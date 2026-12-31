using System.Security.Cryptography;
using System.Text;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Library;

public sealed record LibraryFile(string Path, long Size, string Sha256);

/// <summary>version.json in the folder of a version: what was added, and the files as they were at that moment.</summary>
public sealed record LibraryVersionInfo(int SchemaVersion, Guid LibraryId, Guid PackageId, Guid VersionId, string Name, string Version,
    string? Publisher, string? Organization, DateTime AddedUtc, LibraryFile[] Files);

/// <summary>Where an added package belongs. Neither value: a new entry.</summary>
/// <param name="VersionOf">Entry that gets a new version.</param>
/// <param name="VariantOf">Shared package that the new entry of an organization belongs to.</param>
public sealed record LibraryTarget(Guid? VersionOf = null, Guid? VariantOf = null);

/// <summary>Adds saved packages to a library and reads them back. The original is never changed.</summary>
public static class LibraryPackages
{
    public const string PackageFile = "package" + PackageProject.FileExtension;
    private const string InfoFile = "version.json";
    private const string SourcesFolder = "sources";

    /// <summary>What must be solved before the package can be a fixed version. Reads the disk.</summary>
    public static IReadOnlyList<string> Problems(PackageProject project)
    {
        var problems = project.Validate().Where(i => i.Severity == ValidationSeverity.Error).Select(i =>
            project.Components.FirstOrDefault(c => c.Id == i.ComponentId) is { } component ? $"{component.Title}: {i.Message}" : i.Message).ToList();
        foreach (var target in project.Targets)
            if (project.SourceFolderFor(target) is { Length: > 0 } folder && !(Path.IsPathFullyQualified(folder) && Directory.Exists(folder)))
                problems.Add($"{target.DisplayName(true)}: the source folder is missing: {folder}");
        foreach (var component in project.Components)
            foreach (var file in Files(component).Where(f => !(Path.IsPathFullyQualified(f) && File.Exists(f))))
                problems.Add($"{component.Title}: a file is missing: {file}");
        return problems.Distinct().ToList();
    }

    private static IEnumerable<string> Files(PackageComponent component) => (component switch
    {
        MsiComponent msi => [msi.MsiPath, msi.MstPath, msi.MspPath],
        MsixComponent msix => [msix.PackagePath, .. msix.DependencyPaths],
        ExeComponent exe => [exe.ExePath],
        PowerShellScriptComponent script => [script.InstallScriptPath, script.UninstallScriptPath],
        _ => Array.Empty<string?>()
    }).Where(f => !string.IsNullOrWhiteSpace(f)).Cast<string>();

    /// <summary>The place that fits best: the entry it was copied from, otherwise the same name. Null = a new package.</summary>
    public static LibraryTarget? Suggest(LibrarySnapshot library, PackageProject project, string? organization)
    {
        organization = Text(organization);
        var entries = library.Summaries;
        LibraryTarget? For(LibraryEntry entry)
        {
            if (LibraryStore.Same(entry.Organization, organization)) return new(VersionOf: entry.PackageId);
            var shared = entry.Organization == null ? entry : library.Variants.TryGetValue(entry.PackageId, out var id) ? entries.GetValueOrDefault(id) : null;
            if (shared == null) return null;
            if (organization == null) return new(VersionOf: shared.PackageId);
            var own = library.Variants.Where(v => v.Value == shared.PackageId).Select(v => entries.GetValueOrDefault(v.Key))
                .FirstOrDefault(e => e != null && LibraryStore.Same(e.Organization, organization));
            return own != null ? new(VersionOf: own.PackageId) : new(VariantOf: shared.PackageId);
        }
        if (project.LibraryPackageId is { } origin && entries.TryGetValue(origin, out var source) && For(source) is { } known) return known;
        var named = entries.Values.Where(e => LibraryStore.Same(e.Name, project.Name)).ToArray();
        return (named.FirstOrDefault(e => LibraryStore.Same(e.Organization, organization)) ?? named.FirstOrDefault(e => e.Organization == null)) is { } match ? For(match) : null;
    }

