using System.Globalization;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Sandbox;

/// <summary>A capture that an AI client asks for. A window of IntunePrepTool runs it, so it does not end with the client.</summary>
/// <param name="NewPackageFolder">Save the changes as a settings package of their own below this folder. Null adds them to the package.</param>
public sealed record CaptureRequest(string Package, string Digest, IReadOnlyList<string> Apps, string? NewPackageFolder = null)
{
    /// <summary>Starts IntunePrepTool.exe with a request file.</summary>
    public const string Option = "--capture-request";

    public const string ResultFile = "result.json", StateFile = "state.txt", StepFile = "step.txt";
}

/// <summary>What was added per app. Only numbers: names and values stay on this PC.</summary>
/// <param name="Package">The new settings package, when one was asked for.</param>
/// <param name="Reason">Why it failed: one of the codes of <see cref="CaptureProblem"/>.</param>
public sealed record CaptureOutcome(string State, IReadOnlyList<CaptureOutcome.App>? Apps = null, string? Package = null, string? Reason = null)
{
    public sealed record App(string Key, bool IsNew, int Registry, int Files);

    public const string Added = "added", Stopped = "stopped", Changed = "packageChanged", AlreadyOpen = "alreadyOpen", Failed = "failed";
}

/// <summary>Why a capture failed. The client gets a code; the full message is on the screen and in a log on this PC.</summary>
public static class CaptureProblem
{
    public const string SandboxClosed = "sandboxClosed", Starting = "couldNotStart", Reading = "couldNotReadChanges", Saving = "couldNotSavePackage", Other = "other";

    public static string LogFile { get; } = Path.Combine(SandboxSession.DefaultRoot, "capture-problem.log");

    /// <summary>Keeps the last problem only. It can hold paths, so it never goes to a client.</summary>
    public static void Log(string reason, Exception problem)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
            File.WriteAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {reason}{Environment.NewLine}{problem}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Where a capture is. The text form goes through a small file, from the Sandbox to the PC and on to the client.</summary>
/// <param name="Proposed">In review: how many changes are selected in the list.</param>
/// <param name="Number">Goes up with every change, so that the same state twice is noticed.</param>
public sealed record CaptureState(string Name, int Proposed = 0, int Number = 0)
{
    /// <summary>The app is being installed, or IntunePrepTool is looking for the changes.</summary>
    public const string Install = "install", Compare = "compare";

    /// <summary>The user has something to do.</summary>
    public const string Setup = "setup", Review = "review", Problem = "problem";

    public const string Stopped = "stopped";

    public bool IsUserTurn => Name is Setup or Review or Problem;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Name}|{Proposed}|{Number}");

    /// <summary>The software in the Sandbox could write anything here.</summary>
    public static CaptureState? Parse(string? text) =>
        text?.Split('|') is [Install or Compare or Setup or Review or Problem or Stopped, var proposed, var number] parts &&
        int.TryParse(proposed, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? new(parts[0], p, n) : null;

    public static CaptureState? Read(string folder) => Parse(SandboxChannel.ReadText(Path.Combine(folder, CaptureRequest.StateFile), 40));

    public void Write(string folder)
    {
        // The other side reads this file at the same time; a missed state would leave it waiting.
        for (var i = 0; ; i++)
            try { File.WriteAllText(Path.Combine(folder, CaptureRequest.StateFile), ToString()); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == 20) return;
                Thread.Sleep(25);
            }
    }
}

/// <summary>What the user says in the chat, on its way to the Sandbox. It does the same as the button there.</summary>
public sealed record CaptureStep(string Name, int Number)
{
    /// <summary>Show my changes, and Add to package.</summary>
    public const string Show = "show", Add = "add";

    public void Write(string folder)
    {
        var file = Path.Combine(folder, CaptureRequest.StepFile);
        File.WriteAllText(file + ".tmp", $"{Name}|{Number.ToString(CultureInfo.InvariantCulture)}");
        File.Move(file + ".tmp", file, true);
    }

    public static CaptureStep? Read(string folder) =>
        SandboxChannel.ReadText(Path.Combine(folder, CaptureRequest.StepFile), 20)?.Split('|') is [Show or Add, var number] parts &&
        int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? new(parts[0], n) : null;
}

/// <summary>One part of a capture in the package.</summary>
public sealed record CapturedPart(AppTarget Target, bool NewApp, int Registry, int Files, PackageComponent Component);

public static class CapturedChanges
{
    /// <summary>The architecture for settings of the computer: the one of the System app.</summary>
    public static PackageArchitecture View(PackageProject project, IReadOnlyList<AppTarget> apps) =>
        Target(project, apps, InstallContext.System)?.Architecture ?? PackageArchitecture.X64;

    private static AppTarget? Target(PackageProject project, IReadOnlyList<AppTarget> apps, InstallContext context) =>
        apps.Concat(project.Targets).Where(t => t.Context == context).Select(t => (AppTarget?)t).FirstOrDefault();

    /// <summary>
    /// Adds the chosen changes to the package: those of the computer to the System app, those of the user to the User app.
    /// </summary>
    /// <param name="apps">The apps that were installed in the Sandbox; they go first.</param>
    /// <param name="addApp">Whether to add an app for this number of changes when the package has none for that context.</param>
    /// <param name="copy">Runs the copying of files, for example with a wait window.</param>
    public static IReadOnlyList<CapturedPart> Apply(PackageProject project, SandboxCapture changes, string resultFolder, IReadOnlyList<AppTarget> apps,
        Func<InstallContext, int, bool> addApp, Action<Action<CancellationToken>> copy)
    {
        var view = View(project, apps);
        var parts = new List<CapturedPart>();
        foreach (var (user, registry, files) in new[] { (false, changes.MachineRegistry, changes.MachineFiles), (true, changes.UserRegistry, changes.UserFiles) })
        {
            if (registry.Count + files.Count == 0) continue;
            var context = user ? InstallContext.User : InstallContext.System;
            var added = false;
            if (Target(project, apps, context) is not { } target)
            {
                if (!addApp(context, registry.Count + files.Count)) continue;
                target = project.AddApp(new AppTarget(context, view)).Target;
                added = true;
            }
            PackageComponent? last = null;
            if (files.Any(f => f.Action == FileFolderAction.Copy))
            {
                var source = project.SourceFolderFor(target) ?? PackageSources.DefaultFolder(project, target);
                copy(ct => SandboxCapture.ImportFiles(resultFolder, user, files, source, ct));
                project.SetSourceFolder(target, source);
            }
            if (files.Count > 0)
            {
                var component = (FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, target);
                component.Items.AddRange(files);
                last = component;
            }
            if (registry.Count > 0)
            {
                var component = (RegistryComponent)project.AddComponent(ComponentKind.Registry, target);
                component.Entries.AddRange(registry);
                last = component;
            }
            parts.Add(new(target, added, registry.Count, files.Count, last!));
        }
        if (parts.Count > 0) project.MarkDirty();
        return parts;
    }
}
