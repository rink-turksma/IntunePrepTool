using System.Globalization;
using System.Text.Json;
using IntunePrepTool.Core.Building;

namespace IntunePrepTool.Core.Library;

public enum LibraryMode { Local, NetworkShare }

public sealed record LibraryLocation(string Folder, Guid LibraryId, LibraryMode Mode);

public sealed record LibraryEntry(Guid PackageId, string Name, string? Version = null,
    string? Publisher = null, string? Organization = null);

/// <summary>One immutable version of a package. Its files are in <see cref="LibraryStore.VersionFolder"/>.</summary>
public sealed record LibraryVersion(Guid PackageId, Guid VersionId, string Version, DateTime AddedUtc);

public sealed record LibrarySnapshot(string Folder, Guid LibraryId, int SchemaVersion, long Revision,
    IReadOnlyList<Guid> PackageIds)
{
    // Schema 1 catalogs without summaries are still valid. No package file has to be opened.
    public IReadOnlyDictionary<Guid, LibraryEntry> Summaries { get; internal init; } = new Dictionary<Guid, LibraryEntry>();

    public IReadOnlyList<LibraryVersion> Versions { get; internal init; } = [];
}

public enum LibraryError
{
    InvalidFolder, FolderNotEmpty, Unavailable, AccessDenied, MissingManifest, MissingCatalog,
    UnsupportedSchema, InvalidData, DifferentLibrary, ReadOnly, Busy, AlreadyPresent
}

public sealed class LibraryStorageException(LibraryError error, string message, Exception? inner = null)
    : IOException(message, inner)
{
    public LibraryError Error { get; } = error;
}

/// <summary>Creates a local library and publishes new revisions. Opening an existing library is strictly read-only.</summary>
public static class LibraryStore
{
    public const int CurrentSchema = 1;
    private const string ManifestName = "library.json";
    private sealed record Manifest(int SchemaVersion, Guid LibraryId, long Revision, string Catalog);
    private sealed record Catalog(int SchemaVersion, Guid LibraryId, long Revision, Guid[] PackageIds,
        LibraryEntry[]? Summaries = null, LibraryVersion[]? Versions = null);

    private const string LockName = ".write.lock";
    private const int KeptCatalogs = 10; // readers can still be busy with the previous one

    internal const string VersionsFolder = "versions";
    public static string VersionFolder(string root, Guid versionId) => Path.Combine(root, VersionsFolder, versionId.ToString("N"));

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    private static string CatalogName(long revision) =>
        "catalog-" + revision.ToString(CultureInfo.InvariantCulture) + ".json";

    /// <summary>Explicit creation only. The caller chooses an existing, empty local folder.</summary>
    public static LibrarySnapshot CreateLocal(string folder) => Access(() =>
    {
        var root = Root(folder, LibraryMode.Local);
        if (Directory.EnumerateFileSystemEntries(root).Any())
            throw new LibraryStorageException(LibraryError.FolderNotEmpty, "Choose an empty folder for a new library.");

        var manifest = new Manifest(CurrentSchema, Guid.NewGuid(), 0, CatalogName(0));
        // The manifest is the commit point. Neither move can replace a file from another creator.
        WriteNew(root, manifest.Catalog, new Catalog(CurrentSchema, manifest.LibraryId, 0, []));
        WriteNew(root, ManifestName, manifest);
        return new LibrarySnapshot(root, manifest.LibraryId, CurrentSchema, 0, []);
    });

