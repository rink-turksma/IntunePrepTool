using System.Text.Json;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Mcp.Tests;

/// <summary>The Package Library for an AI client, with a real temporary library.</summary>
public sealed class LibraryToolTests : IAsyncLifetime
{
    private const string Sys = "System-x64";
    private readonly string _base = Directory.CreateTempSubdirectory("ipt library tools ").FullName;
    private readonly string _root;
    private readonly LibraryLocation _library;
    private readonly JobList _jobs = new(TimeSpan.FromSeconds(20));
    private LibraryLocation? _chosen;

    public LibraryToolTests()
    {
        _root = Directory.CreateDirectory(Path.Combine(_base, "packages")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(_base, "library")).FullName;
        _chosen = _library = new(folder, LibraryStore.CreateLocal(folder).LibraryId, LibraryMode.Local);
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        await _jobs.DisposeAsync();
        Directory.Delete(_base, true);
    }

    private string Package(string name, string version, string? customer = null, Action<PackageProject>? change = null)
    {
        var project = new PackageProject { Name = name, Version = version, CustomerName = customer };
        var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
        project.Apps.Add(new PackageApp { Key = target.Key });
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).SetCode(false, "Write-Output 'SECRET'");
        change?.Invoke(project);
        PackageProjectSerializer.Save(project, Path.Combine(_root, $"{name} {version}.iptpkg"));
        return $"{name} {version}.iptpkg";
    }

    private void Put(string name, string version, string? organization = null, Guid? versionOf = null) =>
        LibraryPackages.Add(_library, Path.Combine(_root, Package(name, version)), organization, target: versionOf is null ? null : new(VersionOf: versionOf));

    private PackageActions Actions(AiLibrary? access)
    {
        var customers = new JsonCustomerRepository(Path.Combine(_base, "customers.json"));
        foreach (var name in new[] { "Contoso", "Fabrikam" })
            if (customers.Find(name) is null) customers.Save(new Customer { Name = name, RootFolder = @"C:\Demo" });
        return new(PackageInspector.Create(_root)!, ActionServices.ForThisPc() with
        {
            Customers = customers, Library = () => _chosen, Edit = library => LibraryWriter.Acquire(library, Path.Combine(_base, "this pc"))
        }, access);
    }

    private AiLibrary Access(bool add = true, string? organization = null, bool all = false) => new(_library.LibraryId, add, organization, all);

    private JsonElement Ask(Func<JsonObject> action, bool failed = false)
    {
        var (data, error) = PackageActions.Run(action);
        Assert.True(failed == error, data.GetRawText());
        Clean(data);
        return data;
    }

    private void Clean(JsonElement data)
    {
        Assert.DoesNotContain(Path.GetFileName(_base), data.GetRawText());
        Assert.DoesNotContain("SECRET", data.GetRawText());
    }

    private async Task<JsonElement> Add(AiLibrary access, string path, string? organization = null, bool shared = false, bool failed = false)
    {
        Func<JobList.Job, Task<JsonObject>>? work = null;
        var (data, error) = PackageActions.Run(() =>
        {
            work = Actions(access).LibraryAdd(path, organization, shared);
            return [];
        });
        if (!error) (data, error) = await _jobs.StartAsync("library_add", work!, CancellationToken.None);
        Assert.True(failed == error, data.GetRawText());
        Clean(data);
        return data;
    }

    private LibrarySnapshot Open() => LibraryStore.Open(_library.Folder);
    private static string[] Names(JsonElement list) => [.. list.GetProperty("packages").EnumerateArray().Select(p => p.GetProperty("name").GetString()! + (p.TryGetProperty("organization", out var o) ? "/" + o.GetString() : ""))];

    [Fact]
    public void A_client_only_finds_what_the_user_allows()
    {
        Put("Editor", "3.2");
        Put("Editor", "3.2-r1", "Contoso");
        Put("Viewer", "1.0", "Fabrikam");
        Assert.Equal(["Editor"], Names(Ask(() => Actions(Access()).LibraryList(null, 1))));
        Assert.Equal(["Editor", "Editor/Contoso"], Names(Ask(() => Actions(Access(organization: "contoso")).LibraryList(null, 1))));
        Assert.Equal(["Editor", "Editor/Contoso", "Viewer/Fabrikam"], Names(Ask(() => Actions(Access(all: true)).LibraryList("", 1))));
        Assert.Equal(["Editor/Contoso"], Names(Ask(() => Actions(Access(all: true)).LibraryList("edit R1", 1))));
        // Not even that it exists.
        var hidden = Ask(() => Actions(Access()).LibraryStatusOf("Viewer", null), failed: true);
        Assert.Equal(hidden.GetRawText(), Ask(() => Actions(Access()).LibraryStatusOf("Nothing", null), failed: true).GetRawText());

        Ask(() => Actions(null).LibraryList(null, 1), failed: true);
        _chosen = _library with { LibraryId = Guid.NewGuid() };
        Assert.Contains("another library", Ask(() => Actions(Access()).LibraryList(null, 1), failed: true).GetProperty("error").GetString());
        _chosen = _library with { Folder = Path.Combine(_base, "gone") };
        Assert.Contains("not available", Ask(() => Actions(Access()).LibraryList(null, 1), failed: true).GetProperty("error").GetString());
    }

    [Fact]
    public void Long_lists_come_in_pages()
    {
        for (var i = 0; i < 23; i++) Put($"App {i:00}", "1.0");
        var first = Ask(() => Actions(Access()).LibraryList(null, 1));
        Assert.Equal((23, 20, 2), (first.GetProperty("total").GetInt32(), Names(first).Length, first.GetProperty("nextPage").GetInt32()));
        Assert.InRange(first.GetRawText().Length, 1, 1200);
        var second = Ask(() => Actions(Access()).LibraryList(null, 2));
        Assert.Equal(["App 20", "App 21", "App 22"], Names(second));
        Assert.False(second.TryGetProperty("nextPage", out _));
        Assert.Empty(Names(Ask(() => Actions(Access()).LibraryList(null, int.MaxValue))));
    }

    [Fact]
    public void Status_shows_versions_per_tenant_and_hides_other_customers()
    {
        Put("Editor", "3.1");
        var package = Open().PackageIds[0];
        Put("Editor", "3.2", versionOf: package);
        var zone = LibraryZones.Add(_library, "Zone A").Zones[0].ZoneId;
        Guid contoso = Guid.NewGuid(), fabrikam = Guid.NewGuid();
        LibraryZones.SetTenant(_library, new(contoso, "Contoso tenant", "Contoso", zone));
        LibraryZones.SetTenant(_library, new(fabrikam, "Fabrikam tenant", "Fabrikam"));
        AppAssignment test = new() { GroupId = "t1", GroupName = "Testers" }, all = new() { Target = AssignmentTargetKind.AllDevices };
        LibraryTargets.Set(_library, new(package, contoso, LibraryAudience.Test, null, [test]));
        LibraryTargets.Set(_library, new(package, contoso, LibraryAudience.Production, null, [all]));
        LibraryStatus.Save(_library, [new(package, contoso, Sys, "id-1", "Editor", "3.2", true, [test], DateTime.UtcNow), new(package, contoso, Sys, "id-2", "Editor", "3.1", true, [all], DateTime.UtcNow)]);

        var item = Ask(() => Actions(Access(organization: "Contoso")).LibraryStatusOf("editor", null)).GetProperty("packages")[0];
        Assert.Equal(["3.2", "3.1"], item.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("version").GetString()));
        var tenant = Assert.Single(item.GetProperty("tenants").EnumerateArray());
        Assert.Equal(("Contoso tenant", "Zone A"), (tenant.GetProperty("tenant").GetString(), tenant.GetProperty("zone").GetString()));
        var app = Assert.Single(tenant.GetProperty("apps").EnumerateArray());
        Assert.Equal(("3.2", "3.1"), (app.GetProperty("test").GetString(), app.GetProperty("production").GetString()));
        Assert.Equal(1, item.GetProperty("tenantsNotShown").GetInt32());
        Assert.DoesNotContain("Fabrikam", item.GetRawText());
        Assert.DoesNotContain("Testers", item.GetRawText());
        Assert.Equal(2, Ask(() => Actions(Access(all: true)).LibraryStatusOf("Editor", null)).GetProperty("packages")[0].GetProperty("tenants").GetArrayLength());
    }

    [Fact]
    public async Task Adding_makes_a_package_a_version_and_a_variant_and_never_the_same_twice()
    {
        var done = await Add(Access(), Package("Editor", "3.1"));
        Assert.Equal(("done", "new package", "3.1", true), (done.GetProperty("state").GetString(), done.GetProperty("result").GetString(), done.GetProperty("version").GetString(), done.GetProperty("shared").GetBoolean()));
        Assert.Equal("new version", (await Add(Access(), Package("Editor", "3.2"))).GetProperty("result").GetString());
        // A client that calls twice, or tries again after a lost answer.
        var (revision, files) = (Open().Revision, Directory.GetFileSystemEntries(_library.Folder, "*", SearchOption.AllDirectories).Length);
        var again = await Add(Access(), "Editor 3.2.iptpkg", failed: true);
        Assert.Contains("already in the library", again.GetProperty("error").GetString());
        Assert.Equal((revision, files), (Open().Revision, Directory.GetFileSystemEntries(_library.Folder, "*", SearchOption.AllDirectories).Length));
        Assert.Equal("new variant of a shared package", (await Add(Access(organization: "Contoso"), Package("Editor", "3.2-r1", "Contoso"))).GetProperty("result").GetString());
        Assert.Equal((2, 3), (Open().PackageIds.Count, Open().Versions.Count));
        // The session ended: another window can edit.
        Assert.Null(LibraryWriter.Current(_library));
    }

    [Fact]
    public async Task Where_a_package_goes_is_never_a_guess()
    {
        var path = Package("Editor", "3.2");
        var all = Access(all: true);
        var question = await Add(all, path, failed: true);
        Assert.Equal(["organization", "shared"], question.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Contains("not known", (await Add(all, path, "Northwind", failed: true)).GetProperty("error").GetString());
        await Add(all, path, "Contoso", shared: true, failed: true);
        await Add(Access(), path, "Contoso", failed: true);
        await Add(Access(organization: "Contoso"), path, "Fabrikam", failed: true);
        await Add(Access(organization: "Contoso"), path, shared: true, failed: true);
        await Add(Access(add: false), path, failed: true);
        // A package of one customer does not end up with another one, or with everyone, unnoticed.
        var own = Package("Portal", "1.0", "Contoso");
        await Add(Access(organization: "Fabrikam"), own, failed: true);
        Assert.Contains("everyone may see it", (await Add(Access(), own, failed: true)).GetProperty("next").GetString());
        Assert.Empty(Open().PackageIds);
        await Add(Access(), own, shared: true);
        Assert.Equal("Contoso", (await Add(all, path, "contoso")).GetProperty("organization").GetString());
    }

    [Fact]
    public async Task Someone_who_is_editing_is_left_alone()
    {
        var path = Package("Editor", "3.2");
        using (LibraryWriter.Acquire(_library, Path.Combine(_base, "other pc")))
        {
            var busy = await Add(Access(), path, failed: true);
            Assert.Contains("editing", busy.GetProperty("error").GetString());
            Assert.DoesNotContain(Environment.UserName + " on", busy.GetRawText());
            Assert.NotNull(LibraryWriter.Current(_library));
        }
        await Add(Access(), path);
        Assert.Empty(LibraryWriter.Takeovers(_library));
    }

    [Fact]
    public async Task Files_from_elsewhere_and_incomplete_packages_stay_out()
    {
        var secret = Path.Combine(_base, "outside.ps1");
        File.WriteAllText(secret, "SECRET");
        var linked = Package("Linked", "1.0", change: p => ((PowerShellScriptComponent)p.Components[0]).InstallScriptPath = secret);
        Assert.Contains("outside the package folder", (await Add(Access(), linked, failed: true)).GetProperty("error").GetString());
        var folder = Package("Folder", "1.0", change: p => p.Apps[0].SourceFolder = Directory.CreateDirectory(Path.Combine(_base, "elsewhere")).FullName);
        Assert.Contains("outside the package folder", (await Add(Access(), folder, failed: true)).GetProperty("error").GetString());
        Assert.Contains("PowerShell code", (await Add(Access(), Package("Empty", "1.0", change: p => ((PowerShellScriptComponent)p.Components[0]).SetCode(false, "")), failed: true)).GetProperty("error").GetString());
        await Add(Access(), "../library/library.iptpkg", failed: true);
        Assert.Empty(Open().PackageIds);
        Assert.False(Directory.Exists(Path.Combine(_library.Folder, "versions")) && Directory.EnumerateFileSystemEntries(Path.Combine(_library.Folder, "versions")).Any());
    }

    [Fact]
    public void The_permission_survives_the_command_line_and_nothing_else_is_accepted()
    {
        foreach (var access in Enum.GetValues<AiAccess>())
            foreach (var library in new[] { null, Access(false), Access(), Access(organization: "Bakkerij & Zn = \"x\""), Access(all: true) })
            {
                Assert.True(McpTools.TryParse(McpTools.Options(access, library), out var given, out var allowed));
                Assert.Equal((access, library), (given, allowed));
                Assert.Equal(library is { Add: true } && access > AiAccess.Read, McpTools.For(given, allowed).Contains("ipt_library_add"));
                Assert.Equal(library is not null, McpTools.For(given, allowed).Contains("ipt_library_list"));
            }
        var id = _library.LibraryId.ToString();
        foreach (var options in new string[][] { ["--library"], ["--library", id], ["--library", id, "write", "all"], ["--library", id, "add", "everything"], ["--library", id, "add", "organization="],
                     ["--library", "x", "add", "all"], ["--library", id, "add", "all", "--allow-changes"], ["--other"], ["--allow-changes", "--allow-upload-requests"], ["--library", Guid.Empty.ToString(), "read", "all"] })
            Assert.False(McpTools.TryParse(options, out _, out _), string.Join(' ', options));
    }
}

