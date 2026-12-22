using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using static IntunePrepTool.Core.Building.ScriptBuilder;

namespace IntunePrepTool.Core.Building;

internal sealed class MsixScriptWriter : IComponentScriptWriter
{
    public ComponentKind Kind => ComponentKind.Msix;
    public IEnumerable<string> GetSourceFiles(PackageComponent component)
    {
        var msix = (MsixComponent)component;
        return msix.DependencyPaths.Prepend(msix.PackagePath);
    }

    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        var msix = (MsixComponent)component;
        var system = component.Context == InstallContext.System;
        static string PathExpression(string file) => $"[IO.Path]::Combine($PSScriptRoot, {Quote(Path.GetFileName(file))})";
        script.Line($"$packageFile = {PathExpression(msix.PackagePath)}");
        var command = system ? "Add-AppxProvisionedPackage -Online -PackagePath $packageFile -SkipLicense"
            : "Add-AppxPackage -Path $packageFile";
        if (msix.DependencyPaths.Count > 0)
        {
            script.Line($"$deps = @({string.Join(", ", msix.DependencyPaths.Select(PathExpression))})");
            command += system ? " -DependencyPackagePath $deps" : " -DependencyPath $deps";
        }
        script.Line(command + " -ErrorAction Stop | Out-Null");
        Query(script, msix);
        script.Line("if (-not $packages.Count) { throw 'MSIX not detected after installation. Check the package family and minimum version.' }");
    }

    private static void Query(ScriptBuilder script, MsixComponent msix, bool checkVersion = true)
    {
        var family = msix.PackageFamilyName!;
        if (msix.Context == InstallContext.System)
        {
            var parts = family.Split('_');
            script.Line($"$packages = @(Get-AppxProvisionedPackage -Online | Where-Object {{ $_.PackageName -like {Quote(parts[0] + "_*_" + parts[1])} }})");
        }
        else script.Line($"$packages = @(Get-AppxPackage | Where-Object {{ $_.PackageFamilyName -eq {Quote(family)} }})");
        if (!checkVersion || string.IsNullOrWhiteSpace(msix.MinimumVersion)) return;
        script.Line($"$minimumMsixVersion = [version]{Quote(msix.MinimumVersion)}")
            .Line("$packages = @($packages | Where-Object {")
            .Line("    $installedVersion = $null")
            .Line("    $candidate = [string]$_.Version");
        if (msix.Context == InstallContext.System)
            script.Line("    if (-not $candidate) { $candidate = $_.PackageName.Split('_')[1] }");
        script.Line("    [version]::TryParse($candidate, [ref]$installedVersion) -and $installedVersion -ge $minimumMsixVersion")
            .Line("})");
    }

    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        Query(script, (MsixComponent)component, checkVersion: false);
        script.Line(component.Context == InstallContext.System
            ? "foreach ($pkg in $packages) { Remove-AppxProvisionedPackage -Online -PackageName $pkg.PackageName -ErrorAction Stop | Out-Null }"
            : "foreach ($pkg in $packages) { Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction Stop }");
    }

    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        Query(script, (MsixComponent)component);
        script.Line("if (-not $packages.Count) { Exit-NotDetected }");
    }
}
