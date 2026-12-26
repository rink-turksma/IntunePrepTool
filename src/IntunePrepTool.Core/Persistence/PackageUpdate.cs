using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Persistence;

/// <summary>A new installer or script for one action of the new version.</summary>
public sealed record ActionReplacement(Guid ComponentId, Action<PackageComponent> Apply);

public static class PackageUpdate
{
    public static PackageProject Create(PackageProject original, string version, string parent,
        CancellationToken token = default, IProgress<string>? progress = null, ActionReplacement? replace = null)
    {
        token.ThrowIfCancellationRequested();
        version = version.Trim();
        if (version.Length == 0 || version.Equals(original.Version.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Enter a different package version.");
        var copy = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(original));
        copy.Version = version;
        copy.CreatedUtc = DateTime.UtcNow;
        foreach (var item in copy.Components.OfType<FileFolderComponent>().SelectMany(c => c.Items))
            item.Id = Guid.NewGuid();
        var name = copy.FullName.Trim();
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.'))
            throw new InvalidOperationException("The package name and version must form a valid folder name.");
        var directory = Path.Combine(Path.GetFullPath(parent), name);
        SourceCopy.RemoveLeftovers(parent, token);
        if (BlockingIo.Run(() => Directory.Exists(directory) || File.Exists(directory), token))
            throw new IOException($"The destination already exists. Choose a different version or parent folder.\n{directory}");
        string? replaced = null;
        PackageComponent? renewed = null;
        if (replace is not null)
        {
            renewed = copy.Components.Single(c => c.Id == replace.ComponentId);
            replaced = InstallerOf(renewed);
            replace.Apply(renewed);
        }
        var oldFolders = copy.Targets.ToDictionary(t => t, original.SourceFolderFor);
        foreach (var source in oldFolders.Values.OfType<string>())
        {
            var relative = Path.GetRelativePath(source, directory);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new IOException("Choose a destination outside the original package sources.");
        }

        foreach (var script in copy.Components.OfType<PowerShellScriptComponent>())
        {
            token.ThrowIfCancellationRequested();
            script.Id = Guid.NewGuid(); // The previous version's success marker cannot detect this version.
            if (!string.IsNullOrWhiteSpace(script.InstallScriptPath))
            {
                script.InstallFileName = Path.GetFileName(script.InstallScriptPath);
                script.SetCode(false, script.GetCode(false));
            }
            if (!string.IsNullOrWhiteSpace(script.UninstallScriptPath))
            {
                script.UninstallFileName = Path.GetFileName(script.UninstallScriptPath);
                script.SetCode(true, script.GetCode(true));
            }
        }

        // Keep per-tenant IDs for supersedence and dependencies, but never offer the
        // previous version's binary for upload under the new version number.
        foreach (var app in copy.Apps)
        {
            app.SourceFolder = null;
            app.LastIntuneWin = null;
            app.LastBuildUtc = null;
            app.LastBuildFingerprint = null;
            app.LastUploadUtc = null;
            app.LastUploadTenant = null;
        }

        // Publish the project and its source trees together. Never modify the previous version.
        var temp = Directory.CreateDirectory(Path.Combine(parent, $".ipt-update-{Guid.NewGuid():N}")).FullName;
        try
        {
            copy.FilePath = Path.Combine(temp, name + PackageProject.FileExtension);
            foreach (var appTarget in copy.Targets)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report($"Preparing {appTarget.DisplayName(true)}…");
                var oldFolder = oldFolders[appTarget];
                var installers = copy.GetComponents(appTarget)
                    .Where(c => c is MsiComponent or ExeComponent or MsixComponent).ToArray();
                if (oldFolder is null && installers.Length == 0) continue;
                var relative = Path.Combine(name + ".sources", copy.SourceFolderName(appTarget), "source");
                var staging = Directory.CreateDirectory(Path.Combine(temp, relative)).FullName;
                if (oldFolder != null)
                {
                    var transfer = new SourceCopy(token, progress);
                    PackageSources.CopyExtras(oldFolder, staging, new(StringComparer.OrdinalIgnoreCase), copy: transfer);
                    transfer.Finish();
                    // The old installer would only make the new package larger. Another action can still need it.
                    if (renewed?.Target == appTarget && !string.IsNullOrWhiteSpace(replaced) &&
                        SamePath(replaced, Path.Combine(oldFolder, Path.GetFileName(replaced))) &&
                        !copy.Components.Any(c => SamePath(InstallerOf(c), replaced)))
                        File.Delete(Path.Combine(staging, Path.GetFileName(replaced)));
                }
                var target = Path.Combine(directory, relative);
                foreach (var installer in installers)
                {
                    if (installer is ExeComponent exe) exe.Id = Guid.NewGuid();
                    if (installer is MsiComponent msi && string.IsNullOrWhiteSpace(msi.MsiPath))
                        throw new InvalidOperationException("Select the missing MSI in the original package before copying.");
                    PackageSources.PrepareUpdate(copy, installer, oldFolder, staging, target, token, progress);
                }
                copy.SetSourceFolder(appTarget, target);
            }
            token.ThrowIfCancellationRequested();
            BlockingIo.Run(() => PackageProjectSerializer.Save(copy, copy.FilePath), token);
            token.ThrowIfCancellationRequested();
            SourceCopy.PublishDirectory(temp, directory, token);
            copy.MarkSaved(Path.Combine(directory, name + PackageProject.FileExtension));
            return copy;
        }
        finally
        {
            SourceCopy.RemoveStaging(temp, progress);
        }
    }

    private static string? InstallerOf(PackageComponent component) => component switch
    {
        MsiComponent msi => msi.MsiPath, ExeComponent exe => exe.ExePath, MsixComponent msix => msix.PackagePath, _ => null
    };

    private static bool SamePath(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
