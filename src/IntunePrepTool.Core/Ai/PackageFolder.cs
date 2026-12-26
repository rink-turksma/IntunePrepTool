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
        if (parts.Length > 32 || parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ') ||
            p.Contains(':') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
            !extension.Equals(Path.GetExtension(parts[^1]), StringComparison.OrdinalIgnoreCase))
            return null;
        var file = new FileInfo(Path.Combine(root, Path.Combine(parts)));
        return Accessible(file.Directory!) && file.Exists &&
               (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0 ? file : null;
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
