using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using static IntunePrepTool.Core.Building.ScriptBuilder;

namespace IntunePrepTool.Core.Building;

internal sealed class PackageManagerScriptWriter(ComponentKind kind) : IComponentScriptWriter
{
    public ComponentKind Kind => kind;
    public IEnumerable<string> GetSourceFiles(PackageComponent component) => [];
    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project) => Run(script, component, "install");
    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project) => Run(script, component, "uninstall");
    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project) => Run(script, component, "list");

    internal static void ResolveWinget(ScriptBuilder script, InstallContext context) =>
        script.Line("$manager = (Get-Command winget.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source")
                .Line("if (-not $manager) {")
                .Line(context == InstallContext.System
                    ? "    $installer = Get-AppxPackage -AllUsers -Name Microsoft.DesktopAppInstaller | Sort-Object Version -Descending | Select-Object -First 1"
                    : "    $installer = Get-AppxPackage -Name Microsoft.DesktopAppInstaller | Sort-Object Version -Descending | Select-Object -First 1")
                .Line("    if ($installer) { $manager = Join-Path $installer.InstallLocation 'winget.exe' }")
                .Line("}");

    private static void Run(ScriptBuilder script, PackageComponent component, string operation)
    {
        var args = new List<string> { operation };
        if (component is WingetComponent w)
        {
            ResolveWinget(script, w.Context);
            args.AddRange(["--id", w.PackageId, "--exact", "--scope", w.Context == InstallContext.System ? "machine" : "user",
                "--source", w.Source == WingetSource.MsStore ? "msstore" : "winget", "--accept-source-agreements", "--disable-interactivity"]);
            if (operation != "list") args.Add("--silent");
            if (operation == "install")
            {
                args.Add("--accept-package-agreements");
                if (!string.IsNullOrWhiteSpace(w.Version)) args.AddRange(["--version", w.Version]);
                if (!string.IsNullOrWhiteSpace(w.Locale)) args.AddRange(["--locale", w.Locale]);
            }
        }
        else
        {
            var ch = (ChocolateyComponent)component;
            script.Line("$chocoRoot = if ($env:ChocolateyInstall) { $env:ChocolateyInstall } else { Join-Path $env:ProgramData 'chocolatey' }")
                .Line("$manager = Join-Path $chocoRoot 'bin\\choco.exe'");
            args.Add(ch.PackageId);
            if (operation == "list") args.AddRange(["--exact", "--limit-output"]);
            else args.AddRange(["--yes", "--no-progress"]);
            if (operation == "install")
            {
                if (!string.IsNullOrWhiteSpace(ch.Version)) args.Add("--version=" + ch.Version);
                if (!string.IsNullOrWhiteSpace(ch.Params)) args.Add("--params=" + InstallerArguments.SingleLine(ch.Params));
            }
        }
        script.Line($"if (-not $manager -or -not [IO.File]::Exists($manager)) {{ throw '{component.Kind} is required on the device.' }}")
            .Line($"$managerArgs = @({string.Join(", ", args.Select(Quote))})");
        if (operation == "list")
        {
            script.Line("$listing = @(& $manager @managerArgs)")
                .Line("if ($LASTEXITCODE -ne 0) { Exit-NotDetected }");
            if (component is ChocolateyComponent ch)
                script.Line($"if (-not ($listing -match {Quote("^" + System.Text.RegularExpressions.Regex.Escape(ch.PackageId) + @"\|")})) {{ Exit-NotDetected }}");
            return;
        }
        script.Line("& $manager @managerArgs")
            .Line("if ($LASTEXITCODE -eq 3010) { $restartRequired = $true }")
            .Line("elseif ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }");
    }
}