    /// <summary>Copies a saved package with all its sources and publishes it as one new version.</summary>
    /// <param name="organization">Null = shared with all organizations.</param>
    /// <param name="writer">Editing session. Required for a library on a share.</param>
    /// <param name="check">Sees exactly the package that is going to be copied, before anything is. Throws to refuse it.</param>
    public static LibraryVersion Add(LibraryLocation library, string packageFile, string? organization,
        CancellationToken token = default, IProgress<string>? progress = null, LibraryTarget? target = null,
        LibraryWriter? writer = null, Action<PackageProject>? check = null)
    {
        if (library.Mode != LibraryMode.Local && writer?.LibraryId != library.LibraryId)
            throw new LibraryStorageException(LibraryError.ReadOnly, "Choose Edit library before you change a shared library.");
        organization = string.IsNullOrWhiteSpace(organization) ? null : organization.Trim();
        packageFile = Path.GetFullPath(packageFile);
        var original = BlockingIo.Run(() => File.ReadAllBytes(packageFile), token);
        var project = Parse(original);
        var snapshot = LibraryStore.Open(library.Folder, library.LibraryId, library.Mode);
        if (Inside(snapshot.Folder, packageFile))
            throw new LibraryStorageException(LibraryError.InvalidFolder, "This package is part of the library. Choose a package outside the library.");
        check?.Invoke(project);
        var problems = BlockingIo.Run(() => Problems(project), token);
        if (problems.Count > 0) throw new InvalidDataException("The package is not complete.\n" + string.Join('\n', problems));

        var version = new LibraryVersion(target?.VersionOf ?? Guid.NewGuid(), Guid.NewGuid(), project.Version.Trim(), DateTime.UtcNow);
        var entry = new LibraryEntry(version.PackageId, project.Name.Trim(), version.Version, Text(project.Publisher), organization);
        if (target?.VersionOf is { } existing && !snapshot.Summaries.ContainsKey(existing))
            throw new LibraryStorageException(LibraryError.InvalidData, "The chosen package is no longer in the library. Refresh and try again.");
        LibraryStore.Check(snapshot, entry, target?.VariantOf);

        writer?.Doing($"adding {project.FullName}");
        var (staging, busy) = LibraryStore.Prepare(snapshot.Folder);
        try
        {
            CopySources(project, staging, token, progress);
            project.LibraryPackageId = null; // belongs to the catalog, not to the package
            File.WriteAllText(Path.Combine(staging, PackageFile), PackageProjectSerializer.Serialize(project));
            progress?.Report("Checking the copied files…");
            var files = Describe(staging, token);
            LibraryStore.WriteNew(staging, InfoFile, new LibraryVersionInfo(LibraryStore.CurrentSchema, library.LibraryId, version.PackageId, version.VersionId,
                entry.Name, version.Version, entry.Publisher, organization, version.AddedUtc, files));
            if (!BlockingIo.Run(() => File.ReadAllBytes(packageFile), token).AsSpan().SequenceEqual(original))
                throw new LibraryStorageException(LibraryError.Busy, "The package was saved again while it was being added. Try again.");
            token.ThrowIfCancellationRequested();
            LibraryStore.Publish(snapshot.Folder, library.LibraryId, staging, entry, version, target?.VariantOf, library.Mode, writer);
            return version;
        }
        finally
        {
            SourceCopy.RemoveStaging(staging, progress);
            busy.Dispose();
            writer?.Doing(null);
            LibraryStore.Clean(snapshot.Folder, library.LibraryId, library.Mode);
        }
    }

    /// <summary>Reads a version with full paths to its files in the library. For reading only: change a copy, never these files.</summary>
    /// <param name="verify">Also compares the content of every file with what was added.</param>
    public static PackageProject Read(LibrarySnapshot library, Guid versionId, bool verify = false, CancellationToken token = default) => LibraryStore.Access(() =>
    {
        var known = library.Versions.FirstOrDefault(v => v.VersionId == versionId)
            ?? throw new LibraryStorageException(LibraryError.InvalidData, "This version is not in the library.");
        var folder = LibraryStore.VersionFolder(library.Folder, versionId);
        var info = LibraryStore.Read<LibraryVersionInfo>(folder, InfoFile, LibraryError.InvalidData);
        if (info.LibraryId != library.LibraryId || info.PackageId != known.PackageId || info.VersionId != versionId || info.Files is null)
            throw LibraryStore.InvalidData();
        foreach (var file in info.Files)
            if (new FileInfo(Resolve(folder, file.Path)) is not { Exists: true } found || found.Length != file.Size)
                throw Changed(file.Path);
        if (verify)
        {
            var added = info.Files.ToDictionary(f => f.Path, f => f.Sha256);
            foreach (var file in Describe(folder, token).Where(f => f.Path != InfoFile))
                if (!added.TryGetValue(file.Path, out var hash) || hash != file.Sha256) throw Changed(file.Path);
        }
        var project = Parse(File.ReadAllBytes(Path.Combine(folder, PackageFile)));
        foreach (var app in project.Apps) app.SourceFolder = Text(app.SourceFolder) is { } source ? Resolve(folder, source) : null;
        MapFiles(project, path => Resolve(folder, path));
        project.LibraryPackageId = known.PackageId;
        return project;

        static LibraryStorageException Changed(string file) => new(LibraryError.InvalidData, $"A file of this version is missing or was changed: {file}");
    });

