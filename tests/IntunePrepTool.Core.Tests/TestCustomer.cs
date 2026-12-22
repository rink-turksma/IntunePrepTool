namespace IntunePrepTool.Core.Tests;

/// <summary>
/// Scripts that really run register their version in HKCU. A unique customer keeps tests that run at the same time apart,
/// and nothing stays behind on the PC afterwards.
/// </summary>
internal static class TestCustomer
{
    private static readonly string Prefix = $"IptTest-{Environment.ProcessId}-";

    static TestCustomer() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        if (!OperatingSystem.IsWindows()) return;
        using var software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("SOFTWARE", true);
        foreach (var name in software?.GetSubKeyNames().Where(n => n.StartsWith("Intune_" + Prefix, StringComparison.Ordinal)) ?? [])
            software!.DeleteSubKeyTree(name, false);
    };

    public static string New() => Prefix + Guid.NewGuid().ToString("N");
}
