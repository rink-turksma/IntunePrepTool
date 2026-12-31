using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.Core.Library;

public enum LibraryMode { Local, NetworkShare }

public sealed record LibraryLocation(string Folder, Guid LibraryId, LibraryMode Mode);

public sealed record LibraryEntry(Guid PackageId, string Name, string? Version = null,
    string? Publisher = null, string? Organization = null);

/// <summary>One immutable version of a package. Its files are in <see cref="LibraryStore.VersionFolder"/>.</summary>
public sealed record LibraryVersion(Guid PackageId, Guid VersionId, string Version, DateTime AddedUtc)
{
    /// <summary>By number, then by the time it was added: 3.2-r1 is a later edition of 3.2.</summary>
    public static IOrderedEnumerable<LibraryVersion> NewestFirst(IEnumerable<LibraryVersion> versions) => versions
        .OrderByDescending(v => ToolVersion.TryParse(v.Version)?.Value ?? new Version(0, 0, 0, 0)).ThenByDescending(v => v.AddedUtc);
}

/// <summary>An entry of one organization that belongs to a shared package.</summary>
public sealed record LibraryVariant(Guid PackageId, Guid SharedPackageId);

/// <summary>A group of tenants that get packages together. The order in the catalog is the order for the user.</summary>
public sealed record LibraryZone(Guid ZoneId, string Name);

/// <summary>A tenant that the library knows. The ID counts, the name is only for display. No certificates or app registrations.</summary>
/// <param name="Organization">The one organization this tenant belongs to: decides which variants it can get.</param>
/// <param name="ZoneId">The first zone. A tenant can be in several, see <see cref="Zones"/>.</param>
public sealed record LibraryTenant(Guid TenantId, string Name, string? Organization = null, Guid? ZoneId = null)
{
    /// <summary>The zones after the first one. Null = none.</summary>
    public Guid[]? MoreZones { get; init; }

    /// <summary>Every zone of this tenant. Each zone has its own groups for Test and Production.</summary>
    public IReadOnlyList<Guid> Zones => ZoneId is { } first ? [first, .. MoreZones ?? []] : [];

    public LibraryTenant WithZones(IEnumerable<Guid> zones)
    {
        var all = zones.Distinct().ToArray();
        return this with { ZoneId = all.Length == 0 ? null : all[0], MoreZones = all.Length > 1 ? all[1..] : null };
    }

    public bool Equals(LibraryTenant? other) => other is not null && TenantId == other.TenantId && Name == other.Name && Organization == other.Organization && Zones.SequenceEqual(other.Zones);
    public override int GetHashCode() => HashCode.Combine(TenantId, Name, Organization, ZoneId);
}

public sealed record LibrarySnapshot(string Folder, Guid LibraryId, int SchemaVersion, long Revision,
    IReadOnlyList<Guid> PackageIds)
{
    // Schema 1 catalogs without summaries are still valid. No package file has to be opened.
    public IReadOnlyDictionary<Guid, LibraryEntry> Summaries { get; internal init; } = new Dictionary<Guid, LibraryEntry>();

    public IReadOnlyList<LibraryVersion> Versions { get; internal init; } = [];

    /// <summary>In the order of the user.</summary>
    public IReadOnlyList<LibraryZone> Zones { get; internal init; } = [];
    public IReadOnlyList<LibraryTenant> Tenants { get; internal init; } = [];

    /// <summary>Groups for Test and Production. Read them with <see cref="LibraryTargets"/>.</summary>
    public IReadOnlyList<LibraryTargetSet> Targets { get; internal init; } = [];

    /// <summary>Apps in Intune that belong to a package, as they were last read. See <see cref="LibraryStatus"/>.</summary>
    public IReadOnlyList<LibraryTenantApp> Apps { get; internal init; } = [];
    internal IDictionary<string, JsonElement>? Unknown { get; init; }

    /// <summary>Entry of an organization → the shared package it is a variant of.</summary>
    public IReadOnlyDictionary<Guid, Guid> Variants { get; internal init; } = new Dictionary<Guid, Guid>();
}

public enum LibraryError
{
    InvalidFolder, FolderNotEmpty, Unavailable, AccessDenied, MissingManifest, MissingCatalog,
    UnsupportedSchema, InvalidData, DifferentLibrary, ReadOnly, Busy, AlreadyPresent, NotWriter
}

