namespace IntunePrepTool.Core.Prerequisites;

public enum PrerequisiteLevel
{
    /// <summary>IntunePrepTool cannot build or upload packages without it.</summary>
    Required,

    /// <summary>Strongly advised; some features do not work without it.</summary>
    Recommended,

    /// <summary>Only needed for a specific feature.</summary>
    Optional
}

public enum PrerequisiteCategory
{
    Tool,
    PowerShellModule,
    WindowsComponent
}

public enum PrerequisiteState
{
    NotChecked,
    Checking,
    Missing,
    UpdateAvailable,
    UpToDate,

    /// <summary>Installed, but the latest version could not be determined (offline, or no version info).</summary>
    Installed,

    /// <summary>Installed, but Windows must restart before it can be used.</summary>
    RestartRequired,

    /// <summary>This device does not meet the requirements; Detail holds the reason.</summary>
    NotSupported,

    /// <summary>The check itself failed.</summary>
    Error
}

public enum ModuleInstallScope
{
    /// <summary>C:\Program Files\WindowsPowerShell\Modules (needs admin, recommended).</summary>
    AllUsers,

    /// <summary>Documents\WindowsPowerShell\Modules (no admin; can be affected by OneDrive folder redirection).</summary>
    CurrentUser
}

/// <summary>Static description of a prerequisite, shown in the prerequisites screen.</summary>
/// <param name="VersionGroup">Modules in the same group are always kept at the same version (e.g. Microsoft Graph).</param>
public sealed record PrerequisiteInfo(
    string Id,
    string Name,
    string Description,
    string UsedFor,
    PrerequisiteLevel Level,
    PrerequisiteCategory Category,
    string? VersionGroup = null);

/// <summary>Result of a check.</summary>
public sealed record PrerequisiteStatus(
    PrerequisiteState State,
    ToolVersion? InstalledVersion = null,
    ToolVersion? LatestVersion = null,
    string? Detail = null,
    string? Location = null)
{
    public static PrerequisiteStatus NotChecked { get; } = new(PrerequisiteState.NotChecked);
    public static PrerequisiteStatus Checking { get; } = new(PrerequisiteState.Checking);

    public bool IsInstalled => State is PrerequisiteState.UpToDate or PrerequisiteState.UpdateAvailable or PrerequisiteState.Installed;

    public bool NeedsAction => State is PrerequisiteState.Missing or PrerequisiteState.UpdateAvailable;

    /// <summary>Builds the status from an installed and a latest version.</summary>
    public static PrerequisiteStatus From(ToolVersion? installed, ToolVersion? latest, string? location = null, string? detail = null)
    {
        if (installed is null)
            return new(PrerequisiteState.Missing, null, latest, detail, location);

        if (latest is null)
            return new(PrerequisiteState.Installed, installed, null, detail ?? "Could not check for a newer version.", location);

        return installed.CompareTo(latest) < 0
            ? new(PrerequisiteState.UpdateAvailable, installed, latest, detail, location)
            : new(PrerequisiteState.UpToDate, installed, latest, detail, location);
    }
}

/// <summary>One action of an install plan.</summary>
public abstract record InstallStep(string Title, bool RequiresAdmin, int Order);

/// <summary>A step executed by Windows PowerShell (steps are merged so there is at most one UAC prompt).</summary>
public sealed record PowerShellInstallStep(string Title, bool RequiresAdmin, int Order, string Script)
    : InstallStep(Title, RequiresAdmin, Order);

/// <summary>A step executed in-process (e.g. a download into the IntunePrepTool tools folder, no admin needed).</summary>
public sealed record DirectInstallStep(string Title, int Order, Func<IProgress<string>, CancellationToken, Task> Run)
    : InstallStep(Title, false, Order);

/// <summary>A PowerShell module to install at an exact version (null = latest from the gallery).</summary>
public sealed record ModuleRequirement(string Name, ToolVersion? Version);
