using System.Globalization;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Building;

/// <summary>The .intunewin of one Win32 app, with the fingerprint of what went into it.</summary>
public sealed record BuiltApp(Win32AppDefinition App, string File, string Fingerprint, string SourceFolder);

/// <summary>The steps of Create .intunewin, shared by the editor and the local MCP server.</summary>
public static class PackageBuild
{
    /// <summary>A new folder next to the package file, named after the time.</summary>
    public static string NewFolder(PackageProject project) =>
        Path.Combine(Path.GetDirectoryName(project.FilePath!)!, Path.GetFileNameWithoutExtension(project.FilePath) + ".build",
            DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));

    public static ScriptGenerator Generator(PackageProject project, ICustomerRepository customers)
    {
        // A customer that this PC does not know gets the log folders of everyone.
        var customer = customers.For(project.CustomerName) ?? customers.Default;
        return new ScriptGenerator(customer.SystemLogFolder) { UserLogFolder = customer.UserLogFolder };
    }

    public static void Validate(PackageProject project, Win32AppDefinition app, bool installTest)
    {
        var error = project.Validate().FirstOrDefault(i => i.ComponentId is null && i.Severity == ValidationSeverity.Error);
        if (error != null) throw new InvalidOperationException(error.Message);
        foreach (var component in app.Components)
        {
            var problem = ScriptGenerator.Issues(component, installTest).FirstOrDefault(i => i.Severity == ValidationSeverity.Error);
            if (problem != null) throw new InvalidOperationException($"{app.DisplayName} – {component.Title}: {problem.Message}");
        }
    }

    public static async Task<BuiltApp> BuildAsync(PackageProject project, Win32AppDefinition app, string root, ScriptGenerator generator,
        IIntuneWinBuilder builder, IProgress<string>? progress, CancellationToken ct)
    {
        var inputs = await Task.Run(() => BuildFingerprint.Inputs(project, app, ct), ct).ConfigureAwait(false);
        var generated = await Task.Run(() => generator.Generate(project, app, root, false, ct, progress), ct).ConfigureAwait(false);
        progress?.Report($"Scripts generated in {generated.SourceFolder}");
        var output = Path.Combine(root, app.SourceFolderName, "output");
        var file = await builder.BuildAsync(generated.SourceFolder, "install.ps1", output, progress, ct).ConfigureAwait(false);
        var fingerprint = await Task.Run(() =>
        {
            if (inputs != BuildFingerprint.Inputs(project, app, ct))
                throw new IOException("Sources changed during packaging. Build this app again.");
            return BuildFingerprint.Complete(inputs, file, generated.DetectionScript, ct);
        }, ct).ConfigureAwait(false);
        return new BuiltApp(app, file, fingerprint, generated.SourceFolder);
    }

    /// <summary>Stores the builds in the package, for the upload. The caller saves the package.</summary>
    public static void Record(PackageProject project, IEnumerable<BuiltApp> builds)
    {
        foreach (var build in builds)
        {
            if (project.FindApp(build.App.Target) is not { } entry) continue;
            entry.LastIntuneWin = build.File;
            entry.LastBuildUtc = DateTime.UtcNow;
            entry.LastBuildFingerprint = build.Fingerprint;
        }
        project.MarkDirty();
    }
}
