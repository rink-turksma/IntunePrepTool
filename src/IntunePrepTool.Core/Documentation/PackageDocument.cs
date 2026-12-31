using System.Globalization;
using System.Text.RegularExpressions;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Documentation;

/// <summary>One row of a list in the document, for example an install action.</summary>
public sealed record DocumentItem(string Title, string Type, string Details);

/// <summary>The data of one Win32 app: single fields plus the lists that repeat a table row.</summary>
public sealed record DocumentApp(IReadOnlyDictionary<string, string> Fields, IReadOnlyDictionary<string, IReadOnlyList<DocumentItem>> Lists);

/// <summary>
/// Everything a documentation template can use. Script code and captured data are never included,
/// and values of arguments and registry entries that look like a password or license key are masked.
/// </summary>
public sealed partial class PackageDocument
{
    public static readonly IReadOnlyList<string> PackageFields =
        ["Package.FullName", "Package.Name", "Package.Version", "Package.Publisher", "Package.Description", "Package.Customer", "Package.AppCount", "Document.Date", "Document.Author"];

    public static readonly IReadOnlyList<string> AppFields =
        ["App.Number", "App.Name", "App.Version", "App.Context", "App.Bitness", "App.Requirement", "App.Description", "App.InstallCommand", "App.UninstallCommand",
         "App.Restart", "App.DependsOn", "App.File", "App.Built", "App.IntuneIds"];

    public static readonly IReadOnlyList<string> Lists = ["Install", "Uninstall", "Detection", "Assignment"];
    public static readonly IReadOnlyList<string> ItemFields = ["Number", "Title", "Type", "Details"];

    public IReadOnlyDictionary<string, string> Fields { get; }
    public IReadOnlyList<DocumentApp> Apps { get; }

    public PackageDocument(PackageProject project, string author, DateTime now)
    {
        var apps = project.GetWin32Apps();
        Fields = new Dictionary<string, string>
        {
            ["Package.FullName"] = project.FullName,
            ["Package.Name"] = project.Name,
            ["Package.Version"] = project.Version,
            ["Package.Publisher"] = Or(project.Publisher),
            ["Package.Description"] = Or(project.Description),
            ["Package.Customer"] = Customers.Customer.Named(project.CustomerName) ?? Customers.Customer.AllName,
            ["Package.AppCount"] = apps.Count.ToString(CultureInfo.InvariantCulture),
            ["Document.Date"] = now.ToString("d", CultureInfo.CurrentCulture),
            ["Document.Author"] = author
        };
        Apps = apps.Select((app, index) => Describe(project, app, index + 1)).ToList();
    }

    private static string Or(string? value) => string.IsNullOrWhiteSpace(value) ? "–" : value.Trim();
    private static string File(string? path) => string.IsNullOrWhiteSpace(path) ? "" : Path.GetFileName(path.Replace('\\', '/'));
    private static string Lines(params string?[] lines) => string.Join('\n', lines.Where(l => !string.IsNullOrWhiteSpace(l)));

    private static DocumentApp Describe(PackageProject project, Win32AppDefinition app, int number)
    {
        var entry = project.FindApp(app.Target);
        var fields = new Dictionary<string, string>
        {
            ["App.Number"] = number.ToString(CultureInfo.InvariantCulture),
            ["App.Name"] = app.DisplayName,
            ["App.Version"] = app.Version,
            ["App.Context"] = app.InstallBehavior,
            ["App.Bitness"] = app.Architecture.DisplayName(),
            ["App.Requirement"] = app.ArchitectureRequirement,
            ["App.Description"] = Or(app.CompanyPortalDescription),
            ["App.InstallCommand"] = app.InstallCommand,
            ["App.UninstallCommand"] = app.UninstallCommand,
            ["App.Restart"] = app.RestartBehavior.DisplayName(),
            ["App.DependsOn"] = app.DependsOn.Count == 0 ? "None" : string.Join(", ", app.DependsOn.Select(project.AppName)),
            ["App.File"] = Or(File(entry?.LastIntuneWin)),
            ["App.Built"] = entry?.LastBuildUtc is { } built ? built.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "Not built yet",
            ["App.IntuneIds"] = entry is { IntuneAppIds.Count: > 0 } ? string.Join('\n', entry.IntuneAppIds.Select(i => $"{i.Key}: {i.Value}")) : "Not uploaded"
        };
        var lists = new Dictionary<string, IReadOnlyList<DocumentItem>>
        {
            ["Install"] = Items(app.Components, Install),
            ["Uninstall"] = Items(app.Components.Reverse(), Uninstall),
            ["Detection"] = Items(app.Components, Detection).Prepend(new DocumentItem("Package version", "Registry",
                $"{Building.PackageRegistration.DisplayPath(project, app)}\nVersion = {project.Version}{(app.DetectNewerVersion && Building.PackageRegistration.CanCompare(project.Version) ? " or newer" : "")}")).ToList(),
            ["Assignment"] = entry?.Assignments.SelectMany(t => t.Value.Select(a => new DocumentItem(a.Description, "Assignment", t.Key))).ToList() ?? []
        };
        return new(fields, lists);
    }