public sealed class LibraryStorageException(LibraryError error, string message, Exception? inner = null)
    : IOException(message, inner)
{
    public LibraryError Error { get; } = error;
}

/// <summary>Creates a local library and publishes new revisions. Opening an existing library is strictly read-only.</summary>
public static class LibraryStore
{
    /// <summary>Of the small files, such as version.json and writer.json.</summary>
    public const int CurrentSchema = 1;

    /// <summary>
    /// Of library.json and the catalog. 2: a tenant can be in several zones, each with its own groups. An older program would drop
    /// those when it saves, so it has to refuse. Schema 1 is read, and becomes 2 with the next save.
    /// </summary>
    public const int CatalogSchema = 2;
    private const string ManifestName = "library.json";
    private sealed record Manifest(int SchemaVersion, Guid LibraryId, long Revision, string Catalog);
    private sealed record Catalog(int SchemaVersion, Guid LibraryId, long Revision, Guid[] PackageIds,
        LibraryEntry[]? Summaries = null, LibraryVersion[]? Versions = null, LibraryVariant[]? Variants = null,
        LibraryZone[]? Zones = null, LibraryTenant[]? Tenants = null, LibraryTargetSet[]? Targets = null, LibraryTenantApp[]? Apps = null)
    {
        /// <summary>Fields of a later version. Saved again, so that an older version does not remove them.</summary>
        [JsonExtensionData] public IDictionary<string, JsonElement>? Unknown { get; init; }
    }


    private const string LockName = ".write.lock";
    private const int KeptCatalogs = 10; // readers can still be busy with the previous one

    internal const string VersionsFolder = "versions";
    public static string VersionFolder(string root, Guid versionId) => Path.Combine(root, VersionsFolder, versionId.ToString("N"));

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        IgnoreReadOnlyProperties = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Everyone reads the whole catalog, also over a slow connection. Without the spaces it is much smaller.</summary>
    private static readonly JsonSerializerOptions Compact = new(Json) { WriteIndented = false };

    private static string CatalogName(long revision) =>
        "catalog-" + revision.ToString(CultureInfo.InvariantCulture) + ".json";

    /// <summary>Explicit creation only. The caller chooses an existing, empty local folder.</summary>
    public static LibrarySnapshot CreateLocal(string folder) => Create(folder, LibraryMode.Local);

