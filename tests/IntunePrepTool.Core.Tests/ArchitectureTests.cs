using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Wizard;

namespace IntunePrepTool.Core.Tests;

public sealed class ArchitectureTests : IDisposable
{
    private static readonly AppTarget SystemX64 = new(InstallContext.System, PackageArchitecture.X64);
    private static readonly AppTarget SystemX86 = new(InstallContext.System, PackageArchitecture.X86);
    private static readonly AppTarget UserX64 = new(InstallContext.User, PackageArchitecture.X64);
    private static readonly AppTarget UserX86 = new(InstallContext.User, PackageArchitecture.X86);

    private readonly string _root = Directory.CreateTempSubdirectory("ipt arch ").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static PackageProject FourApps()
    {
        var project = new PackageProject
        {
            Name = "Runtime",
            Version = "14.0",
            ContextMode = PackageContextMode.SystemAndUser,
            ArchitectureMode = ArchitectureMode.Both
        };
        foreach (var target in project.Targets)
            project.AddComponent(ComponentKind.PowerShellScript, target);
        return project;
    }

    [Fact]
    public void System_user_and_both_bitnesses_give_four_apps_with_unique_names_and_folders()
    {
        var apps = FourApps().GetWin32Apps();

        Assert.Equal([SystemX64, SystemX86, UserX64, UserX86], apps.Select(a => a.Target));
        Assert.Equal(["Runtime (System 64-bit)", "Runtime (System 32-bit)", "Runtime (User 64-bit)", "Runtime (User 32-bit)"], apps.Select(a => a.DisplayName));
        Assert.Equal(["System x64", "System x86", "User x64", "User x86"], apps.Select(a => a.SourceFolderName));
        Assert.Equal([SystemX64], apps[2].DependsOn);
        Assert.Equal([SystemX86], apps[3].DependsOn);
        Assert.Equal(("x64", false), (apps[0].ArchitectureRequirement, apps[0].RunDetectionAs32Bit));
        Assert.Equal(("x86 and x64", true), (apps[1].ArchitectureRequirement, apps[1].RunDetectionAs32Bit));
        Assert.All(apps, a => Assert.Single(a.Components));
    }

    [Fact]
    public void Intune_commands_start_the_powershell_of_the_app_bitness()
    {
        var apps = FourApps().GetWin32Apps();

        Assert.Equal(@"%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1",
            apps[0].InstallCommand);
        Assert.Equal(@"%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1",
            apps[0].UninstallCommand);
        Assert.Equal(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1",
            apps[1].InstallCommand);
    }

    [Fact]
    public void Package_from_a_legacy_layout_gets_variant_names_and_folders()
    {
        var project = new PackageProject { Name = "App", ContextMode = PackageContextMode.SystemAndUser, ArchitectureMode = ArchitectureMode.X86 };
        project.AddComponent(ComponentKind.Msi, InstallContext.System);
        project.AddComponent(ComponentKind.Registry, InstallContext.User);

        var apps = project.GetWin32Apps();

        Assert.Equal(["App (System 32-bit)", "App (User 32-bit)"], apps.Select(a => a.DisplayName));
        Assert.Equal(["System x86", "User x86"], apps.Select(a => a.SourceFolderName));
        Assert.All(project.Components, c => Assert.Equal(PackageArchitecture.X86, c.Architecture));
    }

    [Fact]
    public void Dependency_on_a_later_app_is_rejected()
    {
        var project = FourApps();
        Assert.Throws<InvalidOperationException>(() => project.SetDependency(SystemX64, SystemX86, true));
    }

    [Fact]
    public void Moving_an_app_removes_dependencies_that_would_point_forward()
    {
        var project = FourApps();
        project.SetDependency(SystemX86, SystemX64, true);
        Assert.Equal([SystemX64], project.DependenciesOf(SystemX86));

        Assert.True(project.MoveApp(SystemX86, -1));

        Assert.Equal([SystemX86, SystemX64, UserX64, UserX86], project.Apps.Select(a => a.Target));
        Assert.Empty(project.DependenciesOf(SystemX86));
        project.SetDependency(SystemX64, SystemX86, true);
        Assert.Equal([SystemX86], project.DependenciesOf(SystemX64));
        Assert.False(project.MoveApp(SystemX86, -1));
    }

