using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class DetectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt detect ").FullName;
    private readonly string _customer = "Test " + Guid.NewGuid().ToString("N");
    private int _build;

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"SOFTWARE\Intune_" + _customer, false);
        Directory.Delete(_root, true);
    }

    private PackageProject Project(InstallContext context = InstallContext.User)
    {
        var target = new AppTarget(context, PackageArchitecture.X64);
        var project = new PackageProject { Name = "Reader", Version = "2.1", Publisher = "Contoso", CustomerName = _customer, FilePath = Path.Combine(_root, "Reader.iptpkg") };
        project.AddApp(target);
        foreach (var extra in project.Targets.Where(t => t != target).ToList()) project.RemoveApp(extra);
        return project;
    }

    private GeneratedApp Generate(PackageProject project) =>
        new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), Path.Combine(_root, $"build{++_build}"));

    private static RegistryEntry Value(string name, string value) => new() { KeyPath = @"SOFTWARE\Contoso\Reader", ValueName = name, Value = value };

    [Fact]
    public void Registration_uses_customer_app_and_the_view_of_the_app()
    {
        var project = new PackageProject { Name = "Reader", Version = "1", CustomerName = @"Con\toso" };
        project.AddApp(new(InstallContext.System, PackageArchitecture.X86));
        project.AddApp(new(InstallContext.User, PackageArchitecture.X86));
        string Path(InstallContext context) => PackageRegistration.DisplayPath(project, project.GetWin32Apps().First(a => a.Context == context && a.Architecture == PackageArchitecture.X86));
        Assert.Equal(@"HKLM\SOFTWARE\WOW6432Node\Intune_Con_toso\Reader (System 32-bit)", Path(InstallContext.System));
        Assert.Equal(@"HKCU\SOFTWARE\Intune_Con_toso\Reader (User 32-bit)", Path(InstallContext.User));
        project.CustomerName = null;
        Assert.StartsWith(@"HKCU\SOFTWARE\IntunePrepTool\", Path(InstallContext.User));
    }

    [Fact]
    public void Apps_with_the_same_name_get_their_own_key()
    {
        var project = new PackageProject { Name = "Reader", Version = "1" };
        foreach (var architecture in new[] { PackageArchitecture.X64, PackageArchitecture.X86 })
        {
            project.AddApp(new(InstallContext.System, architecture));
            project.FindApp(new(InstallContext.System, architecture))!.Name = "Reader";
        }
        var paths = project.GetWin32Apps().Where(a => a.DisplayName == "Reader").Select(a => PackageRegistration.KeyPath(project, a)).ToList();
        Assert.Equal(2, paths.Distinct().Count());
    }

    [Fact]
    public void Version_is_registered_last_and_checked_first()
    {
        var project = Project(InstallContext.System);
        var registry = (RegistryComponent)project.AddComponent(ComponentKind.Registry, project.Targets.Single());
        registry.Entries.Add(Value("Mode", "secret data"));
        registry.Entries.Add(new() { KeyPath = @"SOFTWARE\Contoso\Old", Action = RegistryAction.RemoveKey, Detection = DetectionRule.None });
        var built = Generate(project);
        if (Environment.GetEnvironmentVariable("IPT_SAMPLE_SCRIPTS") is { Length: > 0 } sample)
            foreach (var script in new[] { built.InstallScript, built.UninstallScript, built.DetectionScript }) File.Copy(script, Path.Combine(sample, Path.GetFileName(script)), true);
        var install = File.ReadAllText(built.InstallScript);
        Assert.True(install.IndexOf("SetValue('Version', $packageVersion", StringComparison.Ordinal) > install.IndexOf("secret data", StringComparison.Ordinal));
        Assert.True(install.LastIndexOf("Registered version", StringComparison.Ordinal) < install.IndexOf("if ($restartRequired) { exit 3010 }", StringComparison.Ordinal));
        var detection = File.ReadAllText(built.DetectionScript);
        Assert.True(detection.IndexOf("$packageVersion = '2.1'", StringComparison.Ordinal) < detection.IndexOf(@"registry HKLM\SOFTWARE\Contoso\Reader", StringComparison.Ordinal));
        Assert.DoesNotContain(@"Contoso\Old", detection);
        Assert.DoesNotContain(detection.Split('\n'), l => l.StartsWith("$check", StringComparison.Ordinal) && l.Contains("secret data"));
        Assert.Contains("DeleteSubKeyTree($registrationPath", File.ReadAllText(built.UninstallScript));
    }

    [Fact]
    public void Newer_versions_are_only_accepted_for_numeric_versions()
    {
        var project = Project();
        ((RegistryComponent)project.AddComponent(ComponentKind.Registry, project.Targets.Single())).Entries.Add(Value("Mode", "1"));
        project.Apps.Single().DetectNewerVersion = true;
        Assert.Contains("-lt (ConvertTo-PackageVersion $packageVersion)", File.ReadAllText(Generate(project).DetectionScript));
        project.Version = "2024 R2";
        Assert.DoesNotContain("ConvertTo-PackageVersion", File.ReadAllText(Generate(project).DetectionScript));
    }

    [Fact]
    public async Task Installed_changed_updated_and_removed_packages_are_detected_correctly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var project = Project();
        var target = project.Targets.Single();
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "settings.ini"), "package");
        project.SetSourceFolder(target, source);
        var copied = Path.Combine(_root, "target", "settings.ini");
        var files = (FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, target);
        files.Items.Add(new() { SourcePath = "settings.ini", DestinationPath = copied, Overwrite = true, RemoveOnUninstall = true, Detection = DetectionRule.Content });
        var key = $@"SOFTWARE\Intune_{_customer}\Settings";
        var registry = (RegistryComponent)project.AddComponent(ComponentKind.Registry, target);
        registry.Entries.Add(new() { KeyPath = key, ValueName = "Mode", Value = "1", ValueKind = RegistryValueKind.DWord });
        registry.Entries.Add(new() { KeyPath = key, ValueName = "Window", Value = "a", Detection = DetectionRule.Exists });
        var built = Generate(project);

        async Task Expect(GeneratedApp app, string? problem)
        {
            var result = await new PackageTestRunner(app.DetectionScript).RunAsync(false);
            Assert.True(result.ExitCode == (problem == null ? 0 : 1), $"{result.ExitCode}: {result.Output}");
            Assert.Contains(problem == null ? "Installed" : "Not detected: " + problem, result.Output);
        }
        async Task Run(string script)
        {
            var result = await new PackageTestRunner(script).RunAsync(false);
            Assert.True(result.ExitCode == 0, result.Output);
        }

        await Expect(built, "package version 2.1");
        await Run(built.InstallScript);
        await Expect(built, null);
        using (var settings = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key, true)!)
        {
            settings.SetValue("Window", "moved by the user");
            await Expect(built, null);
            settings.SetValue("Mode", 2);
            await Expect(built, $@"registry HKCU\{key} · Mode");
            settings.SetValue("Mode", 1);
        }
        File.WriteAllText(copied, "changed");
        await Expect(built, "content of");
        await Run(built.InstallScript);
        await Expect(built, null);

        // A newer build of the same package: not detected until it is installed, and the old one no longer is afterwards.
        project.Version = "2.10";
        var update = Generate(project);
        await Expect(update, "package version 2.10");
        await Run(update.InstallScript);
        await Expect(update, null);
        await Expect(built, "package version 2.1");
        project.Version = "2.1";
        project.Apps.Single().DetectNewerVersion = true;
        await Expect(Generate(project), null);
        await Run(update.UninstallScript);
        await Expect(update, "package version 2.10");
        Assert.False(File.Exists(copied));
        using var registration = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"SOFTWARE\Intune_{_customer}\{project.GetWin32Apps().Single().DisplayName}");
        Assert.Null(registration);
    }
}
