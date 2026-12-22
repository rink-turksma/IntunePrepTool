using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class PackageActionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt actions ").FullName;
    private readonly PackageProject _project = new() { Name = "Example", CustomerName = TestCustomer.New() };
    private string ProjectPath => Path.Combine(_root, "Example.iptpkg");
    private GeneratedApp Build(PackageProject p) => new ScriptGenerator().Generate(p, p.GetWin32Apps().Single(),
        Path.Combine(_root, Guid.NewGuid().ToString("N")));
    private PowerShellScriptComponent Add() => (PowerShellScriptComponent)_project.AddComponent(
        ComponentKind.PowerShellScript, InstallContext.System);
    private MsiComponent Msi()
    {
        var msi = (MsiComponent)_project.AddComponent(ComponentKind.Msi, InstallContext.System);
        msi.MsiPath = Path.Combine(_root, "setup.msi");
        File.WriteAllText(msi.MsiPath, "test");
        msi.ProductCode = Guid.NewGuid().ToString("B");
        return msi;
    }

    [Fact]
    public void Update_never_substitutes_a_different_external_installer_with_the_same_name()
    {
        var msi = Msi();
        PackageProjectSerializer.Save(_project, ProjectPath);
        var source = PackageSources.Prepare(_project, msi.Target);
        var existing = Path.Combine(source, "setup.msi");
        File.WriteAllText(existing, "old!");
        Assert.Throws<IOException>(() => PackageUpdate.Create(_project, "2", _root));
        Assert.Equal("old!", File.ReadAllText(existing));
        Assert.Equal("test", File.ReadAllText(msi.MsiPath!));
        Assert.Empty(Directory.GetDirectories(_root, ".ipt-update-*"));
    }

    [Fact]
    public void Update_rejects_a_destination_inside_the_original_source()
    {
        var msi = Msi();
        PackageProjectSerializer.Save(_project, ProjectPath);
        var source = PackageSources.Prepare(_project, msi);
        Assert.Throws<IOException>(() => PackageUpdate.Create(_project, "2", Path.Combine(source, "nested")));
        Assert.False(Directory.Exists(Path.Combine(source, "nested")));
    }

    private sealed class CancelCopy(CancellationTokenSource stop) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value.StartsWith("Copied ", StringComparison.Ordinal)) stop.Cancel();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Update_cancellation_preserves_original_and_allows_retry(bool prepared)
    {
        var msi = Msi();
        PackageProjectSerializer.Save(_project, ProjectPath);
        if (prepared) PackageSources.Prepare(_project, msi);
        PackageProjectSerializer.Save(_project, ProjectPath);
        var original = File.ReadAllText(ProjectPath);
        var path = msi.MsiPath!;
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => PackageUpdate.Create(_project, "2", _root, stop.Token, new CancelCopy(stop)));
        Assert.Equal(original, File.ReadAllText(ProjectPath));
        Assert.Equal("test", File.ReadAllText(path));
        Assert.Empty(Directory.GetDirectories(_root, ".ipt-update-*"));
        Assert.False(Directory.Exists(Path.Combine(_root, "Example 2")));
        var next = PackageUpdate.Create(_project, "2", _root);
        Assert.Equal("test", File.ReadAllText(next.Components.OfType<MsiComponent>().Single().MsiPath!));
    }

    [Fact]
    public void Update_creates_isolated_version_and_keeps_original_sources()
    {
        var msi = Msi();
        var script = Add();
        script.SetCode(false, "Write-Output 'demo'");
        var originalApp = _project.FindApp(msi.Target)!;
        originalApp.LastIntuneWin = Path.Combine(_root, "old.intunewin");
        File.WriteAllText(originalApp.LastIntuneWin, "old build");
        originalApp.LastBuildUtc = originalApp.LastUploadUtc = DateTime.UtcNow;
        originalApp.IntuneAppIds["Example"] = "previous-id";
        _project.CompanyPortalLogoPng = [137, 80, 78, 71];
        PackageProjectSerializer.Save(_project, ProjectPath);
        var old = PackageSources.Prepare(_project, msi);
        File.WriteAllText(Path.Combine(old, "support.dat"), "old");
        PackageProjectSerializer.Save(_project, ProjectPath);
        var before = File.ReadAllText(ProjectPath);
        Assert.Throws<InvalidOperationException>(() => PackageUpdate.Create(_project, _project.Version, _root));
        var update = PackageUpdate.Create(_project, "2.0", _root);
        Assert.Throws<IOException>(() => PackageUpdate.Create(_project, "2.0", _root));
        var loaded = PackageProjectSerializer.Load(update.FilePath!);
        Assert.Equal("2.0", loaded.Version);
        var next = loaded.FindApp(msi.Target)!;
        Assert.Null(next.LastIntuneWin);
        Assert.Null(next.LastBuildUtc);
        Assert.Null(next.LastUploadUtc);
        Assert.Equal("previous-id", next.IntuneAppIds["Example"]);
        Assert.Equal("old build", File.ReadAllText(originalApp.LastIntuneWin));
        var systemApp = new AppTarget(InstallContext.System, PackageArchitecture.X64);
        Assert.NotEqual(old, loaded.SourceFolderFor(systemApp));
        Assert.NotEqual(script.Id, loaded.Components.OfType<PowerShellScriptComponent>().Single().Id);
        var newMsi = loaded.Components.OfType<MsiComponent>().Single();
        Assert.Equal(loaded.SourceFolderFor(systemApp), Path.GetDirectoryName(newMsi.MsiPath));
        File.WriteAllText(newMsi.MsiPath, "new installer");
        var extra = Path.Combine(loaded.SourceFolderFor(systemApp)!, "support.dat");
        Assert.Equal("old", File.ReadAllText(extra));
        File.WriteAllText(extra, "new");
        Assert.Equal("old", File.ReadAllText(Path.Combine(old, "support.dat")));
        Assert.Equal("test", File.ReadAllText(msi.MsiPath));
        Assert.Equal(before, File.ReadAllText(ProjectPath));
        var generated = Build(loaded);
        Assert.Equal(_project.CompanyPortalLogoPng, File.ReadAllBytes(generated.LogoPath!));
        Assert.False(File.Exists(Path.Combine(generated.SourceFolder, "logo.png")));
    }

    [Fact]
    public void Msi_contexts_have_separate_sources_logs_and_detection()
    {
        _project.ContextMode = PackageContextMode.SystemAndUser;
        var system = Msi();
        var user = (MsiComponent)_project.AddComponent(ComponentKind.Msi, InstallContext.User);
        user.MsiPath = system.MsiPath;
        user.ProductCode = Guid.NewGuid().ToString("B");
        user.DisplayName = "Viewer per user";
        PackageProjectSerializer.Save(_project, ProjectPath);
        var machineFiles = PackageSources.Prepare(_project, system);
        var userFiles = PackageSources.Prepare(_project, user);
        Assert.NotEqual(machineFiles, userFiles);
        File.WriteAllText(Path.Combine(machineFiles, "machine.txt"), "system");
        File.WriteAllText(Path.Combine(userFiles, "profile.txt"), "user");
        PackageProjectSerializer.Save(_project, ProjectPath);
        var p = PackageProjectSerializer.Load(ProjectPath);
        var generator = new ScriptGenerator("machine-logs") { UserLogFolder = "profile-logs" };
        var apps = p.GetWin32Apps().Select(a => generator.Generate(p, a, _root)).ToArray();
        var machine = apps.Single(a => a.App.Context == InstallContext.System);
        var personal = apps.Single(a => a.App.Context == InstallContext.User);
        Assert.True(File.Exists(Path.Combine(personal.SourceFolder, "profile.txt")));
        Assert.False(File.Exists(Path.Combine(personal.SourceFolder, "machine.txt")));
        Assert.False(File.Exists(Path.Combine(machine.SourceFolder, "profile.txt")));
        Assert.Contains("CurrentUser", File.ReadAllText(personal.DetectionScript));
        Assert.Contains("LocalMachine", File.ReadAllText(machine.DetectionScript));
        Assert.Contains("ALLUSERS=2 MSIINSTALLPERUSER=1", File.ReadAllText(personal.InstallScript));
        Assert.DoesNotContain("MSIINSTALLPERUSER", File.ReadAllText(machine.InstallScript));
        Assert.Contains("profile-logs", File.ReadAllText(personal.UninstallScript));
        Assert.Contains("machine-logs", File.ReadAllText(machine.InstallScript));
        Assert.Equal("Viewer per user", personal.InstallSteps.Single().Title);
        user.DisplayName = " ";
        Assert.Equal("setup.msi", user.Title);
        user.InstallArguments = "/qn ALLUSERS=1";
        Assert.NotEmpty(user.Validate());
    }

    [Fact]
    public void Automatic_names_follow_source_or_position_and_custom_names_win()
    {
        var first = Add();
        var second = Add();
        Assert.Equal("PowerShell script 2", second.Title);
        second.SetCode(true, "exit 0");
        second.UninstallFileName = "remove.ps1";
        Assert.Equal("remove.ps1", second.Title);
        second.DisplayName = "Cleanup";
        var loaded = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(_project));
        Assert.Equal("Cleanup", loaded.Components[1].Title);
        loaded.Components[1].DisplayName = "";
        Assert.Equal("remove.ps1", loaded.Components[1].Title);
        second.DisplayName = "";
        second.SetCode(true, "");
        _project.RemoveComponent(first);
        Assert.Equal("PowerShell script 1", second.Title);
    }

    [Fact]
    public void Imported_copy_and_pasted_code_round_trip_in_component_order()
    {
        var file = Path.Combine(_root, "install.ps1");
        File.WriteAllText(file, "Write-Output 'één'");
        var ps = Add();
        ps.SetCode(false, PowerShellScriptComponent.ReadScript(file));
        ps.SetCode(true, "Write-Output 'remove'");
        File.WriteAllText(file, "changed");
        var msi = Msi();
        Assert.Same(msi, _project.Components.First());
        Assert.True(_project.MoveComponent(ps, -1));
        PackageProjectSerializer.Save(_project, ProjectPath);
        var built = Build(PackageProjectSerializer.Load(ProjectPath));
        var install = File.ReadAllText(built.InstallScript);
        var uninstall = File.ReadAllText(built.UninstallScript);
        Assert.True(install.IndexOf("PowerShell install") >= 0 && install.IndexOf("PowerShell install") < install.IndexOf("setup.msi"));
        Assert.True(uninstall.IndexOf("/x ") >= 0 && uninstall.IndexOf("/x ") < uninstall.IndexOf("PowerShell uninstall"));
        Assert.Contains("Sysnative", install);
        Assert.Equal("Write-Output 'één'", File.ReadAllText(Directory.GetFiles(built.SourceFolder, "action-*-install.ps1").Single()));
        Assert.Contains(msi.ProductCode!, File.ReadAllText(built.DetectionScript), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Legacy_path_and_one_sided_actions_supported()
    {
        var ps = Add();
        Assert.NotEmpty(ps.Validate());
        ps.UninstallScriptPath = Path.Combine(_root, "uninstall.ps1");
        File.WriteAllText(ps.UninstallScriptPath, "exit 0");
        Assert.Empty(ps.Validate());
        var result = Build(_project);
        Assert.DoesNotContain("PowerShell install", File.ReadAllText(result.InstallScript));
        Assert.Contains("PowerShell uninstall", File.ReadAllText(result.UninstallScript));
        ps.SetCode(true, "");
        ps.SetCode(false, "exit 0");
        Assert.Empty(ps.Validate());
        Assert.DoesNotContain("PowerShell uninstall", File.ReadAllText(Build(_project).UninstallScript));
        Assert.Throws<InvalidDataException>(() => PowerShellScriptComponent.ReadScript("setup.cmd"));
    }

    [Fact]
    public void Extra_files_survive_rebuild_and_original_installer_is_independent()
    {
        var msi = Msi();
        var original = msi.MsiPath;
        msi.MstPath = Path.Combine(_root, "transform.mst");
        File.WriteAllText(msi.MstPath, "transform");
        PackageProjectSerializer.Save(_project, ProjectPath);
        var folder = PackageSources.Prepare(_project, msi);
        Assert.Equal(folder, Path.GetDirectoryName(msi.MstPath));
        PackageProjectSerializer.Save(_project, ProjectPath);
        File.WriteAllText(original, "original changed");
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        var extra = Path.Combine(folder, "data", "config.txt");
        File.WriteAllText(extra, "first");
        var loaded = PackageProjectSerializer.Load(ProjectPath);
        var one = Build(loaded);
        File.WriteAllText(extra, "second");
        var two = Build(loaded);
        Assert.Equal("first", File.ReadAllText(Path.Combine(one.SourceFolder, "data", "config.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(two.SourceFolder, "data", "config.txt")));
        Assert.Equal("test", File.ReadAllText(Path.Combine(two.SourceFolder, "setup.msi")));
        File.WriteAllText(Path.Combine(folder, "INSTALL.PS1"), "keep");
        Assert.Throws<IOException>(() => Build(loaded));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(folder, "INSTALL.PS1")));
        msi.MsiPath = original;
        Assert.Throws<IOException>(() => PackageSources.Prepare(_project, msi));
    }

    [Fact]
    public async Task Isolated_actions_preserve_output_restart_and_detection()
    {
        if (!OperatingSystem.IsWindows()) return;
        _project.ContextMode = PackageContextMode.User;
        PowerShellScriptComponent UserAction() => (PowerShellScriptComponent)_project.AddComponent(
            ComponentKind.PowerShellScript, InstallContext.User);
        var first = UserAction();
        first.SetCode(false, "Write-Output 'start-action'\nexit 3010");
        first.SetCode(true, "Write-Output 'remove-action'\nexit 0");
        var second = UserAction();
        second.SetCode(false, "Write-Output 'next-action'\nexit 0");
        var app = Build(_project);
        async Task<IntunePrepTool.Core.Prerequisites.PowerShellResult> Run(string file)
        {
            // Keep test markers inside this test's private directory, including for detection.
            File.WriteAllText(file, File.ReadAllText(file).Replace("$env:LOCALAPPDATA", "$PSScriptRoot"), System.Text.Encoding.UTF8);
            return await new PackageTestRunner(file).RunAsync(false);
        }
        Assert.Equal(1, (await Run(app.DetectionScript)).ExitCode);
        var installed = await Run(app.InstallScript);
        Assert.True(installed.ExitCode == 3010, installed.Output);
        Assert.Contains("start-action", installed.Output);
        Assert.Contains("next-action", installed.Output);
        Assert.Equal(0, (await Run(app.DetectionScript)).ExitCode);
        Assert.Contains("remove-action", (await Run(app.UninstallScript)).Output);
        Assert.Equal(1, (await Run(app.DetectionScript)).ExitCode);
        File.AppendAllText(Directory.GetFiles(app.SourceFolder, "action-*-install.ps1").First(), "\n# changed");
        Assert.Contains("action changed", (await Run(app.InstallScript)).Output);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
