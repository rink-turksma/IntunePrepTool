using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Wizard;

namespace IntunePrepTool.Core.Persistence;

public static class PackageCreation
{
    /// <summary>
    /// Saves a new package with one MSI in its own folder below <paramref name="parent"/>, with its own copy of the MSI.
    /// The same rules and defaults as the New package wizard; nothing is left behind when it fails.
    /// </summary>
    public static PackageProject FromMsi(string msi, MsiMetadata data, string parent, AppTarget target, string? customer,
        string? name = null, string? version = null, CancellationToken token = default, IProgress<string>? progress = null)
    {
        var state = new PackageWizardState
        {
            SimpleTarget = target, Name = string.IsNullOrWhiteSpace(name) ? data.Name : name, Publisher = data.Manufacturer,
            Version = string.IsNullOrWhiteSpace(version) ? data.Version : version, CustomerName = customer
        };
        state.SetSelected(ComponentKind.Msi, target, true);
        var project = state.BuildProject();
        var component = project.Components.OfType<MsiComponent>().Single();
        component.MsiPath = msi;
        component.ProductCode = data.Code;
        component.ProductVersion = data.Version;

        var folder = project.FullName.Trim();
        if (folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || folder.EndsWith('.'))
            throw new InvalidOperationException("The package name and version must form a valid folder name.");
        var directory = Path.Combine(Path.GetFullPath(parent), folder);
        SourceCopy.RemoveLeftovers(parent, token);
        if (BlockingIo.Run(() => Directory.Exists(directory) || File.Exists(directory), token))
            throw new IOException("A package with this name and version already exists.");
        var temp = Directory.CreateDirectory(Path.Combine(parent, $".ipt-update-{Guid.NewGuid():N}")).FullName;
        try
        {
            project.FilePath = Path.Combine(temp, folder + PackageProject.FileExtension);
            var relative = Path.Combine(folder + ".sources", project.SourceFolderName(target), "source");
            var staging = Directory.CreateDirectory(Path.Combine(temp, relative)).FullName;
            PackageSources.PrepareUpdate(project, component, null, staging, Path.Combine(directory, relative), token, progress);
            BlockingIo.Run(() => PackageProjectSerializer.Save(project, project.FilePath), token);
            token.ThrowIfCancellationRequested();
            SourceCopy.PublishDirectory(temp, directory, token);
            project.MarkSaved(Path.Combine(directory, folder + PackageProject.FileExtension));
            return project;
        }
        finally { SourceCopy.RemoveStaging(temp, progress); }
    }
}