    /// <summary>Explicit creation only. The caller chooses an existing, empty folder.</summary>
    public static LibrarySnapshot Create(string folder, LibraryMode mode) => Access(() =>
    {
        var root = Root(folder, mode);
        if (Directory.EnumerateFileSystemEntries(root).Any())
            throw new LibraryStorageException(LibraryError.FolderNotEmpty, "Choose an empty folder for a new library.");

        var manifest = new Manifest(CatalogSchema, Guid.NewGuid(), 0, CatalogName(0));
        // The manifest is the commit point. Neither move can replace a file from another creator.
        WriteNew(root, manifest.Catalog, new Catalog(CatalogSchema, manifest.LibraryId, 0, []));
        WriteNew(root, ManifestName, manifest);
        return new LibrarySnapshot(root, manifest.LibraryId, CatalogSchema, 0, []);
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
        var variants = new Dictionary<Guid, Guid>();
        foreach (var variant in catalog.Variants ?? [])
            if (variant == null || !ids.Contains(variant.PackageId) || !ids.Contains(variant.SharedPackageId) ||
                !variants.TryAdd(variant.PackageId, variant.SharedPackageId)) throw InvalidData();
        if (variants.Values.Any(variants.ContainsKey)) throw InvalidData();
        var zones = catalog.Zones ?? [];
        var tenants = catalog.Tenants ?? [];
        var known = tenants.Where(t => t != null).Select(t => t.TenantId).ToHashSet();
        if (zones.Any(z => z == null || z.ZoneId == Guid.Empty || string.IsNullOrWhiteSpace(z.Name)) || zones.DistinctBy(z => z.ZoneId).Count() != zones.Length ||
            tenants.Any(t => t == null || t.TenantId == Guid.Empty || string.IsNullOrWhiteSpace(t.Name) || t.ZoneId is null && t.MoreZones is { Length: > 0 } ||
                t.Zones.Distinct().Count() != t.Zones.Count || t.Zones.Any(id => zones.All(z => z.ZoneId != id))) ||
            tenants.DistinctBy(t => t.TenantId).Count() != tenants.Length) throw InvalidData();
        // Chosen before zones had groups of their own: they belong to the one zone that the tenant had.
        var first = tenants.ToDictionary(t => t.TenantId);
        var targets = (catalog.Targets ?? []).Select(t => t is { ZoneId: null } && first.GetValueOrDefault(t.TenantId)?.ZoneId is { } only ? t with { ZoneId = only } : t).ToArray();
        if (targets.Any(t => t?.Items == null || t.Items.Contains(null!) || !Enum.IsDefined(t.Audience) || !ids.Contains(t.PackageId) || !known.Contains(t.TenantId) ||
                t.ZoneId is { } place && !first[t.TenantId].Zones.Contains(place)) ||
            targets.DistinctBy(t => (t.PackageId, t.TenantId, t.ZoneId, t.Audience, t.AppKey)).Count() != targets.Length) throw InvalidData();
        var apps = catalog.Apps ?? [];
        if (apps.Any(a => a == null || string.IsNullOrWhiteSpace(a.AppKey) || string.IsNullOrWhiteSpace(a.AppId) || !ids.Contains(a.PackageId) || !known.Contains(a.TenantId)) ||
            apps.DistinctBy(a => (a.TenantId, a.AppId.ToUpperInvariant())).Count() != apps.Length) throw InvalidData();
        return new LibrarySnapshot(root, manifest.LibraryId, manifest.SchemaVersion, manifest.Revision, Array.AsReadOnly(catalog.PackageIds))
            { Summaries = entries.AsReadOnly(), Versions = Array.AsReadOnly(versions), Variants = variants.AsReadOnly(),
                Zones = Array.AsReadOnly(zones), Tenants = Array.AsReadOnly(tenants), Targets = Array.AsReadOnly(targets), Apps = Array.AsReadOnly(apps), Unknown = catalog.Unknown };
    });

    /// <summary>
    /// Publishes a prepared version folder as one new revision: a new entry, or a version of an existing one. The replacement of
    /// library.json is the commit point: before it, readers see nothing of the new version.
    /// </summary>
    /// <param name="staging">Complete folder on the same drive, inside the library. Moved, not copied.</param>
    internal static LibrarySnapshot Publish(string folder, Guid libraryId, string staging, LibraryEntry entry, LibraryVersion version, Guid? variantOf,
        LibraryMode mode = LibraryMode.Local, LibraryWriter? writer = null)
    {
        string? target = null;
        return Commit(folder, libraryId, mode, writer, current =>
        {
            Check(current, entry, variantOf);
            target = VersionFolder(current.Folder, version.VersionId);
            SourceCopy.PublishDirectory(staging, target, CancellationToken.None);
            return Next(current, entry, version, variantOf);
        }, () =>
        {
            if (target != null) SourceCopy.RemoveStaging(target);
        });
    }

    /// <summary>See <see cref="LibraryPackages.Remove"/>. The files go afterwards: without the catalog they are left over.</summary>
    /// <param name="publisherOf">Of a version that stays and becomes the newest.</param>
    internal static LibrarySnapshot Remove(LibraryLocation library, LibraryWriter? writer, Guid packageId, Guid? versionId, Func<LibrarySnapshot, LibraryVersion, string?> publisherOf) =>
        Commit(library.Folder, library.LibraryId, library.Mode, writer, current =>
        {
            if (!current.Summaries.TryGetValue(packageId, out var entry) || versionId is { } id && !current.Versions.Any(v => v.VersionId == id && v.PackageId == packageId))
                throw new LibraryStorageException(LibraryError.InvalidData, "This is no longer in the library. Refresh and try again.");
            var left = LibraryVersion.NewestFirst(current.Versions.Where(v => v.PackageId == packageId && versionId != null && v.VersionId != versionId)).ToArray();
            var catalog = From(current);
            if (left.Length == 0)
                return catalog with
                {
                    PackageIds = [.. current.PackageIds.Where(p => p != packageId)], Summaries = [.. current.Summaries.Values.Where(e => e.PackageId != packageId)],
                    Versions = [.. current.Versions.Where(v => v.PackageId != packageId)], Variants = [.. catalog.Variants!.Where(v => v.PackageId != packageId && v.SharedPackageId != packageId)],
                    Targets = [.. current.Targets.Where(t => t.PackageId != packageId)], Apps = [.. current.Apps.Where(a => a.PackageId != packageId)]
                };
            var publisher = entry.Publisher;
            if (left[0].Version != entry.Version)
                try { publisher = publisherOf(current, left[0]); }
                catch (LibraryStorageException) { } // only for show
            return catalog with
            {
                Versions = [.. current.Versions.Where(v => v.VersionId != versionId)],
                Summaries = [.. current.Summaries.Values.Select(e => e.PackageId == packageId ? e with { Version = left[0].Version, Publisher = publisher } : e)],
                Apps = [.. current.Apps, .. LibraryStatus.OnlyIn(current, packageId, versionId!.Value)]
            };
        });