    /// <summary>Pass the saved ID when reconnecting to a previously selected location.</summary>
    public static LibrarySnapshot Open(string folder, Guid? expectedId = null, LibraryMode? mode = null) => Access(() =>
    {
        var root = Root(folder, mode);
        var manifest = Read<Manifest>(root, ManifestName, LibraryError.MissingManifest);
        if (manifest.LibraryId == Guid.Empty || manifest.Revision < 0 ||
            manifest.Catalog != CatalogName(manifest.Revision))
            throw InvalidData();
        if (expectedId.HasValue && expectedId != manifest.LibraryId)
            throw new LibraryStorageException(LibraryError.DifferentLibrary,
                "This folder now contains a different library. Select it explicitly to switch.");

        var catalog = Read<Catalog>(root, manifest.Catalog, LibraryError.MissingCatalog);
        if (catalog.LibraryId != manifest.LibraryId || catalog.Revision != manifest.Revision ||
            catalog.PackageIds is null) throw InvalidData();
        var ids = catalog.PackageIds.ToHashSet();
        if (ids.Contains(Guid.Empty) || ids.Count != catalog.PackageIds.Length) throw InvalidData();
        var entries = new Dictionary<Guid, LibraryEntry>();
        foreach (var entry in catalog.Summaries ?? [])
            if (entry == null || string.IsNullOrWhiteSpace(entry.Name) || !ids.Contains(entry.PackageId) ||
                !entries.TryAdd(entry.PackageId, entry)) throw InvalidData();
        var versions = catalog.Versions ?? [];
        if (versions.Any(v => v == null || v.VersionId == Guid.Empty || string.IsNullOrWhiteSpace(v.Version) || !ids.Contains(v.PackageId)) ||
            versions.DistinctBy(v => v.VersionId).Count() != versions.Length) throw InvalidData();
        return new LibrarySnapshot(root, manifest.LibraryId, manifest.SchemaVersion, manifest.Revision,
            Array.AsReadOnly(catalog.PackageIds)) { Summaries = entries.AsReadOnly(), Versions = Array.AsReadOnly(versions) };
    });

