namespace IntunePrepTool.Core.Ai;

public static class PackageFolder
{
    public static string? Resolve(string directory)
    {
        try
        {
            if (!Path.IsPathFullyQualified(directory) ||
                (OperatingSystem.IsWindows() && (!char.IsAsciiLetter(directory[0]) || directory[1] != ':')))
                return null;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var drive = Path.GetPathRoot(root)!;
            if (root == drive || (OperatingSystem.IsWindows() && new DriveInfo(drive).DriveType != DriveType.Fixed))
                return null;
            return Accessible(new DirectoryInfo(root)) ? root : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// An existing file for a relative path below <paramref name="root"/>. Null for everything else: absolute paths,
    /// parent folders, links and other file types. The path comes from an AI client.
    /// </summary>
    public static FileInfo? Find(string root, string relative, string extension)
    {
        var parts = relative.Split('/', '\\');
        if (!Below(parts) || !extension.Equals(Path.GetExtension(parts[^1]), StringComparison.OrdinalIgnoreCase))
            return null;
        var file = new FileInfo(Path.Combine(root, Path.Combine(parts)));
        return Accessible(file.Directory!) && file.Exists &&
               (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0 ? file : null;
    }

    private static bool Below(string[] parts) => parts.Length <= 32 && !parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
        p.Contains(':') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0);

    /// <summary>An existing folder below <paramref name="root"/>, with the same rules as <see cref="Find"/>. "." is the folder itself.</summary>
    public static DirectoryInfo? FindFolder(string root, string relative)
    {
        var parts = relative.Trim().TrimEnd('/', '\\').Split('/', '\\');
        var folder = parts is ["."] ? new DirectoryInfo(root) : Below(parts) ? new DirectoryInfo(Path.Combine(root, Path.Combine(parts))) : null;
        return folder is not null && Accessible(folder) ? folder : null;
    }

    /// <summary>
    /// Files that can be installers. Without links, hidden files, packages and what belongs to a package. Null when there are more
    /// than <paramref name="max"/>.
    /// </summary>
    public static IReadOnlyList<FileInfo>? Files(DirectoryInfo folder, bool subfolders, int max, CancellationToken token)
    {
        var found = new List<FileInfo>();
        return Add(folder, 0) ? found : null;

        bool Add(DirectoryInfo current, int depth)
        {
            token.ThrowIfCancellationRequested();
            const FileAttributes skip = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Hidden | FileAttributes.System;
            foreach (var file in current.EnumerateFiles().Where(f => (f.Attributes & skip) == 0).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (found.Count == max) return false;
                found.Add(file);
            }
            return !subfolders || depth == 8 || current.EnumerateDirectories().Where(d => (d.Attributes & skip) == 0).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Where(d => !d.Name.EndsWith(".sources", StringComparison.OrdinalIgnoreCase) && !d.Name.EndsWith(".build", StringComparison.OrdinalIgnoreCase) && !d.EnumerateFiles("*.iptpkg").Any())
                .All(d => Add(d, depth + 1));
        }
    }

    /// <summary>Relative paths of the packages in the folder, the last changed one first. Names only, no package is opened.</summary>
    public static IReadOnlyList<string> Packages(string root, int max)
    {
        try
        {
            return [.. new DirectoryInfo(root).EnumerateFiles("*.iptpkg", new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = 8, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Hidden | FileAttributes.System
                })
                .Take(2000).OrderByDescending(f => f.LastWriteTimeUtc).Take(max).Select(f => Path.GetRelativePath(root, f.FullName))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The path is inside the folder, by name. Check links separately with <see cref="Accessible"/>.</summary>
    public static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
        return relative != ".." && !Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static bool Accessible(DirectoryInfo directory)
    {
        if (directory.Parent is { } parent && !Accessible(parent)) return false;
        return directory.Exists && (directory.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0;
    }
}
