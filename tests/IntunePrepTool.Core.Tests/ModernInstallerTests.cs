using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class ModernInstallerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-installers").FullName;

    [Theory]
    [InlineData(InstallContext.System)]
    [InlineData(InstallContext.User)]
    public async Task Msix_and_dependencies_are_copied_and_scoped(InstallContext context)
    {
        var project = new PackageProject { Name = "Reader", ContextMode = PackageContextMode.SystemAndUser };
        var msix = (MsixComponent)project.AddComponent(ComponentKind.Msix, context);
        msix.PackagePath = Path.Combine(_root, "Reader's app.msixbundle");
        msix.PackageFamilyName = "Contoso.Reader_abcdefghijklm";
        msix.DependencyPaths = [Path.Combine(_root, "dep.appx"), Path.Combine(_root, "dep2.msix")];
        foreach (var file in msix.DependencyPaths.Prepend(msix.PackagePath)) File.WriteAllText(file, "fixture");
        PackageProjectSerializer.Save(project, Path.Combine(_root, "Reader.iptpkg"));
        PackageSources.Prepare(project, msix);
        var update = PackageUpdate.Create(project, "2", _root);
        var app = new ScriptGenerator().Generate(update, update.GetWin32Apps().Single(a => a.Context == context), _root);
        Assert.True(File.Exists(Path.Combine(app.SourceFolder, "dep2.msix")));
        Assert.Contains("Reader''s app.msixbundle", File.ReadAllText(app.InstallScript));
        var system = context == InstallContext.System;
        Assert.Contains(system ? "-DependencyPackagePath" : "-DependencyPath", File.ReadAllText(app.InstallScript));
        Assert.Contains(system ? "Remove-AppxProvisionedPackage" : "Remove-AppxPackage", File.ReadAllText(app.UninstallScript));
        Assert.Contains(system ? "Contoso.Reader_*_abcdefghijklm" : msix.PackageFamilyName, File.ReadAllText(app.DetectionScript));
        await ParseOnly(app);
    }

    [Theory]
    [InlineData(ComponentKind.Winget)]
    [InlineData(ComponentKind.Chocolatey)]
    public async Task Package_manager_arguments_are_scoped_and_quoted(ComponentKind kind)
    {
        var project = new PackageProject { Name = "Demo" };
        var component = project.AddComponent(kind, InstallContext.System);
        if (component is WingetComponent w)
        {
            w.PackageId = "Vendor.Demo";
            w.Locale = "nl-NL";
            w.Version = "2.0";
        }
        else
        {
            var ch = (ChocolateyComponent)component;
            ch.PackageId = "demo-app";
            ch.Params = "/Title:O'Brien\r\n/NoDesktop";
            ch.Version = "2.0";
        }
        var app = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), _root);
        var install = File.ReadAllText(app.InstallScript);
        Assert.Contains(kind == ComponentKind.Winget ? "'--scope', 'machine'" : "'--params=/Title:O''Brien /NoDesktop'", install);
        Assert.Contains("2.0", install);
        Assert.Contains(kind == ComponentKind.Winget ? "'list'" : "'demo-app.nuspec'", File.ReadAllText(app.DetectionScript));
        Assert.Contains("'uninstall'", File.ReadAllText(app.UninstallScript));
        Assert.DoesNotContain("--version", File.ReadAllText(app.UninstallScript));
        await ParseOnly(app);
    }

    private async Task ParseOnly(GeneratedApp app)
    {
        if (!OperatingSystem.IsWindows()) return;
        var check = Path.Combine(_root, "parse.ps1");
        var paths = new[] { app.InstallScript, app.UninstallScript, app.DetectionScript }.Select(ScriptBuilder.Quote);
        File.WriteAllText(check, "foreach ($file in @(" + string.Join(", ", paths) + ")) {\n" + """
            $errors = $null
            $null = [Management.Automation.Language.Parser]::ParseFile($file, [ref]$null, [ref]$errors)
            if ($errors.Count) { throw $errors[0] }
            }
            exit 0
            """, System.Text.Encoding.UTF8);
        var result = await new PackageTestRunner(check).RunAsync(false);
        Assert.True(result.ExitCode == 0, result.Output);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
