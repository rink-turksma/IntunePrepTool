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

    public static bool Accessible(DirectoryInfo directory)
    {
        if (directory.Parent is { } parent && !Accessible(parent)) return false;
        return directory.Exists && (directory.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0;
    }
}
