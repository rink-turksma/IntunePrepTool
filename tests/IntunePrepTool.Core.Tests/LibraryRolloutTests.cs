using System.Net;
using IntunePrepTool.Core.Building;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

public sealed class LibraryRolloutTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt library rollout ");
    private readonly LibraryLocation _library;
    private readonly Guid _package, _v31, _v32, _zone, _noord = Guid.NewGuid();
    private readonly FakeIntuneWinBuilder _builder = new();
    private readonly List<string> _log = [];

    public LibraryRolloutTests()
    {
        var root = _temp.CreateSubdirectory("Library").FullName;
        _library = new(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
        var first = LibraryPackages.Add(_library, Package("3.1", "app-31"), null);
        (_package, _v31) = (first.PackageId, first.VersionId);
        _v32 = LibraryPackages.Add(_library, Package("3.2", null), null, target: new(VersionOf: _package)).VersionId;
        _zone = LibraryZones.Add(_library, "Update zone A").Zones[0].ZoneId;
        LibraryZones.SetTenant(_library, new(_noord, "Noord", null, _zone));
        Choose(LibraryAudience.Test, Group("t1"));
        Choose(LibraryAudience.Production, Group("p1"), Group("p2"));
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private string Package(string version, string? id, bool user = false)
    {
        var project = new PackageProject { Name = "Editor", Version = version };
        var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
        project.Apps.Add(new PackageApp { Key = target.Key });
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).SetCode(false, "Write-Output 'demo'");
        if (user)
        {
            var other = new AppTarget(InstallContext.User, PackageArchitecture.X64);
            project.AddApp(other);
            ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, other)).SetCode(false, "Write-Output 'demo'");
            project.FindApp(other)!.DependsOn = [target.Key];
        }
        if (id != null) project.FindApp(target)!.IntuneAppIds["Noord"] = id;
        var file = Path.Combine(_temp.FullName, "Editor.iptpkg");
        PackageProjectSerializer.Save(project, file);
        return file;
    }

    private static AppAssignment Group(string id) => new() { GroupId = id, GroupName = "SG " + id };
    private void Choose(LibraryAudience audience, params AppAssignment[] items) => LibraryTargets.Set(_library, new(_package, _noord, audience, null, items));
    private LibrarySnapshot Open() => LibraryStore.Open(_library.Folder);

    private static FakeIntune Intune(params (string Id, string Version, JsonObject[] Rows)[] apps)
    {
        var fake = new FakeIntune { Published = apps.ToDictionary(a => a.Id, a => (string?)a.Version) };
        foreach (var (id, _, rows) in apps) fake.Assignments[id] = new JsonArray([.. rows]);
        return fake;
    }

    private static JsonObject Row(string group) => IntuneDirectory.Body(Group(group));

    private static RolloutTenant Tenant(FakeIntune fake)
    {
        var http = new HttpClient(fake);
        return new(new IntuneDirectory(http, "token"), new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero }, [], [], ["Noord"]);
    }

    private async Task<PromotionPlan> Plan(FakeIntune fake, LibraryAudience audience, Guid? version = null)
    {
        var library = Open();
        var reading = await LibraryPromotion.ReadAsync(library, _package, _noord, ["Noord"], Tenant(fake).Directory, [], [], default);
        return LibraryPromotion.Plan(library, version ?? _v32, _zone, audience, LibraryPackages.AppList(library, version ?? _v32), [reading]);
    }

    private async Task<RolloutResult> Run(FakeIntune fake, PromotionPlan plan, LibraryWriter? writer = null, CancellationToken ct = default)
    {
        using var build = new LibraryBuild(Open(), plan.Version.VersionId, new JsonCustomerRepository(Path.Combine(_temp.FullName, "customers.json")), _builder);
        return await LibraryRollout.RunAsync(_library, writer, plan, _noord, build, _ => Task.FromResult(Tenant(fake)), new Log(_log), ct);
    }

    private sealed class Log(List<string> lines) : IProgress<string>
    {
        public void Report(string value) { lock (lines) lines.Add(value); }
    }

    private static string[] Groups(FakeIntune fake, string app) => fake.Assignments.TryGetValue(app, out var rows) ? [.. rows.Select(r => r!["target"]!["groupId"]!.ToString())] : [];
    private static string[] Writes(FakeIntune fake) => [.. fake.Requests.Where(r => r.Method != HttpMethod.Get && r.Url.StartsWith("https://graph", StringComparison.Ordinal))
        .Select(r => $"{r.Method} {r.Url.Split("mobileApps", 2)[1]}")];

    [Fact]
    public async Task A_new_version_gets_the_group_before_the_old_one_loses_it()
    {
        var fake = Intune(("app-31", "3.1", [Row("t1"), Row("p1"), Row("p2")]));
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.True(result.State == RolloutState.Done, result.Message + string.Join('\n', _log));
        Assert.Equal(PromotionState.UpToDate, result.After!.State);
        Assert.Equal(["t1"], Groups(fake, "app-1"));
        Assert.Equal(["p1", "p2"], Groups(fake, "app-31"));
        var writes = Writes(fake);
        Assert.True(Array.IndexOf(writes, "POST /app-1/assign") is > 0 and var first && first < Array.IndexOf(writes, "POST /app-31/assign"));
        Assert.Equal("3.2", fake.Apps.Single()["displayVersion"]!.ToString());
        Assert.Contains($"library: {_package:D} {_v32:D} System-x64", fake.Apps.Single()["notes"]!.ToString());

        // The library knows the app now, and has the operation with its outcome.
        Assert.Contains(Open().Apps, a => a.AppId == "app-1" && a.Assignments!.Single().GroupId == "t1");
        var operation = Assert.Single(LibraryRollout.Operations(_library));
        // The new app says itself that it supersedes the old one.
        var link = Assert.Single(fake.Relationships["app-1"])!;
        Assert.Equal(("#microsoft.graph.mobileAppSupersedence", "app-31", "replace"), (link["@odata.type"]!.ToString(), link["targetId"]!.ToString(), link["supersedenceType"]!.ToString()));
        Assert.Equal((RolloutState.Done, 4, 4), (operation.State, operation.Steps.Length, operation.Results.Length));
        Assert.NotNull(operation.EndedUtc);
        Assert.Empty(Directory.GetDirectories(Path.GetTempPath(), "IntunePrepTool-rollout-*"));

        // Production uses the same app: no build and no upload.
        result = await Run(fake, await Plan(fake, LibraryAudience.Production));
        Assert.Equal(RolloutState.Done, result.State);
        Assert.Equal((1, 1), (_builder.Builds, fake.Apps.Count));
        Assert.Equal(["t1", "p1", "p2"], Groups(fake, "app-1"));
        Assert.Empty(Groups(fake, "app-31"));
        Assert.Equal(2, LibraryRollout.Operations(_library).Count);
        Assert.Equal(("3.2", "Noord", "Update zone A"), (operation.Version, operation.Tenant, operation.Zone));
        Assert.Equal(LibraryAudience.Production, Assert.Single(LibraryRollout.Operations(_library, _package, newest: 1)).Audience);
        Assert.Empty(LibraryRollout.Operations(_library, Guid.NewGuid()));
        // A record of Preview67 and older does not have the package in its name.
        var record = Directory.GetFiles(Path.Combine(_library.Folder, "operations")).Order().First();
        Assert.EndsWith($"-{_package:N}.json", record);
        File.Move(record, record.Replace($"-{_package:N}", ""));
        Assert.Equal(2, LibraryRollout.Operations(_library, _package).Count);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(fake, await Plan(fake, LibraryAudience.Production)));
    }

    [Fact]
    public async Task An_app_that_was_there_already_supersedes_and_keeps_its_other_relationships()
    {
        var fake = Intune(("app-32", "3.2", []), ("app-31", "3.1", [Row("t1")]));
        LibraryStatus.Save(_library, [new(_package, _noord, "System-x64", "app-32", "Editor", "3.2", true, [], DateTime.UtcNow)]);
        fake.Relationships["app-32"] = new JsonArray(new JsonObject { ["@odata.type"] = "#microsoft.graph.mobileAppDependency", ["targetId"] = "runtime", ["dependencyType"] = "detect", ["targetType"] = "child" });
        var library = Open();
        var reading = await LibraryPromotion.ReadAsync(library, _package, _noord, ["Noord"], Tenant(fake).Directory, [], [], default);
        var plan = LibraryPromotion.Plan(library, _v32, _zone, LibraryAudience.Test, LibraryPackages.AppList(library, _v32), [reading], replace: false);
        var result = await Run(fake, plan);
        Assert.True(result.State == RolloutState.Done, result.Message + string.Join('\n', _log));
        Assert.Empty(fake.Apps);
        Assert.Equal([("runtime", "detect"), ("app-31", "update")], fake.Relationships["app-32"].Select(r => (r!["targetId"]!.ToString(), (r["dependencyType"] ?? r["supersedenceType"])!.ToString())));
        Assert.Contains("Superseded Editor 3.1 (install over it).", result.Results);

        // Not confirmed: the old version keeps its group, and the proposal still has the step.
        fake = new FakeIntune { Published = new() { ["app-32"] = "3.2", ["app-31"] = "3.1" }, DropRelationships = true };
        fake.Assignments["app-31"] = new JsonArray(Row("t1"));
        result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.Equal(RolloutState.NothingChanged, result.State);
        Assert.Contains("supersedence", result.Message);
        Assert.Equal(["t1"], Groups(fake, "app-31"));
        Assert.Empty(Groups(fake, "app-32"));
    }

    [Fact]
    public async Task What_the_new_version_does_not_have_any_more_goes_with_the_old_one()
    {
        LibraryStatus.Save(_library, [.. new[] { ("app-x86", "System-x86"), ("app-user", "User-x64") }.Select(a => new LibraryTenantApp(_package, _noord, a.Item2, a.Item1, "Editor", "3.1", true, [], DateTime.UtcNow))]);
        var fake = Intune(("app-x86", "3.1", [Row("t1"), Row("p1")]), ("app-user", "3.1", [Row("t1")]));
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.True(result.State == RolloutState.Done, result.Message + string.Join('\n', _log));
        Assert.Equal(("t1", "p1", ""), (string.Join(",", Groups(fake, "app-1")), string.Join(",", Groups(fake, "app-x86")), string.Join(",", Groups(fake, "app-user"))));
        Assert.Equal("app-x86", Assert.Single(fake.Relationships["app-1"])!["targetId"]!.ToString());
        result = await Run(fake, await Plan(fake, LibraryAudience.Production));
        Assert.Equal((RolloutState.Done, 0), (result.State, Groups(fake, "app-x86").Length));
    }

    [Fact]
    public void A_package_file_is_read_once_but_a_change_is_noticed()
    {
        var file = Path.Combine(LibraryStore.VersionFolder(_library.Folder, _v31), LibraryPackages.PackageFile);
        Assert.Equal(["app-31"], LibraryPackages.Apps(Open(), _v31, ["Noord"]).Single().IntuneIds);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(["app-31"], LibraryPackages.Apps(Open(), _v31, ["Noord"]).Single().IntuneIds);
        File.WriteAllText(file, File.ReadAllText(file).Replace("app-31", "app-31b"));
        Assert.Equal(["app-31b"], LibraryPackages.Apps(Open(), _v31, ["Noord"]).Single().IntuneIds);
        File.Delete(file);
        Assert.ThrowsAny<IOException>(() => LibraryPackages.Apps(Open(), _v31, ["Noord"]));
    }

    [Fact]
    public async Task One_zone_of_a_tenant_moves_and_its_other_zone_stays()
    {
        var second = LibraryZones.Add(_library, "Update zone B").Zones[1].ZoneId;
        LibraryZones.SetTenant(_library, Open().Tenants.Single().WithZones([_zone, second]));
        LibraryTargets.Set(_library, new(_package, _noord, LibraryAudience.Test, null, [Group("b1")], ZoneId: second));
        var fake = Intune(("app-31", "3.1", [Row("t1"), Row("b1"), Row("p1"), Row("p2")]));

        async Task<PromotionPlan> For(Guid zone)
        {
            var library = Open();
            var reading = await LibraryPromotion.ReadAsync(library, _package, _noord, ["Noord"], Tenant(fake).Directory, [], [], default);
            return LibraryPromotion.Plan(library, _v32, zone, LibraryAudience.Test, LibraryPackages.AppList(library, _v32), [reading]);
        }
        var result = await Run(fake, await For(second));
        Assert.True(result.State == RolloutState.Done, result.Message + string.Join('\n', _log));
        Assert.Equal(["b1"], Groups(fake, "app-1"));
        Assert.Equal(["t1", "p1", "p2"], Groups(fake, "app-31"));
        Assert.Equal(second, LibraryRollout.Operations(_library).Single().ZoneId);

        // The first zone follows later, with the same app and without another upload.
        result = await Run(fake, await For(_zone));
        Assert.True(result.State == RolloutState.Done, result.Message + string.Join('\n', _log));
        Assert.Equal(["b1", "t1"], Groups(fake, "app-1"));
        Assert.Equal(["p1", "p2"], Groups(fake, "app-31"));
        Assert.Equal((1, 1), (_builder.Builds, fake.Apps.Count));
    }

    [Fact]
    public async Task What_others_set_in_Intune_stays()
    {
        JsonObject changed = Row("t1"), elsewhere = Row("x9"), policy = Row("p9");
        changed["intent"] = "available";
        changed["settings"]!["autoUpdateSettings"] = new JsonObject { ["mode"] = "secret" };
        elsewhere["settings"]!["vendor"] = "kept";
        policy["source"] = "policySets";
        var fake = Intune(("app-31", "3.2", [changed, elsewhere, policy]));
        // Intune does not touch assignments of a policy set when a list is replaced.
        fake.Lose = (method, url) =>
        {
            if (method == HttpMethod.Post && url.EndsWith("/assign", StringComparison.Ordinal)) fake.Assignments["app-31"].Add(policy.DeepClone());
        };
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.True(result.State == RolloutState.Done, result.Message);
        var rows = fake.Assignments["app-31"];
        Assert.Equal(["t1", "x9", "p9"], Groups(fake, "app-31"));
        Assert.Equal(("required", "secret"), (rows[0]!["intent"]!.ToString(), rows[0]!["settings"]!["autoUpdateSettings"]!["mode"]!.ToString()));
        Assert.Equal("kept", rows[1]!["settings"]!["vendor"]!.ToString());
        Assert.DoesNotContain("p9", fake.Requests.Last(r => r.Url.EndsWith("/assign", StringComparison.Ordinal)).Body);
    }

    [Fact]
    public async Task Another_situation_than_the_user_saw_changes_nothing()
    {
        var fake = Intune(("app-31", "3.1", [Row("t1")]));
        var plan = await Plan(fake, LibraryAudience.Test);
        fake.Assignments["app-31"].Add(Row("x9"));
        var result = await Run(fake, plan);
        Assert.Equal(RolloutState.NothingChanged, result.State);
        Assert.Contains("different from what you saw", result.Message);
        Assert.Contains(result.After!.Notes, n => n.Contains("stays for"));
        // The same for the library: other groups were chosen in the meantime.
        plan = await Plan(fake, LibraryAudience.Test);
        Choose(LibraryAudience.Test, Group("t2"));
        Assert.Equal(RolloutState.NothingChanged, (await Run(fake, plan)).State);
        Assert.Empty(Writes(fake));
        Assert.Empty(LibraryRollout.Operations(_library));
    }

    [Fact]
    public async Task The_old_version_keeps_its_group_when_the_new_one_is_not_confirmed()
    {
        var fake = Intune(("app-31", "3.1", [Row("t1")]));
        fake.Answer = (method, url) => method == HttpMethod.Post && url.EndsWith("/app-1/assign", StringComparison.Ordinal) ? new(HttpStatusCode.Forbidden) : null;
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.Equal(RolloutState.Incomplete, result.State);
        Assert.Equal(["t1"], Groups(fake, "app-31"));
        Assert.Equal(RolloutState.Incomplete, Assert.Single(LibraryRollout.Operations(_library)).State);
        // The app is there already, so only the assignments are left.
        Assert.Equal([PromotionStepKind.Add, PromotionStepKind.Remove], result.After!.Steps.Select(s => s.Kind));
        fake.Answer = null;
        Assert.Equal(RolloutState.Done, (await Run(fake, await Plan(fake, LibraryAudience.Test))).State);
        Assert.Equal((1, 1), (fake.Apps.Count, _builder.Builds));
    }

    [Fact]
    public async Task A_lost_answer_is_read_back_and_not_sent_again()
    {
        var fake = Intune(("app-31", "3.2", []));
        fake.Lose = (method, url) => { if (method == HttpMethod.Post) throw new HttpRequestException("Connection lost."); };
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.Equal(RolloutState.Done, result.State);
        Assert.Equal(["POST /app-31/assign"], Writes(fake));

        // Not carried out at all: nothing changed, and that is certain too.
        fake = Intune(("app-31", "3.2", []));
        fake.Answer = (method, _) => method == HttpMethod.Post ? throw new HttpRequestException("Connection lost.") : null;
        result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.Equal(RolloutState.NothingChanged, result.State);
        Assert.Contains("Connection lost", result.Message);

        // Nothing can be read any more.
        fake = Intune(("app-31", "3.2", []));
        var plan = await Plan(fake, LibraryAudience.Test);
        var lost = false;
        fake.Lose = (method, _) => { if (method == HttpMethod.Post) { lost = true; throw new HttpRequestException("Connection lost."); } };
        fake.Answer = (_, _) => lost ? throw new HttpRequestException("Offline.") : null;
        result = await Run(fake, plan);
        Assert.Equal((RolloutState.Incomplete, null), (result.State, result.After));
        Assert.Contains("Review again", result.Message);
    }

    [Fact]
    public async Task An_app_whose_ID_was_not_saved_is_found_and_not_made_again()
    {
        var fake = Intune(("app-31", "3.1", [Row("t1")]), ("lost-1", "3.2", []));
        fake.Notes["lost-1"] = "Created with IntunePrepTool 2.0\n" + LibraryRollout.Origin(_package, _v32, "System-x64");
        var plan = await Plan(fake, LibraryAudience.Test);
        Assert.Equal([PromotionStepKind.Supersede, PromotionStepKind.Add, PromotionStepKind.Remove], plan.Tenants[0].Steps.Select(s => s.Kind));
        Assert.Equal(RolloutState.Done, (await Run(fake, plan)).State);
        Assert.Equal(["t1"], Groups(fake, "lost-1"));
        Assert.Contains(Open().Apps, a => a.AppId == "lost-1");

        // Half an upload is not usable, and no reason to make a second app.
        fake.Notes["half-1"] = LibraryRollout.Origin(_package, _v31, "System-x64");
        fake.Published!["half-1"] = "3.1";
        fake.WithoutContent.Add("half-1");
        var tenant = (await Plan(fake, LibraryAudience.Production)).Tenants[0];
        Assert.Contains("without its content (half-1)", Assert.Single(tenant.Blockers));
    }

    [Fact]
    public async Task A_failed_upload_leaves_no_app_and_no_assignment()
    {
        var fake = new FakeIntune { Published = new() { ["app-31"] = "3.1" }, FailStorage = true };
        fake.Assignments["app-31"] = new JsonArray(Row("t1"));
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.Equal(RolloutState.NothingChanged, result.State);
        Assert.Equal(["app-31"], fake.Published!.Keys);
        Assert.DoesNotContain(Writes(fake), w => w.EndsWith("/assign", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancelling_stops_before_the_next_step()
    {
        var fake = Intune(("app-31", "3.1", [Row("t1")]));
        using var stop = new CancellationTokenSource();
        fake.Lose = (method, url) => { if (url.EndsWith("/app-1/assign", StringComparison.Ordinal)) stop.Cancel(); };
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test), ct: stop.Token);
        // The list that was being saved is finished and checked. The old version was not touched.
        Assert.Equal(RolloutState.Incomplete, result.State);
        Assert.Equal(["t1", "t1"], [.. Groups(fake, "app-1"), .. Groups(fake, "app-31")]);
        Assert.Equal(PromotionStepKind.Remove, result.After!.Steps.Single(s => s.Kind != PromotionStepKind.Keep).Kind);

        using var early = new CancellationTokenSource();
        early.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Run(fake, await Plan(fake, LibraryAudience.Test), ct: early.Token));
        Assert.Single(LibraryRollout.Operations(_library));
    }

    [Fact]
    public async Task A_session_that_was_taken_over_changes_nothing_more()
    {
        string One() => _temp.CreateSubdirectory("pc1").FullName;
        var fake = Intune(("app-31", "3.1", [Row("t1")]));
        using var writer = LibraryWriter.Acquire(_library, One());
        var plan = await Plan(fake, LibraryAudience.Test);
        // Someone else is editing: nothing starts without that session.
        await Assert.ThrowsAsync<LibraryStorageException>(() => Run(fake, plan));
        Assert.Empty(Writes(fake));

        LibraryWriter? other = null;
        fake.Lose = (method, url) =>
        {
            if (method == HttpMethod.Patch) other = LibraryWriter.TakeOver(_library, LibraryWriter.Current(_library), "Colleague is away", _temp.CreateSubdirectory("pc2").FullName);
        };
        var result = await Run(fake, plan, writer);
        using (other)
        {
            Assert.Equal(RolloutState.Incomplete, result.State);
            Assert.Contains("no longer editing", result.Message);
            Assert.DoesNotContain(Writes(fake), w => w.EndsWith("/assign", StringComparison.Ordinal));
            // The new session finds the app that was made, although its ID never reached the library.
            Assert.DoesNotContain(Open().Apps, a => a.AppId == "app-1");
            Assert.Equal(RolloutState.Started, Assert.Single(LibraryRollout.Operations(_library)).State);
            fake.Lose = null;
            Assert.Equal(RolloutState.Done, (await Run(fake, await Plan(fake, LibraryAudience.Test), other)).State);
            Assert.Single(fake.Apps);
        }
    }

    [Fact]
    public async Task Dependencies_come_first_and_must_be_confirmed()
    {
        var version = LibraryPackages.Add(_library, Package("3.3", null, user: true), null, target: new(VersionOf: _package)).VersionId;
        LibraryTargets.Set(_library, new(_package, _noord, LibraryAudience.Test, "System-x64", []));
        var fake = Intune();
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test, version));
        Assert.True(result.State == RolloutState.Done, result.Message);
        Assert.Equal("app-1", fake.Relationships["app-2"].Single()!["targetId"]!.ToString());
        Assert.Equal(["t1"], Groups(fake, "app-2"));
        Assert.Empty(Groups(fake, "app-1"));

        fake = new FakeIntune { Published = [], FailRelationships = true };
        LibraryStore.Change(_library, null, draft => draft.Apps.Clear());
        result = await Run(fake, await Plan(fake, LibraryAudience.Test, version));
        Assert.Equal(RolloutState.Incomplete, result.State);
        Assert.Empty(Groups(fake, "app-2"));
        // An app without its dependency is never handed out later either.
        Assert.Contains("dependency is not set", Assert.Single(result.After!.Blockers));
    }

    private LibraryBuildTool Tool => new(_builder, new JsonCustomerRepository(Path.Combine(_temp.FullName, "customers.json")));

    [Fact]
    public async Task A_version_brings_its_own_intunewin_and_that_file_is_rolled_out()
    {
        // The last build of the package goes along as it is.
        var file = Package("4.0", null, user: true);
        var project = PackageProjectSerializer.Load(file);
        foreach (var app in project.GetWin32Apps())
            PackageBuild.Record(project, [await PackageBuild.BuildAsync(project, app, Path.Combine(_temp.FullName, "build"), new ScriptGenerator(), _builder, null, default)]);
        PackageProjectSerializer.Save(project, file);
        Assert.True(LibraryPackages.HasCurrentBuilds(PackageProjectSerializer.Load(file)));
        var tested = File.ReadAllBytes(project.Apps[0].LastIntuneWin!);
        var version = LibraryPackages.Add(_library, file, null, target: new(VersionOf: _package), tool: new(null, Tool.Customers)).VersionId;
        Assert.Equal(2, _builder.Builds);
        var folder = LibraryStore.VersionFolder(_library.Folder, version);
        Assert.Equal(tested, File.ReadAllBytes(Path.Combine(folder, "intunewin", "System x64", "install.intunewin")));
        Assert.Contains("4.0", File.ReadAllText(Path.Combine(folder, "intunewin", "System x64", "detection.ps1")));
        Assert.Equal(["System-x64", "User-x64"], LibraryPackages.Builds(Open(), version).Select(b => b.AppKey).Order());
        Assert.Null(LibraryPackages.Read(Open(), version, verify: true).Apps[0].LastIntuneWin);

        // Rolled out without the Content Prep Tool.
        var fake = Intune();
        var plan = await Plan(fake, LibraryAudience.Test, version);
        using var build = new LibraryBuild(Open(), version, Tool.Customers, null);
        var (_, uploads) = await build.ForAsync(["System-x64", "User-x64"], null, default);
        Assert.Equal(tested, File.ReadAllBytes(uploads.Single(u => u.App.Key == "System-x64").IntuneWinPath));
        var result = await LibraryRollout.RunAsync(_library, null, plan, _noord, build, _ => Task.FromResult(Tenant(fake)), null, default);
        Assert.True(result.State == RolloutState.Done, result.Message);
        Assert.Equal((2, 2), (fake.Apps.Count, _builder.Builds));
        Assert.Equal(File.ReadAllText(Path.Combine(folder, "intunewin", "System x64", "detection.ps1")),
            System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(fake.Apps[0]["rules"]![0]!["scriptContent"]!.ToString())).TrimStart('\uFEFF'));

        // A changed file is never sent.
        File.AppendAllText(Path.Combine(folder, "intunewin", "System x64", "detection.ps1"), "# changed");
        using var changed = new LibraryBuild(Open(), version, Tool.Customers, _builder);
        await Assert.ThrowsAsync<LibraryStorageException>(() => changed.ForAsync(["System-x64"], null, default));
    }

    [Fact]
    public async Task An_outdated_or_missing_build_is_made_when_a_version_is_added()
    {
        var file = Package("4.0", null);
        Assert.False(LibraryPackages.HasCurrentBuilds(PackageProjectSerializer.Load(file)));
        var (revision, folders) = (Open().Revision, Directory.GetFileSystemEntries(Path.Combine(_library.Folder, "versions")).Length);
        Assert.Contains("Prerequisites", Assert.Throws<InvalidOperationException>(() => LibraryPackages.Add(_library, file, null, target: new(VersionOf: _package), tool: Tool with { Builder = null })).Message);
        Assert.Equal((revision, folders), (Open().Revision, Directory.GetFileSystemEntries(Path.Combine(_library.Folder, "versions")).Length));
        var version = LibraryPackages.Add(_library, file, null, target: new(VersionOf: _package), tool: Tool).VersionId;
        Assert.Equal((1, "System-x64"), (_builder.Builds, Assert.Single(LibraryPackages.Builds(Open(), version)).AppKey));
        Assert.Empty(Directory.GetDirectories(Path.GetTempPath(), "IntunePrepTool-library-*"));

        // A build that no longer belongs to the package is not used.
        var project = PackageProjectSerializer.Load(Package("4.1", null));
        PackageBuild.Record(project, [await PackageBuild.BuildAsync(project, project.GetWin32Apps()[0], Path.Combine(_temp.FullName, "old"), new ScriptGenerator(), _builder, null, default)]);
        ((PowerShellScriptComponent)project.Components[0]).SetCode(false, "Write-Output 'changed'");
        PackageProjectSerializer.Save(project, file);
        LibraryPackages.Add(_library, file, null, target: new(VersionOf: _package), tool: Tool);
        Assert.Equal(3, _builder.Builds);
    }

    [Fact]
    public async Task A_version_from_before_gets_its_intunewin_later()
    {
        Assert.Empty(LibraryPackages.Builds(Open(), _v32));
        var revision = Open().Revision;
        // Half a copy of an interrupted attempt is not part of the version, and disappears.
        var folder = LibraryStore.VersionFolder(_library.Folder, _v32);
        Directory.CreateDirectory(Path.Combine(folder, "intunewin", "old"));
        File.WriteAllText(Path.Combine(folder, "intunewin", "old", "half.intunewin"), "x");
        LibraryPackages.Read(Open(), _v32, verify: true);
        Assert.True(LibraryPackages.Complete(_library, _v32, Tool));
        Assert.False(LibraryPackages.Complete(_library, _v32, Tool));
        Assert.NotNull(LibraryPackages.Document(Open(), _v32));
        Assert.Equal((1, revision), (_builder.Builds, Open().Revision));
        Assert.False(Directory.Exists(Path.Combine(folder, "intunewin", "old")));
        Assert.True(File.Exists(Path.Combine(folder, "intunewin", "System x64", "detection.ps1")));
        LibraryPackages.Read(Open(), _v32, verify: true);
        var fake = Intune(("app-31", "3.1", [Row("t1")]));
        Assert.Equal(RolloutState.Done, (await Run(fake, await Plan(fake, LibraryAudience.Test))).State);
        Assert.Equal(1, _builder.Builds);
        // An extra file is still noticed.
        File.WriteAllText(Path.Combine(folder, "intunewin", "extra.txt"), "x");
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Read(Open(), _v32, verify: true));
        using (LibraryWriter.Acquire(_library, _temp.CreateSubdirectory("pc").FullName))
            Assert.Throws<LibraryStorageException>(() => LibraryPackages.Complete(_library, _v31, Tool));
        Assert.DoesNotContain(Directory.GetDirectories(Path.Combine(_library.Folder, "versions")), d => Path.GetFileName(d).StartsWith('.'));
    }

    [Fact]
    public async Task An_old_app_still_loses_its_group_after_its_version_was_removed()
    {
        // Only the package file of 3.1 knows app-31: it was uploaded before there was a library.
        Assert.Empty(Open().Apps);
        LibraryPackages.Remove(_library, _package, _v31);
        var library = Open();
        Assert.Equal(("app-31", default(DateTime)), (library.Apps.Single().AppId, library.Apps.Single().ReadUtc));
        var line = LibraryStatus.Overview(library, _package, [new("System-x64", "Editor", [])]).Single();
        Assert.Equal(("Unknown", null, VersionEvidence.Unknown), (line.InIntune, line.ReadUtc, line.Test.Evidence));
        Assert.Contains("removed version", line.Test.Detail);
        Assert.Equal(2, library.Targets.Count);

        var fake = Intune(("app-31", "3.1", [Row("t1"), Row("p1")]));
        var result = await Run(fake, await Plan(fake, LibraryAudience.Test));
        Assert.True(result.State == RolloutState.Done, result.Message + string.Join('\n', _log));
        Assert.Equal(["t1"], Groups(fake, "app-1"));
        Assert.Equal(["p1"], Groups(fake, "app-31"));
        // The last reading says who still has it.
        Assert.Equal(["Noord"], LibraryPackages.AssignedIn(Open(), _package, "3.2"));
    }

    [Fact]
    public void Every_version_gets_a_document_that_people_may_change()
    {
        var file = Package("3.3", null);
        var tool = Tool with { Template = Path.Combine(_temp.FullName, "missing.docx") };
        var version = LibraryPackages.Add(_library, file, null, target: new(VersionOf: _package), tool: tool);
        Assert.Contains("standard one", Assert.Single(tool.Notes));
        var document = LibraryPackages.Document(Open(), version.VersionId)!;
        Assert.Equal("Editor 3.3 documentation.docx", Path.GetFileName(document));
        using (var zip = System.IO.Compression.ZipFile.OpenRead(document))
        using (var text = new StreamReader(zip.GetEntry("word/document.xml")!.Open()))
        {
            var content = text.ReadToEnd();
            Assert.Contains(Customer.AllName, content);
            Assert.DoesNotContain("Not built yet", content);
        }
        // Word leaves such a file while the document is open. Neither that nor a change makes the version unusable.
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(document)!, "~$itor 3.3 documentation.docx"), "x");
        using (File.Open(document, FileMode.Append, FileAccess.Write, FileShare.None))
            LibraryPackages.Read(Open(), version.VersionId, verify: true);
        Assert.Equal(document, LibraryPackages.Document(Open(), version.VersionId));
    }

    [Fact]
    public async Task Without_the_tool_or_with_a_changed_file_nothing_starts()
    {
        var fake = Intune();
        var plan = await Plan(fake, LibraryAudience.Test);
        using (var build = new LibraryBuild(Open(), _v32, new JsonCustomerRepository(Path.Combine(_temp.FullName, "customers.json")), null))
            Assert.Contains("Prerequisites", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
                LibraryRollout.RunAsync(_library, null, plan, _noord, build, _ => Task.FromResult(Tenant(fake)), null, default))).Message);
        var file = Path.Combine(LibraryStore.VersionFolder(_library.Folder, _v32), "package.iptpkg");
        File.WriteAllText(file, File.ReadAllText(file).Replace("demo", "evil"));
        await Assert.ThrowsAsync<LibraryStorageException>(() => Run(fake, plan));
        Assert.Empty(Writes(fake));
        Assert.Empty(LibraryRollout.Operations(_library));
    }
}
