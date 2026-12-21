using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace IntunePrepTool.Core.Prerequisites;

public sealed record InstalledModule(string Name, ToolVersion Version, string Path, ModuleInstallScope Scope);

/// <summary>
/// Finds installed PowerShell modules by scanning the module folders directly.
/// Much faster than starting PowerShell for Get-Module -ListAvailable.
/// </summary>
public sealed partial class PowerShellModuleScanner
{
    private readonly IReadOnlyList<(string Path, ModuleInstallScope Scope)> _roots;

    public PowerShellModuleScanner(IEnumerable<(string Path, ModuleInstallScope Scope)>? roots = null) =>
        _roots = (roots ?? DefaultRoots()).DistinctBy(r => r.Path.TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase).ToList();

    public static IEnumerable<(string, ModuleInstallScope)> DefaultRoots()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        yield return (Path.Combine(programFiles, "WindowsPowerShell", "Modules"), ModuleInstallScope.AllUsers);
        yield return (Path.Combine(documents, "WindowsPowerShell", "Modules"), ModuleInstallScope.CurrentUser);
        yield return (Path.Combine(programFiles, "PowerShell", "Modules"), ModuleInstallScope.AllUsers);
        yield return (Path.Combine(documents, "PowerShell", "Modules"), ModuleInstallScope.CurrentUser);

        // Extra folders from PSModulePath (e.g. custom locations), counted as all users unless under the profile.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var path in (Environment.GetEnvironmentVariable("PSModulePath") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (path.Contains(@"\System32\", StringComparison.OrdinalIgnoreCase)) continue;
            yield return (path, path.StartsWith(profile, StringComparison.OrdinalIgnoreCase) ? ModuleInstallScope.CurrentUser : ModuleInstallScope.AllUsers);
        }
    }

    public IReadOnlyList<InstalledModule> GetInstalled(string moduleName)
    {
        var found = new List<InstalledModule>();
        foreach (var (root, scope) in _roots)
        {
            var moduleDir = Path.Combine(root, moduleName);
            if (!Directory.Exists(moduleDir)) continue;

            try
            {
                // Versioned layout: <root>\<name>\<version>\<name>.psd1
                foreach (var versionDir in Directory.EnumerateDirectories(moduleDir))
                {
                    var version = ToolVersion.TryParse(Path.GetFileName(versionDir));
                    if (version is not null && File.Exists(Path.Combine(versionDir, moduleName + ".psd1")))
                        found.Add(new InstalledModule(moduleName, version, versionDir, scope));
                }

                // Flat layout: <root>\<name>\<name>.psd1 with ModuleVersion inside.
                var flatManifest = Path.Combine(moduleDir, moduleName + ".psd1");
                if (File.Exists(flatManifest) && ReadManifestVersion(flatManifest) is { } flatVersion)
                    found.Add(new InstalledModule(moduleName, flatVersion, moduleDir, scope));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // unreadable folder: ignore
            }
        }

        return found.OrderByDescending(m => m.Version).ToList();
    }

    public InstalledModule? GetHighest(string moduleName) => GetInstalled(moduleName).FirstOrDefault();

    public static ToolVersion? ReadManifestVersion(string psd1Path)
    {
        var match = ManifestVersionPattern().Match(File.ReadAllText(psd1Path));
        return match.Success ? ToolVersion.TryParse(match.Groups["v"].Value) : null;
    }

    [GeneratedRegex(@"ModuleVersion\s*=\s*['""](?<v>[^'""]+)['""]", RegexOptions.IgnoreCase)]
    private static partial Regex ManifestVersionPattern();
}

/// <summary>
/// Builds Import-Module lines that pin the highest installed version, so IntunePrepTool always
/// uses the newest module even when older versions (e.g. installed by 1.x) are still present.
/// </summary>
public static class ModuleImports
{
    public static string ImportLine(PowerShellModuleScanner scanner, string moduleName)
    {
        var highest = scanner.GetHighest(moduleName);
        return highest is null
            ? $"Import-Module -Name '{moduleName}' -ErrorAction Stop"
            : $"Import-Module -Name '{moduleName}' -RequiredVersion '{highest.Version.Text}' -Force -ErrorAction Stop";
    }
}

public static class LocalEnvironment
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    public static bool IsElevated => OperatingSystem.IsWindows() && IsElevatedWindows();

    [SupportedOSPlatform("windows")]
    private static bool IsElevatedWindows()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static string WindowsPowerShellPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>File version of an executable, or null when it does not exist.</summary>
    public static ToolVersion? FileVersion(string path)
    {
        if (!File.Exists(path)) return null;
        var info = FileVersionInfo.GetVersionInfo(path);
        // FileVersion is the clean number; ProductVersion often carries a build hash or branch name.
        return ToolVersion.TryParse(info.FileVersion) ?? ToolVersion.TryParse(info.ProductVersion);
    }

    /// <summary>Runs a command and returns its standard output (null when it cannot be started or times out).</summary>
    public static async Task<string?> RunAndReadAsync(string fileName, string arguments, TimeSpan timeout, CancellationToken ct = default)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (process is null) return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return output;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
    }
}
