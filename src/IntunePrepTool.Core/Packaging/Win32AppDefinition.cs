namespace IntunePrepTool.Core.Packaging;

/// <summary>
/// One Win32 app (= one .intunewin file) produced from a package. A package gives one or more apps:
/// System and/or User, each in 64-bit and/or 32-bit, each with its own source folder, scripts and detection.
/// </summary>
/// <param name="DependsOn">Apps Intune must install first (Intune dependencies with automatic install).</param>
public sealed record Win32AppDefinition(
    AppTarget Target,
    string DisplayName,
    string Version,
    string SourceFolderName,
    IReadOnlyList<PackageComponent> Components,
    IReadOnlyList<AppTarget> DependsOn)
{
    public InstallContext Context => Target.Context;
    public PackageArchitecture Architecture => Target.Architecture;
    public string Key => Target.Key;
    public string CompanyPortalDescription { get; init; } = string.Empty;

    /// <summary>Intune "Device restart behavior".</summary>
    public RestartBehavior RestartBehavior { get; init; } = RestartBehavior.BasedOnReturnCode;

    /// <summary>Detection also accepts a newer registered package version.</summary>
    public bool DetectNewerVersion { get; init; }

    /// <summary>Intune install behavior: System or User.</summary>
    public string InstallBehavior => Context.IntuneInstallBehavior();

    /// <summary>Intune requirement for the operating system architecture.</summary>
    public string ArchitectureRequirement => Architecture.IntuneRequirement();

    /// <summary>Intune "Run script as 32-bit process on 64-bit clients" for the detection script.</summary>
    public bool RunDetectionAs32Bit => Architecture == PackageArchitecture.X86;

    /// <summary>
    /// Windows PowerShell that Intune must start for this app. The Intune Management Extension is a
    /// 32-bit process: "System32" then resolves to the 32-bit PowerShell (SysWOW64) and "Sysnative" to the
    /// 64-bit one. The scripts also check their bitness themselves and relaunch when the command does not match.
    /// </summary>
    public string PowerShellPath => Architecture == PackageArchitecture.X64
        ? @"%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
        : @"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe";

    /// <summary>Install command for the Win32 app in Intune (run from the extracted .intunewin folder).</summary>
    public string? ExternalInstallCommand { get; init; }
    public string? ExternalUninstallCommand { get; init; }
    public string InstallCommand => ExternalInstallCommand ?? Command("install.ps1");

    /// <summary>Uninstall command for the Win32 app in Intune.</summary>
    public string UninstallCommand => ExternalUninstallCommand ?? Command("uninstall.ps1");

    private string Command(string script) => $"{PowerShellPath} -NoProfile -ExecutionPolicy Bypass -File .\\{script}";
}
