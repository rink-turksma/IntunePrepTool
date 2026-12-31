using System.Text.Json.Nodes;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class LibraryZonesTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt library zones ");
    private readonly LibraryLocation _library;

    public LibraryZonesTests()
    {
        var root = _temp.CreateSubdirectory("Library").FullName;
        _library = new(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private static string Order(LibrarySnapshot library) => string.Join(", ", library.Zones.Select(z => z.Name));
    private LibraryError Error(Action action) => Assert.Throws<LibraryStorageException>(action).Error;

    [Fact]
    public void Zones_can_be_added_renamed_ordered_and_deleted()
    {
        LibraryZones.Add(_library, " Update zone A ");
        LibraryZones.Add(_library, "Update zone B");
        var library = LibraryZones.Add(_library, "Test tenant");
        var test = library.Zones[2].ZoneId;
        LibraryZones.Move(_library, test, -1);
        library = LibraryZones.Move(_library, test, -1);
        Assert.Equal("Test tenant, Update zone A, Update zone B", Order(library));
        // Already first: no new revision.
        Assert.Equal(library.Revision, LibraryZones.Move(_library, test, -1).Revision);
        library = LibraryZones.Rename(_library, test, "Test");
        Assert.Equal((test, "Test"), (library.Zones[0].ZoneId, library.Zones[0].Name));
        Assert.Equal(library.Revision, LibraryZones.Rename(_library, test, "Test").Revision);
        Assert.Equal(LibraryError.AlreadyPresent, Error(() => LibraryZones.Rename(_library, test, "update ZONE a")));
        Assert.Equal(LibraryError.AlreadyPresent, Error(() => LibraryZones.Add(_library, "TEST")));
        Assert.Equal(LibraryError.InvalidData, Error(() => LibraryZones.Add(_library, "  ")));
        library = LibraryZones.Delete(_library, test);
        Assert.Equal("Update zone A, Update zone B", Order(library));
        Assert.Equal(LibraryError.InvalidData, Error(() => LibraryZones.Rename(_library, test, "Gone")));
        Assert.Equal(library.Revision, LibraryStore.Open(_library.Folder).Revision);
    }

    [Fact]
    public void A_tenant_has_its_zones_and_one_organization_by_its_id()
    {
        var a = LibraryZones.Add(_library, "A").Zones[0].ZoneId;
        var b = LibraryZones.Add(_library, "B").Zones[1].ZoneId;
        var id = Guid.NewGuid();
        LibraryZones.SetTenant(_library, new(id, "Contoso", "Noord", a));
        // Another PC calls the same tenant something else.
        var library = LibraryZones.SetTenant(_library, new(id, "Contoso NL", " Noord ", b));
        Assert.Equal(new LibraryTenant(id, "Contoso NL", "Noord", b), Assert.Single(library.Tenants));
        LibraryZones.SetTenant(_library, new(Guid.NewGuid(), "Fabrikam", null, b));
        Assert.Contains("2 tenants", Assert.Throws<LibraryStorageException>(() => LibraryZones.Delete(_library, b)).Message);
        LibraryZones.Delete(_library, a);
        Assert.Equal(LibraryError.InvalidData, Error(() => LibraryZones.SetTenant(_library, new(id, "Contoso", null, a))));
        library = LibraryZones.RemoveTenant(_library, id);
        Assert.Equal("Fabrikam", Assert.Single(library.Tenants).Name);
    }

    [Fact]
    public void Packages_and_zones_do_not_remove_each_other()
    {
        var zone = LibraryZones.Add(_library, "A").Zones[0].ZoneId;
        LibraryZones.SetTenant(_library, new(Guid.NewGuid(), "Contoso", "Noord", zone));
        var project = new PackageProject { Name = "Editor", Version = "1.0" };
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, InstallContext.System)).SetCode(false, "Write-Output 'demo'");
        var file = Path.Combine(_temp.FullName, "Editor.iptpkg");
        PackageProjectSerializer.Save(project, file);
        var version = LibraryPackages.Add(_library, file, null);
        LibraryPackages.Add(_library, file, "Noord");
        var library = LibraryZones.Rename(_library, zone, "Update zone A");
        Assert.Equal((2, 2, 1, 1, 1), (library.PackageIds.Count, library.Versions.Count, library.Variants.Count, library.Zones.Count, library.Tenants.Count));
        LibraryPackages.Read(library, version.VersionId, verify: true);
    }

    [Fact]
    public void Fields_of_a_later_version_survive_a_save()
    {
        LibraryZones.Add(_library, "A");
        var file = Path.Combine(_library.Folder, "catalog-1.json");
        var catalog = JsonNode.Parse(File.ReadAllText(file))!;
        catalog["promotions"] = new JsonArray(new JsonObject { ["id"] = 7 });
        File.WriteAllText(file, catalog.ToJsonString());
        LibraryZones.Add(_library, "B");
        Assert.Equal(7, (int)JsonNode.Parse(File.ReadAllText(Path.Combine(_library.Folder, "catalog-2.json")))!["promotions"]![0]!["id"]!);
    }

    [Fact]
    public void Zones_follow_the_editing_session()
    {
        Assert.Equal(LibraryError.ReadOnly, Error(() => LibraryZones.Add(_library with { Mode = LibraryMode.NetworkShare }, "A")));
        using var writer = LibraryWriter.Acquire(_library, _temp.CreateSubdirectory("PC").FullName);
        Assert.Equal(LibraryError.Busy, Error(() => LibraryZones.Add(_library, "A")));
        Assert.Single(LibraryZones.Add(_library, "A", writer).Zones);
        writer.Release();
        Assert.Equal(LibraryError.NotWriter, Error(() => LibraryZones.Add(_library, "B", writer)));
    }

    [Theory]
    [InlineData("""{"zones":[{"zoneId":"11111111-1111-1111-1111-111111111111","name":"A"},{"zoneId":"11111111-1111-1111-1111-111111111111","name":"B"}]}""")]
    [InlineData("""{"zones":[{"zoneId":"11111111-1111-1111-1111-111111111111","name":" "}]}""")]
    [InlineData("""{"zones":[{"zoneId":"11111111-1111-1111-1111-111111111111","name":"A"}],"tenants":[{"tenantId":"11111111-1111-1111-1111-111111111111","name":"T","zoneId":"11111111-1111-1111-1111-111111111111","moreZones":["11111111-1111-1111-1111-111111111111"]}]}""")]
    [InlineData("""{"zones":[{"zoneId":"11111111-1111-1111-1111-111111111111","name":"A"}],"tenants":[{"tenantId":"11111111-1111-1111-1111-111111111111","name":"T","moreZones":["11111111-1111-1111-1111-111111111111"]}]}""")]
    [InlineData("""{"tenants":[{"tenantId":"11111111-1111-1111-1111-111111111111","name":"T","zoneId":"22222222-2222-2222-2222-222222222222"}]}""")]
    public void An_inconsistent_catalog_is_refused(string change)
    {
        var file = Path.Combine(_library.Folder, "catalog-0.json");
        var catalog = JsonNode.Parse(File.ReadAllText(file))!;
        foreach (var (key, value) in JsonNode.Parse(change)!.AsObject()) catalog[key] = value!.DeepClone();
        File.WriteAllText(file, catalog.ToJsonString());
        Assert.Equal(LibraryError.InvalidData, Error(() => LibraryStore.Open(_library.Folder)));
    }
}