public sealed partial class ServerTests
{
    [Fact]
    public async Task The_library_works_through_a_real_client()
    {
        var folder = _work.CreateSubdirectory("library").FullName;
        var packages = _work.CreateSubdirectory("packages").FullName;
        var id = LibraryStore.CreateLocal(folder).LibraryId;
        AiLibrary library = new(id, Add: true);
        var project = new PackageProject { Name = "Editor", Version = "3.2" };
        var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
        project.Apps.Add(new PackageApp { Key = target.Key });
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).SetCode(false, "Write-Output 'demo'");
        PackageProjectSerializer.Save(project, Path.Combine(packages, "Editor.iptpkg"));

        await using (var read = await ConnectAsync(packages, [.. McpTools.Options(AiAccess.Read, library)]))
        {
            var names = (await read.ListToolsAsync(cancellationToken: Token)).Select(t => t.Name).ToArray();
            Assert.Equal(McpTools.For(AiAccess.Read, library).Order(), names.Order());
            Assert.DoesNotContain("ipt_library_add", names);
            // The library is not chosen in the settings of this profile yet.
            Assert.True((await read.CallToolAsync("ipt_library_list", new Dictionary<string, object?>(), cancellationToken: Token)).IsError);
        }
        await using var client = await ConnectAsync(packages, [.. McpTools.Options(AiAccess.Upload, library)]);
        var tools = (await client.ListToolsAsync(cancellationToken: Token)).Select(t => t.ProtocolTool).ToList();
        Assert.Equal(McpTools.For(AiAccess.Upload, library).Order(), tools.Select(t => t.Name).Order());
        Assert.True(client.ServerInstructions!.Length <= 512, client.ServerInstructions.Length.ToString());
        Assert.InRange(JsonSerializer.Serialize(tools).Length, 1, 13000);
        Assert.False(tools.Single(t => t.Name == "ipt_library_add").Annotations!.ReadOnlyHint);
        Assert.True(tools.Single(t => t.Name == "ipt_library_list").Annotations!.ReadOnlyHint);
        var info = Assert.IsType<JsonElement>((await client.CallToolAsync("ipt_info", new Dictionary<string, object?>(), cancellationToken: Token)).StructuredContent);
        Assert.Equal("shared packages", info.GetProperty("library").GetString());
    }
}
