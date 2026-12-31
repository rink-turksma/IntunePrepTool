using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Documentation;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Library;

public sealed record LibraryFile(string Path, long Size, string Sha256);

/// <summary>version.json in the folder of a version: what was added, and the files as they were at that moment.</summary>
public sealed record LibraryVersionInfo(int SchemaVersion, Guid LibraryId, Guid PackageId, Guid VersionId, string Name, string Version,
    string? Publisher, string? Organization, DateTime AddedUtc, LibraryFile[] Files)
{
    /// <summary>For every Win32 app, or null when the version was added without.</summary>
    public LibraryAppBuild[]? Builds { get; init; }
}

/// <summary>What Intune needs for one Win32 app. The paths are in the folder of the version, and also in the list of files.</summary>
public sealed record LibraryAppBuild(string AppKey, string File, string Detection, DateTime BuiltUtc);

/// <summary>Makes what every version gets: the .intunewin of an app that has no current one, and the documentation.</summary>
/// <param name="Builder">Null: the Win32 Content Prep Tool is not installed.</param>
public sealed record LibraryBuildTool(IIntuneWinBuilder? Builder, Customers.ICustomerRepository Customers)
{
    /// <summary>The Word template of the user. Null: the standard one.</summary>
    public string? Template { get; init; }

    /// <summary>What the user should know although it went well, for example that the template could not be read.</summary>
    public ConcurrentQueue<string> Notes { get; } = new();

