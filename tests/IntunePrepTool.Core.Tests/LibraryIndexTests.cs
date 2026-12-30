using System.Text.Json;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Library;

namespace IntunePrepTool.Core.Tests;

public sealed class LibraryIndexTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt-index ");
    private readonly LibrarySnapshot _empty;
    private readonly LibraryIndex _cache;
    private readonly LibraryEntry _editor = new(Guid.NewGuid(), "Éditor", "3.2", "North", "Example");
    private readonly LibraryEntry _pdf = new(Guid.NewGuid(), "PDF 100%_A", "1.1", "O'Neil");

    public LibraryIndexTests()
    {
        _empty = LibraryStore.CreateLocal(_temp.CreateSubdirectory("Source").FullName);
        _cache = new LibraryIndex(_empty.LibraryId, Path.Combine(_temp.FullName, "User"));
    }

    public void Dispose() => _temp.Delete(true);

    private LibrarySnapshot Catalog(long revision, params LibraryEntry[] entries)
    {
        var path = _empty.Folder;
        var name = $"catalog-{revision}.json";
        var id = _empty.LibraryId;
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        File.WriteAllText(Path.Combine(path, name), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, libraryId = id, revision, packageIds = entries.Select(e => e.PackageId), summaries = entries
        }, json));
        File.WriteAllText(Path.Combine(path, "library.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, libraryId = id, revision, catalog = name
        }, json));
        return LibraryStore.Open(path, id);
    }

    [Fact]
    public void Filters_are_exact_and_apply_to_counts_and_pages()
    {
        _cache.Synchronize(Catalog(1, _pdf, _editor, _editor with { PackageId = Guid.NewGuid() }));
        var filters = _cache.Filters();
        Assert.Equal("Example", Assert.Single(filters.Organizations));
        Assert.Equal(new[] { "North", "O'Neil" }, filters.Publishers);
        Assert.Equal(_pdf, Assert.Single(_cache.Search("%_", organization: "", publisher: "O'Neil").Entries));
        Assert.Equal(0, _cache.Search(organization: "Exam").Total);
        Assert.Equal(0, _cache.Search(publisher: "' OR 1=1 --").Total);
        var page = _cache.Search("Édi", offset: 1, limit: 1, organization: "Example", publisher: "North");
        Assert.Equal(2, page.Total);
        Assert.Single(page.Entries);
    }

    [Fact]
    public void Denied_access_blocks_pages_and_filters_until_successful_sync()
    {
        var snapshot = Catalog(1, _pdf);
        _cache.Synchronize(snapshot);
        _cache.BlockOffline();
        var reopened = new LibraryIndex(snapshot.LibraryId, Path.Combine(_temp.FullName, "User"));
        Assert.Throws<UnauthorizedAccessException>(() => reopened.Search());
        Assert.Throws<UnauthorizedAccessException>(() => reopened.Filters());
        Assert.Throws<IOException>(() => reopened.Synchronize(_empty));
        Assert.Throws<UnauthorizedAccessException>(() => reopened.Search());
        reopened.Synchronize(snapshot);
        Assert.Equal(_pdf, Assert.Single(reopened.Search().Entries));
    }

    [Fact]
    public void Queries_read_only_cached_summaries_and_match_literal_characters()
    {
        var snapshot = Catalog(1, _pdf, _editor);
        var source = Directory.GetFiles(snapshot.Folder).ToDictionary(f => f, File.ReadAllText);
        var update = _cache.Synchronize(snapshot);
        Assert.True(update.Rebuilt);
        Assert.Equal(2, update.Changed);
        Assert.Equal(source.Count, Directory.GetFiles(snapshot.Folder).Length);
        foreach (var file in source) Assert.Equal(file.Value, File.ReadAllText(file.Key));
        Directory.Move(snapshot.Folder, Path.Combine(_temp.FullName, "offline"));
        var result = _cache.Search("ÉDItoR");
        Assert.Equal(update.SyncedUtc, result.SyncedUtc);
        Assert.Equal(1, result.Revision);
        Assert.Equal(_editor, Assert.Single(result.Entries));
        Assert.Equal(_editor, Assert.Single(_cache.Search("example").Entries));
        Assert.Equal(_pdf, Assert.Single(_cache.Search("%_").Entries));
        Assert.Equal(_pdf, Assert.Single(_cache.Search("O'Neil").Entries));
        Assert.Equal(0, _cache.Search("' OR 1=1 --").Total);
        Assert.Equal(_pdf, Assert.Single(_cache.Search("1.1").Entries));
    }

    [Fact]
    public void Sorting_paging_and_change_counts_follow_the_active_revision()
    {
        var first = Catalog(1, _pdf, _editor);
        _cache.Synchronize(first);
        Assert.Equal(0, _cache.Synchronize(first).Changed);
        var page = _cache.Search(sort: LibrarySort.Publisher, descending: true, limit: 1);
        Assert.Equal(2, page.Total);
        Assert.Equal(_pdf, Assert.Single(page.Entries));
        Assert.Equal(_editor, Assert.Single(_cache.Search(sort: LibrarySort.Publisher, descending: true, offset: 1).Entries));
        var newer = _editor with { Version = "4.0" };
        var update = _cache.Synchronize(Catalog(2, newer));
        Assert.False(update.Rebuilt);
        Assert.Equal(1, update.Changed);
        Assert.Equal(1, update.Removed);
        Assert.Equal(newer, Assert.Single(_cache.Search().Entries));
        Assert.Throws<IOException>(() => _cache.Synchronize(first));
        Assert.Equal(2, _cache.Search().Revision);
        _cache.Synchronize(Catalog(3));
        Assert.Empty(_cache.Search().Entries);
    }

    [Fact]
    public void A_missing_damaged_or_foreign_index_can_be_rebuilt()
    {
        var snapshot = Catalog(1, _editor);
        _cache.Synchronize(snapshot);
        File.Delete(_cache.DatabasePath);
        Assert.True(_cache.Synchronize(snapshot).Rebuilt);
        File.WriteAllText(_cache.DatabasePath, "broken database");
        Assert.True(_cache.Synchronize(snapshot).Rebuilt);
        var other = LibraryStore.CreateLocal(_temp.CreateSubdirectory("Other").FullName);
        var second = new LibraryIndex(other.LibraryId, Path.Combine(_temp.FullName, "User"));
        second.Synchronize(other);
        File.Copy(second.DatabasePath, _cache.DatabasePath, true);
        Assert.Throws<InvalidDataException>(() => _cache.Search());
        Assert.True(_cache.Synchronize(snapshot).Rebuilt);
        Assert.Equal(_editor, Assert.Single(_cache.Search().Entries));
        Assert.Empty(second.Search().Entries);
    }

    [Fact]
    public void Another_user_a_wrong_id_or_cancellation_cannot_replace_the_last_good_cache()
    {
        var snapshot = Catalog(1, _editor);
        _cache.Synchronize(snapshot);
        var other = new LibraryIndex(snapshot.LibraryId, Path.Combine(_temp.FullName, "Another user"));
        Assert.False(File.Exists(other.DatabasePath));
        Assert.Throws<InvalidDataException>(() => _cache.Synchronize(snapshot with { LibraryId = Guid.NewGuid() }));
        Assert.Throws<OperationCanceledException>(() => _cache.Synchronize(Catalog(2, _pdf), new CancellationToken(true)));
        Assert.Equal(_editor, Assert.Single(_cache.Search().Entries));
    }

    [Fact]
    public void The_cache_cannot_be_created_inside_the_library()
    {
        var index = new LibraryIndex(_empty.LibraryId, Path.Combine(_empty.Folder, "Cache"));
        Assert.Throws<IOException>(() => index.Synchronize(_empty));
        Assert.Empty(Directory.GetDirectories(_empty.Folder));
    }

    [Fact]
    public void A_large_catalog_is_searchable_without_its_source()
    {
        var entries = Enumerable.Range(1, 5000).Select(i =>
            new LibraryEntry(Guid.NewGuid(), $"Package {i:D4}", "1.0", "Example")).ToArray();
        var snapshot = Catalog(1, entries);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(5000, _cache.Synchronize(snapshot).Changed);
        var build = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        Assert.Equal(0, _cache.Synchronize(snapshot).Changed);
        var refresh = timer.Elapsed.TotalMilliseconds;
        Directory.Move(snapshot.Folder, Path.Combine(_temp.FullName, "disconnected"));
        var times = new List<double>();
        for (var i = 0; i < 21; i++)
        {
            timer.Restart();
            var result = _cache.Search("Package 4", descending: true, limit: 25);
            times.Add(timer.Elapsed.TotalMilliseconds);
            Assert.Equal(1000, result.Total);
            Assert.Equal(25, result.Entries.Count);
            Assert.Equal("Package 4999", result.Entries[0].Name);
        }
        Console.WriteLine($"5000 entries (ms): initial {build:F2}, unchanged {refresh:F2}, search median {times.Order().ElementAt(10):F2}");
    }

    [Fact]
    public void An_id_only_catalog_works_without_looking_for_a_package_file()
    {
        var snapshot = Catalog(1, _pdf);
        var file = Path.Combine(snapshot.Folder, "catalog-1.json");
        var data = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        data.Remove("summaries");
        File.WriteAllText(file, data.ToJsonString());
        _cache.Synchronize(LibraryStore.Open(snapshot.Folder));
        Assert.Equal(_pdf.PackageId, Assert.Single(_cache.Search().Entries).PackageId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Duplicate_or_unlisted_summaries_are_rejected_before_refresh(bool duplicate)
    {
        var snapshot = Catalog(1, _pdf);
        _cache.Synchronize(snapshot);
        var file = Path.Combine(snapshot.Folder, "catalog-1.json");
        var data = JsonNode.Parse(File.ReadAllText(file))!;
        if (duplicate) data["summaries"]!.AsArray().Add(data["summaries"]![0]!.DeepClone());
        else data["packageIds"] = new JsonArray();
        File.WriteAllText(file, data.ToJsonString());
        var ex = Assert.Throws<LibraryStorageException>(() => LibraryStore.Open(snapshot.Folder));
        Assert.Equal(LibraryError.InvalidData, ex.Error);
        Assert.Equal(_pdf, Assert.Single(_cache.Search().Entries));
    }
}
