using System.Security.Cryptography;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Persistence;

// Exclude inaccessible items on both sides. A failed read must never become a removal.
public sealed class CaptureStats
{
    private readonly HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);
    private int _scanned;
    public int Scanned => Volatile.Read(ref _scanned);
    internal int CountItem() => Interlocked.Increment(ref _scanned);
    public int Skipped { get { lock (_excluded) return _excluded.Count; } }
    internal void Skip(string path) { lock (_excluded) _excluded.Add(path); }
    internal static bool Unavailable(Exception ex) =>
        ex is UnauthorizedAccessException or IOException or System.Security.SecurityException;

    public bool Includes(string path, string? valueName = null)
    {
        if (_excluded.Count == 0) return true;
        if (valueName != null && _excluded.Contains(path + '\0' + valueName)) return false;
        while (!_excluded.Contains(path))
        {
            var end = path.LastIndexOfAny(['\\', '/']);
            if (end < 0) return true;
            path = path[..end];
        }
        return false;
    }
}

public sealed record CapturedFile(string Path, bool Folder, long Size, DateTime ModifiedUtc, string? Digest)
{
    public string Summary => Folder ? "Folder" : $"{Size:N0} B · {ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
}

public sealed record FileChange(CapturedFile? Before, CapturedFile? After)
{
    public CapturedFile Item => (After ?? Before)!;
    public string Kind => Before == null ? "Added" : After == null ? "Removed" : "Changed";
}

public static class FileCapture
{
    private static CapturedFile Inspect(FileSystemInfo item, CancellationToken token)
    {
        if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
            throw new IOException("Linked or offline file.");
        if (item is not FileInfo file) return new(item.FullName, true, 0, default, null);
        string? digest = null;
        if (file.Length <= 8 * 1024 * 1024)
        {
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[16384];
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer[..read]);
            }
            digest = Convert.ToHexString(hash.GetHashAndReset());
        }
        return new(file.FullName, false, file.Length, file.LastWriteTimeUtc, digest);
    }

    public static List<CapturedFile> Read(string path, CaptureStats stats, CancellationToken token, IProgress<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Choose a local folder to capture.");
        var root = new DirectoryInfo(path);
        if (root.Parent == null || !root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Choose an existing folder below a drive root, without a link.");
        var result = new List<CapturedFile>();
        Visit(root);
        return result;

        void Visit(DirectoryInfo directory)
        {
            token.ThrowIfCancellationRequested();
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (stats.CountItem() % 250 == 0)
                    progress?.Report($"{stats.Scanned:N0} files and folders · {stats.Skipped:N0} skipped");
                if (stats.Scanned > 500_000) throw new InvalidDataException("More than 500,000 items. Select a smaller folder.");
                try
                {
                    result.Add(Inspect(item, token));
                    if (item is DirectoryInfo sub) Visit(sub);
                }
                catch (Exception ex) when (CaptureStats.Unavailable(ex)) { stats.Skip(item.FullName); }
            }
        }
    }

    public static List<FileChange> Compare(IEnumerable<CapturedFile> before, IEnumerable<CapturedFile> after,
        CaptureStats first, CaptureStats last)
    {
        var old = before.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var changes = new List<FileChange>();
        foreach (var file in after)
        {
            old.Remove(file.Path, out var previous);
            if (!first.Includes(file.Path) || !last.Includes(file.Path)) continue;
            if (previous != null && previous.Folder != file.Folder)
            {
                changes.Add(new(previous, null));
                previous = null;
            }
            if (previous == null || previous.Size != file.Size || previous.ModifiedUtc != file.ModifiedUtc || previous.Digest != file.Digest)
                changes.Add(new(previous, file));
        }
        foreach (var previous in old.Values)
            if (first.Includes(previous.Path) && last.Includes(previous.Path)) changes.Add(new(previous, null));
        return changes.OrderBy(c => c.After == null ? 0 : 1)
            .ThenBy(c => (c.After == null ? -1 : 1) * c.Item.Path.Length).ToList();
    }

    public static List<FileFolderEntry> Prepare(IReadOnlyList<FileChange> selected, InstallContext context,
        bool uninstall, string? source, CancellationToken token)
    {
        var entries = new List<FileFolderEntry>();
        var copies = new List<(CapturedFile File, FileFolderEntry Entry)>();
        foreach (var change in selected)
        {
            token.ThrowIfCancellationRequested();
            var item = change.Item;
            var destination = FileFolderEntry.SuggestedDestination(item.Path, context);
            if (!FileFolderEntry.IsDestination(destination)) throw new InvalidDataException($"Unsupported destination: {destination}");
            var entry = new FileFolderEntry
            {
                OnUninstall = uninstall, DestinationPath = destination,
                Action = change.After == null ? FileFolderAction.Remove :
                    item.Folder ? FileFolderAction.CreateFolder : FileFolderAction.Copy,
                Overwrite = change.Before != null && change.After != null
            };
            if (entry.Action == FileFolderAction.Copy) copies.Add((item, entry));
            entries.Add(entry);
        }
        if (copies.Count == 0) return entries;
        if (source == null) throw new InvalidOperationException("Save the package before importing captured files.");
        // Stage only selected files. A separate folder avoids collisions with installers and prior captures.
        var temp = Directory.CreateTempSubdirectory("capture-");
        try
        {
            foreach (var (file, entry) in copies)
            {
                token.ThrowIfCancellationRequested();
                var name = Path.Combine(entry.Id.ToString("N"), Path.GetFileName(file.Path));
                var staged = Path.Combine(temp.FullName, name);
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                if (File.GetAttributes(file.Path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("File became a link.");
                new SourceCopy(token, null).Copy(file.Path, staged);
                var check = Inspect(new FileInfo(staged), token);
                if (check.Size != file.Size || check.Digest != file.Digest || File.GetLastWriteTimeUtc(file.Path) != file.ModifiedUtc)
                    throw new IOException($"File changed again. Compare before importing: {file.Path}");
                entry.SourcePath = Path.Combine(temp.Name, name);
            }
            PackageSources.ImportFiles(source, [temp.FullName], token, null);
        }
        finally { SourceCopy.RemoveStaging(temp.FullName); }
        return entries;
    }
}
