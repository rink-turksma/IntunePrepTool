using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Wizard;

namespace IntunePrepTool.Core.Persistence;

/// <summary>A new package with one action. <paramref name="Fill"/> sets the action; <paramref name="Extras"/> are files that go along with it.</summary>
public sealed record NewPackage(ComponentKind Kind, AppTarget Target, string Name, string Version, string Publisher, string? Customer,
    Action<PackageComponent> Fill, IReadOnlyList<string>? Extras = null);

public static class PackageCreation
{
    /// <summary>
    /// Saves a new package in its own folder below <paramref name="parent"/>, with its own copy of the files.
    /// The same rules and defaults as the New package wizard; nothing is left behind when it fails.
    /// </summary>
    public static PackageProject Create(NewPackage package, string parent, CancellationToken token = default, IProgress<string>? progress = null)
    {
        var target = package.Target;
        var state = new PackageWizardState
        {
            SimpleTarget = target, Name = package.Name, Publisher = package.Publisher, Version = package.Version, CustomerName = package.Customer
        };
        state.SetSelected(package.Kind, target, true);
        var project = state.BuildProject();
        var component = project.Components.Single();
        package.Fill(component);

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
            if (package.Extras is { Count: > 0 } extras) PackageSources.ImportFiles(staging, extras, token, progress, flatFiles: true);
            BlockingIo.Run(() => PackageProjectSerializer.Save(project, project.FilePath), token);
            token.ThrowIfCancellationRequested();
            SourceCopy.PublishDirectory(temp, directory, token);
            project.MarkSaved(Path.Combine(directory, folder + PackageProject.FileExtension));
            return project;
        }
        finally { SourceCopy.RemoveStaging(temp, progress); }
    }
}
