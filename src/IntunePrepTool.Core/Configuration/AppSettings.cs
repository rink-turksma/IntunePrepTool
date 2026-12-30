using IntunePrepTool.Core.Prerequisites;
using IntunePrepTool.Core.Library;

namespace IntunePrepTool.Core.Configuration;

/// <summary>General user settings for IntunePrepTool 2.0.</summary>
public sealed class AppSettings
{
    public const int MaxRecentFiles = 10;

    public string? LastCustomer { get; set; }
    public List<string> RecentPackages { get; set; } = [];

    public const string DefaultThemeName = "Fluent.Teal";

    /// <summary>Accent color of the Fluent design (Fluent = Windows accent, Fluent.Teal, Fluent.Blue, ...).</summary>
    public string ThemeName { get; set; } = DefaultThemeName;

    /// <summary>Bumped when the default theme changes, so existing installs move to the new default once.</summary>
    public int ThemeRevision { get; set; }

    public const int CurrentThemeRevision = 2;

    /// <summary>Where PowerShell modules are installed (All users needs admin, Current user does not).</summary>
    public ModuleInstallScope ModuleScope { get; set; } = ModuleInstallScope.AllUsers;

    /// <summary>Check prerequisites (and newer versions) in the background at every start.</summary>
    public bool CheckPrerequisitesAtStartup { get; set; } = true;

    /// <summary>False until the user has seen the prerequisites screen once (first start).</summary>
    public bool PrerequisitesIntroShown { get; set; }

    /// <summary>The user closed the message about this version; a later version is announced again.</summary>
    public string? DismissedUpdate { get; set; }

    /// <summary>Word template for the package documentation (null = the standard template).</summary>
    public string? DocumentTemplate { get; set; }

    public LibraryLocation? Library { get; set; }

    /// <summary>The last choice in the test window: Windows Sandbox instead of this PC.</summary>
    public bool TestInSandbox { get; set; }

    /// <summary>Internet in Windows Sandbox.</summary>
    public bool SandboxNetwork { get; set; } = true;

    public void AddRecent(string path)
    {
        RecentPackages.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentPackages.Insert(0, path);
        if (RecentPackages.Count > MaxRecentFiles)
            RecentPackages.RemoveRange(MaxRecentFiles, RecentPackages.Count - MaxRecentFiles);
    }

    public static AppSettings Load() => JsonFileStore.Load<AppSettings>(AppPaths.SettingsFile);
    public void Save() => JsonFileStore.Save(AppPaths.SettingsFile, this);
}
