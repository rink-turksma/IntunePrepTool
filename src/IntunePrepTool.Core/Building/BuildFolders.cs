using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Building;

public static class BuildFolders
{
    // Tests have a separate suffix. Only complete script sets count as generated sources.
    public static IReadOnlyList<string> Latest(PackageProject project, bool output)
    {
        if (project.FilePath is null) return [];
        if (output)
        {
            var files = project.Apps.Where(a => File.Exists(a.LastIntuneWin))
                .OrderByDescending(a => a.LastBuildUtc).Select(a => a.LastIntuneWin!).ToList();
            if (files.Count == 0) return [];
            string Root(string file) => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));
            var root = Root(files[0]);
            return files.Where(f => string.Equals(Root(f), root, StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetDirectoryName(Path.GetFullPath(f))!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        var builds = Path.ChangeExtension(project.FilePath, ".build");
        if (!Directory.Exists(builds)) return [];
        foreach (var run in Directory.EnumerateDirectories(builds).OrderDescending(StringComparer.Ordinal))
        {
            if (!DateTime.TryParseExact(Path.GetFileName(run), "yyyyMMdd-HHmmss-fff",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)) continue;
            var sources = project.Targets.Select(t => Path.Combine(run, project.SourceFolderName(t), "source"))
                .Where(s => File.Exists(Path.Combine(s, "install.ps1")) && File.Exists(Path.Combine(s, "uninstall.ps1"))
                    && File.Exists(Path.Combine(s, "detection.ps1"))).ToList();
            if (sources.Count > 0) return sources;
        }
        return [];
    }
}