    /// <summary>The Win32 apps of a version and the Intune app IDs that its package has for tenants with one of these names.</summary>
    public static IReadOnlyList<(string AppKey, string Name, string[] IntuneIds, string[] DependsOn)> Apps(LibrarySnapshot library, Guid versionId, IReadOnlyCollection<string> tenantNames) => LibraryStore.Access(() =>
    {
        // Only the package file, so this stays quick for a package with many versions.
        var project = Parse(File.ReadAllBytes(Path.Combine(LibraryStore.VersionFolder(library.Folder, versionId), PackageFile)));
        return project.Targets.Select(t => (t.Key, project.AppName(t), project.FindApp(t)!.IntuneAppIds.Where(i => tenantNames.Contains(i.Key, StringComparer.OrdinalIgnoreCase))
            .Select(i => i.Value).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), project.FindApp(t)!.DependsOn.ToArray())).ToArray();
    });

    private static PackageProject Parse(byte[] content)
    {
        using var reader = new StreamReader(new MemoryStream(content), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        try { return PackageProjectSerializer.Deserialize(reader.ReadToEnd()); }
        catch (System.Text.Json.JsonException ex) { throw new InvalidDataException("This is not a valid package file.", ex); }
    }

    private static void CopySources(PackageProject project, string staging, CancellationToken token, IProgress<string>? progress)
    {
        foreach (var script in project.Components.OfType<PowerShellScriptComponent>())
        {
            // Linked scripts become part of the package, as with a new version.
            if (Text(script.InstallScriptPath) is { } install)
            {
                script.InstallFileName = Path.GetFileName(install);
                script.SetCode(false, script.GetCode(false));
            }
            if (Text(script.UninstallScriptPath) is { } uninstall)
            {
                script.UninstallFileName = Path.GetFileName(uninstall);
                script.SetCode(true, script.GetCode(true));
            }
        }
        foreach (var app in project.Apps)
        {
            token.ThrowIfCancellationRequested();
            var target = app.Target;
            // The build stays with the original: it belongs to other paths and is not part of this version.
            app.LastIntuneWin = null;
            app.LastBuildUtc = null;
            app.LastBuildFingerprint = null;
            app.LastUploadUtc = null;
            app.LastUploadTenant = null;
            var source = Text(app.SourceFolder);
            var installers = project.GetComponents(target).Where(c => c is MsiComponent or ExeComponent or MsixComponent).ToArray();
            app.SourceFolder = null;
            if (source is null && installers.Length == 0) continue;
            progress?.Report($"Copying {target.DisplayName(true)}…");
            var relative = Path.Combine(SourcesFolder, project.SourceFolderName(target));
            var folder = Directory.CreateDirectory(Path.Combine(staging, relative)).FullName;
            if (source != null)
            {
                var copy = new SourceCopy(token, progress);
                PackageSources.CopyExtras(source, folder, new(StringComparer.OrdinalIgnoreCase), copy: copy);
                copy.Finish();
            }
            foreach (var installer in installers)
                PackageSources.PrepareUpdate(project, installer, source, folder, relative, token, progress);
            app.SourceFolder = Portable(relative);
        }
        MapFiles(project, Portable);
    }

    private static void MapFiles(PackageProject project, Func<string, string> map)
    {
        foreach (var component in project.Components)
            switch (component)
            {
                case MsiComponent msi:
                    msi.MsiPath = map(msi.MsiPath);
                    if (Text(msi.MstPath) is { } mst) msi.MstPath = map(mst);
                    if (Text(msi.MspPath) is { } msp) msi.MspPath = map(msp);
                    break;
                case MsixComponent msix:
                    msix.PackagePath = map(msix.PackagePath);
                    msix.DependencyPaths = msix.DependencyPaths.Select(map).ToList();
                    break;
                case ExeComponent exe:
                    exe.ExePath = map(exe.ExePath);
                    break;
            }
    }

    private static LibraryFile[] Describe(string root, CancellationToken token)
    {
        var files = new List<LibraryFile>();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            long size = 0;
            for (int count; (count = stream.Read(buffer)) > 0; size += count)
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, count);
            }
            files.Add(new(Portable(Path.GetRelativePath(root, path)), size, Convert.ToHexString(hash.GetHashAndReset())));
        }
        return files.ToArray();
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Portable(string path) => path.Replace('\\', '/');

    /// <summary>A path from the library never leaves the folder of its version.</summary>
    private static string Resolve(string folder, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)) throw LibraryStore.InvalidData();
        var full = Path.GetFullPath(Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar)));
        return Inside(folder, full) ? full : throw LibraryStore.InvalidData();
    }

    private static bool Inside(string folder, string path)
    {
        var relative = Path.GetRelativePath(folder, path);
        return relative != "." && !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
