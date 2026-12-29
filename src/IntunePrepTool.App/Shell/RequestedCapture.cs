using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IntunePrepTool.App.UI;
using IntunePrepTool.App.Views;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Sandbox;

namespace IntunePrepTool.App.Shell;

/// <summary>
/// A capture for an AI client. The user sets up the app in the Sandbox and is told in the chat what to do. This window
/// does the work and saves the package, also when the client was closed in the meantime.
/// </summary>
internal static class RequestedCapture
{
    public static void Run(AppServices services, string file)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var request = JsonSerializer.Deserialize<CaptureRequest>(File.ReadAllText(file)) ?? throw new InvalidDataException("The capture request is empty.");
        var outcome = Open(services, request, folder, form => form.ShowDialog());
        try { File.WriteAllText(Path.Combine(folder, CaptureRequest.ResultFile), JsonSerializer.Serialize(outcome)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the client stopped waiting
    }

    internal static CaptureOutcome Open(AppServices services, CaptureRequest request, string folder, Func<CaptureInSandboxForm, DialogResult> show)
    {
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(request.Package).ToUpperInvariant())));
        using var single = new Mutex(false, "IntunePrepTool-capture-" + name);
        try { if (!single.WaitOne(0)) return new(CaptureOutcome.AlreadyOpen); }
        catch (AbandonedMutexException) { }
        var saving = false;
        try
        {
            if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(request.Package))) != request.Digest) return new(CaptureOutcome.Changed);
            var project = PackageProjectSerializer.Load(request.Package);
            var apps = project.GetWin32Apps().Where(a => request.Apps.Contains(a.Key)).ToList();
            if (apps.Count == 0) return new(CaptureOutcome.Changed);
            foreach (var app in apps) PackageBuild.Validate(project, app, installTest: true);
            var root = PackageBuild.NewFolder(project) + "-capture";
            var generator = PackageBuild.Generator(project, services.Customers);
            var generated = WaitForm.Run(null, $"Preparing {project.FullName}",
                ct => apps.Select(a => generator.Generate(project, a, root, a.Components.Any(c => c is ExeComponent), ct, null)).ToList());
            var targets = apps.Select(a => a.Target).ToList();
            using var form = new CaptureInSandboxForm(generated, services.Settings, CapturedChanges.View(project, targets), folder);
            if (show(form) != DialogResult.OK || form.Result is not { } changes || form.Session is not { } sandbox)
                return form.Failed ? new(CaptureOutcome.Failed, Reason: form.Reason) : new(CaptureOutcome.Stopped);
            saving = true;
            sandbox.Close();
            // The editor can have saved the package while the user was busy: add to what is there now.
            project = PackageProjectSerializer.Load(request.Package);
            IReadOnlyList<CaptureOutcome.App> Count(IEnumerable<CapturedPart> added, bool isNew) =>
                [.. added.Select(p => new CaptureOutcome.App(p.Target.Key, isNew && p.NewApp, p.Registry, p.Files))];
            if (request.NewPackageFolder is { } parent)
            {
                var (settings, saved) = SettingsPackage.Create(project, changes, sandbox.ResultFolder, targets, parent,
                    copy => WaitForm.Run(null, "Saving the settings package…", copy));
                return new(CaptureOutcome.Added, Count(saved, false), settings.FilePath);
            }
            // The user chose these changes and waits in the chat, so a missing app is added and reported there.
            var parts = CapturedChanges.Apply(project, changes, sandbox.ResultFolder, [.. targets.Where(project.Targets.Contains)], (_, _) => true,
                copy => WaitForm.Run(null, "Adding the captured files to the package…", copy));
            if (parts.Count == 0) return new(CaptureOutcome.Stopped);
            PackageProjectSerializer.Save(project, request.Package);
            return new(CaptureOutcome.Added, Count(parts, true));
        }
        catch (OperationCanceledException) { return new(CaptureOutcome.Stopped); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException or NotSupportedException)
        {
            var reason = saving ? CaptureProblem.Saving : CaptureProblem.Starting;
            CaptureProblem.Log(reason, ex);
            new CaptureState(CaptureState.Problem, 0, int.MaxValue).Write(folder);
            MessageBox.Show(ex.Message, "Capture in Windows Sandbox", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return new(CaptureOutcome.Failed, Reason: reason);
        }
        finally { single.ReleaseMutex(); }
    }
}
