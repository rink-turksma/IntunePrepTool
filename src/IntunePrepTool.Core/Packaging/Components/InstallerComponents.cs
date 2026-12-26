namespace IntunePrepTool.Core.Packaging.Components;

public enum MsiLogLevel { Verbose, Status, Off }

public sealed class MsiComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.Msi;

    public string MsiPath { get; set; } = string.Empty;
    public string? MstPath { get; set; }
    public string? MspPath { get; set; }
    public string InstallArguments { get; set; } = "/qn /norestart";
    public string UninstallArguments { get; set; } = "/qn /norestart";

    /// <summary>MSI ProductCode, used for uninstall and detection.</summary>
    public string? ProductCode { get; set; }
    public string? ProductVersion { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DetectProductVersion { get; set; }

    public MsiLogLevel LogLevel { get; set; }

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        foreach (var issue in Required(MsiPath, "MSI file")) yield return issue;
        if (DetectProductVersion && !Version.TryParse(ProductVersion, out _))
            yield return Error("Version detection requires a numeric MSI product version, e.g. 2.4.0.");
        if (Context == InstallContext.User && System.Text.RegularExpressions.Regex.IsMatch(
            InstallArguments, @"(?i)(?:^|\s)(?:ALLUSERS|MSIINSTALLPERUSER)\s*="))
            yield return Error("Remove ALLUSERS and MSIINSTALLPERUSER. User context supplies these automatically.");
        foreach (var (path, extension) in new[] { (MsiPath, ".msi"), (MstPath, ".mst"), (MspPath, ".msp") })
            if (!string.IsNullOrWhiteSpace(path) && !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
                yield return Error($"Expected a {extension} file.");
        if (!Guid.TryParse(ProductCode, out var code) || code == Guid.Empty)
            yield return Error("Choose an MSI or enter a valid ProductCode for uninstall and detection.");
    }
}

public sealed class MsixComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.Msix;

    public string PackagePath { get; set; } = string.Empty;
    public List<string> DependencyPaths { get; set; } = [];
    public string? PackageFamilyName { get; set; }
    public MsixMetadata? Metadata { get; set; }
    public string? MinimumVersion { get; set; }

    public void SelectPackage(string path, MsixMetadata metadata)
    {
        PackagePath = path;
        Metadata = metadata;
        PackageFamilyName = metadata.FamilyName;
        MinimumVersion = metadata.SuggestedMinimum(Context);
    }

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        foreach (var issue in Required(PackagePath, "MSIX file")) yield return issue;
        // Provisioning uses DISM, and a 32-bit DISM cannot service a running 64-bit Windows.
        if (Target.Variant == new AppTarget(InstallContext.System, PackageArchitecture.X86))
            yield return Warning("Provisioning an MSIX from a 32-bit app fails on 64-bit Windows. Change this app to System, 64-bit.");
        if (string.IsNullOrEmpty(PackageFamilyName) ||
            !System.Text.RegularExpressions.Regex.IsMatch(PackageFamilyName, @"\A[A-Za-z0-9.-]+_[a-zA-Z0-9]{13}\z"))
            yield return Error("Enter the package family name, including the 13-character publisher ID.");
        if (Metadata != null && !string.Equals(PackageFamilyName, Metadata.FamilyName, StringComparison.OrdinalIgnoreCase))
            yield return Error("The package family differs from the manifest. Reload the metadata.");
        var available = Metadata?.SuggestedMinimum(Context);
        if (available != null && !MsixMetadata.ValidVersion(available))
            yield return Error("Invalid saved manifest version. Reload the metadata.");
        if (!string.IsNullOrWhiteSpace(MinimumVersion))
        {
            if (!MsixMetadata.ValidVersion(MinimumVersion))
                yield return Error("Enter four version numbers between 0 and 65535, e.g. 2.4.0.0.");
            else if (Version.TryParse(available, out var packaged) && Version.Parse(MinimumVersion) > packaged)
                yield return Error("The minimum version exceeds the selected installer version.");
        }
        foreach (var path in DependencyPaths.Prepend(PackagePath))
            if (!string.IsNullOrWhiteSpace(path) && Path.GetExtension(path).ToLowerInvariant() is not (".msix" or ".appx" or ".msixbundle" or ".appxbundle"))
                yield return Error("Choose an MSIX, Appx or bundle file.");
    }
}