    public const string Missing = "The .intunewin cannot be created: the Win32 Content Prep Tool is not installed. Install it on the Prerequisites page and try again.";
}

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

    /// <summary>One folder per Win32 app, with the .intunewin and its detection script.</summary>
    public const string BuildsFolder = "intunewin";

    /// <summary>
    /// The Word document of the version. For people: it is not part of what goes to Intune and not in the list of files, so the version
    /// stays usable when someone opens or completes it.
    /// </summary>
    public const string DocumentsFolder = "documentation";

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
    /// <param name="tool">Gives every app its .intunewin and detection script: the last build when it is current, otherwise a new one.
    /// Null: only what is current goes along, without documentation.</param>
    public static LibraryVersion Add(LibraryLocation library, string packageFile, string? organization,
        CancellationToken token = default, IProgress<string>? progress = null, LibraryTarget? target = null,
        LibraryWriter? writer = null, Action<PackageProject>? check = null,
        LibraryBuildTool? tool = null)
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
            var builds = IncludeBuilds(Parse(original), staging, tool, token, progress);
            progress?.Report("Checking the copied files…");
            var files = Describe(staging, token);
            if (tool != null) WriteDocument(staging, Placed(staging), builds, tool, token, progress);
            LibraryStore.WriteNew(staging, InfoFile, new LibraryVersionInfo(LibraryStore.CurrentSchema, library.LibraryId, version.PackageId, version.VersionId,
                entry.Name, version.Version, entry.Publisher, organization, version.AddedUtc, files) { Builds = builds });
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
        var info = Info(library, versionId);
        var folder = LibraryStore.VersionFolder(library.Folder, versionId);
        foreach (var file in info.Files)
            if (new FileInfo(Resolve(folder, file.Path)) is not { Exists: true } found || found.Length != file.Size)
                throw Changed(file.Path);
        if (verify)
        {
            var added = info.Files.ToDictionary(f => f.Path, f => f.Sha256);
            foreach (var file in Describe(folder, token).Where(f => f.Path != InfoFile))
                if (!added.TryGetValue(file.Path, out var hash) ? !Unfinished(info, file.Path) : hash != file.Sha256) throw Changed(file.Path);
        }
        var project = Placed(folder);
        project.LibraryPackageId = info.PackageId;
        return project;

        static LibraryStorageException Changed(string file) => new(LibraryError.InvalidData, $"A file of this version is missing or was changed: {file}");
    });

    /// <summary>The package file in a folder, with full paths to the files next to it.</summary>
    private static PackageProject Placed(string folder)
    {
        var project = Parse(File.ReadAllBytes(Path.Combine(folder, PackageFile)));
        foreach (var app in project.Apps) app.SourceFolder = Text(app.SourceFolder) is { } source ? Resolve(folder, source) : null;
        MapFiles(project, path => Resolve(folder, path));
        return project;
    }

    /// <summary>Left behind when adding a .intunewin to a version was interrupted. Not part of the version, and replaced the next time.</summary>
    private static bool Unfinished(LibraryVersionInfo info, string path) => info.Builds is null && path.StartsWith(BuildsFolder + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Makes the document in the folder of a version. The own template never stops a version from being added.</summary>
    private static void WriteDocument(string root, PackageProject project, IEnumerable<LibraryAppBuild>? builds, LibraryBuildTool tool, CancellationToken token, IProgress<string>? progress)
    {
        progress?.Report("Creating the documentation…");
        foreach (var build in builds ?? [])
            if (project.Apps.FirstOrDefault(a => a.Key.Equals(build.AppKey, StringComparison.OrdinalIgnoreCase)) is { } app)
                (app.LastIntuneWin, app.LastBuildUtc) = (build.File, build.BuiltUtc);
        var data = new PackageDocument(project, Environment.UserName, DateTime.Now);
        byte[] content;
        try
        {
            var template = tool.Template is { } own ? WordTemplate.Read(own) : WordTemplate.Default();
            if (WordTemplate.Check(template).Count is > 0 and var problems) tool.Notes.Enqueue($"The documentation template has {problems} problem(s). See Settings → Templates.");
            content = WordTemplate.Fill(template, data);
        }
        catch (Exception ex) when (tool.Template is not null && ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            tool.Notes.Enqueue("Your documentation template could not be read, so the document uses the standard one. See Settings → Templates.");
            content = WordTemplate.Fill(WordTemplate.Default(), data);
        }
        token.ThrowIfCancellationRequested();
        var folder = Directory.CreateDirectory(Path.Combine(root, DocumentsFolder)).FullName;
        // Half a document never gets the real name.
        var temp = Path.Combine(folder, "~" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(temp, content);
        File.Move(temp, Path.Combine(folder, PackageDocumentation.FileName(project) + ".docx"), overwrite: true);
    }

    /// <summary>The document of a version, or null. Reads only the names in one folder.</summary>
    public static string? Document(LibrarySnapshot library, Guid versionId) => LibraryStore.Access(() =>
    {
        var folder = Path.Combine(LibraryStore.VersionFolder(library.Folder, versionId), DocumentsFolder);
        return !Directory.Exists(folder) ? null : Directory.EnumerateFiles(folder, "*.docx").Where(f => !Path.GetFileName(f).StartsWith('~')).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    });

    /// <summary>The last build still belongs to the package and its sources as they are now.</summary>
    private static bool IsCurrent(PackageProject project, Win32AppDefinition app, CancellationToken token)
    {
        if (project.FindApp(app.Target) is not { LastIntuneWin: { Length: > 0 } file, LastBuildFingerprint: { } fingerprint } || !File.Exists(file)) return false;
        try { return BuildFingerprint.Complete(BuildFingerprint.Inputs(project, app, token), file, Upload.IntuneUploader.DetectionScriptFor(file), token) == fingerprint; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or ArgumentException) { return false; }
    }

    /// <summary>Whether every app has a build that can go along as it is.</summary>
    public static bool HasCurrentBuilds(PackageProject project, CancellationToken token = default) => project.GetWin32Apps() is { Count: > 0 } apps && apps.All(a => IsCurrent(project, a, token));

    private static LibraryAppBuild[]? IncludeBuilds(PackageProject original, string staging, LibraryBuildTool? tool, CancellationToken token, IProgress<string>? progress)
    {
        var apps = original.GetWin32Apps();
        var current = apps.Where(a => IsCurrent(original, a, token)).Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // All or nothing: half a set would only surprise later.
        if (tool is null && current.Count < apps.Count) return null;
        var result = new List<LibraryAppBuild>();
        foreach (var app in apps.Where(a => current.Contains(a.Key)))
        {
            var entry = original.FindApp(app.Target)!;
            progress?.Report($"Copying the .intunewin of {app.DisplayName}…");
            result.Add(Place(staging, app, entry.LastIntuneWin!, entry.LastBuildUtc ?? DateTime.UtcNow, token));
            if (!IsCurrent(original, app, token)) throw new LibraryStorageException(LibraryError.Busy, $"{app.DisplayName} was changed or built again while it was being added. Try again.");
        }
        if (current.Count < apps.Count) result.AddRange(MakeBuilds(Placed(staging), a => !current.Contains(a.Key), staging, tool!, token, progress));
        return [.. result];
    }

    /// <summary>Builds from the files in the library, so the .intunewin has exactly those.</summary>
    private static List<LibraryAppBuild> MakeBuilds(PackageProject project, Func<Win32AppDefinition, bool> which, string target, LibraryBuildTool tool, CancellationToken token, IProgress<string>? progress)
    {
        if (tool.Builder is null) throw new InvalidOperationException(LibraryBuildTool.Missing);
        var work = Path.Combine(Path.GetTempPath(), "IntunePrepTool-library-" + Guid.NewGuid().ToString("N"));
        try
        {
            var result = new List<LibraryAppBuild>();
            var generator = PackageBuild.Generator(project, tool.Customers);
            foreach (var app in project.GetWin32Apps().Where(which))
            {
                PackageBuild.Validate(project, app, installTest: false);
                progress?.Report($"Creating the .intunewin of {app.DisplayName}…");
                var built = PackageBuild.BuildAsync(project, app, work, generator, tool.Builder, progress, token).GetAwaiter().GetResult();
                result.Add(Place(target, app, built.File, DateTime.UtcNow, token));
            }
            return result;
        }
        finally { SourceCopy.RemoveStaging(work, progress); }
    }

    private static LibraryAppBuild Place(string root, Win32AppDefinition app, string intuneWin, DateTime builtUtc, CancellationToken token)
    {
        var relative = Path.Combine(BuildsFolder, app.SourceFolderName);
        var folder = Directory.CreateDirectory(Path.Combine(root, relative)).FullName;
        string Copy(string from, string name)
        {
            CopyFile(from, Path.Combine(folder, name), token);
            return Portable(Path.Combine(relative, name));
        }
        return new(app.Key, Copy(intuneWin, Path.GetFileName(intuneWin)), Copy(Upload.IntuneUploader.DetectionScriptFor(intuneWin), "detection.ps1"), builtUtc);
    }

    /// <summary>Returns the hash of what was copied.</summary>
    private static string CopyFile(string from, string to, CancellationToken token)
    {
        using var source = File.OpenRead(from);
        using var target = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        for (int count; (count = source.Read(buffer)) > 0;)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
            target.Write(buffer, 0, count);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static LibraryVersionInfo Info(LibrarySnapshot library, Guid versionId)
    {
        var known = library.Versions.FirstOrDefault(v => v.VersionId == versionId)
            ?? throw new LibraryStorageException(LibraryError.InvalidData, "This version is not in the library.");
        var info = LibraryStore.Read<LibraryVersionInfo>(LibraryStore.VersionFolder(library.Folder, versionId), InfoFile, LibraryError.InvalidData);
        return info.LibraryId == library.LibraryId && info.PackageId == known.PackageId && info.VersionId == versionId && info.Files is not null ? info : throw LibraryStore.InvalidData();
    }

    /// <summary>The .intunewin files of a version and their size. Empty when it was added without. Reads one small file.</summary>
    public static IReadOnlyList<(string AppKey, long Size)> Builds(LibrarySnapshot library, Guid versionId) => LibraryStore.Access(() =>
    {
        var info = Info(library, versionId);
        return (info.Builds ?? []).Select(b => (b.AppKey, info.Files.FirstOrDefault(f => f.Path == b.File)?.Size ?? throw LibraryStore.InvalidData())).ToArray();
    });

    /// <summary>Whether a file with exactly this content was added with the version. Reads one small file.</summary>
    internal static bool HasFile(LibrarySnapshot library, Guid versionId, string sha256) => LibraryStore.Access(() => Info(library, versionId).Files.Any(f => f.Sha256 == sha256));

    /// <summary>
    /// Copies the .intunewin and detection script of these apps to a local folder and compares them with what was added.
    /// Null when the version does not have all of them.
    /// </summary>
    internal static IReadOnlyDictionary<string, (string IntuneWin, string Detection)>? TakeBuilds(LibrarySnapshot library, Guid versionId, IReadOnlyCollection<string> appKeys,
        string target, CancellationToken token) => LibraryStore.Access(() =>
    {
        var info = Info(library, versionId);
        var folder = LibraryStore.VersionFolder(library.Folder, versionId);
        var result = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in appKeys)
        {
            if (info.Builds?.FirstOrDefault(b => b.AppKey.Equals(key, StringComparison.OrdinalIgnoreCase)) is not { } build) return null;
            var place = Directory.CreateDirectory(Path.Combine(target, Guid.NewGuid().ToString("N"))).FullName;
            string Take(string path)
            {
                var to = Path.Combine(place, Path.GetFileName(path));
                if (info.Files.FirstOrDefault(f => f.Path == path)?.Sha256 is not { } expected || !File.Exists(Resolve(folder, path)) || CopyFile(Resolve(folder, path), to, token) != expected)
                    throw new LibraryStorageException(LibraryError.InvalidData, $"A file of this version is missing or was changed: {path}");
                return to;
            }
            result[key] = (Take(build.File), Take(build.Detection));
        }
        return result;
    });

    /// <summary>
    /// Gives a version that was added without them its .intunewin files, detection scripts and document. The files of the package itself
    /// never change. False when it has everything.
    /// </summary>
    public static bool Complete(LibraryLocation library, Guid versionId, LibraryBuildTool tool, LibraryWriter? writer = null, CancellationToken token = default, IProgress<string>? progress = null)
    {
        var built = AddBuilds(library, versionId, tool, writer, token, progress);
        return AddDocument(library, versionId, tool, writer, token, progress) || built;
    }

    private static bool AddDocument(LibraryLocation library, Guid versionId, LibraryBuildTool tool, LibraryWriter? writer, CancellationToken token, IProgress<string>? progress)
    {
        LibraryStore.Verify(library, writer);
        var snapshot = LibraryStore.Open(library.Folder, library.LibraryId, library.Mode);
        if (Document(snapshot, versionId) is not null) return false;
        var info = Info(snapshot, versionId);
        var project = Read(snapshot, versionId, token: token);
        LibraryStore.Editing(library, writer, (_, held) =>
        {
            LibraryStore.StillHeld(held);
            WriteDocument(LibraryStore.VersionFolder(snapshot.Folder, versionId), project, info.Builds, tool, token, progress);
        });
        return true;
    }

    /// <summary>
    /// Removes one version, or (without a version) the package with its versions, groups and readings. Also the files. Nothing changes in
    /// Intune. The last version cannot go alone: then the package goes. A variant of a removed shared package stays, on its own.
    /// </summary>
    public static LibrarySnapshot Remove(LibraryLocation library, Guid packageId, Guid? versionId = null, LibraryWriter? writer = null)
    {
        writer?.Doing("removing a package or version");
        try
        {
            var result = LibraryStore.Remove(library, writer, packageId, versionId, (current, version) => LibraryStore.Access(() => Info(current, version.VersionId).Publisher));
            LibraryStore.Clean(result.Folder, library.LibraryId, library.Mode);
            return result;
        }
        finally { writer?.Doing(null); }
    }

    /// <summary>Tenants that have this version, or any version of the package, assigned according to the last reading.</summary>
    public static IReadOnlyList<string> AssignedIn(LibrarySnapshot library, Guid packageId, string? version = null) =>
        [.. library.Apps.Where(a => a.PackageId == packageId && a.Found && (version is null || LibraryStore.Same(a.Version, version)) && a.Assignments is { Length: > 0 } rows && rows.Any(r => !r.Exclude))
            .Select(a => library.Tenants.FirstOrDefault(t => t.TenantId == a.TenantId)?.Name).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>
    /// Gives a version that was added without them its .intunewin files and detection scripts, made from its own files. Nothing else of
    /// the version changes. False when it has them already.
    /// </summary>
    private static bool AddBuilds(LibraryLocation library, Guid versionId, LibraryBuildTool tool, LibraryWriter? writer, CancellationToken token, IProgress<string>? progress)
    {
        LibraryStore.Verify(library, writer);
        var snapshot = LibraryStore.Open(library.Folder, library.LibraryId, library.Mode);
        if (Info(snapshot, versionId).Builds is { Length: > 0 }) return false;
        progress?.Report("Checking the files in the library…");
        var project = Read(snapshot, versionId, verify: true, token);
        writer?.Doing($"creating the .intunewin of {project.FullName}");
        var (staging, busy) = LibraryStore.Prepare(snapshot.Folder);
        try
        {
            var builds = MakeBuilds(project, _ => true, staging, tool, token, progress);
            var files = Describe(staging, token);
            token.ThrowIfCancellationRequested();
            progress?.Report("Saving…");
            var folder = LibraryStore.VersionFolder(snapshot.Folder, versionId);
            LibraryStore.Editing(library, writer, (_, held) =>
            {
                var info = Info(snapshot, versionId);
                if (info.Builds is { Length: > 0 }) return;
                var target = Path.Combine(folder, BuildsFolder);
                if (Directory.Exists(target)) SourceCopy.RemoveStaging(target);
                SourceCopy.PublishDirectory(Path.Combine(staging, BuildsFolder), target, CancellationToken.None);
                LibraryStore.StillHeld(held);
                // Until this moment the version is what it was: without a .intunewin.
                LibraryStore.WriteNew(folder, InfoFile, info with { Files = [.. info.Files, .. files], Builds = [.. builds] }, replace: true);
            });
            return true;
        }
        finally
        {
            SourceCopy.RemoveStaging(staging, progress);
            busy.Dispose();
            writer?.Doing(null);
        }
    }

    /// <summary>The Win32 apps of a version and the Intune app IDs that its package has for tenants with one of these names.</summary>
    public static IReadOnlyList<(string AppKey, string Name, string[] IntuneIds, string[] DependsOn)> Apps(LibrarySnapshot library, Guid versionId, IReadOnlyCollection<string> tenantNames) => LibraryStore.Access(() =>
    {
        return Facts(library, versionId).Select(a => (a.Key, a.Name, a.IntuneIds.Where(i => tenantNames.Contains(i.Key, StringComparer.OrdinalIgnoreCase))
            .Select(i => i.Value).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), a.DependsOn.ToArray())).ToArray();
    });

    private sealed record AppFacts(string Key, string Name, string[] DependsOn, bool DetectNewerVersion, KeyValuePair<string, string>[] IntuneIds);

    /// <summary>
    /// What the package file of a version says about its apps. Kept, since a version does not change: a review asks this for every version
    /// and every tenant, and on a share each file would be read again. The size and time still show that somebody changed the file.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (long Size, DateTime Time, AppFacts[] Apps)> KnownFacts = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxKnownFacts = 5000;

    private static AppFacts[] Facts(LibrarySnapshot library, Guid versionId)
    {
        // Only the package file, so this stays quick for a package with many versions.
        var file = new FileInfo(Path.Combine(LibraryStore.VersionFolder(library.Folder, versionId), PackageFile));
        var (size, time) = (file.Length, file.LastWriteTimeUtc);
        if (KnownFacts.TryGetValue(file.FullName, out var known) && known.Size == size && known.Time == time) return known.Apps;
        var project = Parse(File.ReadAllBytes(file.FullName));
        AppFacts[] apps = [.. project.Targets.Select(t => project.FindApp(t)!).Select(a => new AppFacts(a.Key, project.AppName(a.Target), [.. a.DependsOn], a.DetectNewerVersion, [.. a.IntuneAppIds]))];
        if (KnownFacts.Count >= MaxKnownFacts) KnownFacts.Clear();
        KnownFacts[file.FullName] = (size, time, apps);
        return apps;
    }

    /// <summary>
    /// For every version of a package, per app: whether its detection also accepts a newer version. Such an app still looks installed
    /// after an update, so Intune must not uninstall it for the new one.
    /// </summary>
    internal static IReadOnlyDictionary<(string AppKey, string Version), bool> AcceptsNewer(LibrarySnapshot library, Guid packageId) => LibraryStore.Access(() =>
    {
        var result = new Dictionary<(string, string), bool>();
        foreach (var version in library.Versions.Where(v => v.PackageId == packageId))
            foreach (var app in Facts(library, version.VersionId))
                result[Of(app.Key, version.Version)] = app.DetectNewerVersion && PackageRegistration.CanCompare(version.Version);
        return result;
    });

    internal static (string AppKey, string Version) Of(string appKey, string? version) => (appKey.ToUpperInvariant(), (version ?? "").Trim().ToUpperInvariant());

    /// <summary>The Win32 apps of a version, in install order.</summary>
    public static IReadOnlyList<PackageAppInfo> AppList(LibrarySnapshot library, Guid versionId) => [.. Apps(library, versionId, []).Select(a => new PackageAppInfo(a.AppKey, a.Name, a.DependsOn))];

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
        var documents = Path.Combine(root, DocumentsFolder) + Path.DirectorySeparatorChar;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(documents, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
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
