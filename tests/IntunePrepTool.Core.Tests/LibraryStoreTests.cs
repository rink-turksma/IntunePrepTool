using System.Text.Json.Nodes;
using IntunePrepTool.Core.Library;

namespace IntunePrepTool.Core.Tests;

public sealed class LibraryStoreTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt library ");
    private string Root => _temp.FullName;
    private string Manifest => Path.Combine(Root, "library.json");
    private string Catalog => Path.Combine(Root, "catalog-0.json");

    public void Dispose() => _temp.Delete(recursive: true);

    private static void Fails(LibraryError error, Func<LibrarySnapshot> action) =>
        Assert.Equal(error, Assert.Throws<LibraryStorageException>(action).Error);

    [Fact]
    public void Reopen_preserves_identity_revision_and_both_files()
    {
        var created = LibraryStore.CreateLocal(Root);
        Assert.NotEqual(Guid.Empty, created.LibraryId);
        Assert.Equal(LibraryStore.CatalogSchema, created.SchemaVersion);
        Assert.Equal(0, created.Revision);
        Assert.Empty(created.PackageIds);
        var files = new[] { Manifest, Catalog };
        var bytes = files.Select(File.ReadAllBytes).ToArray();
        foreach (var file in files) File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch);
        var opened = LibraryStore.Open(Root + Path.DirectorySeparatorChar, created.LibraryId);
        Assert.Equal(Root, opened.Folder);
        Assert.Equal(created.LibraryId, opened.LibraryId);
        Assert.Equal(created.Revision, opened.Revision);
        Assert.Empty(opened.PackageIds);
        Fails(LibraryError.DifferentLibrary, () => LibraryStore.Open(Root, Guid.NewGuid()));
        Fails(LibraryError.FolderNotEmpty, () => LibraryStore.CreateLocal(Root));
        Assert.Equal(created.LibraryId, LibraryStore.Open(Root).LibraryId);
        Assert.Equal(2, Directory.GetFiles(Root).Length);
        for (var i = 0; i < files.Length; i++)
        {
            Assert.Equal(bytes[i], File.ReadAllBytes(files[i]));
            Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(files[i]));
        }
    }

    [Fact]
    public void Opening_never_initializes_or_repairs_a_folder()
    {
        var missing = Path.Combine(Root, "not mounted");
        Fails(LibraryError.Unavailable, () => LibraryStore.Open(missing));
        Assert.False(Directory.Exists(missing));
        Fails(LibraryError.MissingManifest, () => LibraryStore.Open(Root));
        Assert.Empty(_temp.EnumerateFileSystemInfos());
        LibraryStore.CreateLocal(Root);
        File.Delete(Catalog);
        Fails(LibraryError.MissingCatalog, () => LibraryStore.Open(Root));
        Assert.False(File.Exists(Catalog));
        Fails(LibraryError.FolderNotEmpty, () => LibraryStore.CreateLocal(Root));
    }

    [Fact]
    public void Existing_files_and_partial_creates_are_preserved()
    {
        File.WriteAllText(Catalog, "unpublished catalog");
        Fails(LibraryError.MissingManifest, () => LibraryStore.Open(Root));
        Fails(LibraryError.FolderNotEmpty, () => LibraryStore.CreateLocal(Root));
        Assert.Equal("unpublished catalog", File.ReadAllText(Catalog));
        Assert.False(File.Exists(Manifest));
        File.Delete(Catalog);
        _temp.CreateSubdirectory("Packages");
        Fails(LibraryError.FolderNotEmpty, () => LibraryStore.CreateLocal(Root));
        Assert.Empty(Directory.GetFiles(Root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_newer_schema_is_reported_even_if_its_fields_have_changed(bool manifest)
    {
        LibraryStore.CreateLocal(Root);
        var file = manifest ? Manifest : Catalog;
        const string future = """{"schemaVersion":3,"futureLayout":true}""";
        File.WriteAllText(file, future);
        Fails(LibraryError.UnsupportedSchema, () => LibraryStore.Open(Root));
        Assert.Equal(future, File.ReadAllText(file));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"schemaVersion":1,"schemaVersion":2}""")]
    [InlineData("""{"schemaVersion":"1"}""")]
    [InlineData("""{"schemaVersion":1}""")]
    public void Malformed_metadata_never_falls_back_to_defaults(string content)
    {
        File.WriteAllText(Manifest, content);
        Fails(LibraryError.InvalidData, () => LibraryStore.Open(Root));
        Assert.Equal(content, File.ReadAllText(Manifest));
        Assert.False(File.Exists(Catalog));
    }

    [Theory]
    [InlineData("other library")]
    [InlineData("other revision")]
    [InlineData("wrong path")]
    [InlineData("negative revision")]
    [InlineData("empty id")]
    [InlineData("duplicate packages")]
    [InlineData("missing packages")]
    public void Catalog_matches_the_exact_library_and_revision(string change)
    {
        LibraryStore.CreateLocal(Root);
        var manifest = JsonNode.Parse(File.ReadAllText(Manifest))!.AsObject();
        var catalog = JsonNode.Parse(File.ReadAllText(Catalog))!.AsObject();
        var id = Guid.NewGuid();
        switch (change)
        {
            case "other library": catalog["libraryId"] = id; break;
            case "other revision": catalog["revision"] = 1; break;
            case "wrong path": manifest["catalog"] = "../catalog-0.json"; break;
            case "negative revision": manifest["revision"] = -1; break;
            case "empty id": manifest["libraryId"] = Guid.Empty; break;
            case "duplicate packages": catalog["packageIds"] = new JsonArray(id, id); break;
            case "missing packages": catalog.Remove("packageIds"); break;
        }
        File.WriteAllText(Manifest, manifest.ToJsonString());
        File.WriteAllText(Catalog, catalog.ToJsonString());
        Fails(LibraryError.InvalidData, () => LibraryStore.Open(Root));
    }

    [Fact]
    public void Only_the_manifest_selects_the_active_revision()
    {
        var created = LibraryStore.CreateLocal(Root);
        var manifest = JsonNode.Parse(File.ReadAllText(Manifest))!;
        var catalog = JsonNode.Parse(File.ReadAllText(Catalog))!;
        var id = Guid.NewGuid();
        catalog["packageIds"] = new JsonArray(id);
        catalog["revision"] = 1;
        File.WriteAllText(Path.Combine(Root, "catalog-1.json"), catalog.ToJsonString());
        Assert.Empty(LibraryStore.Open(Root).PackageIds);
        manifest["revision"] = 1;
        manifest["catalog"] = "catalog-1.json";
        File.WriteAllText(Manifest, manifest.ToJsonString());
        var opened = LibraryStore.Open(Root, created.LibraryId);
        Assert.Equal(1, opened.Revision);
        Assert.Equal(id, Assert.Single(opened.PackageIds));
    }

    [Fact]
    public void Concurrent_creation_has_only_one_winner()
    {
        var winners = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        Parallel.For(0, 8, _ =>
        {
            try { winners.Add(LibraryStore.CreateLocal(Root).LibraryId); }
            catch (LibraryStorageException ex) when (ex.Error is LibraryError.FolderNotEmpty or LibraryError.Unavailable) { }
        });
        Assert.Equal(Assert.Single(winners), LibraryStore.Open(Root).LibraryId);
        Assert.Equal(2, _temp.GetFiles().Length);
    }

    [Fact]
    public void A_local_folder_is_never_opened_as_a_network_share()
    {
        var local = LibraryStore.CreateLocal(Root);
        Assert.Equal(local.LibraryId, LibraryStore.Open(Root, local.LibraryId, LibraryMode.Local).LibraryId);
        Fails(LibraryError.InvalidFolder, () => LibraryStore.Open(Root, local.LibraryId, LibraryMode.NetworkShare));
        if (OperatingSystem.IsWindows())
        {
            Fails(LibraryError.InvalidFolder, () => LibraryStore.Open(@"\\example.invalid\test\library", mode: LibraryMode.Local));
            Fails(LibraryError.InvalidFolder, () => LibraryStore.Open(@"\\?\C:\Packages", mode: LibraryMode.NetworkShare));
        }
    }

    [Fact]
    public void Creation_rejects_relative_paths_and_windows_shares()
    {
        Fails(LibraryError.InvalidFolder, () => LibraryStore.CreateLocal("relative"));
        if (OperatingSystem.IsWindows())
            Fails(LibraryError.InvalidFolder, () => LibraryStore.CreateLocal(@"\\example.invalid\test\library"));
    }

    /// <summary>The steps of "Back up, move and repair a library" in the README, by hand.</summary>
    [Fact]
    public void A_damaged_library_can_be_repaired_as_the_readme_says()
    {
        var id = LibraryStore.CreateLocal(Root).LibraryId;
        var location = new LibraryLocation(Root, id, LibraryMode.Local);
        foreach (var name in new[] { "Zone A", "Zone B", "Zone C" }) LibraryZones.Add(location, name);
        using var elsewhere = new TemporaryFolder();
        var index = new LibraryIndex(id, elsewhere.Path);
        index.Synchronize(LibraryStore.Open(Root));
        void Point(int revision) => File.WriteAllText(Manifest, $$"""{ "schemaVersion": 2, "libraryId": "{{id}}", "revision": {{revision}}, "catalog": "catalog-{{revision}}.json" }""");

        // library.json is gone: the catalog with the highest number has everything.
        File.WriteAllText(Manifest, "{ dam");
        Fails(LibraryError.InvalidData, () => LibraryStore.Open(Root));
        Point(3);
        Assert.Equal(3, LibraryStore.Open(Root, id).Zones.Count);

        // The newest catalog is damaged: the one before it, under a number that was never used.
        File.WriteAllText(Path.Combine(Root, "catalog-3.json"), "{ dam");
        Fails(LibraryError.InvalidData, () => LibraryStore.Open(Root));
        var good = File.ReadAllText(Path.Combine(Root, "catalog-2.json"));
        File.WriteAllText(Path.Combine(Root, "catalog-4.json"), good.Replace("\"revision\":2", "\"revision\":4"));
        Point(4);
        Assert.Equal(["Zone A", "Zone B"], LibraryStore.Open(Root, id).Zones.Select(z => z.Name));
        Assert.Equal(4, index.Synchronize(LibraryStore.Open(Root)).Revision);
        Assert.Equal(5, LibraryZones.Add(location, "Zone D").Revision);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("ipt index ").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
