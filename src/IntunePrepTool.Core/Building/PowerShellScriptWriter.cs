using System.Security.Cryptography;
using System.Text;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Building;

internal sealed class PowerShellScriptWriter : IComponentScriptWriter
{
    public ComponentKind Kind => ComponentKind.PowerShellScript;

    // Imported files and pasted code use the same staged representation.
    public IEnumerable<string> GetSourceFiles(PackageComponent component) => [];

    public static string FileName(PackageComponent component, bool uninstall) =>
        $"action-{component.Id:N}-{(uninstall ? "uninstall" : "install")}.ps1";

    private static string Marker(PackageComponent component)
    {
        var basePath = component.Context == InstallContext.System ? "$env:ProgramData" : "$env:LOCALAPPDATA";
        return $"$marker = Join-Path {basePath} 'IntunePrepTool\\Actions\\{component.Id:N}.installed'";
    }

    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        var action = (PowerShellScriptComponent)component;
        if (!action.HasAction(false)) return;
        WriteAction(script, action, false);
        script.Line(Marker(action))
            .Line("[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($marker))")
            .Line("[IO.File]::WriteAllText($marker, 'Installed')");
    }

    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        var action = (PowerShellScriptComponent)component;
        if (action.HasAction(true)) WriteAction(script, action, true);
        if (action.HasAction(false))
            script.Line(Marker(action)).Line("if ([IO.File]::Exists($marker)) { [IO.File]::Delete($marker) }");
    }

    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        if (((PowerShellScriptComponent)component).HasAction(false))
            script.Line(Marker(component)).Line("if (-not [IO.File]::Exists($marker)) { Exit-NotDetected }");
    }

    private static void WriteAction(ScriptBuilder script, PowerShellScriptComponent action, bool uninstall)
    {
        var name = FileName(action, uninstall);
        var code = action.GetCode(uninstall);
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(code)).ToArray();
        script.AddActionFile(name, bytes);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var title = string.Concat(action.Title.Where(c => !char.IsControl(c)));
        title = System.Text.RegularExpressions.Regex.Replace(title, "['\u2018\u2019\u201A\u201B]", "$0$0");
        script.Line().Line($"Write-Output 'PowerShell {(uninstall ? "uninstall" : "install")}: {title}'")
            .Line($"$actionFile = Join-Path $PSScriptRoot '{name}'")
            .Line("$engine = Join-Path $env:SystemRoot 'System32\\WindowsPowerShell\\v1.0\\powershell.exe'");
        if (action.Force64BitPowerShell)
            script.Line("if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {")
                .Line("    $engine = Join-Path $env:SystemRoot 'Sysnative\\WindowsPowerShell\\v1.0\\powershell.exe'")
                .Line("}");

        // A separate process isolates exit, scope and preferences from the package entry point.
        script.Line("$inputFile = [IO.File]::OpenRead($actionFile)")
            .Line("try {")
            .Line("    $sha = [Security.Cryptography.SHA256]::Create()")
            .Line("    try { $actual = [BitConverter]::ToString($sha.ComputeHash($inputFile)).Replace('-', '') }")
            .Line("    finally { $sha.Dispose() }")
            .Line($"    if ($actual -ne '{hash}') {{ throw 'PowerShell action changed. Generate scripts again.' }}")
            .Line("    & $engine -NoLogo -NoProfile -NonInteractive -File $actionFile")
            .Line("    $actionExit = $LASTEXITCODE")
            .Line("} finally { $inputFile.Dispose() }")
            .Line("Write-Output \"PowerShell exit code: $actionExit\"")
            .Line("if ($actionExit -eq 3010) { $restartRequired = $true }")
            .Line("elseif ($actionExit -ne 0) { exit $actionExit }");
    }
}
