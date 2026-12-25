using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

/// <summary>Fake Graph (beta) + Azure Storage: records every request and answers like Intune does.</summary>
internal sealed class FakeIntune : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string Body)> Requests { get; } = [];
    public List<JsonObject> Apps { get; } = [];
    public string? Committed { get; private set; }
    /// <summary>The app that GET returns, for updates of an existing app.</summary>
    public JsonObject? Existing { get; init; }
    public bool FailPatch { get; init; }
    private int _next;
    private bool _awaitingCommit;
    public bool FailStorage { get; init; }
    public bool StallStorage { get; init; }
    public int FirstBlockError;
    public int BlockListErrors;
    /// <summary>403 for this many requests to the first address of an app.</summary>
    public int Forbidden;
    public bool ForbiddenUntilRenewed { get; init; }
    public bool FailRenewal { get; init; }
    /// <summary>403 for every request once this many apps exist.</summary>
    public int ForbiddenFromApp { get; init; } = int.MaxValue;
    public int Renewals { get; private set; }
    private bool _renewed;
    public bool FailRelationships { get; init; }
    public bool DropRelationships { get; init; }
    public Action<JsonObject>? ChangeAssignment { get; init; }
    public bool AddAllDevices { get; init; }
    public Func<Uri, HttpResponseMessage>? AssignmentPage { get; init; }
    internal readonly Dictionary<string, JsonArray> Relationships = [];
    internal readonly Dictionary<string, JsonArray> Assignments = [];
    public bool DropFilterOnAssign { get; init; }
    public int PendingPolls { get; init; }
    private int _polls;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests) Requests.Add((request.Method, url, body));
        string json = "{}";
        if (url.StartsWith("https://storage.example/", StringComparison.Ordinal))
        {
            if (Apps.Count >= ForbiddenFromApp || url.Contains("sig=abc", StringComparison.Ordinal) &&
                (ForbiddenUntilRenewed || Interlocked.Decrement(ref Forbidden) >= 0))
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""
                        <?xml version="1.0" encoding="utf-8"?><Error><Code>AuthenticationFailed</Code><Message>Server failed to authenticate the request.</Message>
                        <AuthenticationErrorDetail>SAS identifier cannot be found for specified signed identifier</AuthenticationErrorDetail></Error>
                        """.Trim(), Encoding.UTF8, "application/xml")
                };
            if (StallStorage) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Interlocked.Exchange(ref FirstBlockError, 0) is > 0 and var status)
            {
                var error = new HttpResponseMessage((HttpStatusCode)status);
                error.Headers.RetryAfter = new(TimeSpan.Zero);
                return error;
            }
            if (url.Contains("comp=blocklist", StringComparison.Ordinal) && Interlocked.Decrement(ref BlockListErrors) >= 0)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return new HttpResponseMessage(HttpStatusCode.Created);
        }
        var path = url.Replace("https://graph.microsoft.com/beta/", string.Empty);
        if (request.Method == HttpMethod.Get && path.StartsWith("deviceAppManagement/mobileApps?", StringComparison.Ordinal))
            json = path.Contains("skiptoken", StringComparison.Ordinal)
                ? """{"value":[{"id":"old-2","displayName":"7-Zip","displayVersion":"23.01"}]}"""
                : """{"value":[{"id":"old-1","displayName":"Zoom","displayVersion":"5.0","publisher":"Zoom"}],"@odata.nextLink":"https://graph.microsoft.com/beta/deviceAppManagement/mobileApps?$skiptoken=x"}""";
        else if (request.Method == HttpMethod.Get && Existing is not null && path == "deviceAppManagement/mobileApps/old-1") json = Existing.ToJsonString();
        else if (request.Method == HttpMethod.Patch && FailPatch) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        else if (request.Method == HttpMethod.Get && path.StartsWith("groups/", StringComparison.Ordinal))
        {
            if (path.StartsWith("groups/gone", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            json = """{"id":"g1","displayName":"SG-Win-Devices"}""";
        }
        else if (request.Method == HttpMethod.Post && path == "deviceAppManagement/mobileApps")
        {
            Apps.Add(JsonNode.Parse(body)!.AsObject());
            json = $$"""{"id":"app-{{++_next}}"}""";
        }
        else if (request.Method == HttpMethod.Post && path.EndsWith("/contentVersions", StringComparison.Ordinal)) json = """{"id":"1"}""";
        else if (request.Method == HttpMethod.Post && path.EndsWith("/files", StringComparison.Ordinal))
        {
            _awaitingCommit = false;
            _renewed = false;
            json = """{"id":"file-1"}""";
        }
        else if (request.Method == HttpMethod.Get && path.EndsWith("/files/file-1", StringComparison.Ordinal))
            json = FailStorage ? """{"uploadState":"azureStorageUriRequestFailed"}"""
                : _polls++ < PendingPolls ? """{"uploadState":"azureStorageUriRequestPending"}"""
                : _renewed && !_awaitingCommit
                ? FailRenewal ? """{"uploadState":"azureStorageUriRenewalFailed"}""" : """{"uploadState":"azureStorageUriRenewalSuccess","azureStorageUri":"https://storage.example/blob?sig=new"}"""
                : !_awaitingCommit
                ? """{"uploadState":"azureStorageUriRequestSuccess","azureStorageUri":"https://storage.example/blob?sig=abc"}"""
                : """{"uploadState":"commitFileSuccess"}""";
        else if (request.Method == HttpMethod.Post && path.EndsWith("/updateRelationships", StringComparison.Ordinal))
        {
            if (FailRelationships)
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    { Content = new StringContent("""{"error":{"code":"BadRequest","message":"Supersedence not allowed"}}""", Encoding.UTF8, "application/json") };
            var id = path.Split('/')[2];
            var list = JsonNode.Parse(body)!["relationships"]!.AsArray();
            Relationships[id] = DropRelationships ? [] : JsonNode.Parse(list.ToJsonString())!.AsArray();
        }
        else if (request.Method == HttpMethod.Get && path.EndsWith("/relationships", StringComparison.Ordinal))
        {
            var id = path.Split('/')[2];
            json = new JsonObject { ["value"] = Relationships.TryGetValue(id, out var list) ? JsonNode.Parse(list.ToJsonString()) : new JsonArray() }.ToJsonString();
        }
        else if (request.Method == HttpMethod.Get && path.StartsWith("groups?", StringComparison.Ordinal))
            json = """{"value":[{"id":"g2","displayName":"SG-Win-Users","groupTypes":[],"securityEnabled":true},{"id":"g1","displayName":"SG-Win-Devices","groupTypes":["DynamicMembership"],"securityEnabled":true}]}""";
        else if (request.Method == HttpMethod.Get && path.StartsWith("deviceManagement/assignmentFilters", StringComparison.Ordinal))
            json = """{"value":[{"id":"f1","displayName":"Win11","platform":"windows10AndLater","assignmentFilterManagementType":"devices","rule":"(device.osVersion -startsWith \"10.0.22\")"},{"id":"f2","displayName":"iOS","platform":"iOS"},{"id":"f3","displayName":"Win apps","platform":"windows10AndLater","assignmentFilterManagementType":"apps"}]}""";
        else if (request.Method == HttpMethod.Post && path.EndsWith("/assign", StringComparison.Ordinal))
        {
            var id = path.Split('/')[2];
            var list = JsonNode.Parse(body)!["mobileAppAssignments"]!.AsArray();
            if (DropFilterOnAssign)
                foreach (var item in list) item!["target"]!.AsObject().Remove("deviceAndAppManagementAssignmentFilterId");
            foreach (var item in list.OfType<JsonObject>()) ChangeAssignment?.Invoke(item);
            if (AddAllDevices) list.Add(IntuneDirectory.Body(new AppAssignment { Target = AssignmentTargetKind.AllDevices }));
            Assignments[id] = JsonNode.Parse(list.ToJsonString())!.AsArray();
        }
        else if (request.Method == HttpMethod.Get && AssignmentPage is not null && request.RequestUri.AbsolutePath.EndsWith("/assignments", StringComparison.Ordinal))
            return AssignmentPage(request.RequestUri);
        else if (request.Method == HttpMethod.Get && path.EndsWith("/assignments", StringComparison.Ordinal))
        {
            var id = path.Split('/')[2];
            json = new JsonObject { ["value"] = Assignments.TryGetValue(id, out var list) ? JsonNode.Parse(list.ToJsonString()) : new JsonArray() }.ToJsonString();
        }
        else if (path.EndsWith("/renewUpload", StringComparison.Ordinal))
        {
            Renewals++;
            _renewed = true;
        }
        else if (path.EndsWith("/commit", StringComparison.Ordinal))
        {
            Committed = body;
            _awaitingCommit = true;
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

public sealed class UploadTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ipt-upload-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string FakeBuild(string appFolder, int contentBytes = 100)
    {
        var output = Directory.CreateDirectory(Path.Combine(_folder, appFolder, "output")).FullName;
        var source = Directory.CreateDirectory(Path.Combine(_folder, appFolder, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "detection.ps1"), "Write-Output 'Installed'");
        var file = Path.Combine(output, "install.intunewin");
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry(IntuneWinFile.DetectionEntry).Open()))
            writer.Write("""
                <ApplicationInfo xmlns:xsd="http://www.w3.org/2001/XMLSchema" ToolVersion="1.8.6">
                  <Name>install.ps1</Name><UnencryptedContentSize>4096</UnencryptedContentSize>
                  <FileName>IntunePackage.intunewin</FileName><SetupFile>install.ps1</SetupFile>
                  <EncryptionInfo><EncryptionKey>ek</EncryptionKey><MacKey>mk</MacKey><InitializationVector>iv</InitializationVector>
                  <Mac>mac</Mac><ProfileIdentifier>ProfileVersion1</ProfileIdentifier><FileDigest>fd</FileDigest>
                  <FileDigestAlgorithm>SHA256</FileDigestAlgorithm></EncryptionInfo>
                </ApplicationInfo>
                """);
        using (var content = zip.CreateEntry("IntuneWinPackage/Contents/IntunePackage.intunewin").Open())
            content.Write(new byte[contentBytes]);
        return file;
    }

    private static PackageProject Project()
    {
        var project = new PackageProject { Name = "Zoom", Version = "6.1", Publisher = "Zoom" };
        project.Apps.Add(new PackageApp { Key = PackageProject.DefaultVariant.Key });
        project.AddComponent(ComponentKind.PowerShellScript, PackageProject.DefaultVariant);
        var user = new AppTarget(InstallContext.User, PackageArchitecture.X86);
        project.AddApp(user);
        project.AddComponent(ComponentKind.PowerShellScript, user);
        project.FindApp(user)!.RestartBehavior = RestartBehavior.Force;
        return project;
    }

    [Fact]
    public void Reads_detection_xml_of_an_intunewin()
    {
        var file = IntuneWinFile.Read(FakeBuild("System x86"));
        Assert.Equal("install.ps1", file.SetupFile);
        Assert.Equal(4096, file.UnencryptedSize);
        Assert.Equal("ek", file.Encryption.EncryptionKey);
        var content = file.ExtractContent();
        try { Assert.Equal(100, new FileInfo(content).Length); } finally { File.Delete(content); }
    }

    [Fact]
    public void Plan_requires_a_built_intunewin_per_app()
    {
        var project = Project();
        Assert.Throws<InvalidOperationException>(() => IntuneUploader.Plan(project, project.Targets));
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target));
        var plan = IntuneUploader.Plan(project, project.Targets.Reverse());
        Assert.Equal(project.Targets, plan.Select(p => p.App.Target)); // install order, not selection order
        Assert.EndsWith(Path.Combine("source", "detection.ps1"), plan[0].DetectionScriptPath);
    }

    [Fact]
    public async Task Lists_tenant_win32_apps_over_all_pages()
    {
        var fake = new FakeIntune();
        using var http = new HttpClient(fake);
        var apps = await new IntuneUploader(http, "token").ListWin32AppsAsync(CancellationToken.None);
        Assert.Equal(["7-Zip 23.01", "Zoom 5.0"], apps.Select(a => a.ToString()));
        // $select with displayVersion fails on the mobileApp base type (400 BadRequest in a real tenant).
        Assert.DoesNotContain(fake.Requests, r => r.Url.Contains("$select", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Uploads_apps_with_content_dependencies_and_supersedence()
    {
        var project = Project();
        project.Description = "Legacy package description";
        project.Apps[1].CompanyPortalDescription = "User app only";
        project = Persistence.PackageProjectSerializer.Deserialize(Persistence.PackageProjectSerializer.Serialize(project));
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target), 7 * 1024 * 1024);
        var user = new AppTarget(InstallContext.User, PackageArchitecture.X86);
        var plan = IntuneUploader.Plan(project, project.Targets, new Dictionary<AppTarget, IReadOnlyList<Supersedence>>
        {
            [user] = [new Supersedence("old-1", "Zoom 5.0", Replace: true), new Supersedence("old-2", "7-Zip 23.01", Replace: false)]
        });
        var fake = new FakeIntune();
        using var http = new HttpClient(fake);
        var uploader = new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero };
        var result = await uploader.UploadAsync(project, plan, "https://contoso.com/privacy", new Dictionary<AppTarget, string>(), null, CancellationToken.None);

        Assert.Equal(["app-1", "app-2"], result.Select(r => r.AppId));
        var system = fake.Apps[0];
        Assert.Equal("Legacy package description", system["description"]!.GetValue<string>());
        Assert.Equal("User app only", fake.Apps[1]["description"]!.GetValue<string>());
        Assert.Equal("#microsoft.graph.win32LobApp", system["@odata.type"]!.GetValue<string>());
        Assert.Equal("system", system["installExperience"]!["runAsAccount"]!.GetValue<string>());
        Assert.Equal("x86,x64", system["applicableArchitectures"]!.GetValue<string>());
        Assert.Equal("https://contoso.com/privacy", system["privacyInformationUrl"]!.GetValue<string>());
        Assert.True(system["rules"]![0]!["runAs32Bit"]!.GetValue<bool>());
        Assert.Equal("user", fake.Apps[1]["installExperience"]!["runAsAccount"]!.GetValue<string>());
        Assert.Equal("force", fake.Apps[1]["installExperience"]!["deviceRestartBehavior"]!.GetValue<string>());

        var blocks = fake.Requests.Where(r => r.Url.Contains("comp=block&", StringComparison.Ordinal)).ToList();
        Assert.Equal(48, blocks.Count); // one balanced wave per 7 MiB app
        Assert.Equal(14 * 1024 * 1024, blocks.Sum(b => b.Body.Length));
        Assert.Null(result[0].Relationships);
        Assert.True(result[1].Relationships!.Success);
        Assert.Equal(3, result[1].Relationships!.Lines.Count);
        Assert.Contains("\"encryptionKey\":\"ek\"", fake.Committed);
        Assert.Contains(fake.Requests, r => r.Method == HttpMethod.Patch && r.Body.Contains("\"committedContentVersion\":\"1\"", StringComparison.Ordinal));

        var relationships = fake.Requests.Single(r => r.Url.EndsWith("app-2/updateRelationships", StringComparison.Ordinal));
        Assert.Contains("\"targetId\":\"app-1\"", relationships.Body);
        Assert.Contains("\"dependencyType\":\"autoInstall\"", relationships.Body);
        Assert.Contains("\"supersedenceType\":\"replace\"", relationships.Body);
        Assert.Contains("\"targetId\":\"old-2\",\"supersedenceType\":\"update\"", relationships.Body); // several per app
        Assert.DoesNotContain(fake.Requests, r => r.Url.EndsWith("app-1/updateRelationships", StringComparison.Ordinal));
    }

    internal (PackageProject Project, IReadOnlyList<AppUpload> Plan) SingleAppPlan()
    {
        var project = Project();
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target));
        return (project, IntuneUploader.Plan(project, [PackageProject.DefaultVariant]));
    }

    [Fact]
    public async Task External_archive_uses_custom_commands_and_detection_without_changing_project()
    {
        var (project, original) = SingleAppPlan();
        var app = Assert.Single(original);
        var path = Path.Combine(Path.GetDirectoryName(app.IntuneWinPath)!, "custom.ps1");
        File.WriteAllText(path, "Write-Output 'custom detection'");
        var external = new ExternalInstaller(app.IntuneWinPath, path, "custom.exe /setup", "custom.exe /remove");
        var plan = IntuneUploader.Plan(project, [app.App.Target], external: external);
        Assert.Equal(path, Assert.Single(plan).DetectionScriptPath);
        var fake = new FakeIntune();
        using var http = new HttpClient(fake);
        var uploader = new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero };
        await uploader.UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), null, CancellationToken.None);
        var body = Assert.Single(fake.Apps);
        Assert.Equal(external.Install, body["installCommandLine"]!.GetValue<string>());
        Assert.Equal(external.Uninstall, body["uninstallCommandLine"]!.GetValue<string>());
        Assert.Contains("install.ps1", project.GetWin32Apps().First().InstallCommand);
        Assert.Throws<InvalidOperationException>(() => IntuneUploader.Plan(project, [app.App.Target],
            external: external with { Uninstall = "" }));
    }

    [Fact]
    public async Task A_failed_block_list_is_retried_without_sending_the_content_again()
    {
        var project = Project();
        project.RemoveApp(project.Targets[1]);
        project.Apps[0].LastIntuneWin = FakeBuild(project.SourceFolderName(project.Targets[0]), 600_000);
        var plan = IntuneUploader.Plan(project, project.Targets);
        var fake = new FakeIntune { BlockListErrors = 2 };
        using var http = new HttpClient(fake);
        var uploader = new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero, StallTimeout = TimeSpan.FromSeconds(4) };
        await uploader.UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), null, CancellationToken.None);
        Assert.Equal(3, fake.Requests.Count(r => r.Url.Contains("comp=blocklist", StringComparison.Ordinal)));
        var blocks = fake.Requests.Where(r => r.Url.Contains("comp=block&", StringComparison.Ordinal)).Select(r => r.Url).ToList();
        Assert.Equal(blocks.Distinct().Count(), blocks.Count);
        Assert.Single(fake.Apps);
    }

    private async Task<List<string>> UploadOne(FakeIntune fake, TimeSpan patience, TimeSpan giveUp)
    {
        var project = Project();
        project.RemoveApp(project.Targets[1]);
        project.Apps[0].LastIntuneWin = FakeBuild(project.SourceFolderName(project.Targets[0]), 1_500_000);
        var plan = IntuneUploader.Plan(project, project.Targets);
        using var http = new HttpClient(fake);
        var log = new List<string>();
        try
        {
            await new IntuneUploader(http, "token")
            {
                PollInterval = TimeSpan.Zero, AddressPause = TimeSpan.FromMilliseconds(1), AddressPatience = patience, AddressGiveUp = giveUp
            }.UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), new SyncProgress(log), CancellationToken.None);
        }
        finally
        {
            lock (log)
            {
                Assert.Contains(log, l => l.Contains("SAS identifier cannot be found") && l.Contains("30 seconds"));
                Assert.DoesNotContain(log, l => l.Contains("sig=")); // the address is a secret
            }
        }
        return log;
    }

    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task A_new_storage_address_gets_time_without_using_up_the_attempts()
    {
        var fake = new FakeIntune { Forbidden = 60 }; // far more than BlockAttempts for the 5 blocks
        await UploadOne(fake, Long, Long);
        Assert.Equal(0, fake.Renewals);
        Assert.Single(fake.Apps);
        Assert.DoesNotContain(fake.Requests, r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task An_address_that_stays_refused_is_renewed_once_for_all_blocks()
    {
        var fake = new FakeIntune { ForbiddenUntilRenewed = true };
        await UploadOne(fake, TimeSpan.Zero, Long);
        Assert.Equal(1, fake.Renewals);
        Assert.Single(fake.Apps);
    }

    [Fact]
    public async Task A_refused_renewal_does_not_end_the_upload()
    {
        // What Intune did on 22 December 2026: 403 on the new address, then azureStorageUriRenewalFailed.
        var fake = new FakeIntune { Forbidden = 60, FailRenewal = true };
        var log = await UploadOne(fake, TimeSpan.Zero, Long);
        Assert.Contains(log, l => l.Contains("azureStorageUriRenewalFailed") && l.Contains("current one"));
        Assert.DoesNotContain(fake.Requests, r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task An_address_that_is_never_accepted_ends_with_the_explanation_of_Azure()
    {
        var fake = new FakeIntune { ForbiddenFromApp = 1 };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => UploadOne(fake, Long, TimeSpan.FromMilliseconds(300)));
        Assert.Contains("SAS identifier cannot be found", error.Message);
        Assert.Contains(fake.Requests, r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public void Only_an_upload_of_the_last_build_to_the_same_tenant_counts_as_uploaded()
    {
        var built = new DateTime(2026, 12, 22, 17, 0, 0, DateTimeKind.Utc);
        var app = new PackageApp { LastBuildUtc = built, LastUploadUtc = built.AddMinutes(5), IntuneAppIds = new() { ["Contoso"] = "1" } };
        Assert.True(app.IsUploaded("contoso")); // package from before the tenant was saved
        app.IntuneAppIds["Fabrikam"] = "2";
        Assert.False(app.IsUploaded("Contoso"));
        app.LastUploadTenant = "Contoso";
        Assert.True(app.IsUploaded("Contoso"));
        Assert.False(app.IsUploaded("Fabrikam"));
        app.LastBuildUtc = built.AddHours(1);
        Assert.False(app.IsUploaded("Contoso"));
    }

    [Fact]
    public async Task When_a_later_app_fails_the_uploaded_app_is_completed_and_kept()
    {
        var project = Project();
        var user = project.Targets[1];
        project.FindApp(user)!.DependsOn.Clear();
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target));
        var plan = IntuneUploader.Plan(project, project.Targets,
            new Dictionary<AppTarget, IReadOnlyList<Supersedence>> { [project.Targets[0]] = [new Supersedence("old-1", "Zoom 5.0", true)] });
        var fake = new FakeIntune { ForbiddenFromApp = 2 };
        using var http = new HttpClient(fake);
        var kept = new List<UploadedApp>();
        var error = await Assert.ThrowsAsync<PartialUploadException>(() =>
            new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero, AddressPause = TimeSpan.Zero, AddressGiveUp = TimeSpan.FromMilliseconds(50) }
                .UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), null, CancellationToken.None, new Keep(kept)));
        Assert.Equal("app-1", Assert.Single(kept).AppId);
        Assert.True(Assert.Single(error.Uploaded).Relationships!.Success);
        Assert.Equal(user, Assert.Single(error.Missing).App.Target);
        Assert.Contains("403", error.Message);
        var deleted = Assert.Single(fake.Requests, r => r.Method == HttpMethod.Delete);
        Assert.EndsWith("mobileApps/app-2", deleted.Url);
    }

    private sealed class Keep(List<UploadedApp> list) : IProgress<UploadedApp>
    {
        public void Report(UploadedApp value) => list.Add(value);
    }

    [Fact]
    public void Large_archives_get_more_time_and_need_enough_temporary_space()
    {
        using var http = new HttpClient();
        var uploader = new IntuneUploader(http, "token");
        Assert.Equal(15, uploader.CommitTimeout(50_000_000).TotalMinutes, 0);
        Assert.Equal(55, uploader.CommitTimeout(10L * 1024 * 1024 * 1024).TotalMinutes, 0);
        IntuneWinFile.RequireSpace(100, 100);
        IntuneWinFile.RequireSpace(100, null); // unknown free space never blocks
        Assert.Throws<IOException>(() => IntuneWinFile.RequireSpace(101, 100));
    }

    [Fact]
    public void Cancelled_extraction_leaves_no_temporary_file()
    {
        var file = IntuneWinFile.Read(FakeBuild("System x86", 5_000_000));
        var before = Directory.GetFiles(Path.GetTempPath(), "ipt-upload-*.bin").ToHashSet();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => file.ExtractContent(null, cancel.Token));
        File.WriteAllBytes(file.Path, File.ReadAllBytes(file.Path)[..2_000]); // damaged archive
        Assert.ThrowsAny<Exception>(() => file.ExtractContent());
        Assert.DoesNotContain(Directory.GetFiles(Path.GetTempPath(), "ipt-upload-*.bin"), f => !before.Contains(f));
    }

    [Fact]
    public async Task Failed_upload_logs_the_state_and_removes_the_incomplete_app()
    {
        var project = Project();
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target));
        var plan = IntuneUploader.Plan(project, [PackageProject.DefaultVariant]);
        var fake = new FakeIntune { FailStorage = true };
        using var http = new HttpClient(fake);
        var log = new List<string>();
        var uploader = new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uploader.UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), new SyncProgress(log), CancellationToken.None));
        Assert.Contains("azureStorageUriRequestFailed", error.Message);
        Assert.Contains(fake.Requests, r => r.Method == HttpMethod.Delete && r.Url.EndsWith("mobileApps/app-1", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("Removed the incomplete app", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Relationship_problems_are_reported_without_failing_the_upload(bool fail, bool drop)
    {
        var project = Project();
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target));
        var user = new AppTarget(InstallContext.User, PackageArchitecture.X86);
        var plan = IntuneUploader.Plan(project, [user], new Dictionary<AppTarget, IReadOnlyList<Supersedence>>
        {
            [user] = [new Supersedence("old-1", "Zoom 5.0", Replace: true)]
        });
        var fake = new FakeIntune { FailRelationships = fail, DropRelationships = drop };
        using var http = new HttpClient(fake);
        var result = await new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero }
            .UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), null, CancellationToken.None);
        var relationships = Assert.Single(result).Relationships!;
        Assert.False(relationships.Success);
        Assert.Contains(relationships.Lines, l => l.Contains("Zoom 5.0", StringComparison.Ordinal));
        Assert.DoesNotContain(fake.Requests, r => r.Method == HttpMethod.Delete); // the app itself stays
    }

    [Fact]
    public async Task Pending_state_is_logged_while_waiting()
    {
        var project = Project();
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target));
        var plan = IntuneUploader.Plan(project, [PackageProject.DefaultVariant]);
        var fake = new FakeIntune { PendingPolls = 3 };
        using var http = new HttpClient(fake);
        var log = new List<string>();
        await new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero }
            .UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), new SyncProgress(log), CancellationToken.None);
        Assert.Contains(log, l => l.StartsWith("Intune state: azureStorageUriRequestPending", StringComparison.Ordinal));
        Assert.Contains(log, l => l.StartsWith("All 1 block(s) sent", StringComparison.Ordinal));
        Assert.Contains(log, l => l.StartsWith("Upload time:", StringComparison.Ordinal) &&
            l.Contains("Azure transfer") && l.Contains("Intune commit"));
        Assert.DoesNotContain(fake.Requests, r => r.Method == HttpMethod.Delete);
    }

    [Theory]
    [InlineData(1, 24, 1)]
    [InlineData(524287, 24, 1)]
    [InlineData(524288, 24, 2)]
    [InlineData(16777217, 24, 24)]
    [InlineData(50331649, 24, 48)]
    [InlineData(16777217, 1, 9)]
    [InlineData(16777217, 128, 32)]
    [InlineData(21474836480L, 24, 10248)]
    public void Blocks_cover_the_file_without_an_empty_tail(long bytes, int parallel, int expected)
    {
        var (count, size) = IntuneUploader.BlockLayout(bytes, parallel);
        Assert.Equal(expected, count);
        Assert.InRange(size, 1, 2 * 1024 * 1024);
        Assert.InRange(bytes - (long)(count - 1) * size, 1, size);
    }

    [Fact]
    public async Task Temporary_storage_failure_retries_only_the_failed_block()
    {
        var project = Project();
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target));
        var plan = IntuneUploader.Plan(project, [PackageProject.DefaultVariant]);
        foreach (var status in new[] { 408, 429, 503 })
        {
            var fake = new FakeIntune { FirstBlockError = status };
            using var http = new HttpClient(fake);
            var log = new List<string>();
            await new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero }
                .UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), new SyncProgress(log), CancellationToken.None);
            Assert.Single(fake.Apps);
            Assert.Equal(2, fake.Requests.Count(r => r.Url.Contains("comp=block&")));
            Assert.Contains(log, line => line.Contains($"HTTP {status}") && line.Contains("retrying"));
        }
    }

    [Fact]
    public async Task Missing_payload_creates_no_remote_app()
    {
        var project = Project();
        foreach (var app in project.Apps) app.LastIntuneWin = FakeBuild(project.SourceFolderName(app.Target));
        var plan = IntuneUploader.Plan(project, [PackageProject.DefaultVariant]);
        using (var zip = ZipFile.Open(plan.Single().IntuneWinPath, ZipArchiveMode.Update))
            zip.GetEntry("IntuneWinPackage/Contents/IntunePackage.intunewin")!.Delete();
        var fake = new FakeIntune();
        using var http = new HttpClient(fake);
        await Assert.ThrowsAsync<InvalidDataException>(() => new IntuneUploader(http, "token")
            .UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), null, CancellationToken.None));
        Assert.Empty(fake.Requests);
    }
}

public sealed class UploadStallTests : IDisposable
{
    private readonly UploadTests _helper = new();

    public void Dispose() => _helper.Dispose();

    [Fact]
    public async Task Stalled_storage_upload_fails_with_a_clear_message_and_cleans_up()
    {
        var (project, plan) = _helper.SingleAppPlan();
        var fake = new FakeIntune { StallStorage = true };
        using var http = new HttpClient(fake);
        var log = new List<string>();
        var uploader = new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero, StallTimeout = TimeSpan.FromMilliseconds(200), ResponseTimeout = TimeSpan.FromMilliseconds(200) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            uploader.UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), new SyncProgress(log), CancellationToken.None));
        Assert.Contains("storage.example", error.Message);
        Assert.Contains("blob.core.windows.net", error.Message);
        Assert.Equal(4, log.Count(l => l.Contains("retrying", StringComparison.Ordinal)));
        Assert.Contains(fake.Requests, r => r.Method == HttpMethod.Delete);
    }
}

public sealed class AssignmentTests : IDisposable
{
    private readonly UploadTests _helper = new();

    public void Dispose() => _helper.Dispose();

    private static AppAssignment DeviceGroup() => new()
    {
        Intent = AssignmentIntent.Required, Target = AssignmentTargetKind.DeviceGroup, GroupId = "g1", GroupName = "SG-Win-Devices",
        FilterId = "f1", FilterName = "Win11", FilterMode = AssignmentFilterMode.Include
    };

    [Fact]
    public async Task Searches_groups_and_lists_only_windows_device_filters()
    {
        var fake = new FakeIntune();
        using var http = new HttpClient(fake);
        var directory = new IntuneDirectory(http, "token");
        var groups = await directory.SearchGroupsAsync("SG-Win's", CancellationToken.None);
        Assert.Equal(["SG-Win-Devices", "SG-Win-Users"], groups.Select(g => g.DisplayName));
        Assert.True(groups[0].Dynamic);
        Assert.Contains(fake.Requests, r => r.Url.Contains("startswith(displayName,'SG-Win''s')", StringComparison.Ordinal));
        var filters = await directory.ListWindowsFiltersAsync(CancellationToken.None);
        Assert.Equal(["Win11"], filters.Select(f => f.DisplayName));
    }

    [Fact]
    public void ValidatesAssignments()
    {
        Assert.Empty(DeviceGroup().Validate());
        Assert.NotEmpty(new AppAssignment { Target = AssignmentTargetKind.DeviceGroup }.Validate()); // no group
        Assert.Empty(new AppAssignment { Intent = AssignmentIntent.Available, Target = AssignmentTargetKind.AllDevices }.Validate()); // Available for devices is allowed
        Assert.NotEmpty(new AppAssignment { Target = AssignmentTargetKind.UserGroup, GroupId = "g2", FilterId = "f1" }.Validate());
        Assert.NotEmpty(new AppAssignment { Target = AssignmentTargetKind.DeviceGroup, GroupId = "g1", Exclude = true, FilterId = "f1" }.Validate());
        Assert.Empty(new AppAssignment { Intent = AssignmentIntent.Available, Target = AssignmentTargetKind.UserGroup, GroupId = "g2" }.Validate());
        Assert.Empty(new AppAssignment { Intent = AssignmentIntent.Available, Target = AssignmentTargetKind.DeviceGroup, GroupId = "g1", FilterId = "f1" }.Validate());
    }

    [Fact]
    public void Builds_graph_assignment_bodies()
    {
        var device = IntuneDirectory.Body(DeviceGroup());
        Assert.Equal("required", device["intent"]!.GetValue<string>());
        Assert.Equal("#microsoft.graph.groupAssignmentTarget", device["target"]!["@odata.type"]!.GetValue<string>());
        Assert.Equal("f1", device["target"]!["deviceAndAppManagementAssignmentFilterId"]!.GetValue<string>());
        Assert.Equal("include", device["target"]!["deviceAndAppManagementAssignmentFilterType"]!.GetValue<string>());
        Assert.Equal("#microsoft.graph.win32LobAppAssignmentSettings", device["settings"]!["@odata.type"]!.GetValue<string>());
        var exclude = IntuneDirectory.Body(new AppAssignment { Target = AssignmentTargetKind.UserGroup, GroupId = "g2", Exclude = true });
        Assert.Equal("#microsoft.graph.exclusionGroupAssignmentTarget", exclude["target"]!["@odata.type"]!.GetValue<string>());
        var users = IntuneDirectory.Body(new AppAssignment { Intent = AssignmentIntent.Available, Target = AssignmentTargetKind.AllUsers });
        Assert.Equal("#microsoft.graph.allLicensedUsersAssignmentTarget", users["target"]!["@odata.type"]!.GetValue<string>());
        Assert.Equal("available", users["intent"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Upload_assigns_from_the_package_per_tenant_and_confirms(bool dropFilter, bool expected)
    {
        var (project, _) = _helper.SingleAppPlan();
        project.FindApp(PackageProject.DefaultVariant)!.Assignments["Contoso"] =
            [DeviceGroup(), new AppAssignment { Intent = AssignmentIntent.Available, Target = AssignmentTargetKind.AllUsers }];
        Assert.Empty(IntuneUploader.Plan(project, [PackageProject.DefaultVariant], tenantName: "Other")[0].Assignments);
        var plan = IntuneUploader.Plan(project, [PackageProject.DefaultVariant], tenantName: "Contoso");
        Assert.Equal(2, plan[0].Assignments.Count);

        var fake = new FakeIntune { DropFilterOnAssign = dropFilter };
        using var http = new HttpClient(fake);
        var result = await new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero }
            .UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), null, CancellationToken.None);
        var assignments = Assert.Single(result).Assignments!;
        Assert.Equal(expected, assignments.Success);
        Assert.Equal(dropFilter ? 3 : 2, assignments.Lines.Count);
        Assert.Contains(fake.Requests, r => r.Url.EndsWith("/assign", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Readback_rejects_wrong_intent_or_reversed_filter(bool changeIntent)
    {
        var fake = new FakeIntune
        {
            ChangeAssignment = row =>
            {
                if (changeIntent) row["intent"] = "uninstall";
                else row["target"]!["deviceAndAppManagementAssignmentFilterType"] = "exclude";
            }
        };
        using var http = new HttpClient(fake);
        var assignment = changeIntent ? new AppAssignment { Target = AssignmentTargetKind.AllDevices } : DeviceGroup();
        var result = await new IntuneDirectory(http, "token").AssignAsync("test", [assignment], null, CancellationToken.None);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task Readback_flags_unexpected_all_devices_even_when_the_requested_group_is_present()
    {
        using var http = new HttpClient(new FakeIntune { AddAllDevices = true });
        var result = await new IntuneDirectory(http, "token").AssignAsync("test", [DeviceGroup()], null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains(result.Lines, s => s.StartsWith("UNEXPECTED") && s.Contains("allDevicesAssignmentTarget"));
    }

    private const string NextAssignments = "https://graph.microsoft.com/beta/deviceAppManagement/mobileApps/test/assignments?$skiptoken=A%2BB%3D";

    private static HttpResponseMessage Page(string? next, params AppAssignment[] assignments)
    {
        var data = new JsonObject
        {
            ["value"] = new JsonArray(assignments.Select(a => (JsonNode)IntuneDirectory.Body(a)).ToArray()),
            ["@odata.nextLink"] = next
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(data.ToJsonString()) };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Assignments_are_compared_across_pages_without_resubmitting(bool expectAllDevices)
    {
        var all = new AppAssignment { Target = AssignmentTargetKind.AllDevices };
        var fake = new FakeIntune
        {
            AssignmentPage = uri => uri.OriginalString == NextAssignments ? Page(null, all) : Page(NextAssignments, DeviceGroup())
        };
        using var http = new HttpClient(fake);
        var result = await new IntuneDirectory(http, "token").AssignAsync("test",
            expectAllDevices ? [all, DeviceGroup()] : [DeviceGroup()], null, CancellationToken.None);
        Assert.Equal(expectAllDevices, result.Success);
        Assert.Equal(2, result.Lines.Count);
        if (!expectAllDevices) Assert.Contains(result.Lines, s => s.StartsWith("UNEXPECTED"));
        Assert.Single(fake.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal(2, fake.Requests.Count(r => r.Method == HttpMethod.Get));
    }

    [Theory]
    [InlineData("https://example.org/assignments?$skiptoken=x", 1)]
    [InlineData("https://graph.microsoft.com/beta/deviceAppManagement/mobileApps/other/assignments?$skiptoken=x", 1)]
    [InlineData(NextAssignments, 2)]
    public async Task Assignment_verification_stops_on_foreign_or_repeated_links(string link, int requests)
    {
        var fake = new FakeIntune { AssignmentPage = _ => Page(link) };
        using var http = new HttpClient(fake);
        var result = await new IntuneDirectory(http, "token").VerifyAssignmentsAsync("test", [DeviceGroup()], null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.StartsWith("INCOMPLETE", Assert.Single(result.Lines));
        Assert.Equal(requests, fake.Requests.Count);
        Assert.All(fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Theory]
    [InlineData("forbidden")]
    [InlineData("network")]
    [InlineData("invalid")]
    public async Task Incomplete_assignment_page_does_not_claim_missing_targets(string error)
    {
        var fake = new FakeIntune
        {
            AssignmentPage = uri => uri.Query.Length == 0 ? Page(NextAssignments) : error switch
            {
                "forbidden" => new HttpResponseMessage(HttpStatusCode.Forbidden),
                "network" => throw new HttpRequestException(),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"value":[null]}""") }
            }
        };
        using var http = new HttpClient(fake);
        var result = await new IntuneDirectory(http, "token").AssignAsync("test", [DeviceGroup()], null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.StartsWith("INCOMPLETE", Assert.Single(result.Lines));
        Assert.Single(fake.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public void Assignments_survive_save_and_load()
    {
        var (project, _) = _helper.SingleAppPlan();
        project.FindApp(PackageProject.DefaultVariant)!.Assignments["Contoso"] = [DeviceGroup()];
        var json = IntunePrepTool.Core.Persistence.PackageProjectSerializer.Serialize(project);
        Assert.Contains("\"deviceGroup\"", json, StringComparison.OrdinalIgnoreCase);
        var loaded = IntunePrepTool.Core.Persistence.PackageProjectSerializer.Deserialize(json);
        var assignment = Assert.Single(loaded.FindApp(PackageProject.DefaultVariant)!.Assignments["contoso"]);
        Assert.Equal(("g1", "f1", AssignmentTargetKind.DeviceGroup), (assignment.GroupId, assignment.FilterId, assignment.Target));
    }
}

/// <summary>IProgress that records synchronously (Progress&lt;T&gt; posts to the thread pool).</summary>
internal sealed class SyncProgress(List<string> log) : IProgress<string>
{
    public void Report(string value) => log.Add(value);
}
