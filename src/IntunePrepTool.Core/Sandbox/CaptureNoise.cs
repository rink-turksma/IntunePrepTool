using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Sandbox;

/// <summary>
/// A new Windows writes a lot by itself in the first minutes. These rules hide that by default,
/// so that the list shows what the app and the user changed. The user can still show everything.
/// </summary>
public static class CaptureNoise
{
    // Below Software\, for both hives.
    private static readonly string[] Keys =
    [
        @"Classes\Local Settings", @"Classes\AppX", @"Classes\ActivatableClasses", @"Classes\PackagedCom", @"Classes\Extensions", "RegisteredApplications", "OpenSSH", "Clients",
        @"Microsoft\Active Setup", @"Microsoft\AppModel", @"Microsoft\AssignedAccess", @"Microsoft\Clipboard", @"Microsoft\Cryptography", @"Microsoft\CTF", @"Microsoft\DataSharing",
        @"Microsoft\Device Association Framework", @"Microsoft\DeviceDirectory", @"Microsoft\DirectX", @"Microsoft\DirectInput", @"Microsoft\Direct3D", @"Microsoft\DusmSvc", @"Microsoft\EdgeUpdate",
        @"Microsoft\EdgeWebView", @"Microsoft\EventSystem", @"Microsoft\GameBar", @"Microsoft\IdentityCRL", @"Microsoft\IdentityStore", @"Microsoft\Input", @"Microsoft\InputPersonalization",
        @"Microsoft\Internet Explorer", @"Microsoft\MSLicensing", @"Microsoft\OnlineProviders", @"Microsoft\PCHC", @"Microsoft\Personalization", @"Microsoft\Phone", @"Microsoft\PolicyManager",
        @"Microsoft\Poom", @"Microsoft\Provisioning", @"Microsoft\RADAR", @"Microsoft\RAS AutoDial", @"Microsoft\RemovalTools", @"Microsoft\SecurityManager", @"Microsoft\Security Center", @"Microsoft\Shared Tools",
        @"Microsoft\SQMClient", @"Microsoft\SystemCertificates", @"Microsoft\EnterpriseCertificates", @"Microsoft\SystemSettings", @"Microsoft\TaskFlowDataEngine", @"Microsoft\Tracing", @"Microsoft\UserData", @"Microsoft\WBEM",
        @"Microsoft\WcmSvc", @"Microsoft\Wlansvc", @"Microsoft\Windows", @"Microsoft\Windows Advanced Threat Protection", @"Microsoft\Windows Defender", @"Microsoft\Windows Defender Security Center", @"Microsoft\Windows NT",
        @"Microsoft\Windows Script Host", @"Microsoft\Windows Search", @"Microsoft\Windows Security Health", @"Microsoft\WindowsRuntime", @"Microsoft\WindowsSelfHost", @"Microsoft\WindowsUpdate", @"Microsoft\XboxLive", @"Policies\Microsoft\SystemCertificates"
    ];

    // Exceptions: here a change is often the setting that the user made.
    private static readonly string[] Keep =
    [
        @"Microsoft\Windows\CurrentVersion\Run", @"Microsoft\Windows\CurrentVersion\RunOnce", @"Microsoft\Windows\CurrentVersion\Policies",
        @"Microsoft\Windows\CurrentVersion\App Paths", @"Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"
    ];

    private static readonly string[] Folders =
    [
        @"AppData\Local\Microsoft", @"AppData\Local\Packages", @"AppData\Local\Temp", @"AppData\Local\CrashDumps", @"AppData\Local\ConnectedDevicesPlatform", @"AppData\Local\D3DSCache",
        @"AppData\Local\PeerDistRepub", @"AppData\Local\Publishers", @"AppData\Local\VirtualStore", @"AppData\Local\IconCache.db", @"AppData\LocalLow\Microsoft", @"AppData\Roaming\Microsoft",
        "Links", "Searches", "Favorites", "Contacts", "Saved Games", "OneDrive", "MicrosoftEdgeBackups", ".IntunePrepTool"
    ];
    private static readonly string[] ProgramData = ["Microsoft", "Package Cache", "Packages", "regid.1991-06.com.microsoft", "SoftwareDistribution", "USOPrivate", "USOShared", "ssh"];
    private static readonly string[] Programs = ["WindowsApps", "Windows Defender", "Windows Defender Advanced Threat Protection", "ModifiableWindowsApps", "PackageManagement", @"Microsoft\Edge", @"Microsoft\EdgeUpdate", @"Microsoft\EdgeWebView", @"Microsoft\EdgeCore", @"Microsoft\Temp"];

    private static readonly HashSet<string> Caches = new(StringComparer.OrdinalIgnoreCase)
        { "Cache", "Caches", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "ShaderCache", "CachedData", "Crashpad", "CrashReports", "Logs", "Log", "Temp", "INetCache" };
    private static readonly string[] Extensions = [".log", ".tmp", ".etl", ".dmp", ".lock", ".log1", ".log2", ".blf", ".regtrans-ms"];

    public static bool Is(RegistryChange change)
    {
        var parts = change.ExportValue.Key.Split('\\', 3); // HKEY_…\Software\rest
        if (parts.Length < 3) return true;
        var key = parts[2];
        if (key.StartsWith(@"WOW6432Node\", StringComparison.OrdinalIgnoreCase)) key = key[12..];
        return Below(key, Keys, prefix: true) && !Below(key, Keep);
    }

    /// <param name="folders">The scanned folders: profile, ProgramData and both Program Files.</param>
    public static bool Is(FileChange change, CaptureFolders folders)
    {
        var path = change.Item.Path;
        string? Relative(string root) => root.Length > 0 && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ? path[(root.Length + 1)..] : null;
        // Creating a folder is part of copying a file into it.
        if (Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return true;
        var relative = Relative(folders.Profile);
        if (relative != null)
        {
            if (relative.StartsWith("NTUSER.", StringComparison.OrdinalIgnoreCase) || Below(relative, Folders)) return true;
        }
        else if ((relative = Relative(folders.ProgramData)) != null)
        {
            if (Below(relative, ProgramData)) return true;
        }
        else if ((relative = Relative(folders.ProgramFiles) ?? Relative(folders.ProgramFilesX86)) != null && Below(relative, Programs)) return true;
        return (relative ?? path).Split('\\').Any(Caches.Contains);
    }

    private static bool Below(string value, string[] roots, bool prefix = false) => roots.Any(root =>
        value.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (value.Length == root.Length || value[root.Length] == '\\' || prefix && root.EndsWith("AppX", StringComparison.Ordinal)));

    /// <summary>Values that only make sense in this Sandbox, such as a path in its user profile.</summary>
    public static bool OnlyHere(RegistryChange change, string userName) => change.After != null &&
        (change.ExportValue.Data.Contains(userName, StringComparison.OrdinalIgnoreCase) ||
         change.ExportValue.Data.Contains(Convert.ToHexString(System.Text.Encoding.Unicode.GetBytes(userName)).Chunk(2).Select(c => new string(c))
             .Aggregate((a, b) => a + "," + b), StringComparison.OrdinalIgnoreCase));
}

public sealed record CaptureFolders(string Profile, string ProgramData, string ProgramFiles, string ProgramFilesX86)
{
    public static CaptureFolders Current() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

    public IEnumerable<string> All => new[] { Profile, ProgramData, ProgramFiles, ProgramFilesX86 }
        .Where(f => f.Length > 0 && Directory.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase);
}
