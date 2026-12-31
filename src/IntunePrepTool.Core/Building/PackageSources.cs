using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Building;

/// <summary>Editable sources are separate for each app and live outside the build snapshots.</summary>
public static class PackageSources
{
    public static string Prepare(PackageProject project, PowerShellScriptComponent script)
        => Prepare(project, script.Target);

    public static string Prepare(PackageProject project, AppTarget target)
    {
        var folder = FolderFor(project, target);
        Directory.CreateDirectory(folder);
        project.SetSourceFolder(target, folder);
        project.MarkDirty();
        return folder;
    }

    public static string Import(PackageProject project, AppTarget target, string path)
    {
        if (project.FilePath == null) throw new InvalidOperationException("Save the package first.");
        var root = project.SourceFolderFor(target) ?? DefaultFolder(project, target);
        var result = ImportFiles(root, [path], default, null);
        project.SetSourceFolder(target, root);
        project.MarkDirty();
        return result[0];
    }

    // Only the caller updates the project, after the entire selection is ready.
    public static string[] ImportFiles(string source, IReadOnlyList<string> paths, CancellationToken token, IProgress<string>? progress, bool flatFiles = false)
    {
        var copy = new SourceCopy(token, progress);
        copy.Check();
        SourceCopy.RemoveLeftovers(source, token);
        if (flatFiles && paths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Count)
            throw new InvalidOperationException("Installer and dependency filenames must be unique.");
        var result = new string[paths.Count];
        var pending = new List<(string Path, string Name, bool Folder)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        copy.Run(() => { for (int i = 0; i < paths.Count; i++) Inspect(i); });
        void Inspect(int i)
        {
            copy.Check();
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths[i]));
            var relative = Path.GetRelativePath(source, path);
            if (relative == ".") throw new IOException("Choose a file or subfolder inside the source.");
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Choose a file or folder without a link.");
            if (flatFiles && attributes.HasFlag(FileAttributes.Directory)) throw new IOException($"Expected a file: {path}");
            if (FileFolderEntry.IsRelativeSource(relative) && (!flatFiles || relative == Path.GetFileName(path)))
            {
                if (!attributes.HasFlag(FileAttributes.Directory)) SourceCopy.Unblock(path); // put there by the user
                result[i] = relative;
                return;
            }
            var name = Path.GetFileName(path);
            if (name.Length == 0) throw new IOException("Choose a folder below the drive root.");
            result[i] = name;
            var folder = attributes.HasFlag(FileAttributes.Directory);
            if (folder && FileFolderEntry.IsRelativeSource(Path.GetRelativePath(path, source)))
                throw new IOException("The folder contains the package source.");
            var destination = Path.Combine(source, name);
            if (!folder && File.Exists(destination) && Identical(path, destination, token))
            {
                SourceCopy.Unblock(destination);
                return;
            }
            if (!names.Add(name) || File.Exists(destination) || Directory.Exists(destination))
                throw new IOException($"Already present. Select the existing source copy or rename the item: {destination}");
            pending.Add((path, name, folder));
        }

        copy.Check();
        copy.Run(() => Directory.CreateDirectory(source));
        if (pending.Count == 0) return result;
        var staging = Directory.CreateDirectory(Path.Combine(source, $".import-{Guid.NewGuid():N}")).FullName;
        try
        {
            copy.Run(() =>
            {
                foreach (var item in pending)
                {
                    var temp = Path.Combine(staging, item.Name);
                    if (item.Folder)
                    {
                        Directory.CreateDirectory(temp);
                        CopyExtras(item.Path, temp, new(StringComparer.OrdinalIgnoreCase), reserveScripts: false, copy: copy);
                    }
                    else copy.Copy(item.Path, temp);
                }
            });
            copy.Finish();
            // The final renames are short and non-cancellable. Never replace existing items.
            var moved = 0;
            try
            {
                foreach (var item in pending)
                {
                    Move(item, staging, source);
                    moved++;
                }
            }
            catch
            {
                while (moved > 0) Move(pending[--moved], source, staging);
                throw;
            }
        }
        finally { SourceCopy.RemoveStaging(staging, progress); }
        return result;

        static void Move((string Path, string Name, bool Folder) item, string from, string to)
        {
            var original = Path.Combine(from, item.Name);
            var target = Path.Combine(to, item.Name);
            if (item.Folder) SourceCopy.PublishDirectory(original, target, CancellationToken.None);
            else SourceCopy.MoveWithRetry(() => File.Move(original, target), CancellationToken.None);
        }
    }

    private static string FolderFor(PackageProject project, AppTarget target)
    {
        if (project.FilePath == null) throw new InvalidOperationException("Save the package first.");
        return project.SourceFolderFor(target) ?? DefaultFolder(project, target);
    }

    private static string[] InstallerFiles(PackageComponent component) => component switch
    {
        MsiComponent msi when !string.IsNullOrWhiteSpace(msi.MsiPath) =>
            new[] { msi.MsiPath, msi.MstPath, msi.MspPath }.Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToArray(),
        MsixComponent msix when !string.IsNullOrWhiteSpace(msix.PackagePath) => [msix.PackagePath, ..msix.DependencyPaths],
        ExeComponent exe when !string.IsNullOrWhiteSpace(exe.ExePath) => [exe.ExePath],
        MsiComponent or MsixComponent or ExeComponent => throw new InvalidOperationException("Choose the installer first."),
        _ => []
    };

    private static string Apply(PackageProject project, PackageComponent component, string folder)
    {
        string Local(string path) => Path.Combine(folder, Path.GetFileName(path));
        project.SetSourceFolder(component.Target, folder);
        switch (component)
        {
            case MsiComponent msi:
                msi.MsiPath = Local(msi.MsiPath!);
                if (!string.IsNullOrWhiteSpace(msi.MstPath)) msi.MstPath = Local(msi.MstPath);
                if (!string.IsNullOrWhiteSpace(msi.MspPath)) msi.MspPath = Local(msi.MspPath);
                break;
            case MsixComponent msix:
                msix.PackagePath = Local(msix.PackagePath!);
                msix.DependencyPaths = msix.DependencyPaths.Select(Local).ToList();
                break;
            case ExeComponent exe:
                exe.ExePath = Local(exe.ExePath!);
                break;
        }
        project.MarkDirty();
        return folder;
    }

    public static string Prepare(PackageProject project, PackageComponent component)
    {
        var folder = FolderFor(project, component.Target);
        ImportFiles(folder, InstallerFiles(component), default, null, flatFiles: true);
        return Apply(project, component, folder);
    }

    internal static void PrepareUpdate(PackageProject project, PackageComponent component,
        string? copiedFrom, string staging, string destination, CancellationToken token, IProgress<string>? progress)
    {
        var files = InstallerFiles(component);
        // Only direct children of the copied source are already in the right place.
        // External installers still go through normal name and content conflict checks.
        if (copiedFrom != null)
        {
            for (int i = 0; i < files.Length; i++)
            {
                var name = Path.GetFileName(files[i]);
                if (SameFile(files[i], Path.Combine(copiedFrom, name)))
                    files[i] = Path.Combine(staging, name);
            }
        }
        ImportFiles(staging, files, token, progress, flatFiles: true);
        Apply(project, component, destination);
    }

    public static async Task<string> PrepareAsync(PackageProject project, PackageComponent component,
        CancellationToken token, IProgress<string>? progress)
    {
        var folder = FolderFor(project, component.Target);
        var files = InstallerFiles(component);
        await Task.Run(() => ImportFiles(folder, files, token, progress, flatFiles: true), token);
        return Apply(project, component, folder);
    }

    /// <summary>Default editable source folder of an app: &lt;project&gt;.sources\&lt;System|User[ x64|x86]&gt;\source.</summary>
    public static string DefaultFolder(PackageProject project, AppTarget target)
    {
        var parent = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(project.FilePath!))!, Path.GetFileNameWithoutExtension(project.FilePath) + ".sources");
        // An app that was changed to another variant keeps its folder. A new app of the old variant gets its own.
        for (var number = 1; ; number++)
        {
            var folder = Path.Combine(parent, project.SourceFolderName(target) + (number == 1 ? "" : $" ({number})"), "source");
            if (!project.Apps.Any(a => a.Target != target && a.SourceFolder is { } used && SameFile(used, folder))) return folder;
        }
    }

    private static bool SameFile(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static bool Identical(string a, string b, CancellationToken token = default)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var first = File.OpenRead(a);
        using var second = File.OpenRead(b);
        var left = new byte[65536];
        var right = new byte[left.Length];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = first.ReadAtLeast(left, left.Length, throwOnEndOfStream: false);
            if (second.ReadAtLeast(right, right.Length, throwOnEndOfStream: false) != count ||
                !left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) return false;
            if (count == 0) return true;
        }
    }

    internal static void CopyExtras(string folder, string staging, Dictionary<string, string> inputs, bool reserveScripts = true, SourceCopy? copy = null)
    {
        if (copy != null) copy.Run(() => CopyTree(folder, staging, inputs, reserveScripts, copy));
        else CopyTree(folder, staging, inputs, reserveScripts, null);
    }

    private static void CopyTree(string folder, string staging, Dictionary<string, string> inputs, bool reserveScripts, SourceCopy? copy)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Package source folder is missing: {folder}");
        if (Path.GetFullPath(staging).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Build output cannot be inside the editable source folder.");
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "install.ps1", "uninstall.ps1", "detection.ps1" };
        void Copy(string directory)
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Linked source folder is not supported: {directory}");
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                copy?.Check();
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Linked source item is not supported: {path}");
                var relative = Path.GetRelativePath(root, path);
                if (relative.StartsWith(".import-", StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParseExact(relative[8..], "N", out _) && attributes.HasFlag(FileAttributes.Directory))
                    throw new IOException($"Unfinished import in the package source. Wait for it to finish. If no import is running, delete this temporary folder and try again: {path}");
                if (reserveScripts && reserved.Contains(relative)) throw new IOException($"The package generator reserves {relative}. Rename the source item.");
                var destination = Path.Combine(staging, relative);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.CreateDirectory(destination);
                    Copy(path);
                }
                else if (inputs.TryGetValue(relative, out var original))
                {
                    if (!SameFile(original, path)) throw new IOException($"Source file conflicts with a component: {relative}");
                }
                else if (copy != null) copy.Copy(path, destination);
                else
                {
                    File.Copy(path, destination);
                    SourceCopy.Unblock(destination);
                }
            }
        }
        Copy(root);
    }
}
