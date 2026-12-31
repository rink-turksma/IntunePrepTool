using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

public sealed class LibraryTargetsTests : IDisposable
{
    private const string System64 = "System-x64", User64 = "User-x64";
    private static readonly PackageAppInfo[] Apps = [new(System64, "System", []), new(User64, "User", [])];
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt library targets ");
    private readonly LibraryLocation _library;
    private readonly Guid _shared, _noord = Guid.NewGuid(), _zuid = Guid.NewGuid(), _loose = Guid.NewGuid(), _a, _b;

    public LibraryTargetsTests()
    {
        var root = _temp.CreateSubdirectory("Library").FullName;
        _library = new(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
        _shared = LibraryPackages.Add(_library, Package(), null).PackageId;
        _a = LibraryZones.Add(_library, "A").Zones[0].ZoneId;
        _b = LibraryZones.Add(_library, "B").Zones[1].ZoneId;
        LibraryZones.SetTenant(_library, new(_loose, "Aaa without zone"));
        LibraryZones.SetTenant(_library, new(_zuid, "Zuid", "Contoso Zuid", _a));
        LibraryZones.SetTenant(_library, new(_noord, "Noord", "Contoso Noord", _b));
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private string Package()
    {
        var project = new PackageProject { Name = "Editor", Version = "1.0" };
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, InstallContext.System)).SetCode(false, "Write-Output 'demo'");
        var file = Path.Combine(_temp.FullName, "Editor.iptpkg");
        PackageProjectSerializer.Save(project, file);
        return file;
    }

    private static AppAssignment Group(string id, bool exclude = false, AssignmentTargetKind kind = AssignmentTargetKind.DeviceGroup) =>
        new() { Target = kind, GroupId = id, GroupName = "SG " + id, Exclude = exclude };

    private LibrarySnapshot Set(LibraryAudience audience, string? app, params AppAssignment[] items) => LibraryTargets.Set(_library, new(_shared, _noord, audience, app, items));
    private LibrarySnapshot Open() => LibraryStore.Open(_library.Folder);
    private IReadOnlyList<string> Blockers(LibraryAudience audience) => LibraryTargets.Blockers(Open(), _shared, _noord, _b, audience, Apps);

    [Fact]
    public void Test_and_production_are_separate_and_an_app_can_differ()
    {
        Set(LibraryAudience.Test, null, Group("t1"), Group("t2", kind: AssignmentTargetKind.UserGroup), Group("x", exclude: true));
        Set(LibraryAudience.Production, null, Group("p1"));
        var library = Set(LibraryAudience.Production, User64, Group("p2", kind: AssignmentTargetKind.UserGroup));
        string Text(LibraryAudience audience, string app) => string.Join(", ", LibraryTargets.Effective(library, _shared, _noord, _b, audience, Apps, app)!.Items.Select(a => a.GroupId));
        Assert.Equal(("t1, t2, x", "t1, t2, x", "p1", "p2"), (Text(LibraryAudience.Test, System64), Text(LibraryAudience.Test, User64), Text(LibraryAudience.Production, System64), Text(LibraryAudience.Production, User64)));
        Assert.Empty(Blockers(LibraryAudience.Test));
        Assert.Empty(Blockers(LibraryAudience.Production));
        Assert.Null(LibraryTargets.Effective(library, _shared, _zuid, _a, LibraryAudience.Test, Apps, System64));

        // An app without assignments of its own, for example one that is only installed as a dependency.
        library = Set(LibraryAudience.Production, User64);
        Assert.Empty(LibraryTargets.Effective(library, _shared, _noord, _b, LibraryAudience.Production, Apps, User64)!.Items);
        library = LibraryTargets.Follow(_library, _shared, _noord, _b, LibraryAudience.Production, "user-X64");
        Assert.Equal("p1", Text(LibraryAudience.Production, User64));
        library = Set(LibraryAudience.Production, null);
        Assert.Equal(["No groups chosen."], Blockers(LibraryAudience.Production));
        Assert.Equal(library.Revision, Set(LibraryAudience.Production, null).Revision);
    }

