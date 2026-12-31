using System.Text.Json.Nodes;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

public sealed class LibraryPromotionTests : IDisposable
{
    private const string Sys = "System-x64", User = "User-x64";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt library promotion ");
    private readonly LibraryLocation _library;
    private readonly Guid _package, _v31, _v32, _zone, _noord = Guid.NewGuid();
    private static readonly PackageAppInfo[] OneApp = [new(Sys, "Editor", [])];

    public LibraryPromotionTests()
    {
        var root = _temp.CreateSubdirectory("Library").FullName;
        _library = new(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
        var first = LibraryPackages.Add(_library, Package("3.1", "app-31"), null);
        (_package, _v31) = (first.PackageId, first.VersionId);
        _v32 = LibraryPackages.Add(_library, Package("3.2", "app-32"), null, target: new(VersionOf: _package)).VersionId;
        _zone = LibraryZones.Add(_library, "Update zone A").Zones[0].ZoneId;
        LibraryZones.SetTenant(_library, new(_noord, "Noord", null, _zone));
        Choose(LibraryAudience.Test, Group("t1"));
        Choose(LibraryAudience.Production, Group("p1"), Group("p2"));
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private string Package(string version, string id)
    {
        var project = new PackageProject { Name = "Editor", Version = version };
        var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
        project.Apps.Add(new PackageApp { Key = target.Key });
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).SetCode(false, "Write-Output 'demo'");
        project.FindApp(target)!.IntuneAppIds["Noord"] = id;
        var file = Path.Combine(_temp.FullName, "Editor.iptpkg");
        PackageProjectSerializer.Save(project, file);
        return file;
    }

    private static AppAssignment Group(string id, bool exclude = false) => new() { GroupId = id, GroupName = "SG " + id, Exclude = exclude };
    private static AppAssignment Everyone => new() { Target = AssignmentTargetKind.AllDevices };
    private void Choose(LibraryAudience audience, params AppAssignment[] items) => LibraryTargets.Set(_library, new(_package, _noord, audience, null, items));
    private LibrarySnapshot Open() => LibraryStore.Open(_library.Folder);

    private static FakeIntune Intune(params (string Id, string Version, AppAssignment[] Items)[] apps)
    {
        var fake = new FakeIntune { Published = apps.ToDictionary(a => a.Id, a => (string?)a.Version) };
        foreach (var (id, _, items) in apps) fake.Assignments[id] = new JsonArray([.. items.Select(i => (JsonNode)IntuneDirectory.Body(i))]);
        return fake;
    }

    private Task<PromotionReading> Read(FakeIntune fake, params string[] missing) =>
        LibraryPromotion.ReadAsync(Open(), _package, _noord, ["Noord"], new IntuneDirectory(new HttpClient(fake), "token"), [], missing, default);

    private async Task<PromotionTenant> Plan(FakeIntune fake, LibraryAudience audience, Guid? version = null, PackageAppInfo[]? apps = null)
    {
        var (revision, files) = (Open().Revision, Directory.GetFiles(_library.Folder).Length);
        var plan = LibraryPromotion.Plan(Open(), version ?? _v32, _zone, audience, apps ?? OneApp, [await Read(fake)]);
        // A plan is only a plan.
        Assert.All(fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal((revision, files), (Open().Revision, Directory.GetFiles(_library.Folder).Length));
        return Assert.Single(plan.Tenants);
    }

    private static string Steps(PromotionTenant tenant) => string.Join(", ", tenant.Steps.Select(s => $"{s.Kind} {s.Version} {(s.Assignment ?? s.Before)?.GroupId ?? (s.Assignment ?? s.Before)?.Target.ToString()}".Trim()));

    [Fact]
    public async Task A_version_that_is_not_there_yet_becomes_a_new_app_and_the_old_assignment_is_named()
    {
        var tenant = await Plan(Intune(("app-31", "3.1", [Group("t1"), Group("p1"), Group("p2")])), LibraryAudience.Test);
        Assert.Equal(PromotionState.Ready, tenant.State);
        Assert.Equal("Publish 3.2, Supersede 3.1, Add 3.2 t1, Remove 3.1 t1", Steps(tenant));
        Assert.Equal(("app-31", "app-31"), (tenant.Steps[1].AppId, tenant.Steps[3].AppId));
        Assert.Null(tenant.Steps[2].AppId);
        Assert.EndsWith("Intune uninstalls it first", tenant.Steps[1].Text);
        // Production keeps what it has, and the plan says so.
        Assert.Contains("Editor 3.1 stays for Group: SG p1.", tenant.Notes.Select(n => n.Replace("SG-Win-Devices", "SG p1")));
    }

    [Fact]
    public async Task Production_uses_the_app_that_test_has_already()
    {
        var fake = Intune(("app-32", "3.2", [Group("t1")]), ("app-31", "3.1", [Group("p1"), Group("p2")]));
        var tenant = await Plan(fake, LibraryAudience.Production);
        Assert.Equal("Supersede 3.1, Add 3.2 p1, Add 3.2 p2, Remove 3.1 p1, Remove 3.1 p2", Steps(tenant));
        Assert.All(tenant.Steps.Skip(1).Take(2), s => Assert.Equal("app-32", s.AppId));
        // Nothing left to do afterwards.
        tenant = await Plan(Intune(("app-32", "3.2", [Group("t1"), Group("p1"), Group("p2")]), ("app-31", "3.1", [])), LibraryAudience.Production);
        Assert.Equal((PromotionState.UpToDate, "Keep 3.2 p1, Keep 3.2 p2"), (tenant.State, Steps(tenant)));
        // Who has it already is left alone, also without supersedence. The plan says so.
        Assert.Contains(tenant.Notes, n => n.Contains("does not supersede 3.1"));
    }

    [Fact]
    public async Task Other_settings_for_the_same_group_are_shown_as_a_change()
    {
        var now = Group("t1");
        now.Intent = AssignmentIntent.Available;
        var tenant = await Plan(Intune(("app-32", "3.2", [now])), LibraryAudience.Test);
        var step = Assert.Single(tenant.Steps);
        Assert.Equal(PromotionStepKind.Change, step.Kind);
        Assert.Matches("Available.*→.*Required", step.Text);
    }

    [Fact]
    public async Task Nobody_gets_two_versions_through_all_devices()
    {
        // Test gets 3.2, but Production has 3.1 for all devices.
        Choose(LibraryAudience.Production, Everyone, Group("t1", exclude: true));
        var tenant = await Plan(Intune(("app-31", "3.1", [Everyone])), LibraryAudience.Test);
        Assert.Equal(PromotionState.Blocked, tenant.State);
        Assert.Contains("would get two versions", Assert.Single(tenant.Blockers));
        Assert.Equal(PromotionState.Ready, (await Plan(Intune(("app-31", "3.1", [Everyone, Group("t1", exclude: true)])), LibraryAudience.Test)).State);

        // The other way round: all of Production gets 3.1 while Test has 3.2.
        var fake = Intune(("app-32", "3.2", [Group("t1")]));
        Assert.Equal("Publish 3.1, Add 3.1 AllDevices, Add 3.1 t1", Steps(await Plan(fake, LibraryAudience.Production, _v31)));
        Choose(LibraryAudience.Production, Everyone);
        Assert.Contains("would get two versions", Assert.Single((await Plan(fake, LibraryAudience.Production, _v31)).Blockers));
    }

    [Fact]
    public async Task The_test_group_stays_included_when_production_gets_the_same_app()
    {
        Choose(LibraryAudience.Production, Everyone, Group("t1", exclude: true));
        var tenant = await Plan(Intune(("app-32", "3.2", [Group("t1")])), LibraryAudience.Production);
        Assert.Equal("Add 3.2 AllDevices", Steps(tenant));
        Assert.Contains(tenant.Notes, n => n.Contains("stays included"));
    }

    [Fact]
    public async Task Going_back_to_an_older_version_is_a_plan_with_a_warning()
    {
        var tenant = await Plan(Intune(("app-32", "3.2", [Group("t1")]), ("app-31", "3.1", [])), LibraryAudience.Test, _v31);
        Assert.Equal("Add 3.1 t1, Remove 3.2 t1", Steps(tenant));
        Assert.Contains(tenant.Notes, n => n.Contains("3.1 is older than 3.2"));
    }

    [Fact]
    public async Task What_is_not_clear_blocks()
    {
        Assert.Contains("which one to use", Assert.Single((await Plan(Intune(("app-32", "3.2", []), ("app-31", "3.2", [])), LibraryAudience.Test)).Blockers));

        var incomplete = new FakeIntune { Published = new() { ["app-31"] = "3.1" }, AssignmentPage = _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) };
        Assert.Contains("could not be read completely", Assert.Single((await Plan(incomplete, LibraryAudience.Test)).Blockers));

        var policy = IntuneDirectory.Body(Group("t1"));
        policy["source"] = "policySets";
        var fake = Intune(("app-31", "3.1", []));
        fake.Assignments["app-31"] = new JsonArray(policy);
        Assert.Contains("from a policy set", Assert.Single((await Plan(fake, LibraryAudience.Test)).Blockers));

        Choose(LibraryAudience.Test, Group("gone-1"));
        Assert.Contains("no longer in the tenant", Assert.Single((await Plan(Intune(), LibraryAudience.Test)).Blockers));

        var reading = await Read(Intune(), "Group.Read.All");
        var tenant = Assert.Single(LibraryPromotion.Plan(Open(), _v32, _zone, LibraryAudience.Production, OneApp, [reading]).Tenants);
        Assert.Contains("Group.Read.All", Assert.Single(tenant.Blockers));
        Assert.Equal(PromotionState.Blocked, Assert.Single(LibraryPromotion.Plan(Open(), _v32, _zone, LibraryAudience.Production, OneApp, []).Tenants).State);
    }

    [Fact]
    public async Task Apps_that_others_need_come_along_without_an_assignment()
    {
        // The groups of the package are for the last app. The other one needs no choice.
        PackageAppInfo[] apps = [new(Sys, "Editor (System)", []), new(User, "Editor (User)", [Sys])];
        var tenant = await Plan(Intune(), LibraryAudience.Test, apps: apps);
        Assert.Equal("Publish 3.2, Publish 3.2, Add 3.2 t1", Steps(tenant));
        Assert.Contains(tenant.Notes, n => n.Contains("installs it for Editor (User), which depends on it"));
        // From before: both apps of the old version have the group. Both lose it, only the last one is superseded.
        var fake = Intune(("app-31", "3.1", [Group("t1")]), ("app-u31", "3.1", [Group("t1")]));
        LibraryStatus.Save(_library, [new(_package, _noord, User, "app-u31", "Editor (User)", "3.1", true, [], DateTime.UtcNow)]);
        Assert.Equal("Publish 3.2, Remove 3.1 t1, Publish 3.2, Supersede 3.1, Add 3.2 t1, Remove 3.1 t1", Steps(await Plan(fake, LibraryAudience.Test, apps: apps)));
        LibraryTargets.Set(_library, new(_package, _noord, LibraryAudience.Test, Sys, []));
        PackageAppInfo[] separate = [new(Sys, "Editor (System)", []), new(User, "Editor (User)", [])];
        tenant = await Plan(Intune(), LibraryAudience.Test, apps: separate);
        Assert.Equal("Publish 3.2, Add 3.2 t1", Steps(tenant));
        Assert.Contains(tenant.Notes, n => n.Contains("left out"));
    }

    [Fact]
    public async Task Relationships_of_an_app_that_is_used_again_are_mentioned()
    {
        var fake = Intune(("app-32", "3.2", []));
        fake.Relationships["app-32"] = new JsonArray(new JsonObject { ["@odata.type"] = "#microsoft.graph.mobileAppSupersedence", ["targetId"] = "x", ["targetDisplayName"] = "Old Editor", ["targetDisplayVersion"] = "2.0", ["targetType"] = "child" });
        Assert.Contains("Editor 3.2 already supersedes Old Editor 2.0 in Intune.", (await Plan(fake, LibraryAudience.Test)).Notes);
    }

    [Fact]
    public async Task Only_older_versions_that_are_not_superseded_yet_are_named_and_no_more_than_Intune_allows()
    {
        static JsonArray Older(string id) => new(new JsonObject { ["@odata.type"] = "#microsoft.graph.mobileAppSupersedence", ["targetId"] = id, ["targetType"] = "child" });
        // 3.1 supersedes 3.0 already. 4.0 is newer and has nothing to do with it.
        LibraryStatus.Save(_library, [.. new[] { ("app-30", "3.0"), ("app-40", "4.0") }.Select(a => new LibraryTenantApp(_package, _noord, Sys, a.Item1, "Editor", a.Item2, true, [], DateTime.UtcNow))]);
        var fake = Intune(("app-31", "3.1", [Group("t1")]), ("app-30", "3.0", []), ("app-40", "4.0", []));
        fake.Relationships["app-31"] = Older("app-30");
        Assert.Equal("Publish 3.2, Supersede 3.1, Add 3.2 t1, Remove 3.1 t1", Steps(await Plan(fake, LibraryAudience.Test)));
        // Another choice of the user, in the same place.
        var step = LibraryPromotion.Plan(Open(), _v32, _zone, LibraryAudience.Test, OneApp, [await Read(fake)], replace: false).Tenants[0].Steps[1];
        Assert.EndsWith("installs over it", step.Text);

        // Linked the other way around by hand: Intune does not accept a circle.
        fake = Intune(("app-32", "3.2", []), ("app-31", "3.1", [Group("t1")]));
        fake.Relationships["app-31"] = Older("app-32");
        var tenant = await Plan(fake, LibraryAudience.Test);
        Assert.Equal("Add 3.2 t1, Remove 3.1 t1", Steps(tenant));
        Assert.Contains(tenant.Notes, n => n.Contains("is not superseded"));

        var many = Enumerable.Range(1, 12).Select(i => ($"old-{i}", $"2.{i}")).ToArray();
        LibraryStatus.Save(_library, [.. many.Select(a => new LibraryTenantApp(_package, _noord, Sys, a.Item1, "Editor", a.Item2, true, [], DateTime.UtcNow))]);
        tenant = await Plan(Intune([.. many.Select(a => (a.Item1, a.Item2, Array.Empty<AppAssignment>()))]), LibraryAudience.Test);
        Assert.Equal(10, tenant.Steps.Count(s => s.Kind == PromotionStepKind.Supersede));
        Assert.Equal(["2.12", "2.11"], tenant.Steps.Where(s => s.Kind == PromotionStepKind.Supersede).Take(2).Select(s => s.Version));
        Assert.Equal(2, tenant.Notes.Count(n => n.Contains("Intune allows 10")));
    }

    [Fact]
    public async Task An_old_version_that_accepts_newer_ones_is_never_uninstalled_first()
    {
        // 3.1 in the library, now with the wider detection.
        var folder = LibraryStore.VersionFolder(_library.Folder, _v31);
        var project = PackageProjectSerializer.Load(Path.Combine(folder, LibraryPackages.PackageFile));
        project.Apps[0].DetectNewerVersion = true;
        PackageProjectSerializer.Save(project, Path.Combine(folder, LibraryPackages.PackageFile));
        LibraryStatus.Save(_library, [new(_package, _noord, Sys, "app-20", "Editor", "2.0", true, [], DateTime.UtcNow)]);
        var fake = Intune(("app-31", "3.1", [Group("t1")]), ("app-20", "2.0", []));
        var tenant = await Plan(fake, LibraryAudience.Test);
        Assert.Equal([("3.1", false), ("2.0", true)], tenant.Steps.Where(s => s.Kind == PromotionStepKind.Supersede).Select(s => (s.Version, s.Replace)));
        Assert.Contains(tenant.Notes, n => n.StartsWith("3.1 is not uninstalled first"));
        Assert.Contains(tenant.Notes, n => n.StartsWith("2.0 is not in the library"));

        // Set like that in Intune before.
        fake = Intune(("app-32", "3.2", []), ("app-31", "3.1", [Group("t1")]));
        fake.Relationships["app-32"] = new JsonArray(new JsonObject { ["@odata.type"] = "#microsoft.graph.mobileAppSupersedence", ["targetId"] = "app-31", ["supersedenceType"] = "replace", ["targetType"] = "child" });
        Assert.Contains((await Plan(fake, LibraryAudience.Test)).Notes, n => n.Contains("Set Uninstall previous version to No"));
    }

    [Fact]
    public async Task An_app_that_the_new_version_does_not_have_loses_its_groups_too()
    {
        // 3.1 had a 32-bit System app and a User app, 3.2 has only the 64-bit System app.
        LibraryStatus.Save(_library, [.. new[] { ("app-x86", "System-x86"), ("app-user", User) }.Select(a => new LibraryTenantApp(_package, _noord, a.Item2, a.Item1, "Editor", "3.1", true, [], DateTime.UtcNow))]);
        var fake = Intune(("app-31", "3.1", []), ("app-x86", "3.1", [Group("t1"), Group("p1")]), ("app-user", "3.1", [Group("t1")]));
        fake.Relationships["app-31"] = new JsonArray();
        var tenant = await Plan(fake, LibraryAudience.Test);
        Assert.Equal(PromotionState.Ready, tenant.State);
        string Ids(PromotionStepKind kind) => string.Join(", ", tenant.Steps.Where(s => s.Kind == kind).Select(s => s.AppId).Order());
        // The other bitness is superseded. A User app is another place on the device, so that one only loses its groups.
        Assert.Equal(("app-31, app-x86", "app-user, app-x86"), (Ids(PromotionStepKind.Supersede), Ids(PromotionStepKind.Remove)));
        Assert.Contains(tenant.Notes, n => n.Contains("is not part of 3.2"));
        Assert.Contains(tenant.Notes, n => n.Contains("stays for Group"));

        fake = Intune(("app-31", "3.1", []), ("app-x86", "3.1", [Everyone]), ("app-user", "3.1", []));
        Assert.Contains((await Plan(fake, LibraryAudience.Test)).Blockers, b => b.Contains("would get two versions"));
        // Also in the overview: these groups still have something of the old version.
        LibraryStatus.Save(_library, [new(_package, _noord, "System-x86", "app-x86", "Editor 32", "3.1", true, [Group("t1")], DateTime.UtcNow)]);
        Assert.Contains(LibraryStatus.Overview(Open(), _package, OneApp), l => l.AppKey == "System-x86" && l.Test.Text == "3.1");
    }

    [Fact]
    public async Task Only_the_tenants_of_the_zone_and_never_the_shared_package_over_a_variant()
    {
        Guid zuid = Guid.NewGuid(), elsewhere = Guid.NewGuid();
        LibraryZones.SetTenant(_library, new(zuid, "Zuid", "Contoso Zuid", _zone));
        LibraryZones.SetTenant(_library, new(elsewhere, "Elsewhere"));
        var variant = LibraryPackages.Add(_library, Package("3.2-r1", "app-z"), "Contoso Zuid");
        var reading = await Read(Intune());
        var plan = LibraryPromotion.Plan(Open(), _v32, _zone, LibraryAudience.Test, OneApp, [reading]);
        Assert.Equal([("Noord", PromotionState.Ready), ("Zuid", PromotionState.NotApplicable)], plan.Tenants.Select(t => (t.Tenant.Name, t.State)));
        Assert.Contains("own variant", plan.Tenants[1].Notes[0]);
        plan = LibraryPromotion.Plan(Open(), variant.VersionId, _zone, LibraryAudience.Test, OneApp, [reading]);
        Assert.Equal((PromotionState.NotApplicable, PromotionState.Blocked), (plan.Tenants[0].State, plan.Tenants[1].State));
        Assert.Throws<LibraryStorageException>(() => LibraryPromotion.Plan(Open(), Guid.NewGuid(), _zone, LibraryAudience.Test, OneApp, []));
    }

    [Fact]
    public async Task Two_zones_of_one_tenant_can_have_different_versions()
    {
        var second = LibraryZones.Add(_library, "Update zone B").Zones[1].ZoneId;
        LibraryZones.SetTenant(_library, Open().Tenants[0].WithZones([_zone, second]));
        LibraryTargets.Set(_library, new(_package, _noord, LibraryAudience.Test, null, [Group("t9")], ZoneId: second));
        LibraryTargets.Set(_library, new(_package, _noord, LibraryAudience.Production, null, [Everyone, Group("t1", exclude: true), Group("p1", exclude: true), Group("p2", exclude: true), Group("t9", exclude: true)], ZoneId: second));
        async Task<PromotionTenant> Of(FakeIntune fake, Guid zone, LibraryAudience audience, Guid version) =>
            Assert.Single(LibraryPromotion.Plan(Open(), version, zone, audience, OneApp, [await Read(fake)]).Tenants);

        // Zone A gets the new version. Everyone in zone B keeps the old one, and nobody gets two.
        var fake = Intune(("app-31", "3.1", [Group("t1"), Group("p1"), Group("p2"), Everyone, Group("t9")]));
        Assert.Contains("would get two versions", Assert.Single((await Of(fake, _zone, LibraryAudience.Test, _v32)).Blockers));
        fake = Intune(("app-31", "3.1", [Group("p1"), Group("p2"), Everyone, Group("t1", exclude: true), Group("t9")]));
        var tenant = await Of(fake, _zone, LibraryAudience.Test, _v32);
        Assert.Equal("Publish 3.2, Supersede 3.1, Add 3.2 t1", Steps(tenant));
        Assert.Contains(tenant.Notes, n => n.Contains("stays for All devices"));

        // Zone B uses the app that zone A has, without touching the groups of zone A.
        fake = Intune(("app-32", "3.2", [Group("t1")]), ("app-31", "3.1", [Everyone, Group("t9"), Group("t1", exclude: true), Group("p1", exclude: true), Group("p2", exclude: true)]));
        Assert.Equal("Supersede 3.1, Add 3.2 t9, Remove 3.1 t9", Steps(await Of(fake, second, LibraryAudience.Test, _v32)));
        tenant = await Of(fake, second, LibraryAudience.Production, _v32);
        Assert.Equal("Supersede 3.1, Add 3.2 AllDevices, Add 3.2 p1, Add 3.2 p2, Add 3.2 t9, Remove 3.1 AllDevices", Steps(tenant));
        Assert.Contains(tenant.Notes, n => n.Contains("SG-Win-Devices stays included") && n.Contains("another zone"));
        // Without groups of its own a zone has nothing to roll out.
        LibraryTargets.Set(_library, new(_package, _noord, LibraryAudience.Test, null, [], ZoneId: second));
        Assert.Contains("No groups chosen.", (await Of(fake, second, LibraryAudience.Test, _v32)).Blockers);
    }
}
