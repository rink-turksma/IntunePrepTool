using System.Diagnostics;

namespace IntunePrepTool.Core.Ai;

/// <summary>
/// The program that AI clients start. A portable IntunePrepTool.exe gets another name or place with every version, so clients
/// use a copy in a fixed place, which a newer version replaces. An installed IntunePrepTool already has a fixed place.
/// </summary>
public sealed class AiServerCopy
{
    private readonly string _current;
    private readonly Func<string, Version?> _version;

    /// <summary>The path for the settings of a client.</summary>
    public string Target { get; }

    public bool IsCopy => !string.Equals(Target, _current, StringComparison.OrdinalIgnoreCase);

    public AiServerCopy(string home, string current, IEnumerable<string>? installFolders = null, Func<string, Version?>? version = null)
    {
        _current = current;
        _version = version ?? (path => Version.TryParse(FileVersionInfo.GetVersionInfo(path).FileVersion, out var v) ? v : null);
        var folders = installFolders ?? [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Path.Combine(home, "AppData", "Local", "Programs")];
        var installed = folders.Any(f => f.Length > 0 && Path.IsPathFullyQualified(current) && PackageFolder.Contains(f, current));
        // A build folder of a developer: the exe does not work without the files next to it.
        var loose = File.Exists(Path.ChangeExtension(current, ".dll"));
        Target = installed || loose ? current : Path.Combine(home, "AppData", "Local", "IntunePrepTool", "Server", "IntunePrepTool.exe");
    }

    /// <summary>
    /// Makes or replaces the copy, unless it is newer than this program. A client can be running the old one: Windows lets it be
    /// renamed, and the client starts the new one next time.
    /// </summary>
    public bool Refresh()
    {
        if (!IsCopy || !File.Exists(_current)) return false;
        var (from, to) = (new FileInfo(_current), new FileInfo(Target));
        if (to.Exists)
        {
            if (from.Length == to.Length && from.LastWriteTimeUtc == to.LastWriteTimeUtc) return false;
            if (_version(Target) is { } existing && _version(_current) is { } own && existing > own) return false;
        }
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(Target)!).FullName;
        foreach (var leftover in Directory.EnumerateFiles(folder, "IntunePrepTool.*.old").Concat(Directory.EnumerateFiles(folder, "IntunePrepTool.*.tmp")))
            TryDelete(leftover);
        var id = Guid.NewGuid().ToString("N");
        var temp = Path.Combine(folder, $"IntunePrepTool.{id}.tmp");
        try
        {
            File.Copy(_current, temp); // keeps the time, so the next comparison is quick
            if (!to.Exists)
            {
                File.Move(temp, Target);
                return true;
            }
            var old = Path.Combine(folder, $"IntunePrepTool.{id}.old");
            File.Move(Target, old);
            try { File.Move(temp, Target); }
            catch
            {
                File.Move(old, Target);
                throw;
            }
            TryDelete(old);
            return true;
        }
        finally { TryDelete(temp); }
    }

    /// <summary>At the start of the program: only when clients use the copy already.</summary>
    public bool RefreshWhenUsed() => IsCopy && File.Exists(Target) && Refresh();

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // still running in a client
    }
}