    [Fact]
    public void Only_the_last_app_of_a_chain_gets_the_groups()
    {
        PackageAppInfo[] chain = [new("A", "Runtime", []), new("B", "Program", ["a"]), new("C", "Settings", ["B"]), new("D", "Tool", [])];
        Assert.Equal(["C", "D"], LibraryTargets.Last(chain).Select(a => a.Key));
        Assert.Equal(["B"], LibraryTargets.NeededBy(chain, "a").Select(a => a.Key));
        Set(LibraryAudience.Test, null, Group("t1"));
        var library = Set(LibraryAudience.Production, "A", Group("p1"));
        LibraryTargetSet? Of(LibraryAudience audience, string key) => LibraryTargets.Effective(library, _shared, _noord, _b, audience, chain, key);
        Assert.Equal((null, null, "t1", "t1"), (Of(LibraryAudience.Test, "A"), Of(LibraryAudience.Test, "B"), Of(LibraryAudience.Test, "C")!.Items[0].GroupId, Of(LibraryAudience.Test, "D")!.Items[0].GroupId));
        // What somebody chose for that app itself still counts.
        Assert.Equal("p1", Of(LibraryAudience.Production, "A")!.Items[0].GroupId);
        Assert.Empty(LibraryTargets.Blockers(library, _shared, _noord, _b, LibraryAudience.Test, chain));

        var lines = LibraryStatus.Overview(library, _shared, chain).Where(l => l.Tenant.Tenant.TenantId == _noord).ToArray();
        Assert.Equal(["Dependency", "Dependency", "Unknown", "Unknown"], lines.Select(l => l.Test.Text));
        Assert.Contains("Intune installs it for Program", lines[0].Test.Detail);
    }

    [Fact]
    public void Every_setting_of_an_assignment_survives()
    {
        var item = Group("t1");
        (item.Intent, item.FilterId, item.FilterName, item.FilterMode, item.Notifications) = (AssignmentIntent.Available, "f1", "Win11", AssignmentFilterMode.Exclude, AssignmentNotifications.HideAll);
        (item.AvailableFrom, item.DeviceTime, item.Foreground) = (new DateTime(2027, 1, 4, 8, 0, 0), true, true);
        Set(LibraryAudience.Test, null, item);
        var text = File.ReadAllText(Path.Combine(_library.Folder, $"catalog-{Open().Revision}.json"));
        Assert.Contains("\"Available\"", text);
        Assert.DoesNotContain("targetText", text);
        Assert.Equal(item.Description, Assert.Single(Open().Targets).Items[0].Description);
        // Adding a version keeps the groups.
        LibraryZones.Add(_library, "C");
        Assert.Single(Open().Targets);
    }

    [Fact]
    public void Wrong_lists_are_refused_and_change_nothing()
    {
        var revision = Open().Revision;
        void Refused(string text, params AppAssignment[] items) => Assert.Contains(text, Assert.Throws<LibraryStorageException>(() => Set(LibraryAudience.Test, null, items)).Message);
        Refused("Choose an Entra group", new AppAssignment());
        Refused("more than once", Group("t1"), Group("T1", exclude: true));
        Refused("nobody would get", Group("t1", exclude: true));
        Refused("more than once", new AppAssignment { Target = AssignmentTargetKind.AllUsers }, new AppAssignment { Target = AssignmentTargetKind.AllUsers, Intent = AssignmentIntent.Available });
        Assert.Equal(revision, Open().Revision);
    }

    [Fact]
    public void The_same_group_in_both_blocks_both_but_excluding_it_is_fine()
    {
        Set(LibraryAudience.Test, null, Group("t1"));
        Set(LibraryAudience.Production, null, new AppAssignment { Target = AssignmentTargetKind.AllDevices }, Group("t1", exclude: true));
        Assert.Empty(Blockers(LibraryAudience.Test));
        Assert.Empty(Blockers(LibraryAudience.Production));
        Set(LibraryAudience.Production, User64, Group("T1"));
        Assert.Contains("both Test and Production", Assert.Single(Blockers(LibraryAudience.Test)));
        Assert.Contains("both Test and Production", Assert.Single(Blockers(LibraryAudience.Production)));
        // An app that the package does not have (any more) does not count.
        Assert.Empty(LibraryTargets.Blockers(Open(), _shared, _noord, _b, LibraryAudience.Production, Apps[..1]));
    }