    /// <summary>
    /// Publishes a prepared version folder of a new package as one new revision. The replacement of library.json is the
    /// commit point: before it, readers see nothing of the new version.
    /// </summary>
    /// <param name="staging">Complete folder on the same drive, inside the library. Moved, not copied.</param>
    internal static LibrarySnapshot Publish(string folder, Guid libraryId, string staging, LibraryEntry entry, LibraryVersion version) => Access(() =>
    {
        var root = Root(folder, LibraryMode.Local);
        using var writer = Lock(root);
        var current = Open(root, libraryId, LibraryMode.Local);
        CheckNew(current, entry);
        var target = VersionFolder(root, version.VersionId);
        SourceCopy.PublishDirectory(staging, target, CancellationToken.None);
        var revision = current.Revision + 1;
        try
        {
            // A catalog that an interrupted save left behind was never referenced.
            WriteNew(root, CatalogName(revision), new Catalog(CurrentSchema, libraryId, revision, [.. current.PackageIds, entry.PackageId],
                [.. current.Summaries.Values, entry], [.. current.Versions, version]), replace: true);
            WriteNew(root, ManifestName, new Manifest(CurrentSchema, libraryId, revision, CatalogName(revision)), replace: true);
        }
        catch
        {
            // Nothing refers to the folder yet, unless the last rename was completed after all.
            if (Referenced(root) is { } known && known < revision) SourceCopy.RemoveStaging(target);
            throw;
        }
        if (revision >= KeptCatalogs)
            try { File.Delete(Path.Combine(root, CatalogName(revision - KeptCatalogs))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Open(root, libraryId, LibraryMode.Local);
    });

    /// <summary>The same package for the same organization has one entry. Adding versions to an entry comes later.</summary>
    internal static void CheckNew(LibrarySnapshot current, LibraryEntry entry)
    {
        static string Key(string? text) => (text ?? "").Trim();
        var known = current.Summaries.Values.FirstOrDefault(e =>
            Key(e.Name).Equals(Key(entry.Name), StringComparison.OrdinalIgnoreCase) &&
            Key(e.Organization).Equals(Key(entry.Organization), StringComparison.OrdinalIgnoreCase));
        if (known == null) return;
        var scope = known.Organization is { Length: > 0 } name ? $"for {name}" : "as a shared package";
        throw new LibraryStorageException(LibraryError.AlreadyPresent,
            Key(known.Version).Equals(Key(entry.Version), StringComparison.OrdinalIgnoreCase)
                ? $"{known.Name} {known.Version} is already in the library {scope}."
                : $"{known.Name} {known.Version} is already in the library {scope}. Adding another version to it is not available yet.");
    }

    private static long? Referenced(string root)
    {
        try { return Read<Manifest>(root, ManifestName, LibraryError.MissingManifest).Revision; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static FileStream Lock(string root)
    {
        // Between the windows and processes on this PC. The writer of a share is a separate step.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(Path.Combine(root, LockName), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1);
            }
            catch (IOException ex) when (ex is not (DirectoryNotFoundException or PathTooLongException))
            {
                if (attempt == 20)
                    throw new LibraryStorageException(LibraryError.Busy, "Another IntunePrepTool window is saving to this library. Try again.", ex);
                Thread.Sleep(100);
            }
        }
    }

    internal static string Root(string folder, LibraryMode? mode)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
            throw InvalidFolder();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var drive = Path.GetPathRoot(root)!;
        if (root == drive || mode is { } selected && !Enum.IsDefined(selected)) throw InvalidFolder();
        if (OperatingSystem.IsWindows())
        {
            if (root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw InvalidFolder();
            var unc = root.StartsWith(@"\\", StringComparison.Ordinal);
            var type = unc ? DriveType.Network : new DriveInfo(drive).DriveType;
            if (mode == LibraryMode.Local && type == DriveType.Network)
                throw new LibraryStorageException(LibraryError.InvalidFolder, "Select Network share to open a shared library.");
            if (mode == LibraryMode.NetworkShare && type is DriveType.Fixed or DriveType.Removable)
                throw new LibraryStorageException(LibraryError.InvalidFolder, "Select Local to open a folder on this PC.");
            if (mode != null && type is not (DriveType.Network or DriveType.Fixed or DriveType.Removable))
                throw new LibraryStorageException(LibraryError.Unavailable, "The selected drive is unavailable.");
        }
        else if (mode == LibraryMode.NetworkShare) throw InvalidFolder();

        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
        {
            var attributes = File.GetAttributes(dir.FullName);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw InvalidFolder();
        }
        return root;
    }

    internal static T Read<T>(string root, string name, LibraryError missing) where T : class
    {
        try
        {
            var path = Path.Combine(root, name);
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw InvalidData();
            // A writer may replace library.json while it is read.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("schemaVersion", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version < 1)
                throw InvalidData();
            // A future schema may have completely different fields.
            if (version != CurrentSchema)
                throw new LibraryStorageException(LibraryError.UnsupportedSchema,
                    $"Library format {version} is not supported. Open it with a compatible version of IntunePrepTool.");
            return data.Deserialize<T>(Json) ?? throw InvalidData();
        }
        catch (FileNotFoundException ex)
        {
            throw new LibraryStorageException(missing, missing == LibraryError.MissingManifest
                ? "No library.json was found in this folder."
                : "The catalog referenced by library.json is missing.", ex);
        }
        catch (JsonException ex) { throw InvalidData(ex); }
    }

    internal static void WriteNew<T>(string root, string name, T value, bool replace = false)
    {
        var temp = Path.Combine(root, $".{Guid.NewGuid():N}.tmp");
        var target = Path.Combine(root, name);
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }
            SourceCopy.MoveWithRetry(() => File.Move(temp, target, overwrite: replace), CancellationToken.None);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static T Access<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (LibraryStorageException) { throw; }
        catch (UnauthorizedAccessException ex)
        {
            throw new LibraryStorageException(LibraryError.AccessDenied, "Access to the library was denied.", ex);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw InvalidFolder(ex);
        }
        catch (IOException ex)
        {
            throw new LibraryStorageException(LibraryError.Unavailable,
                "The library location is unavailable. Check the folder or connection and retry.", ex);
        }
    }

    private static LibraryStorageException InvalidFolder(Exception? cause = null) =>
        new(LibraryError.InvalidFolder, "Choose an absolute folder without links. Creation requires a local folder.", cause);

    internal static LibraryStorageException InvalidData(Exception? cause = null) =>
        new(LibraryError.InvalidData, "The library manifest or catalog is invalid or inconsistent.", cause);
}