    /// <summary>What a change can work on. Packages and versions only change by adding or removing a version.</summary>
    internal sealed record Draft(LibrarySnapshot Current, List<LibraryZone> Zones, List<LibraryTenant> Tenants, List<LibraryTargetSet> Targets,
        List<LibraryTenantApp> Apps);

    /// <summary>Changes settings of the library as one new revision. Without a difference there is no new revision.</summary>
    internal static LibrarySnapshot Change(LibraryLocation library, LibraryWriter? writer, Action<Draft> change) =>
        Commit(library.Folder, library.LibraryId, library.Mode, writer, current =>
        {
            var draft = new Draft(current, current.Zones.ToList(), current.Tenants.ToList(), current.Targets.ToList(), current.Apps.ToList());
            change(draft);
            static string Text<T>(IReadOnlyList<T> list) => JsonSerializer.Serialize(list, Json);
            return draft.Zones.SequenceEqual(current.Zones) && draft.Tenants.SequenceEqual(current.Tenants) && Text(draft.Targets) == Text(current.Targets) &&
                Text(draft.Apps) == Text(current.Apps) ? null :
                From(current) with { Zones = [.. draft.Zones], Tenants = [.. draft.Tenants], Targets = [.. draft.Targets], Apps = [.. draft.Apps] };
        });

