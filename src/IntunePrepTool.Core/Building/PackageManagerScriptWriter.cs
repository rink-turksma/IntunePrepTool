using System.Text.RegularExpressions;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using static IntunePrepTool.Core.Building.ScriptBuilder;

namespace IntunePrepTool.Core.Building;

internal sealed class PackageManagerScriptWriter(ComponentKind kind) : IComponentScriptWriter
{
    public ComponentKind Kind => kind;
    public IEnumerable<string> GetSourceFiles(PackageComponent component) => [];
    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        if (component is WingetComponent winget) RunWinget(script, winget, "install");
        else InstallChocolatey(script, (ChocolateyComponent)component);
    }

    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        if (component is WingetComponent winget) RunWinget(script, winget, "uninstall");
        else UninstallChocolatey(script, (ChocolateyComponent)component);
    }

    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        if (component is WingetComponent winget) DetectWinget(script, winget);
        else DetectChocolatey(script, (ChocolateyComponent)component);
    }

    /// <summary>Compares versions such as 2.10.1, v3.0, 1.1.1w and 2.0-beta. $null when that is not possible.</summary>
    private static void WriteCompare(ScriptBuilder script) => script
        .Line("function Test-PackageVersion([string]$Installed, [string]$Minimum) {")
        .Line("    if ($Installed -eq $Minimum) { return $true }")
        .Line(@"    $pattern = '^[vV]?(\d+(?:\.\d+)*)([^+]*)'")
        .Line("    $a = [regex]::Match($Installed, $pattern)")
        .Line("    $b = [regex]::Match($Minimum, $pattern)")
        .Line("    if (-not $a.Success -or -not $b.Success) { return $null }")
        .Line("    $x = $a.Groups[1].Value.Split('.')")
        .Line("    $y = $b.Groups[1].Value.Split('.')")
        .Line("    for ($i = 0; $i -lt [Math]::Max($x.Length, $y.Length); $i++) {")
        .Line("        $p = [bigint]0; if ($i -lt $x.Length) { $p = [bigint]::Parse($x[$i]) }")
        .Line("        $q = [bigint]0; if ($i -lt $y.Length) { $q = [bigint]::Parse($y[$i]) }")
        .Line("        if ($p -ne $q) { return ($p -gt $q) }")
        .Line("    }")
        .Line("    $s = $a.Groups[2].Value")
        .Line("    $t = $b.Groups[2].Value")
        .Line("    if ($s -eq $t) { return $true }")
        .Line("    # 2.0-beta comes before 2.0, and 1.1.1w after 1.1.1.")
        .Line("    if (-not $s) { return $t.StartsWith('-') }")
        .Line("    if (-not $t) { return (-not $s.StartsWith('-')) }")
        .Line("    return $null")
        .Line("}");

    internal static void ResolveWinget(ScriptBuilder script, InstallContext context) =>
        script.Line("$manager = (Get-Command winget.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source")
                .Line("if (-not $manager) {")
                .Line(context == InstallContext.System
                    ? "    $installer = Get-AppxPackage -AllUsers -Name Microsoft.DesktopAppInstaller | Sort-Object Version -Descending | Select-Object -First 1"
                    : "    $installer = Get-AppxPackage -Name Microsoft.DesktopAppInstaller | Sort-Object Version -Descending | Select-Object -First 1")
                .Line("    if ($installer) { $manager = Join-Path $installer.InstallLocation 'winget.exe' }")
                .Line("}");

    private static void RequireManager(ScriptBuilder script, ComponentKind kind) =>
        script.Line($"if (-not $manager -or -not [IO.File]::Exists($manager)) {{ throw '{kind} is required on the device.' }}");

    private static void RunWinget(ScriptBuilder script, WingetComponent winget, string operation)
    {
        ResolveWinget(script, winget.Context);
        var args = WingetArguments(winget, operation);
        args.Add("--silent");
        if (operation == "install")
        {
            args.Add("--accept-package-agreements");
            if (!string.IsNullOrWhiteSpace(winget.Version)) args.AddRange(["--version", winget.Version.Trim()]);
            if (!string.IsNullOrWhiteSpace(winget.Locale)) args.AddRange(["--locale", winget.Locale]);
        }
        RequireManager(script, winget.Kind);
        script.Line($"$managerArgs = @({string.Join(", ", args.Select(Quote))})")
            .Line("& $manager @managerArgs")
            .Line("if ($LASTEXITCODE -in @(3010, -1978334967, -1978334965)) { $restartRequired = $true }");
        // Codes of WinGet: no applicable update, already installed, another or a newer version installed; and nothing found to remove.
        script.Line(operation == "install"
            ? "elseif ($LASTEXITCODE -in @(-1978335189, -1978335135, -1978334963, -1978334962)) { Write-Output 'WinGet: the app is installed already.' }"
            : "elseif ($LASTEXITCODE -eq -1978335212) { Write-Output 'WinGet: the app is not installed.' }")
            .Line("elseif ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }");
    }

    private static List<string> WingetArguments(WingetComponent winget, string operation) =>
    [
        operation, "--id", winget.PackageId, "--exact", "--scope", winget.Context == InstallContext.System ? "machine" : "user",
        "--source", winget.Source == WingetSource.MsStore ? "msstore" : "winget", "--accept-source-agreements", "--disable-interactivity"
    ];

    private static void DetectWinget(ScriptBuilder script, WingetComponent winget)
    {
        ResolveWinget(script, winget.Context);
        RequireManager(script, winget.Kind);
        script.Line($"$managerArgs = @({string.Join(", ", WingetArguments(winget, "list").Select(Quote))})")
            .Line("$listing = @(& $manager @managerArgs)")
            .Line("if ($LASTEXITCODE -ne 0) { Exit-NotDetected }");
        if (winget.MinimumVersion is not { } minimum) return;
        // The table has translated headers, so look for the version behind the ID. WinGet writes "< 2.0" or "> 2.0" when it only
        // knows a limit, and Unknown when it knows nothing. The app then counts as installed: it is there, and a new installation changes nothing.
        WriteCompare(script);
        script.Line($"$minimumVersion = {Quote(minimum)}")
            .Line($"$row = $listing | Select-String -Pattern {Quote(@"(?:^|\s)" + Regex.Escape(winget.PackageId) + @"\s+([<>]?)\s*(\S+)")} | Select-Object -Last 1")
            .Line("if ($row) {")
            .Line("    $limit = $row.Matches[0].Groups[1].Value")
            .Line("    $installedVersion = $row.Matches[0].Groups[2].Value")
            .Line("    $older = if ($limit -eq '<') { (Test-PackageVersion $minimumVersion $installedVersion) -eq $true }")
            .Line("        elseif ($limit -eq '>') { $false }")
            .Line("        else { (Test-PackageVersion $installedVersion $minimumVersion) -eq $false }")
            .Line("    if ($older) { $check += \" (version $limit$installedVersion, needs $minimumVersion)\"; Exit-NotDetected }")
            .Line("}");
    }

    /// <summary>
    /// Reads what Chocolatey keeps on disk. "choco list" of version 1 searches the online catalog, and version 2 does not accept
    /// the option that prevents this.
    /// </summary>
    private static void FindChocolatey(ScriptBuilder script, ChocolateyComponent package) =>
        script.Line("$chocoRoot = if ($env:ChocolateyInstall) { $env:ChocolateyInstall } else { Join-Path $env:ProgramData 'chocolatey' }")
            .Line($"$nuspec = [IO.Path]::Combine($chocoRoot, 'lib', {Quote(package.PackageId)}, {Quote(package.PackageId + ".nuspec")})")
            .Line("$installedVersion = $null")
            .Line("if ([IO.File]::Exists($nuspec)) { $installedVersion = [string]([xml][IO.File]::ReadAllText($nuspec)).package.metadata.version }");

    private static void DetectChocolatey(ScriptBuilder script, ChocolateyComponent package)
    {
        FindChocolatey(script, package);
        script.Line("if (-not $installedVersion) { Exit-NotDetected }");
        if (package.MinimumVersion is not { } minimum) return;
        WriteCompare(script);
        script.Line($"$minimumVersion = {Quote(minimum)}")
            .Line("if ((Test-PackageVersion $installedVersion $minimumVersion) -eq $false) { $check += \" (version $installedVersion, needs $minimumVersion)\"; Exit-NotDetected }");
    }

    private static void InstallChocolatey(ScriptBuilder script, ChocolateyComponent package)
    {
        var args = new List<string> { package.PackageId, "--yes", "--no-progress" };
        if (!string.IsNullOrWhiteSpace(package.Version)) args.Add("--version=" + package.Version.Trim());
        if (!string.IsNullOrWhiteSpace(package.Params)) args.Add("--params=" + InstallerArguments.SingleLine(package.Params));
        FindChocolatey(script, package);
        script.Line("$manager = [IO.Path]::Combine($chocoRoot, 'bin', 'choco.exe')");
        RequireManager(script, package.Kind);
        // "choco install" leaves an older version alone and reports success.
        script.Line("$operation = 'install'");
        if (!string.IsNullOrWhiteSpace(package.Version))
        {
            WriteCompare(script);
            script.Line($"if ($installedVersion) {{ $operation = if ((Test-PackageVersion $installedVersion {Quote(package.Version.Trim())}) -eq $false) {{ 'upgrade' }} else {{ $null }} }}");
        }
        script.Line("if (-not $operation) { Write-Output \"Chocolatey: version $installedVersion is installed already.\" }")
            .Line("else {")
            .Line($"    $managerArgs = @($operation, {string.Join(", ", args.Select(Quote))})");
        RunChocolatey(script);
        script.Line("}");
    }

    private static void UninstallChocolatey(ScriptBuilder script, ChocolateyComponent package)
    {
        FindChocolatey(script, package);
        script.Line("$manager = [IO.Path]::Combine($chocoRoot, 'bin', 'choco.exe')")
            .Line("if (-not $installedVersion) { Write-Output 'Chocolatey: the package is not installed.' }")
            .Line("else {")
            .Line($"    if (-not [IO.File]::Exists($manager)) {{ throw '{package.Kind} is required on the device.' }}")
            .Line($"    $managerArgs = @('uninstall', {Quote(package.PackageId)}, '--yes', '--no-progress')");
        RunChocolatey(script);
        script.Line("}");
    }

    private static void RunChocolatey(ScriptBuilder script) => script
        .Line("    & $manager @managerArgs")
        .Line("    if ($LASTEXITCODE -in @(3010, 1641)) { $restartRequired = $true }")
        .Line("    elseif ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }");
}