    [Fact]
    public void Order_dependencies_names_and_bitness_are_saved_in_the_package_file()
    {
        var project = FourApps();
        project.MoveApp(SystemX86, -1);
        project.SetDependency(SystemX64, SystemX86, true);
        project.SetAppName(UserX86, "Runtime per user 32");

        var copy = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(project));

        Assert.Equal(project.Apps.Select(a => a.Key), copy.Apps.Select(a => a.Key));
        Assert.Equal([SystemX86], copy.DependenciesOf(SystemX64));
        Assert.Equal("Runtime per user 32", copy.AppName(UserX86));
        Assert.Equal(project.Components.Select(c => c.Target), copy.Components.Select(c => c.Target));
    }

    [Fact]
    public void Schema_1_files_are_migrated_to_apps()
    {
        const string json = """
            {
              "schemaVersion": 1,
              "name": "Legacy",
              "version": "1.0",
              "contextMode": "SystemAndUser",
              "userAppName": "Legacy for users",
              "userAppDependsOnSystemApp": false,
              "systemSourceFolder": "C:\\Packages\\Legacy.sources\\System\\source",
              "components": [
                { "$kind": "registry", "context": "System" },
                { "$kind": "shortcut", "context": "User" }
              ]
            }
            """;

        var project = PackageProjectSerializer.Deserialize(json);

        Assert.Equal([SystemX64, UserX64], project.Apps.Select(a => a.Target));
        Assert.Equal("Legacy for users", project.AppName(UserX64));
        Assert.Empty(project.DependenciesOf(UserX64));
        Assert.Equal(@"C:\Packages\Legacy.sources\System\source", project.SourceFolderFor(SystemX64));
        Assert.All(project.Components, c => Assert.Equal(PackageArchitecture.X64, c.Architecture));

        var saved = PackageProjectSerializer.Serialize(project);
        Assert.DoesNotContain("userAppName", saved);
        Assert.DoesNotContain("systemSourceFolder", saved);
        Assert.Contains("\"schemaVersion\": 3", saved);
        Assert.DoesNotContain("contextMode", saved);
    }

    [Fact]
    public void Repeated_variant_keeps_its_own_actions_sources_and_dependencies()
    {
        var wizard = new PackageWizardState { Name = "Reader", MultiMode = true };
        var extra = SystemX64.NextAvailable([SystemX64]);
        wizard.SetMultiTargets([SystemX64, extra, UserX64]);
        foreach (var target in wizard.Targets) wizard.SetSelected(ComponentKind.Registry, target, true);
        var project = wizard.BuildProject();
        project.SetDependency(UserX64, extra, true);
        project.SetSourceFolder(extra, _root);
        project.FindApp(extra)!.IntuneAppIds["Demo"] = "Second";
        var action = project.GetComponents(extra).Single();
        var json = PackageProjectSerializer.Serialize(project);
        Assert.Contains("\"schemaVersion\": 4", json);
        var copy = PackageProjectSerializer.Deserialize(json);
        Assert.Equal(action.Id, copy.GetComponents(extra).Single().Id);
        Assert.Equal(3, copy.GetWin32Apps().Select(a => a.SourceFolderName).Distinct().Count());
        Assert.Equal(3, copy.GetWin32Apps().Select(a => a.DisplayName).Distinct().Count());
        Assert.Equal(_root, copy.SourceFolderFor(extra));
        Assert.Null(copy.SourceFolderFor(SystemX64));
        Assert.Empty(copy.FindApp(SystemX64)!.IntuneAppIds);
        Assert.Equal([SystemX64, extra], copy.DependenciesOf(UserX64));
        copy.MoveApp(extra, -1);
        copy.RemoveApp(SystemX64);
        Assert.Equal([extra], copy.DependenciesOf(UserX64));
        Assert.Equal(action.Id, copy.GetComponents(extra).Single().Id);
        Assert.Equal("Second", copy.FindApp(extra)!.IntuneAppIds["Demo"]);
    }

    [Fact]
    public void Apps_can_be_added_removed_and_changed_afterwards()
    {
        var project = new PackageProject { Name = "Runtime" };
        project.Apps.Add(new PackageApp { Key = SystemX86.Key });
        project.AddComponent(ComponentKind.Msi, SystemX86);
        Assert.False(project.HasMultipleApps);
        Assert.Equal("Runtime", project.AppName(SystemX86));

        project.AddApp(UserX86);
        Assert.Equal([SystemX86], project.DependenciesOf(UserX86));
        Assert.Equal("Runtime (System 32-bit)", project.AppName(SystemX86));
        var second = project.AddApp(UserX86).Target;
        Assert.Equal("User-x86-2", second.Key);
        project.RemoveApp(second);

        project.ChangeAppTarget(SystemX86, SystemX64);
        Assert.Equal(SystemX64, project.Components.Single().Target);
        Assert.Equal([SystemX64], project.DependenciesOf(UserX86)); // the dependency follows the changed app
        project.AddComponent(ComponentKind.Registry, UserX86);
        Assert.Throws<InvalidOperationException>(() => project.ChangeAppTarget(SystemX64, UserX86));

        project.RemoveApp(SystemX64);
        Assert.Equal([UserX86], project.Targets);
        Assert.All(project.Components, c => Assert.Equal(UserX86, c.Target));
        Assert.Throws<InvalidOperationException>(() => project.RemoveApp(UserX86));
    }

    [Fact]
    public void Restart_behavior_is_saved_per_app_and_passed_to_the_win32_app()
    {
        var project = FourApps();
        project.FindApp(UserX86)!.RestartBehavior = RestartBehavior.Force;
        var copy = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(project));
        var app = copy.GetWin32Apps().Single(a => a.Target == UserX86);
        Assert.Equal(RestartBehavior.Force, app.RestartBehavior);
        Assert.Equal("force", app.RestartBehavior.GraphValue());
        Assert.Equal(RestartBehavior.BasedOnReturnCode, copy.GetWin32Apps()[0].RestartBehavior);
    }

    [Fact]
    public void Chocolatey_cannot_move_to_a_user_app()
    {
        var project = new PackageProject { Name = "Tools" };
        project.Apps.Add(new PackageApp { Key = SystemX86.Key });
        project.AddComponent(ComponentKind.Chocolatey, SystemX86);
        var error = Assert.Throws<InvalidOperationException>(() => project.ChangeAppTarget(SystemX86, UserX86));
        Assert.Contains("User context", error.Message);
    }

    [Fact]
    public void Scripts_relaunch_in_the_bitness_of_the_app()
    {
        var project = FourApps();
        foreach (var script in project.Components.OfType<PowerShellScriptComponent>())
            script.SetCode(false, "Write-Output 'hello'");
        var generator = new ScriptGenerator();
        var apps = project.GetWin32Apps();

        var x64 = generator.Generate(project, apps[0], _root);
        var x86 = generator.Generate(project, apps[1], _root);

        var x64Script = File.ReadAllText(x64.InstallScript);
        var x86Script = File.ReadAllText(x86.InstallScript);
        Assert.Contains(@"'Sysnative\WindowsPowerShell\v1.0\powershell.exe'", x64Script);
        Assert.Contains("-not [Environment]::Is64BitProcess", x64Script);
        Assert.Contains(@"'SysWOW64\WindowsPowerShell\v1.0\powershell.exe'", x86Script);
        Assert.Contains("exit $LASTEXITCODE", x86Script);
        Assert.Equal(Path.Combine(_root, "System x86", "source"), x86.SourceFolder);
        Assert.Contains("Package bitness: 32-bit", File.ReadAllText(x86.UninstallScript));
    }

    [Fact]
    public void Exe_actions_wait_for_the_whole_process_tree()
    {
        var project = new PackageProject { Name = "Example" };
        var exe = (ExeComponent)project.AddComponent(ComponentKind.Exe, InstallContext.System);
        exe.ExePath = Path.Combine(_root, "setup.exe");
        File.WriteAllText(exe.ExePath, "fixture, never executed");
        exe.UninstallMode = ExeUninstallMode.SameExe;
        exe.UninstallArguments = "/uninstall /S";

        var app = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), _root);

        foreach (var script in new[] { app.InstallScript, app.UninstallScript }.Select(File.ReadAllText))
        {
            Assert.Contains("function Wait-IptProcessTree", script);
            Assert.Contains("Wait-IptProcessTree -Process $process", script);
            Assert.Contains("ParentProcessId", script);
            Assert.DoesNotContain("Wait = $true", script);
            Assert.True(script.IndexOf("Wait-IptProcessTree -Process", StringComparison.Ordinal) <
                        script.IndexOf("EXE exit code", StringComparison.Ordinal));
        }
    }
}
