using System.Security.Cryptography;
using System.Text.Json;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Building;

// Freshness check, not an integrity guarantee. Avoid rereading multi-GB installers on a network share.
public static class BuildFingerprint
{
    private sealed record Source(string Path, long Size, long Modified);

    private static Source Describe(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException($"Build input is missing: {path}. Check the sources and rebuild.", path);
        return new(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
    }

    private static string Digest(object data) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data, PackageProjectSerializer.Options)));

    public static string Inputs(PackageProject project, Win32AppDefinition app, CancellationToken token = default) =>
        BlockingIo.Run(() => Collect(project, app, token), token);

    private static string Collect(PackageProject project, Win32AppDefinition app, CancellationToken token)
    {
        var sources = SourceTree(project.SourceFolderFor(app.Target), token);
        var generator = new ScriptGenerator();
        foreach (var component in app.Components)
        {
            token.ThrowIfCancellationRequested();
            foreach (var file in generator.InputFiles(component))
                sources[Path.GetFullPath(file)] = Describe(file);
            if (component is PowerShellScriptComponent ps)
                foreach (var file in new[] { ps.InstallScriptPath, ps.UninstallScriptPath })
                    if (!string.IsNullOrWhiteSpace(file)) sources[Path.GetFullPath(file)] = Describe(file);
        }
        return Digest(new { project.Name, project.Version, project.CustomerName, app.Key, app.DisplayName, app.DetectNewerVersion, Scripts = 2, project.Publisher, app.Components, sources = sources.Values });
    }

    // The Sandbox reads the generated tree, which can change independently of the original inputs.
    // Keep this snapshot separate from the persisted build fingerprint for existing packages.
    public static string TestSource(string folder, CancellationToken token) =>
        BlockingIo.Run(() => Digest(SourceTree(folder, token).Values), token);

    private static SortedDictionary<string, Source> SourceTree(string? root, CancellationToken token)
    {
        var sources = new SortedDictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
        if (root != null) AddTree(new DirectoryInfo(root));
        return sources;

        void AddTree(DirectoryInfo directory)
        {
            token.ThrowIfCancellationRequested();
            if (!directory.Exists) throw new DirectoryNotFoundException($"Missing source folder: {directory.FullName}");
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked folders are not supported.");
            sources[directory.FullName] = new(directory.FullName, -1, 0);
            foreach (var child in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Linked source item: {child.FullName}");
                if (child is DirectoryInfo sub) AddTree(sub);
                else sources[child.FullName] = Describe(child.FullName);
            }
        }
    }

    public static string Complete(string inputs, string archive, string detection, CancellationToken token = default) =>
        BlockingIo.Run(() => Digest(new { inputs, archive = Describe(archive), detection = SHA256.HashData(File.ReadAllBytes(detection)) }), token);
}