    private static List<DocumentItem> Items(IEnumerable<PackageComponent> components, Func<PackageComponent, string> details) =>
        components.Select(c => new DocumentItem(c.Title.Contains(":\\") ? File(c.Title) : c.Title, c.Descriptor.DisplayName, Mask(details(c)))).Where(i => i.Details.Length > 0).ToList();

    private static string Install(PackageComponent component) => component switch
    {
        MsiComponent m => Lines(File(m.MsiPath), m.MstPath is { Length: > 0 } ? "Transform: " + File(m.MstPath) : null,
            m.MspPath is { Length: > 0 } ? "Patch: " + File(m.MspPath) : null, Arguments(m.InstallArguments)),
        ExeComponent e => Lines(File(e.ExePath), Arguments(e.InstallArguments)),
        MsixComponent x => Lines(File(x.PackagePath), x.DependencyPaths.Count > 0 ? "Dependencies: " + string.Join(", ", x.DependencyPaths.Select(File)) : null),
        WingetComponent w => Lines($"{w.PackageId} from {w.Source}", w.Version is { Length: > 0 } ? "Version: " + w.Version : "Latest version", w.Locale is { Length: > 0 } ? "Locale: " + w.Locale : null),
        ChocolateyComponent c => Lines(c.PackageId, c.Version is { Length: > 0 } ? "Version: " + c.Version : "Latest version", c.Params is { Length: > 0 } ? "Package parameters: " + c.Params : null,
            c.AddWeeklyUpdateTask ? "Weekly update task" : null, c.AddStartupUpdateTask ? "Update task at startup" : null),
        PowerShellScriptComponent p => p.HasAction(false) ? "Script: " + (File(p.InstallFileName ?? p.InstallScriptPath) is { Length: > 0 } name ? name : "included in the package") : "",
        RegistryComponent r => Registry(r, false),
        ShortcutComponent s => Lines(s.Shortcuts.Select(l => $"{l.Name} ({l.Location}{(string.IsNullOrWhiteSpace(l.StartMenuFolder) ? "" : "\\" + l.StartMenuFolder)}) → {l.Target}" +
            (string.IsNullOrWhiteSpace(l.Arguments) ? "" : " " + l.Arguments)).ToArray()),
        FileFolderComponent f => Files(f, false),
        ScheduledTaskComponent t => Lines(t.TaskName, t.Description, $"Runs as {(t.RunsAsSignedInUser ? "the signed-in user" : "SYSTEM")}", "Triggers: " + t.Triggers + (t.Time is { } time ? $" at {time:HH\\:mm}" : ""),
            t.Days.Count > 0 ? "Days: " + string.Join(", ", t.Days) : null,
            t.ActionKind == ScheduledTaskActionKind.PowerShellScript ? "Action: PowerShell script in the package" : $"Action: {t.ProgramPath} {t.ProgramArguments}".TrimEnd()),
        _ => ""
    };

    private static string Uninstall(PackageComponent component) => component switch
    {
        MsiComponent m => Lines("Product code " + Or(m.ProductCode), Arguments(m.UninstallArguments)),
        ExeComponent { UninstallMode: ExeUninstallMode.MsiExec } e => Lines("Product code " + Or(e.ProductCode), Arguments(e.UninstallArguments)),
        ExeComponent { UninstallMode: ExeUninstallMode.OtherExe } e => Lines(Or(e.UninstallExePath), Arguments(e.UninstallArguments)),
        ExeComponent { UninstallMode: ExeUninstallMode.SameExe } e => Lines(File(e.ExePath), Arguments(e.UninstallArguments)),
        ExeComponent => "Not configured",
        MsixComponent x => "Removes " + Or(x.PackageFamilyName),
        WingetComponent w => "Removes " + w.PackageId,
        ChocolateyComponent c => "Removes " + c.PackageId,
        PowerShellScriptComponent p => p.HasAction(true) ? "Script: " + (File(p.UninstallFileName ?? p.UninstallScriptPath) is { Length: > 0 } name ? name : "included in the package") : "",
        RegistryComponent r => Registry(r, true),
        ShortcutComponent s => "Removes " + string.Join(", ", s.Shortcuts.Select(l => l.Name)),
        FileFolderComponent f => Files(f, true),
        ScheduledTaskComponent t => "Removes the task " + t.TaskName,
        _ => ""
    };

