namespace IntunePrepTool.Core.Packaging.Components;

public sealed class PowerShellScriptComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.PowerShellScript;

    public string InstallScriptPath { get; set; } = string.Empty;
    public string? UninstallScriptPath { get; set; }
    public string InstallCode { get; set; } = string.Empty;
    public string UninstallCode { get; set; } = string.Empty;
    public string? InstallFileName { get; set; }
    public string? UninstallFileName { get; set; }
    internal int Number { get; set; } = 1;
    internal string AutoName => new[] { InstallFileName, InstallScriptPath, UninstallFileName, UninstallScriptPath }
        .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFileName(p!)).FirstOrDefault() ?? $"PowerShell script {Number}";
    public bool Force64BitPowerShell { get; set; } = true;

    public bool HasAction(bool uninstall) =>
        !string.IsNullOrWhiteSpace(uninstall ? UninstallCode : InstallCode) ||
        !string.IsNullOrWhiteSpace(uninstall ? UninstallScriptPath : InstallScriptPath);

    public void SetCode(bool uninstall, string code)
    {
        if (uninstall)
        {
            UninstallCode = code;
            UninstallScriptPath = null;
            if (string.IsNullOrWhiteSpace(code)) UninstallFileName = null;
        }
        else
        {
            InstallCode = code;
            InstallScriptPath = string.Empty;
            if (string.IsNullOrWhiteSpace(code)) InstallFileName = null;
        }
    }

    public static string ReadScript(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".ps1", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a PowerShell script (.ps1).");
        using var reader = new StreamReader(path, new System.Text.UTF8Encoding(false, true), true);
        var text = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0'))
            throw new InvalidDataException("Choose a non-empty PowerShell text file.");
        return text;
    }

    public string GetCode(bool uninstall)
    {
        var text = uninstall ? UninstallCode : InstallCode;
        if (!string.IsNullOrWhiteSpace(text)) return text;
        var path = uninstall ? UninstallScriptPath : InstallScriptPath;
        return string.IsNullOrWhiteSpace(path) ? "" : ReadScript(path);
    }

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        if (!HasAction(false) && !HasAction(true))
            yield return Error("Add an install script, an uninstall script, or both.");
        foreach (var path in new[] { InstallScriptPath, UninstallScriptPath })
            if (!string.IsNullOrWhiteSpace(path) && !string.Equals(Path.GetExtension(path), ".ps1", StringComparison.OrdinalIgnoreCase))
                yield return Error("PowerShell files must use the .ps1 extension.");
    }
}

[Flags]
public enum ScheduledTaskTrigger
{
    None = 0,
    AtStartup = 1,
    AtLogon = 2,
    Daily = 4,
    Weekly = 8
}

/// <summary>What the scheduled task starts.</summary>
public enum ScheduledTaskActionKind
{
    /// <summary>PowerShell code stored in the package; installed as a protected .ps1 on the device.</summary>
    PowerShellScript,

    /// <summary>An existing program on the device, e.g. a file installed by an earlier action.</summary>
    Program
}

/// <summary>Account a scheduled task of the System app runs as.</summary>
public enum ScheduledTaskRunAs
{
    /// <summary>LocalSystem with highest privileges.</summary>
    System,

    /// <summary>The signed-in user (Users group, limited rights). Created once by the System app for every user.</summary>
    SignedInUsers
}

/// <summary>
/// A scheduled task created by the package. In the System app the task is machine-wide and runs as SYSTEM
/// or as every signed-in user (like 1.x). In the User app the task is registered for the installing user only.
/// </summary>
public sealed class ScheduledTaskComponent : PackageComponent
{
    private static readonly char[] InvalidNameChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    public override ComponentKind Kind => ComponentKind.ScheduledTask;

    public string TaskName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    public ScheduledTaskActionKind ActionKind { get; set; } = ScheduledTaskActionKind.PowerShellScript;

    /// <summary>PowerShell code the task runs (stored in the package).</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>File name of an imported .ps1 (information only; the code is embedded).</summary>
    public string? ImportedFileName { get; set; }

    /// <summary>Program the task starts; environment variables are expanded by Task Scheduler.</summary>
    public string ProgramPath { get; set; } = string.Empty;
    public string ProgramArguments { get; set; } = string.Empty;

    /// <summary>Only used in the System app.</summary>
    public ScheduledTaskRunAs RunAs { get; set; } = ScheduledTaskRunAs.System;

    public ScheduledTaskTrigger Triggers { get; set; } = ScheduledTaskTrigger.None;

    /// <summary>Time of the daily and weekly triggers (device local time).</summary>
    public TimeOnly? Time { get; set; }

    /// <summary>Days of the weekly trigger.</summary>
    public List<DayOfWeek> Days { get; set; } = [];

    /// <summary>Starts the task once at the end of the installation.</summary>
    public bool RunAfterInstall { get; set; }

    /// <summary>Stop the task when it runs longer than this (0 = no limit).</summary>
    public int TimeLimitMinutes { get; set; } = 120;

    /// <summary>Schema 1: script path (never configurable). Read for compatibility only.</summary>
    public string? ScriptPath { get; set; }

    /// <summary>Task folder in Task Scheduler for tasks of the System app.</summary>
    public const string TaskFolder = "\\IntunePrepTool\\";

    public bool IsSystem => Context == InstallContext.System;

    /// <summary>Effective account: the User app always runs as the installing user.</summary>
    public bool RunsAsSignedInUser => !IsSystem || RunAs == ScheduledTaskRunAs.SignedInUsers;

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        var name = TaskName.Trim();
        if (name.Length == 0)
            yield return Error("Task name is required.");
        else if (name.IndexOfAny(InvalidNameChars) >= 0 || name.Any(char.IsControl))
            yield return Error("The task name cannot contain \\ / : * ? \" < > |");

        if (ActionKind == ScheduledTaskActionKind.PowerShellScript && string.IsNullOrWhiteSpace(Code))
            yield return Error("Enter or import the PowerShell code the task runs.");
        if (ActionKind == ScheduledTaskActionKind.Program && string.IsNullOrWhiteSpace(ProgramPath))
            yield return Error("Enter the program the task starts.");
        if (ActionKind == ScheduledTaskActionKind.Program && ProgramPath.Trim().StartsWith('"'))
            yield return Error("Enter the program path without quotes; put parameters under Arguments.");

        if (Triggers == ScheduledTaskTrigger.None)
            yield return Error("Choose at least one trigger.");

        if (Triggers.HasFlag(ScheduledTaskTrigger.AtStartup) && RunsAsSignedInUser)
            yield return Error("'At startup' needs a task that runs as SYSTEM (no user is signed in yet).");

        if ((Triggers.HasFlag(ScheduledTaskTrigger.Daily) || Triggers.HasFlag(ScheduledTaskTrigger.Weekly)) && Time is null)
            yield return Error("A daily or weekly trigger needs a time.");

        if (Triggers.HasFlag(ScheduledTaskTrigger.Weekly) && Days.Count == 0)
            yield return Error("A weekly trigger needs at least one day.");

        if (TimeLimitMinutes < 0)
            yield return Error("The time limit cannot be negative.");
    }
}