public enum ExeUninstallMode
{
    SameExe,
    OtherExe,
    MsiExec,
    Unconfigured
}

public sealed class ExeComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.Exe;

    public string ExePath { get; set; } = string.Empty;
    public string InstallArguments { get; set; } = string.Empty;
    public ExeUninstallMode UninstallMode { get; set; } = ExeUninstallMode.Unconfigured;
    public string? UninstallExePath { get; set; }
    public string UninstallArguments { get; set; } = string.Empty;
    public string? ProductCode { get; set; }

    public string? DetectionKey { get; set; }
    public string? DetectionView { get; set; }

    public IEnumerable<ValidationIssue> ValidateInstall()
    {
        foreach (var issue in Required(ExePath, "EXE file")) yield return issue;
        if (!string.IsNullOrWhiteSpace(ExePath) && !string.Equals(Path.GetExtension(ExePath), ".exe", StringComparison.OrdinalIgnoreCase))
            yield return Error("Choose an .exe installer.");

        if (string.IsNullOrWhiteSpace(InstallArguments))
            yield return Warning("No install parameters set; the installer may not run unattended.");
    }

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        foreach (var issue in ValidateInstall()) yield return issue;
        if (UninstallMode == ExeUninstallMode.Unconfigured || !Enum.IsDefined(UninstallMode))
            yield return Error("Test install first or configure the uninstall method manually.");
        if (UninstallMode == ExeUninstallMode.SameExe && string.IsNullOrWhiteSpace(UninstallArguments))
            yield return Error("Enter uninstall parameters for the setup EXE.");

        if (UninstallMode == ExeUninstallMode.OtherExe && !Building.UninstallDiscovery.IsInstalledExe(UninstallExePath))
            yield return Error("Enter an absolute path to the installed uninstall EXE without quotes or arguments.");
        if (UninstallMode == ExeUninstallMode.OtherExe && Building.ProfileFolders.IsPersonal(UninstallExePath))
            yield return Warning(@"The uninstall path is in the profile of one user and does not exist on other devices. Use %LOCALAPPDATA%\… or %APPDATA%\… instead.");

        if (UninstallMode == ExeUninstallMode.MsiExec && (!Guid.TryParse(ProductCode, out var code) || code == Guid.Empty))
            yield return Error("Enter a valid MSI product code.");
    }
}

public enum WingetSource
{
    Winget,
    MsStore
}

public sealed class WingetComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.Winget;

    public string PackageId { get; set; } = string.Empty;
    public string? Version { get; set; }

    /// <summary>Detection only looks whether the app is there. Otherwise a given version is the lowest that counts.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DetectAnyVersion { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? MinimumVersion => DetectAnyVersion || string.IsNullOrWhiteSpace(Version) ? null : Version.Trim();
    public string? Locale { get; set; }
    public WingetSource Source { get; set; } = WingetSource.Winget;

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        foreach (var issue in ValidatePackageId(PackageId, Version, "Winget ID")) yield return issue;
        if (!Enum.IsDefined(Source)) yield return Error("Select a WinGet source.");
        if (!string.IsNullOrWhiteSpace(Locale) && !System.Text.RegularExpressions.Regex.IsMatch(Locale, @"\A[A-Za-z]{2,3}(-[a-zA-Z0-9]+)*\z"))
            yield return Error("Enter a locale such as nl-NL.");
    }
}

public sealed class ChocolateyComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.Chocolatey;

    public string PackageId { get; set; } = string.Empty;
    public string? Version { get; set; }

    /// <summary>Detection only looks whether the app is there. Otherwise a given version is the lowest that counts.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DetectAnyVersion { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? MinimumVersion => DetectAnyVersion || string.IsNullOrWhiteSpace(Version) ? null : Version.Trim();
    public string? Params { get; set; }
    public bool AddWeeklyUpdateTask { get; set; }
    public bool AddStartupUpdateTask { get; set; }

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        foreach (var issue in ValidatePackageId(PackageId, Version, "Chocolatey package ID")) yield return issue;
        if (AddWeeklyUpdateTask || AddStartupUpdateTask)
            yield return Error("Use a separate Scheduled task action for Chocolatey updates.");
    }
}
