using System.Text.Json.Nodes;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

/// <summary>Apps that are already in Intune: new content for the same app, and other assignments without an upload.</summary>
public sealed class ExistingAppTests : IDisposable
{
    private readonly UploadTests _helper = new();

    public void Dispose() => _helper.Dispose();

    private static JsonObject Existing(string account = "system") => JsonNode.Parse($$"""
        {"@odata.type":"#microsoft.graph.win32LobApp","id":"old-1","displayName":"Zoom for everyone","displayVersion":"5.0","description":"Own text",
         "installExperience":{"runAsAccount":"{{account}}","deviceRestartBehavior":"allow","maxRunTimeInMinutes":240},
         "rules":[{"@odata.type":"#microsoft.graph.win32LobAppFileSystemRule","ruleType":"requirement","path":"C:\\Data"},
                  {"@odata.type":"#microsoft.graph.win32LobAppPowerShellScriptRule","ruleType":"detection","scriptContent":"b2xk"}]}
        """)!.AsObject();

    private async Task<IReadOnlyList<UploadedApp>> UpdateAsync(FakeIntune fake, IProgress<string>? log = null)
    {
        var (project, plan) = _helper.SingleAppPlan();
        project.FindApp(PackageProject.DefaultVariant)!.Assignments["Contoso"] = [new AppAssignment { Target = AssignmentTargetKind.AllDevices }];
        plan = IntuneUploader.Plan(project, [PackageProject.DefaultVariant], tenantName: "Contoso",
            updates: new Dictionary<AppTarget, string> { [PackageProject.DefaultVariant] = "old-1" });
        using var http = new HttpClient(fake);
        return await new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero }
            .UploadAsync(project, plan, null, new Dictionary<AppTarget, string>(), log, CancellationToken.None);
    }

    [Fact]
    public async Task An_update_replaces_content_and_detection_of_the_same_app_only()
    {
        var fake = new FakeIntune { Existing = Existing() };
        var result = Assert.Single(await UpdateAsync(fake));
        Assert.True(result.Updated);
        Assert.Equal("old-1", result.AppId);
        Assert.Null(result.Assignments);
        Assert.Empty(fake.Apps);
        Assert.DoesNotContain(fake.Requests, r => r.Url.EndsWith("/assign", StringComparison.Ordinal) || r.Url.EndsWith("/updateRelationships", StringComparison.Ordinal));
        var patch = JsonNode.Parse(Assert.Single(fake.Requests, r => r.Method == HttpMethod.Patch).Body)!;
        Assert.Equal("1", patch["committedContentVersion"]!.ToString());
        Assert.Equal("6.1", patch["displayVersion"]!.ToString());
        Assert.Null(patch["displayName"]);
        Assert.Null(patch["description"]);
        Assert.Equal(240, patch["installExperience"]!["maxRunTimeInMinutes"]!.GetValue<int>());
        var rules = patch["rules"]!.AsArray();
        Assert.Equal(["requirement", "detection"], rules.Select(r => r!["ruleType"]!.ToString()));
        Assert.NotEqual("b2xk", rules[1]!["scriptContent"]!.ToString());
        // The app changes only after all content has been committed.
        Assert.True(fake.Requests.FindIndex(r => r.Method == HttpMethod.Patch) > fake.Requests.FindIndex(r => r.Url.EndsWith("/commit", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_update_never_deletes_or_changes_the_existing_app(bool storage)
    {
        var fake = new FakeIntune { Existing = Existing(), FailStorage = storage, FailPatch = !storage };
        await Assert.ThrowsAnyAsync<Exception>(() => UpdateAsync(fake));
        Assert.DoesNotContain(fake.Requests, r => r.Method == HttpMethod.Delete);
        Assert.Equal(!storage, fake.Requests.Any(r => r.Method == HttpMethod.Patch));
    }

    [Fact]
    public async Task An_app_with_another_install_behavior_is_refused_before_anything_is_sent()
    {
        var fake = new FakeIntune { Existing = Existing("user") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateAsync(fake));
        Assert.All(fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task An_update_keeps_relationships_and_adds_the_missing_dependency()
    {
        var (project, _) = _helper.SingleAppPlan();
        var user = project.Targets.Single(t => t != PackageProject.DefaultVariant);
        var plan = IntuneUploader.Plan(project, [user], updates: new Dictionary<AppTarget, string> { [user] = "old-1" });
        var fake = new FakeIntune { Existing = Existing("user") };
        fake.Relationships["old-1"] = JsonNode.Parse("""
            [{"@odata.type":"#microsoft.graph.mobileAppSupersedence","targetId":"old-2","supersedenceType":"replace","targetType":"child"},
             {"@odata.type":"#microsoft.graph.mobileAppDependency","targetId":"other","dependencyType":"detect","targetType":"parent"}]
            """)!.AsArray();
        using var http = new HttpClient(fake);
        await new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero }
            .UploadAsync(project, plan, null, new Dictionary<AppTarget, string> { [PackageProject.DefaultVariant] = "sys-1" }, null, CancellationToken.None);
        var sent = JsonNode.Parse(Assert.Single(fake.Requests, r => r.Url.EndsWith("old-1/updateRelationships", StringComparison.Ordinal)).Body)!["relationships"]!.AsArray();
        Assert.Equal(["old-2", "sys-1"], sent.Select(r => r!["targetId"]!.ToString()));
        Assert.Equal("replace", sent[0]!["supersedenceType"]!.ToString());
    }

    private const string Deadline = """
        {"id":"a1","intent":"required","source":"direct","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget","groupId":"g1",
          "deviceAndAppManagementAssignmentFilterId":"f1","deviceAndAppManagementAssignmentFilterType":"include"},
         "settings":{"@odata.type":"#microsoft.graph.win32LobAppAssignmentSettings","notifications":"showAll","deliveryOptimizationPriority":"foreground",
          "installTimeSettings":{"useLocalTime":true,"deadlineDateTime":"2027-01-04T18:00:00Z"},"restartSettings":null}}
        """;

    private static FakeIntune Assigned(params string[] rows)
    {
        var fake = new FakeIntune();
        fake.Assignments["old-1"] = new JsonArray(rows.Select(r => JsonNode.Parse(r)).ToArray());
        return fake;
    }

    [Fact]
    public async Task Saving_keeps_settings_and_targets_that_the_app_does_not_show()
    {
        const string collection = """{"id":"a2","intent":"availableWithoutEnrollment","target":{"@odata.type":"#microsoft.graph.configurationManagerCollectionAssignmentTarget","collectionId":"c1"},"settings":null}""";
        const string users = """{"id":"a3","intent":"available","target":{"@odata.type":"#microsoft.graph.allLicensedUsersAssignmentTarget","deviceAndAppManagementAssignmentFilterId":"f1","deviceAndAppManagementAssignmentFilterType":"exclude"},"settings":null}""";
        var fake = Assigned(Deadline, collection, users);
        using var http = new HttpClient(fake);
        var directory = new IntuneDirectory(http, "token");
        var loaded = await directory.ReadAssignmentsAsync("old-1", [new AssignmentFilter("f1", "Win11", null)], CancellationToken.None);
        Assert.Equal("Required · Group: SG-Win-Devices · filter include: Win11 · deadline 2027-01-04 18:00 device time · foreground download", loaded[0].Description);
        Assert.True(loaded[1].IsUnknownTarget);
        Assert.Equal("Available · All users · filter exclude: Win11", loaded[2].Description);
        Assert.All(fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));

        var wanted = loaded.Select(a => a.Clone()).ToList();
        wanted[0].Notifications = AssignmentNotifications.HideAll;
        wanted[0].Edited = true;
        wanted[2].Edited = true;
        wanted.Add(new AppAssignment { Target = AssignmentTargetKind.AllDevices });
        var result = await directory.SaveAssignmentsAsync("old-1", loaded, wanted, null, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        var rows = fake.Assignments["old-1"];
        Assert.Equal(4, rows.Count);
        Assert.Equal("hideAll", rows[0]!["settings"]!["notifications"]!.ToString());
        Assert.Equal("2027-01-04T18:00:00Z", rows[0]!["settings"]!["installTimeSettings"]!["deadlineDateTime"]!.ToString());
        Assert.Equal("foreground", rows[0]!["settings"]!["deliveryOptimizationPriority"]!.ToString());
        Assert.Equal("c1", rows[1]!["target"]!["collectionId"]!.ToString());
        Assert.Equal("availableWithoutEnrollment", rows[1]!["intent"]!.ToString());
        Assert.Equal("f1", rows[2]!["target"]!["deviceAndAppManagementAssignmentFilterId"]!.ToString());
        Assert.Null(rows[0]!["id"]);
    }

    [Fact]
    public async Task Nothing_is_written_when_somebody_else_changed_the_assignments()
    {
        var fake = Assigned(Deadline);
        using var http = new HttpClient(fake);
        var directory = new IntuneDirectory(http, "token");
        var loaded = await directory.ReadAssignmentsAsync("old-1", [], CancellationToken.None);
        fake.Assignments["old-1"][0]!["intent"] = "uninstall";
        var result = await directory.SaveAssignmentsAsync("old-1", loaded, [], null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.DoesNotContain(fake.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task All_assignments_can_be_removed_and_deleted_groups_are_shown()
    {
        var fake = Assigned("""{"intent":"required","target":{"@odata.type":"#microsoft.graph.exclusionGroupAssignmentTarget","groupId":"gone"},"settings":null}""");
        using var http = new HttpClient(fake);
        var directory = new IntuneDirectory(http, "token");
        var loaded = await directory.ReadAssignmentsAsync("old-1", [], CancellationToken.None);
        Assert.Equal("Exclude · Group: gone (deleted group)", Assert.Single(loaded).Description);
        Assert.True((await directory.SaveAssignmentsAsync("old-1", loaded, [], null, CancellationToken.None)).Success);
        Assert.Empty(fake.Assignments["old-1"]);
    }

    [Fact]
    public async Task Policy_set_assignments_are_not_shown_and_their_loss_is_reported()
    {
        var fake = Assigned(Deadline, """{"intent":"required","source":"policySets","target":{"@odata.type":"#microsoft.graph.allDevicesAssignmentTarget"},"settings":null}""");
        using var http = new HttpClient(fake);
        var directory = new IntuneDirectory(http, "token");
        var loaded = await directory.ReadAssignmentsAsync("old-1", [], CancellationToken.None);
        Assert.Single(loaded);
        // The fake drops them, like a service that replaces the full list would.
        var result = await directory.SaveAssignmentsAsync("old-1", loaded, loaded, null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("policy set", result.Error);
    }

    [Fact]
    public void Intune_details_are_not_saved_in_the_package()
    {
        var project = new PackageProject { Name = "Zoom" };
        project.Apps.Add(new PackageApp { Key = PackageProject.DefaultVariant.Key });
        project.Apps[0].Assignments["Contoso"] = [new AppAssignment { Target = AssignmentTargetKind.AllDevices, Source = JsonNode.Parse(Deadline)!.AsObject(), Edited = true }];
        var text = Persistence.PackageProjectSerializer.Serialize(project);
        Assert.DoesNotContain("deadlineDateTime", text);
        Assert.DoesNotContain("edited", text, StringComparison.OrdinalIgnoreCase);
    }
}
