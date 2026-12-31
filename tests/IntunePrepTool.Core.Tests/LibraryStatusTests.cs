using System.Net;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

public sealed class LibraryStatusTests : IDisposable
{
    private const string Key = "System-x64";
    private static readonly PackageAppInfo[] Apps = [new(Key, "Editor", [])];
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt library status ");
    private readonly LibraryLocation _library;
    private readonly Guid _package, _noord = Guid.NewGuid();

    public LibraryStatusTests()
    {
        var root = _temp.CreateSubdirectory("Library").FullName;
        _library = new(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
        _package = LibraryPackages.Add(_library, Package("3.1", "app-31"), null).PackageId;
        LibraryPackages.Add(_library, Package("3.2", "app-32"), null, target: new(VersionOf: _package));
        LibraryZones.SetTenant(_library, new(_noord, "Noord"));
        Choose(LibraryAudience.Test, "t1");
        Choose(LibraryAudience.Production, "p1", "p2");
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private string Package(string version, string id)
    {
        var project = new PackageProject { Name = "Editor", Version = version };
        var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
        project.Apps.Add(new PackageApp { Key = target.Key });
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).SetCode(false, "Write-Output 'demo'");
        project.FindApp(target)!.IntuneAppIds["Contoso Noord"] = id;
        project.FindApp(target)!.IntuneAppIds["Another tenant"] = "elsewhere";
        var file = Path.Combine(_temp.FullName, "Editor.iptpkg");
        PackageProjectSerializer.Save(project, file);
        return file;
    }

    private static AppAssignment Group(string id) => new() { GroupId = id, GroupName = "SG " + id };
    private void Choose(LibraryAudience audience, params string[] groups) => LibraryTargets.Set(_library, new(_package, _noord, audience, null, [.. groups.Select(Group)]));
    private LibrarySnapshot Open() => LibraryStore.Open(_library.Folder);

    private static FakeIntune Intune(params (string Id, string? Version, string[] Groups)[] apps)
    {
        var fake = new FakeIntune { Published = apps.ToDictionary(a => a.Id, a => a.Version) };
        foreach (var (id, _, groups) in apps) fake.Assignments[id] = new JsonArray([.. groups.Select(g => (JsonNode)IntuneDirectory.Body(Group(g)))]);
        return fake;
    }

    private async Task<StatusLine> Read(FakeIntune fake)
    {
        var library = Open();
        var known = LibraryStatus.Known(library, _package, _noord, ["Noord", "contoso noord"]);
        var readings = await LibraryStatus.ReadAsync(_package, _noord, known, new IntuneDirectory(new HttpClient(fake), "token"), [], default);
        Assert.All(fake.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        return Assert.Single(LibraryStatus.Overview(LibraryStatus.With(library, readings), _package, Apps));
    }

    [Fact]
    public async Task Shows_the_version_that_each_audience_really_has()
    {
        Assert.Equal([(Key, "app-32"), (Key, "app-31")], LibraryStatus.Known(Open(), _package, _noord, ["contoso noord"]));
        var line = await Read(Intune(("app-32", "3.2", ["t1"]), ("app-31", "3.1", ["p1", "p2"])));
        Assert.Equal(("3.2", "3.2, 3.1", "3.2", "3.1"), (line.LibraryVersion, line.InIntune, line.Test.Text, line.Production.Text));
        Assert.Equal((VersionEvidence.Assigned, VersionEvidence.Assigned), (line.Test.Evidence, line.Production.Evidence));
        Assert.NotNull(line.ReadUtc);
    }

    [Fact]
    public async Task Partial_and_mixed_versions_are_named()
    {
        var line = await Read(Intune(("app-32", "3.2", ["p1"]), ("app-31", "3.1", [])));
        Assert.Equal(("Not assigned", "3.2 (partly)"), (line.Test.Text, line.Production.Text));
        Assert.Contains("p2: not assigned", line.Production.Detail);
        line = await Read(Intune(("app-32", "3.2", ["p1"]), ("app-31", "3.1", ["p1", "p2"])));
        Assert.Equal("Mixed: 3.2, 3.1", line.Production.Text);
        Assert.Contains("p1: 3.2, 3.1", line.Production.Detail);
    }

    [Fact]
    public async Task An_uninstall_or_an_excluded_group_is_not_an_assigned_version()
    {
        var fake = Intune(("app-32", "3.2", []), ("app-31", "3.1", []));
        var uninstall = Group("t1");
        uninstall.Intent = AssignmentIntent.Uninstall;
        var excluded = Group("p1");
        excluded.Exclude = true;
        fake.Assignments["app-31"] = new JsonArray(IntuneDirectory.Body(uninstall), IntuneDirectory.Body(excluded));
        var line = await Read(fake);
        Assert.Equal((VersionEvidence.NotAssigned, VersionEvidence.NotAssigned), (line.Test.Evidence, line.Production.Evidence));
    }

    [Fact]
    public async Task Without_proof_it_says_unknown()
    {
        // Never read: the IDs in the package are no proof.
        var line = Assert.Single(LibraryStatus.Overview(Open(), _package, Apps));
        Assert.Equal(("Unknown", "Unknown", "Unknown", null), (line.InIntune, line.Test.Text, line.Production.Text, line.ReadUtc));
        // One app gives an incomplete list: the other one alone would look like a complete answer.
        var fake = new FakeIntune
        {
            Published = new() { ["app-32"] = "3.2", ["app-31"] = "3.1" },
            AssignmentPage = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        };
        line = await Read(fake);
        Assert.Equal(("3.2, 3.1", "Unknown"), (line.InIntune, line.Production.Text));
        Assert.Contains("could not be read completely", line.Production.Detail);
        Choose(LibraryAudience.Test);
        Assert.Equal(VersionEvidence.NoTargets, (await Read(fake)).Test.Evidence);
    }

    [Fact]
    public async Task An_app_that_was_deleted_or_changed_by_hand_is_not_hidden()
    {
        var line = await Read(Intune(("app-32", "9.9", ["t1"])));
        Assert.Equal(("9.9", "9.9", "Not assigned"), (line.InIntune, line.Test.Text, line.Production.Text));
        Assert.Equal("Not found", (await Read(Intune())).InIntune);
        Assert.Equal("No version", (await Read(Intune(("app-32", null, ["t1"])))).Test.Text);
    }

    [Fact]
    public async Task Readings_can_be_shared_and_never_go_back_in_time()
    {
        var directory = new IntuneDirectory(new HttpClient(Intune(("app-32", "3.2", ["t1"]))), "token");
        var old = await LibraryStatus.ReadAsync(_package, _noord, [(Key, "app-32")], directory, [], default);
        Thread.Sleep(5);
        var recent = await LibraryStatus.ReadAsync(_package, _noord, [(Key, "APP-32")], new IntuneDirectory(new HttpClient(Intune(("APP-32", "3.3", ["t1"]))), "token"), [], default);
        LibraryStatus.Save(_library, recent);
        var library = LibraryStatus.Save(_library, old);
        Assert.Equal("3.3", Assert.Single(library.Apps).Version);
        Assert.Equal("3.3", Assert.Single(LibraryStatus.Overview(library, _package, Apps)).Test.Text);
        // The groups are compared when it is shown, so another choice needs no new reading.
        Choose(LibraryAudience.Test, "t1", "t9");
        Assert.Equal("3.3 (partly)", Assert.Single(LibraryStatus.Overview(Open(), _package, Apps)).Test.Text);
        Assert.Empty(LibraryZones.RemoveTenant(_library, _noord).Apps);
    }
}
