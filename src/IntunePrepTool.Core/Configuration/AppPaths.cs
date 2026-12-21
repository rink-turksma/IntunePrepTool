namespace IntunePrepTool.Core.Configuration;

/// <summary>
/// Locations of IntunePrepTool settings. Version 1.x used %USERPROFILE%\.IntunePrepTool;
/// 2.0 uses a "2.0" subfolder so both versions can run side by side.
/// </summary>
public static class AppPaths
{
    public static string LegacyRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".IntunePrepTool");

    public static string Root { get; } = Path.Combine(LegacyRoot, "2.0");

    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string CustomersFile => Path.Combine(Root, "customers.json");
    public static string TenantsFile => Path.Combine(Root, "tenants.json");
    /// <summary>Unsaved work of open packages, for recovery after a crash.</summary>
    public static string DraftFolder => Path.Combine(Root, "Drafts");

    public static string LogFolder => Path.Combine(Root, "Logs");

    /// <summary>Tools downloaded by IntunePrepTool (IntuneWinAppUtil.exe, libwebp). Per user, no admin needed.</summary>
    public static string ToolsFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntunePrepTool", "Tools");

    /// <summary>The 1.x customer file, for a future import.</summary>
    public static string LegacyCustomersCsv => Path.Combine(LegacyRoot, "config_customerinfo.csv");

    public static void EnsureCreated() => Directory.CreateDirectory(Root);
}