    [Fact]
    public async Task A_group_or_filter_that_is_gone_blocks_only_that_audience()
    {
        var filtered = Group("g1");
        (filtered.FilterId, filtered.FilterName) = ("f-old", "Old filter");
        Set(LibraryAudience.Test, null, Group("g1"));
        Set(LibraryAudience.Production, null, Group("gone-1"), filtered);
        var fake = new FakeIntune();
        var before = Open().Targets;
        var after = await LibraryTargets.CheckAsync(before, new IntuneDirectory(new HttpClient(fake), "token"), default);
        Assert.All(fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        // Changed while the tenant was asked: that set keeps its own state.
        Set(LibraryAudience.Test, null, Group("g1"), Group("g2"));
        var library = LibraryTargets.SaveCheck(_library, before, after);
        Assert.Null(LibraryTargets.Find(library, _shared, _noord, _b, LibraryAudience.Test, null)!.CheckedUtc);
        var production = LibraryTargets.Find(library, _shared, _noord, _b, LibraryAudience.Production, null)!;
        Assert.NotNull(production.CheckedUtc);
        Assert.Equal("SG-Win-Devices", production.Items[1].GroupName); // renamed in the tenant
        var problems = Blockers(LibraryAudience.Production);
        Assert.Contains(problems, p => p.Contains("no longer in the tenant: SG gone-1"));
        Assert.Contains(problems, p => p.Contains("filter is no longer in the tenant: Old filter"));
        Assert.DoesNotContain(Blockers(LibraryAudience.Test), p => p.Contains("no longer"));
    }

    [Fact]
    public void Tenants_follow_the_zones_and_the_variants()
    {
        string Names(Guid package) => string.Join(", ", LibraryTargets.Tenants(Open(), package).Select(t => t.Tenant.Name + (t.OwnVariant is null ? "" : "*")));
        Assert.Equal("Zuid, Noord, Aaa without zone", Names(_shared));
        var variant = LibraryPackages.Add(_library, Package(), "Contoso Zuid").PackageId;
        Assert.Equal("Zuid*, Noord, Aaa without zone", Names(_shared));
        Assert.Equal("Zuid", Names(variant));
        Assert.Contains("own variant", Assert.Throws<LibraryStorageException>(() => LibraryTargets.Set(_library, new(_shared, _zuid, LibraryAudience.Test, null, [Group("t")]))).Message);
        Assert.Throws<LibraryStorageException>(() => LibraryTargets.Set(_library, new(variant, _noord, LibraryAudience.Test, null, [Group("t")])));
        LibraryTargets.Set(_library, new(variant, _zuid, LibraryAudience.Test, null, [Group("t")]));
        Assert.Empty(LibraryZones.RemoveTenant(_library, _zuid).Targets);
    }

    [Fact]
    public void Every_zone_of_a_tenant_has_its_own_groups()
    {
        Set(LibraryAudience.Test, null, Group("t1"));
        Set(LibraryAudience.Production, null, Group("p1"));
        LibraryTenant Noord() => Open().Tenants.Single(t => t.TenantId == _noord);
        LibraryZones.SetTenant(_library, Noord().WithZones([_a, _b]));
        Assert.Equal([_a, _b], Noord().Zones);
        // What was chosen stays with the zone it was chosen for. The new zone starts empty.
        Assert.Null(LibraryTargets.Effective(Open(), _shared, _noord, _a, LibraryAudience.Test, Apps, System64));
        Assert.Equal("t1", LibraryTargets.Effective(Open(), _shared, _noord, _b, LibraryAudience.Test, Apps, System64)!.Items[0].GroupId);
        Assert.Equal(["Noord A", "Zuid A", "Noord B", "Aaa without zone "], LibraryTargets.Tenants(Open(), _shared).Select(t => $"{t.Tenant.Name} {Open().Zones.FirstOrDefault(z => z.ZoneId == t.ZoneId)?.Name}"));

        LibraryTargetSet Of(Guid? zone, params AppAssignment[] items) => new(_shared, _noord, LibraryAudience.Test, null, items, ZoneId: zone);
        // With two zones it has to be said which one.
        Assert.Contains("not in that zone", Assert.Throws<LibraryStorageException>(() => LibraryTargets.Set(_library, Of(null, Group("t2")))).Message);
        LibraryTargets.Set(_library, Of(_a, Group("t2")));
        Assert.Empty(Blockers(LibraryAudience.Test));
        // Nobody can follow two zones for the same package.
        LibraryTargets.Set(_library, Of(_a, Group("t1"), Group("p1")));
        Assert.Contains("SG t1 is also in Test of A", Assert.Single(Blockers(LibraryAudience.Test)));
        Assert.Contains("SG p1 is also in Test of A", Assert.Single(Blockers(LibraryAudience.Production)));
        Assert.Equal(2, LibraryTargets.Blockers(Open(), _shared, _noord, _a, LibraryAudience.Test, Apps).Count);
        LibraryTargets.Set(_library, Of(_a, Group("t2"), Group("t1", exclude: true)));
        Assert.Empty(Blockers(LibraryAudience.Test));

        // Leaving a zone takes its groups away, and only those.
        Assert.Equal((1, 1), (LibraryZones.PackagesWithGroups(Open(), _noord, _a), LibraryZones.PackagesWithGroups(Open(), _noord, _b)));
        Assert.Contains("1 tenant", Assert.Throws<LibraryStorageException>(() => { LibraryZones.SetTenant(_library, Open().Tenants.Single(t => t.TenantId == _zuid).WithZones([])); LibraryZones.Delete(_library, _a); }).Message);
        LibraryZones.SetTenant(_library, Noord().WithZones([_b]));
        Assert.Equal([_b, _b], Open().Targets.Select(t => t.ZoneId!.Value));
        Assert.Equal(0, LibraryZones.PackagesWithGroups(Open(), _noord, _b));
        // The last zone: the groups wait for the next one.
        LibraryZones.SetTenant(_library, Noord().WithZones([]));
        Assert.Equal([null, null], Open().Targets.Select(t => t.ZoneId));
        LibraryZones.SetTenant(_library, Noord().WithZones([_a]));
        Assert.Equal([_a, _a], Open().Targets.Select(t => t.ZoneId!.Value));
        LibraryZones.Delete(_library, _b);
    }

    [Fact]
    public void Groups_from_before_belong_to_the_zone_that_the_tenant_had()
    {
        Set(LibraryAudience.Test, null, Group("t1"));
        // As Preview65 and older wrote it.
        var file = Path.Combine(_library.Folder, $"catalog-{Open().Revision}.json");
        var manifest = Path.Combine(_library.Folder, "library.json");
        var old = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        old["schemaVersion"] = 1;
        foreach (var target in old["targets"]!.AsArray()) target!.AsObject().Remove("zoneId");
        foreach (var tenant in old["tenants"]!.AsArray()) tenant!.AsObject().Remove("moreZones");
        File.WriteAllText(file, old.ToJsonString());
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"schemaVersion\": 2", "\"schemaVersion\": 1"));
        Assert.Equal((1, _b), (Open().SchemaVersion, Open().Targets.Single().ZoneId!.Value));
        Assert.Empty(Blockers(LibraryAudience.Test));
        // The next save makes it a library that an older program refuses, instead of losing zones there.
        LibraryZones.Add(_library, "C");
        Assert.Contains("\"schemaVersion\": 2", File.ReadAllText(manifest));
        Assert.Equal(_b, Open().Targets.Single().ZoneId);
    }
}
