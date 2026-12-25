using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using static IntunePrepTool.Core.Building.ScriptBuilder;

namespace IntunePrepTool.Core.Building;

internal sealed class ExeScriptWriter : IComponentScriptWriter
{
    public ComponentKind Kind => ComponentKind.Exe;
    public IEnumerable<string> GetSourceFiles(PackageComponent component) => [((ExeComponent)component).ExePath];

    private static string Marker(PackageComponent component)
    {
        var root = component.Context == InstallContext.System ? "$env:ProgramData" : "$env:LOCALAPPDATA";
        return $"$marker = Join-Path {root} 'IntunePrepTool\\Actions\\{component.Id:N}.installed'";
    }

    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        var exe = (ExeComponent)component;
        Write(script, exe, false);
        script.Line(Marker(exe))
            .Line("[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($marker))")
            .Line("[IO.File]::WriteAllText($marker, 'Installed')");
    }

    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        Write(script, (ExeComponent)component, true);
        script.Line(Marker(component)).Line("if ([IO.File]::Exists($marker)) { [IO.File]::Delete($marker) }");
    }

    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        var exe = (ExeComponent)component;
        if (string.IsNullOrWhiteSpace(exe.DetectionKey) || exe.DetectionView is not ("Registry32" or "Registry64"))
        {
            script.Line(Marker(exe)).Line("if (-not [IO.File]::Exists($marker)) { Exit-NotDetected }");
            return;
        }
        var hive = exe.Context == InstallContext.System ? "LocalMachine" : "CurrentUser";
        var path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + exe.DetectionKey;
        script.Line($"$hive = [Microsoft.Win32.RegistryKey]::OpenBaseKey('{hive}', '{exe.DetectionView}')")
            .Line("try {")
            .Line($"    $key = $hive.OpenSubKey({Quote(path)})")
            .Line("    if (-not $key) { Exit-NotDetected }")
            .Line("    $key.Dispose()")
            .Line("} finally { $hive.Dispose() }");
    }

    private static void Write(ScriptBuilder script, ExeComponent exe, bool remove)
    {
        var mode = remove ? exe.UninstallMode : ExeUninstallMode.SameExe;
        var arguments = InstallerArguments.SingleLine(remove ? exe.UninstallArguments : exe.InstallArguments);
        script.Line().Line($"Write-Output {Quote($"EXE {(remove ? "uninstall" : "install")}: {exe.Title}")}");
        switch (mode)
        {
            case ExeUninstallMode.SameExe:
                script.Line($"$program = Join-Path $PSScriptRoot {Quote(Path.GetFileName(exe.ExePath))}");
                break;
            case ExeUninstallMode.OtherExe:
                script.Line($"$program = [Environment]::ExpandEnvironmentVariables({Quote(exe.UninstallExePath!)})");
                break;
            case ExeUninstallMode.MsiExec:
                script.Line("$program = Join-Path $env:SystemRoot 'System32\\msiexec.exe'");
                arguments = $"/x {Guid.Parse(exe.ProductCode!).ToString("B").ToUpperInvariant()} {arguments}".TrimEnd();
                break;
            default:
                throw new InvalidOperationException("Configure the EXE uninstall method first.");
        }
        script.Line("if (-not [IO.File]::Exists($program)) { throw \"File not found: $program\" }")
            .Line("$options = @{ FilePath = $program; WorkingDirectory = $PSScriptRoot; PassThru = $true }");
        if (arguments.Length > 0) script.Line($"$options.ArgumentList = {Quote(arguments)}");
        // Only the folders that a suggestion fills in; other percent signs belong to the program.
        if (remove && exe.Context == InstallContext.User)
            foreach (var name in ProfileFolders.Variables.Where(v => arguments.Contains($"%{v}%", StringComparison.Ordinal)))
                script.Line($"$options.ArgumentList = $options.ArgumentList.Replace('%{name}%', $env:{name})");
        // Without -Wait: keep the handle so the exit code is available, then wait for the whole process tree.
        script.Line("$process = Start-Process @options")
            .Line("$null = $process.Handle")
            .Line($"{ProcessTreeWait.FunctionName} -Process $process")
            .Line("Write-Output \"EXE exit code: $($process.ExitCode)\"")
            .Line("if ($process.ExitCode -eq 3010) { $restartRequired = $true }")
            .Line(mode == ExeUninstallMode.MsiExec
                ? "elseif ($process.ExitCode -notin @(0, 1605, 1614)) { exit $process.ExitCode }"
                : "elseif ($process.ExitCode -ne 0) { exit $process.ExitCode }");
    }
}