    /// <summary>
    /// The only place that writes a revision, so nothing can get around the editing session or the lock.
    /// </summary>
    /// <param name="next">Under the lock, with the current revision. Null = nothing to change.</param>
    /// <param name="undo">Called when the new revision was certainly not published.</param>
    private static LibrarySnapshot Commit(string folder, Guid libraryId, LibraryMode mode, LibraryWriter? writer,
        Func<LibrarySnapshot, Catalog?> next, Action? undo = null) => Access(() =>
    {
        NeedsWriter(mode, writer);
        var root = Root(folder, mode);
        using var held = Lock(root);
        var current = Open(root, libraryId, mode);
        VerifyHeld(root, writer);
        var revision = current.Revision + 1;
        try
        {
            if (next(current) is not { } catalog) return current;
            // A catalog that an interrupted save left behind was never referenced.
            WriteNew(root, CatalogName(revision), catalog with { Revision = revision }, replace: true);
            StillHeld(held);
            WriteNew(root, ManifestName, new Manifest(CatalogSchema, libraryId, revision, CatalogName(revision)), replace: true);
        }
        catch
        {
            // Nothing refers to the new files yet, unless the last rename was completed after all.
            if (Referenced(root) is { } known && known < revision) undo?.Invoke();
            throw;
        }
        if (revision >= KeptCatalogs)
            try { File.Delete(Path.Combine(root, CatalogName(revision - KeptCatalogs))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Open(root, libraryId, mode);
    });

    private static void NeedsWriter(LibraryMode mode, LibraryWriter? writer)
    {
        if (writer == null && mode != LibraryMode.Local)
            throw new LibraryStorageException(LibraryError.ReadOnly, "Choose Edit library before you change a shared library.");
    }

    private static void VerifyHeld(string root, LibraryWriter? writer)
    {
        if (writer != null) writer.Verify(root);
        else if (LibraryWriter.Holder(root) is { } other) throw new LibraryStorageException(LibraryError.Busy, other.Describe());
    }

    /// <summary>Throws when this session may not change the library now, for work that is about to change something else.</summary>
    internal static void Verify(LibraryLocation library, LibraryWriter? writer) => Editing(library, writer, (_, _) => { });

    /// <summary>Writes a file next to the catalog, with the same rules as a revision. Replaces the file when it is there.</summary>
    internal static void Record<T>(LibraryLocation library, LibraryWriter? writer, string folder, string name, T value) => Editing(library, writer, (root, held) =>
    {
        var target = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        StillHeld(held);
        WriteNew(target, name, value, replace: true);
    });

    /// <summary>Under the lock, with a valid editing session.</summary>
    internal static void Editing(LibraryLocation library, LibraryWriter? writer, Action<string, FileStream> action) => Access(() =>
    {
        NeedsWriter(library.Mode, writer);
        var root = Root(library.Folder, library.Mode);
        using var held = Lock(root);
        Open(root, library.LibraryId, library.Mode);
        VerifyHeld(root, writer);
        action(root, held);
        return true;
    });

    /// <summary>Everything of the current revision, also what this version of IntunePrepTool does not know.</summary>
    private static Catalog From(LibrarySnapshot current) => new(CatalogSchema, current.LibraryId, current.Revision, [.. current.PackageIds],
        [.. current.Summaries.Values], [.. current.Versions], [.. current.Variants.Select(v => new LibraryVariant(v.Key, v.Value))],
        [.. current.Zones], [.. current.Tenants], [.. current.Targets], [.. current.Apps]) { Unknown = current.Unknown };

    private static Catalog Next(LibrarySnapshot current, LibraryEntry entry, LibraryVersion version, Guid? variantOf)
    {
        var summaries = current.Summaries.Values.ToDictionary(e => e.PackageId);
        var variants = current.Variants.ToDictionary();
        LibraryVersion[] versions = [.. current.Versions, version];
        if (!summaries.ContainsKey(entry.PackageId))
        {
            // The same name is the same product, whichever of the two was added first.
            if (entry.Organization == null)
                foreach (var own in summaries.Values.Where(e => e.Organization != null && Same(e.Name, entry.Name)))
                    variants.TryAdd(own.PackageId, entry.PackageId);
            else if ((variantOf ?? summaries.Values.FirstOrDefault(e => e.Organization == null && Same(e.Name, entry.Name))?.PackageId) is { } shared)
                variants.Add(entry.PackageId, shared);
        }
        // An older version can be added later. The entry shows the newest one.
        if (LibraryVersion.NewestFirst(versions.Where(v => v.PackageId == entry.PackageId)).First() == version || !summaries.ContainsKey(entry.PackageId))
            summaries[entry.PackageId] = entry;
        return From(current) with
        {
            PackageIds = [.. current.PackageIds.Union([entry.PackageId])], Summaries = [.. summaries.Values], Versions = versions,
            Variants = [.. variants.Select(v => new LibraryVariant(v.Key, v.Value))]
        };
    }

    internal static bool Same(string? a, string? b) => (a ?? "").Trim().Equals((b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>A published version is never replaced, and one package has one entry per organization.</summary>
    internal static void Check(LibrarySnapshot current, LibraryEntry entry, Guid? variantOf)
    {
        LibraryStorageException Refuse(string message) => new(LibraryError.AlreadyPresent, message);
        static string Scope(LibraryEntry e) => e.Organization is { Length: > 0 } name ? $"for {name}" : "as a shared package";
        var existing = current.Summaries.GetValueOrDefault(entry.PackageId);
        var known = current.Summaries.Values.FirstOrDefault(e => e.PackageId != entry.PackageId && Same(e.Name, entry.Name) && Same(e.Organization, entry.Organization));
        if (known != null)
            throw Refuse(current.Versions.Any(v => v.PackageId == known.PackageId && Same(v.Version, entry.Version))
                ? $"{known.Name} {entry.Version} is already in the library {Scope(known)}."
                : $"{known.Name} is already in the library {Scope(known)}. Add this package as a new version of it.");
        if (variantOf is { } shared && (existing != null || entry.Organization == null || current.Summaries.GetValueOrDefault(shared) is not { Organization: null }))
            throw new LibraryStorageException(LibraryError.InvalidData, "A variant belongs to one organization and to a shared package.");
        if (existing == null)
        {
            if (current.PackageIds.Contains(entry.PackageId)) throw InvalidData();
            return;
        }
        if (!Same(existing.Organization, entry.Organization))
            throw new LibraryStorageException(LibraryError.InvalidData, $"{existing.Name} is in the library {Scope(existing)}. A version cannot move to another organization.");
        if (current.Versions.Any(v => v.PackageId == entry.PackageId && Same(v.Version, entry.Version)))
            throw Refuse($"{existing.Name} {entry.Version} is already in the library {Scope(existing)}. A version in the library never changes. Give the package its own version, such as {entry.Version}-r1.");
    }

    private const string AddPrefix = ".add-", OldPrefix = ".old-", LockSuffix = ".lock";

    /// <summary>Empty folder for one version that is being added. The open lock file next to it shows that someone is still busy.</summary>
    internal static (string Folder, FileStream Busy) Prepare(string root)
    {
        var parent = Directory.CreateDirectory(Path.Combine(root, VersionsFolder)).FullName;
        var folder = Path.Combine(parent, AddPrefix + Guid.NewGuid().ToString("N"));
        var busy = new FileStream(folder + LockSuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        try { return (Directory.CreateDirectory(folder).FullName, busy); }
        catch { busy.Dispose(); throw; }
    }

    /// <summary>
    /// Removes what interrupted saves left behind: folders that the catalog does not know and that nobody is working on.
    /// Never needed for a correct library, so every problem only means that it is tried again after a next save.
    /// </summary>
    internal static int Clean(string folder, Guid libraryId, LibraryMode mode)
    {
        var removed = 0;
        try
        {
            var root = Root(folder, mode);
            var parent = Path.Combine(root, VersionsFolder);
            if (!Directory.Exists(parent)) return 0;
            using (Lock(root))
            {
                // Under the lock no save is between moving its folder and writing the catalog.
                var known = Open(root, libraryId, mode).Versions.Select(v => v.VersionId).ToHashSet();
                foreach (var path in Directory.GetDirectories(parent))
                    if (Guid.TryParseExact(Path.GetFileName(path), "N", out var id) && !known.Contains(id))
                        Directory.Move(path, Path.Combine(parent, OldPrefix + id.ToString("N")));
            }
            foreach (var path in Directory.GetDirectories(parent))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith(AddPrefix, StringComparison.Ordinal))
                {
                    if (!Abandoned(path)) continue;
                }
                else if (!name.StartsWith(OldPrefix, StringComparison.Ordinal)) continue;
                SourceCopy.RemoveStaging(path);
                if (!Directory.Exists(path)) removed++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return removed;
    }

    private static bool Abandoned(string path)
    {
        var file = path + LockSuffix;
        // The lock file is made first and disappears last. Without one there is no owner, but leave a fresh folder alone.
        if (!File.Exists(file)) return DateTime.UtcNow - Directory.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(1);
        try
        {
            using var free = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (IOException) { return false; }
    }

    private static long? Referenced(string root)
    {
        try { return Read<Manifest>(root, ManifestName, LibraryError.MissingManifest).Revision; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>After a lost connection the server has given the lock to someone else and this handle no longer works.</summary>
    internal static void StillHeld(FileStream held)
    {
        held.Position = 0;
        held.WriteByte(1);
        held.Flush(flushToDisk: true);
    }

    /// <summary>Held for the moment of one change, by every window, process and PC. The editing session is <see cref="LibraryWriter"/>.</summary>
    internal static FileStream Lock(string root)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(Path.Combine(root, LockName), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1);
            }
            catch (IOException ex) when (ex is not (DirectoryNotFoundException or PathTooLongException))
            {
                if (attempt == 20)
                    throw new LibraryStorageException(LibraryError.Busy, "The library is being saved by another window or PC. Try again.", ex);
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
            if (version > (typeof(T) == typeof(Manifest) || typeof(T) == typeof(Catalog) ? CatalogSchema : CurrentSchema))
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
                JsonSerializer.Serialize(stream, value, value is Catalog ? Compact : Json);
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
