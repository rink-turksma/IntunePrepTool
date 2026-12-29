using System.Globalization;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Sandbox;

/// <summary>
/// A package with only the settings of an app, for an app that something else installs and updates: the Enterprise App
/// Catalog, WinGet, the Store or another package. The settings then have their own version and do not change with the app.
/// </summary>
public static class SettingsPackage
{
    /// <summary>Saves the changes as a new package in its own folder below <paramref name="parent"/>. Nothing is left behind when it fails.</summary>
    /// <param name="origin">The package that was installed in the Sandbox; it does not change.</param>
    public static (PackageProject Project, IReadOnlyList<CapturedPart> Parts) Create(PackageProject origin, SandboxCapture changes, string resultFolder,
        IReadOnlyList<AppTarget> apps, string parent, Action<Action<CancellationToken>> copy)
    {
        if (changes.MachineCount + changes.UserCount == 0) throw new InvalidOperationException("There are no settings to save.");
        var architecture = CapturedChanges.View(origin, apps);
        var first = new AppTarget(changes.MachineCount > 0 ? InstallContext.System : InstallContext.User, architecture);
        var project = new PackageProject
        {
            Name = $"{origin.Name.Trim()} settings", Publisher = origin.Publisher, CustomerName = origin.CustomerName,
            Description = $"Settings for {origin.Name.Trim()}. Does not install {origin.Name.Trim()} itself."
        };
        project.Apps.Add(new PackageApp { Key = first.Key });
        var directory = "";
        for (var number = 0; ; number++)
        {
            project.Version = $"1.{number.ToString(CultureInfo.InvariantCulture)}";
            if (project.FullName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidOperationException("The package name must form a valid folder name.");
            directory = Path.Combine(Path.GetFullPath(parent), project.FullName);
            if (!Directory.Exists(directory) && !File.Exists(directory)) break;
        }
        Directory.CreateDirectory(directory);
        try
        {
            project.FilePath = Path.Combine(directory, project.FullName + PackageProject.FileExtension);
            var parts = CapturedChanges.Apply(project, changes, resultFolder, [first], (_, _) => true, copy);
            PackageProjectSerializer.Save(project, project.FilePath);
            project.MarkSaved(project.FilePath);
            return (project, parts);
        }
        catch
        {
            try { Directory.Delete(directory, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