    private static string Detection(PackageComponent component) => component switch
    {
        MsiComponent m => Lines("MSI product code " + Or(m.ProductCode), m.DetectProductVersion ? $"Version {m.ProductVersion} or later" : null),
        ExeComponent { DetectionKey.Length: > 0 } e => $"Uninstall entry \"{e.DetectionKey}\" in the {(e.DetectionView == "Registry32" ? "32-bit" : "64-bit")} registry",
        ExeComponent => "Marker file written after a successful installation",
        MsixComponent x => Lines("Package family " + Or(x.PackageFamilyName), x.MinimumVersion is { Length: > 0 } ? $"Version {x.MinimumVersion} or later" : null),
        WingetComponent w => $"WinGet lists {w.PackageId} as installed" + (w.MinimumVersion is { } v ? $", version {v} or newer" : ""),
        ChocolateyComponent c => $"Chocolatey has {c.PackageId} installed" + (c.MinimumVersion is { } v ? $", version {v} or newer" : ""),
        PowerShellScriptComponent p => p.HasAction(false) ? "Marker file written after the script succeeded" : "",
        RegistryComponent r => Limit(r.Entries.Where(e => !e.OnUninstall && e.Detection != DetectionRule.None).Select(e =>
            $"{r.Hive}\\{e.KeyPath}" + (e.Action == RegistryAction.RemoveKey ? "" : $" · {(string.IsNullOrEmpty(e.ValueName) ? "(Default)" : e.ValueName)}") +
            (e.Action != RegistryAction.SetValue ? " is removed" : e.Detection == DetectionRule.Exists ? " exists" : " has the installed value")).ToList()),
        ShortcutComponent s => $"{s.Shortcuts.Count} shortcut(s)",
        FileFolderComponent f => Limit(f.Items.Where(i => !i.OnUninstall && i.EffectiveDetection != DetectionRule.None).Select(i =>
            i.DestinationPath + (i.Action == FileFolderAction.Remove ? " is removed" : i.EffectiveDetection == DetectionRule.Content ? " has the content of the package" : " exists")).ToList()),
        ScheduledTaskComponent t => $"Scheduled task {t.TaskName} exists",
        _ => ""
    };

    private static string? Arguments(string? value) => string.IsNullOrWhiteSpace(value) ? null : "Arguments: " + value.Trim();

    // A captured package can have hundreds of rows; the package itself remains the complete source.
    private const int MaxRows = 40;

    private static string Limit(List<string> rows) => string.Join('\n', rows.Take(MaxRows).Append(rows.Count > MaxRows ? $"… and {rows.Count - MaxRows} more" : null).OfType<string>());

    private static string Registry(RegistryComponent registry, bool uninstall) => Limit(registry.Entries.Where(e => e.OnUninstall == uninstall).Select(e =>
    {
        var name = string.IsNullOrEmpty(e.ValueName) ? "(Default)" : e.ValueName;
        var path = $"{registry.Hive}\\{e.KeyPath}";
        if (e.Action != RegistryAction.SetValue) return $"{(e.Action == RegistryAction.RemoveValue ? $"Remove value {path} · {name}" : $"Remove key {path}")}";
        var value = Secret().IsMatch(name) ? "•••" : e.Value.ReplaceLineEndings(" ");
        return $"{path} · {name} = {(value.Length > 120 ? value[..120] + "…" : value)} ({e.ValueKind})";
    }).ToList());

    private static string Files(FileFolderComponent files, bool uninstall)
    {
        var rows = files.Items.Where(i => i.OnUninstall == uninstall).Select(i => i.Action switch
        {
            FileFolderAction.Copy => $"Copy {i.SourcePath} → {i.DestinationPath}{(i.Overwrite ? " (overwrite)" : "")}",
            FileFolderAction.CreateFolder => $"Create {i.DestinationPath}",
            _ => $"Remove {i.DestinationPath}"
        });
        if (uninstall) rows = rows.Concat(files.Items.Where(i => i.RemoveOnUninstall).Select(i => $"Remove {i.DestinationPath}"));
        return Limit(rows.ToList());
    }

    /// <summary>LICENSEKEY=abc, /password:abc and --token abc keep their name, not their value.</summary>
    internal static string Mask(string text) => SecretArgument().Replace(text, "$1•••");

    [GeneratedRegex(@"pass(word|wd|phrase)?|pwd|secret|token|api.?key|licen[sc]e|serial|product.?key|activation|credential|\bpin\b", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();

    [GeneratedRegex(@"((?:^|[\s;/\-""'])[\w.\-]*(?:pass(?:word|wd|phrase)?|pwd|secret|token|api_?key|licen[sc]e(?:_?key)?|serial(?:_?number)?|product_?key|pid_?key|activation(?:_?code)?|credential)[\w]*(?:\s*[=:]\s*|\s+(?![/\-])))(""[^""]*""|'[^']*'|[^\s""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretArgument();
}
