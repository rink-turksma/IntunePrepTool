using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Building;

internal sealed class MsiScriptWriter(Func<InstallContext, string> logFolder) : IComponentScriptWriter
{
    public ComponentKind Kind => ComponentKind.Msi;

    public IEnumerable<string> GetSourceFiles(PackageComponent component)
    {
        var msi = (MsiComponent)component;
        yield return msi.MsiPath;
        if (!string.IsNullOrWhiteSpace(msi.MstPath)) yield return msi.MstPath;
        if (!string.IsNullOrWhiteSpace(msi.MspPath)) yield return msi.MspPath;
    }

    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (MsiComponent)component, false);

    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (MsiComponent)component, true);

    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        var msi = (MsiComponent)component;
        var code = Guid.Parse(msi.ProductCode!).ToString("B").ToUpperInvariant();
        var hive = component.Context == InstallContext.User ? "CurrentUser" : "LocalMachine";
        script.Line("$found = $false")
            .Line("foreach ($view in 'Registry64', 'Registry32') {")
            .Line($"    $hive = [Microsoft.Win32.RegistryKey]::OpenBaseKey('{hive}', $view)")
            .Line("    try {")
            .Line($"        $key = $hive.OpenSubKey('SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{code}')")
            .Line("        if (-not $key) { continue }");
        if (msi.DetectProductVersion)
        {
            var minimum = Version.Parse(msi.ProductVersion!);
            var normalized = new Version(minimum.Major, minimum.Minor, Math.Max(0, minimum.Build), Math.Max(0, minimum.Revision));
            script.Line("        try { $displayVersion = [string]$key.GetValue('DisplayVersion') } finally { $key.Dispose() }")
                .Line("        $actualVersion = $null")
                .Line("        if (-not [version]::TryParse($displayVersion, [ref]$actualVersion)) { continue }")
                .Line("        $actualVersion = [version]::new($actualVersion.Major, $actualVersion.Minor, [Math]::Max(0, $actualVersion.Build), [Math]::Max(0, $actualVersion.Revision))")
                .Line($"        if ($actualVersion -lt [version]'{normalized}') {{ continue }}");
        }
        else script.Line("        $key.Dispose()");
        script.Line("        $found = $true; break")
            .Line("    } finally { $hive.Dispose() }")
            .Line("}")
            .Line("if (-not $found) { Exit-NotDetected }");
    }

    private static string Literal(string value) => "'" + System.Text.RegularExpressions.Regex.Replace(
        value, "['\u2018\u2019\u201A\u201B]", "$0$0") + "'";

    private static string FileArgument(string prefix, string path) =>
        $"{Literal(prefix + "\"")} + (Join-Path $PSScriptRoot {Literal(Path.GetFileName(path))}) + '\"'";

    private void Write(ScriptBuilder script, MsiComponent msi, bool remove)
    {
        var code = Guid.Parse(msi.ProductCode!).ToString("B").ToUpperInvariant();
        var action = remove ? "uninstall" : "install";
        script.Line().Line($"Write-Output {Literal($"{action}: {msi.Title} ({code})")}");
        if (remove)
            script.Line($"$arguments = '/x {code}'");
        else
        {
            script.Line($"$arguments = {FileArgument("/i ", msi.MsiPath)}");
            if (msi.Context == InstallContext.User)
                script.Line("$arguments += ' ALLUSERS=2 MSIINSTALLPERUSER=1'");
            if (!string.IsNullOrWhiteSpace(msi.MstPath))
                script.Line($"$arguments += {FileArgument(" TRANSFORMS=", msi.MstPath)}");
            if (!string.IsNullOrWhiteSpace(msi.MspPath))
                script.Line($"$arguments += {FileArgument(" PATCH=", msi.MspPath)}");
        }

        script.Line($"$arguments += {Literal(" " + InstallerArguments.SingleLine(remove ? msi.UninstallArguments : msi.InstallArguments))}");
        if (msi.LogLevel != MsiLogLevel.Off)
        {
            var flag = msi.LogLevel == MsiLogLevel.Verbose ? "/l*v" : "/li";
            script.Line($"$logFolder = [Environment]::ExpandEnvironmentVariables({Literal(logFolder(msi.Context))})")
                .Line("[void][IO.Directory]::CreateDirectory($logFolder)")
                .Line($"$logFile = Join-Path $logFolder '{code}-{action}.log'")
                .Line("Write-Output \"MSI log: $logFile\"")
                .Line($"$arguments += ' {flag} \"' + $logFile + '\"'");
        }

        script.Line("$process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\\msiexec.exe') -ArgumentList $arguments -Wait -PassThru")
            .Line("Write-Output \"Windows Installer exit code: $($process.ExitCode)\"")
            .Line("if ($process.ExitCode -eq 3010) { $restartRequired = $true }")
            .Line(remove
                ? "elseif ($process.ExitCode -notin @(0, 1605, 1614)) { exit $process.ExitCode }"
                : "elseif ($process.ExitCode -ne 0) { exit $process.ExitCode }");
    }
}
