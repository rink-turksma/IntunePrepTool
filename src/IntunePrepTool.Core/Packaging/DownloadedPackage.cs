using System.Text.RegularExpressions;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Packaging;

/// <summary>An installer in a download folder and the component type that installs it.</summary>
public sealed record DownloadedInstaller(string Path, ComponentKind Kind, WingetManifest? Manifest)
{
    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// The result of "winget download": the installer(s) with their manifest and, in a Dependencies folder,
/// the packages they need. Turns an installer into a component of a package.
/// </summary>
public sealed class DownloadedPackage
{
    private DownloadedPackage() { }

    public required string Folder { get; init; }
    public required IReadOnlyList<DownloadedInstaller> Installers { get; init; }
    public required IReadOnlyList<string> Dependencies { get; init; }

    /// <summary>Why files in the folder cannot be used as an installer (zip archives, portable apps).</summary>
    public required IReadOnlyList<string> Skipped { get; init; }

    public static DownloadedPackage Read(string folder)
    {
        var installers = new List<DownloadedInstaller>();
        var dependencies = new List<string>();
        var skipped = new List<string>();
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var manifests = files.Where(f => !InDependencies(f) && HasExtension(f, ".yaml")).ToArray();
        foreach (var file in files)
        {
            if (InDependencies(file)) { dependencies.Add(file); continue; }
            ComponentKind? kind = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".msi" => ComponentKind.Msi,
                ".exe" => ComponentKind.Exe,
                ".msix" or ".appx" or ".msixbundle" or ".appxbundle" => ComponentKind.Msix,
                _ => null
            };
            var manifest = ManifestFor(file);
            if (kind is null)
            {
                if (HasExtension(file, ".zip"))
                    skipped.Add($"{Path.GetFileName(file)} is an archive. Extract it and choose the installer in the component editor.");
                continue;
            }
            if (kind == ComponentKind.Exe && string.Equals(manifest?.InstallerType, "portable", StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add($"{Path.GetFileName(file)} is a portable app without an installer. Use a File or folder action to copy it.");
                continue;
            }
            installers.Add(new(file, kind.Value, manifest));
        }
        return new() { Folder = folder, Installers = installers, Dependencies = dependencies, Skipped = skipped };

        bool InDependencies(string file) => Path.GetRelativePath(folder, file)
            .StartsWith("Dependencies" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        WingetManifest? ManifestFor(string file)
        {
            var match = manifests.FirstOrDefault(m => string.Equals(Path.ChangeExtension(m, null), Path.ChangeExtension(file, null), StringComparison.OrdinalIgnoreCase))
                        ?? (manifests.Length == 1 ? manifests[0] : null);
            if (match is null) return null;
            try { return WingetManifest.Read(match); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>Default variant for a new package: 64-bit for System MSIX (provisioning needs it), otherwise the usual default.</summary>
    public static AppTarget SuggestedVariant(DownloadedInstaller installer) => installer.Kind == ComponentKind.Msix
        ? new(InstallContext.System, PackageArchitecture.X64)
        : PackageProject.DefaultVariant;

    /// <summary>A package in simple mode with the name, version and publisher of the download. It has no components yet.</summary>
    public static PackageProject CreateProject(DownloadedInstaller installer, AppTarget target, string? customer)
    {
        var project = new PackageProject
        {
            Name = installer.Manifest?.Name ?? Path.GetFileNameWithoutExtension(installer.Path),
            Version = installer.Manifest?.Version ?? "1.0.0",
            Publisher = installer.Manifest?.Publisher ?? string.Empty,
            CustomerName = customer
        };
        project.Apps.Add(new PackageApp { Key = target.Key });
        return project;
    }

    /// <summary>
    /// Adds the installer to an app of the package. Everything that can fail (reading the MSIX manifest or the MSI)
    /// happens before the package changes.
    /// </summary>
    public PackageComponent AddTo(PackageProject project, DownloadedInstaller installer, AppTarget target,
        Func<string, (string ProductCode, string Version)>? readMsi = null)
    {
        var metadata = installer.Kind == ComponentKind.Msix ? MsixMetadata.Read(installer.Path) : null;
        var product = installer.Kind == ComponentKind.Msi ? readMsi?.Invoke(installer.Path) : null;
        var component = project.AddComponent(installer.Kind, target);
        switch (component)
        {
            case MsiComponent msi:
                msi.MsiPath = installer.Path;
                msi.ProductCode = product?.ProductCode;
                msi.ProductVersion = product?.Version;
                // The per-user properties of a manifest conflict with the ones the User app supplies.
                if (target.Context == InstallContext.System && installer.Manifest?.Custom is { } custom)
                    msi.InstallArguments += " " + custom;
                break;
            case ExeComponent exe:
                exe.ExePath = installer.Path;
                exe.InstallArguments = installer.Manifest?.InstallArguments ?? string.Empty;
                break;
            case MsixComponent msix:
                msix.SelectPackage(installer.Path, metadata!);
                msix.DependencyPaths = Dependencies.Where(IsUsableFramework).ToList();
                break;
        }
        project.MarkDirty();
        return component;
    }

    /// <summary>MSIX dependencies for x86/x64 Windows; the Store download also contains the ARM ones.</summary>
    private static bool IsUsableFramework(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".msix" or ".appx" or ".msixbundle" or ".appxbundle" &&
        !Regex.IsMatch(Path.GetFileNameWithoutExtension(path), "(?<![a-z0-9])arm(64)?(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool HasExtension(string path, string extension) =>
        string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase);
}
