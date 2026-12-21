using System.Text.Json;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Persistence;

/// <summary>Unsaved work of a session that did not end normally.</summary>
public sealed record PackageDraft(string File, string Name, string? OriginalPath, DateTime? OriginalWriteUtc, DateTime SavedUtc);

/// <summary>
/// Keeps a copy of the open package while it has unsaved changes, so it can be recovered after a crash.
/// Each running IntunePrepTool has its own draft and holds a lock file; Windows releases the lock when the
/// process ends for any reason, so a draft without a lock belongs to a session that is gone.
/// </summary>
public sealed class DraftStore(string folder) : IDisposable
{
    private sealed class Content
    {
        public string Name { get; set; } = string.Empty;
        public string? OriginalPath { get; set; }
        public DateTime? OriginalWriteUtc { get; set; }
        public DateTime SavedUtc { get; set; }
        public string Package { get; set; } = string.Empty;
    }

    private readonly string _file = Path.Combine(folder, $"{Guid.NewGuid():N}.json");
    private FileStream? _lock;
    private (string Path, DateTime? WriteUtc)? _original;

    /// <summary>Writes the draft of this session (replaces the previous one).</summary>
    public void Save(PackageProject project)
    {
        Directory.CreateDirectory(folder);
        _lock ??= new FileStream(LockFor(_file), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        // The time of the saved file at the first change, not at each draft: someone may save it in the meantime.
        if (project.FilePath is null) _original = null;
        else if (_original?.Path != project.FilePath) _original = (project.FilePath, WriteTime(project.FilePath));
        var temp = _file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Content
        {
            Name = project.FullName, OriginalPath = project.FilePath, OriginalWriteUtc = _original?.WriteUtc,
            SavedUtc = DateTime.UtcNow, Package = PackageProjectSerializer.Serialize(project)
        }, PackageProjectSerializer.Options));
        File.Move(temp, _file, overwrite: true);
    }

    /// <summary>Removes the draft of this session: the package was saved, closed or discarded.</summary>
    public void Clear()
    {
        _original = null;
        if (File.Exists(_file)) File.Delete(_file);
    }

    /// <summary>Drafts of sessions that ended without saving, newest first. Unreadable files are left alone.</summary>
    public IReadOnlyList<PackageDraft> Recoverable()
    {
        if (!Directory.Exists(folder)) return [];
        var drafts = new List<PackageDraft>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            if (string.Equals(file, _file, StringComparison.OrdinalIgnoreCase) || InUse(file)) continue;
            try
            {
                var content = Load(file);
                drafts.Add(new(file, content.Name, content.OriginalPath, content.OriginalWriteUtc, content.SavedUtc));
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return drafts.OrderByDescending(d => d.SavedUtc).ToList();
    }

    /// <summary>
    /// Opens a draft as a package with unsaved changes. When the original file is gone or was saved by someone else
    /// after the draft started, the package has no file path, so saving asks for a name instead of overwriting it.
    /// </summary>
    public static PackageProject Restore(PackageDraft draft)
    {
        var project = PackageProjectSerializer.Deserialize(Load(draft.File).Package);
        var unchanged = draft.OriginalPath is not null && draft.OriginalWriteUtc is not null && WriteTime(draft.OriginalPath) == draft.OriginalWriteUtc;
        project.FilePath = unchanged ? draft.OriginalPath : null;
        project.MarkDirty();
        return project;
    }

    public static void Delete(PackageDraft draft) => File.Delete(draft.File);

    private static Content Load(string file) =>
        JsonSerializer.Deserialize<Content>(File.ReadAllText(file), PackageProjectSerializer.Options)
        ?? throw new InvalidDataException("The draft is empty.");

    private static string LockFor(string file) => Path.ChangeExtension(file, ".lock");

    private static bool InUse(string file)
    {
        var path = LockFor(file);
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static DateTime? WriteTime(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;

    /// <summary>Releases the lock. The draft file stays unless <see cref="Clear"/> was called.</summary>
    public void Dispose()
    {
        _lock?.Dispose();
        _lock = null;
    }
}
