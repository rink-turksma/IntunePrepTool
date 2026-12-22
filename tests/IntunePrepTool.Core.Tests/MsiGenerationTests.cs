using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class MsiGenerationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-msi-").FullName;
    private readonly PackageProject _project = new() { Name = "Example" };

    private string Source(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
        return path;
    }

    private MsiComponent Add(string file)
    {
        var action = (MsiComponent)_project.AddComponent(ComponentKind.Msi, InstallContext.System);
        action.MsiPath = Source(file);
        action.ProductCode = Guid.NewGuid().ToString("B").ToUpperInvariant();
        return action;
    }

    private GeneratedApp Generate() => new ScriptGenerator(@"%ProgramData%\Log folder").Generate(
        _project, _project.GetWin32Apps().First(), _root);

    [Fact]
    public async Task Optional_version_check_handles_both_views_and_missing_versions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var msi = Add("upgrade.msi");
        msi.DetectProductVersion = true;
        msi.ProductVersion = "unknown";
        Assert.NotEmpty(msi.Validate());
        msi.ProductVersion = "2.10.0";
        var saved = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(_project));
        var build = new ScriptGenerator().Generate(saved, saved.GetWin32Apps().Single(), _root);
        var detection = MsixMetadataTests.Registered(File.ReadAllText(build.DetectionScript));
        Assert.Contains("DisplayVersion", detection);
        const string open = "[Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', $view)";
        Assert.Contains(open, detection);
        foreach (var (first, second, expected) in new[]
        {
            ("2.9.9", "2.9.10", 1), ("", "2.10", 0), ("2.10.0.1", "", 0), ("unknown", "", 1)
        })
        {
            var mock = $$"""
                $fake = [pscustomobject]@{}
                $fake | Add-Member ScriptMethod Dispose {}
                $fake | Add-Member ScriptMethod OpenSubKey { return $this }
                $fake | Add-Member ScriptMethod GetValue {
                    if ($view -eq 'Registry64') { return '{{first}}' }
                    return '{{second}}'
                }
                """;
            File.WriteAllText(build.DetectionScript, mock + Environment.NewLine + detection.Replace(open, "$fake"), System.Text.Encoding.UTF8);
            var result = await new PackageTestRunner(build.DetectionScript).RunAsync(false);
            Assert.True(result.ExitCode == expected, $"{first}, {second}: {result.Output}");
        }
    }

    [Fact]
    public void One_script_pair_per_system_app_reverses_removal_and_excludes_user_actions()
    {
        _project.ContextMode = PackageContextMode.SystemAndUser;
        var a = Add("first.msi");
        var b = Add("second.msi");
        _project.AddComponent(ComponentKind.Registry, InstallContext.User);
        var app = Generate();
        Assert.Equal(3, Directory.GetFiles(app.SourceFolder, "*.ps1").Length);
        var install = File.ReadAllText(app.InstallScript);
        var remove = File.ReadAllText(app.UninstallScript);
        Assert.True(install.IndexOf("first.msi") >= 0 && install.IndexOf("first.msi") < install.IndexOf("second.msi"));
        Assert.True(remove.IndexOf("/x " + b.ProductCode) >= 0 && remove.IndexOf("/x " + b.ProductCode) < remove.IndexOf("/x " + a.ProductCode));
        Assert.Contains("exit 3010", install);
        Assert.Contains("1605", remove);
        var detection = File.ReadAllText(app.DetectionScript);
        Assert.Contains(a.ProductCode!, detection);
        Assert.Contains(b.ProductCode!, detection);
        Assert.DoesNotContain("DisplayVersion", detection);
        Assert.Throws<IOException>(() => Generate());
    }

    [Fact]
    public void Preserves_settings_and_quotes_files_and_properties()
    {
        var msi = Add("O'Brien Setup.msi");
        msi.MstPath = Source("company profile.mst");
        msi.MspPath = Source("upgrade.msp");
        msi.InstallArguments = "/qn NAME=\"A's $value\"";
        msi.UninstallArguments = "/quiet";
        msi.LogLevel = MsiLogLevel.Status;
        var path = Path.Combine(_root, "example.iptpkg");
        PackageProjectSerializer.Save(_project, path);
        var loaded = PackageProjectSerializer.Load(path);
        var app = new ScriptGenerator().Generate(loaded, loaded.GetWin32Apps().Single(), _root);
        var text = File.ReadAllText(app.InstallScript);
        Assert.Contains("O''Brien Setup.msi", text);
        Assert.Contains("A''s $value", text);
        Assert.Contains("TRANSFORMS=", text);
        Assert.Contains("PATCH=", text);
        Assert.Contains("/li ", text);
        Assert.Contains("/quiet", File.ReadAllText(app.UninstallScript));
        Assert.True(File.Exists(Path.Combine(app.SourceFolder, "company profile.mst")));
        Assert.True(File.Exists(Path.Combine(app.SourceFolder, "upgrade.msp")));
    }

    [Fact]
    public void Rejects_bad_code_and_incorrect_extension()
    {
        var msi = Add("bad.exe");
        msi.ProductCode = "unknown";
        Assert.Equal(2, msi.Validate().Count());
        Assert.Throws<InvalidOperationException>(() => Generate());
    }

    [Fact]
    public void Rejects_missing_patch_and_conflicting_sources_before_publishing()
    {
        var msi = Add("setup.msi");
        msi.MspPath = Path.Combine(_root, "missing.msp");
        Assert.Throws<FileNotFoundException>(() => Generate());
        msi.MspPath = null;
        Add(Path.Combine("other", "setup.msi"));
        Assert.Throws<InvalidOperationException>(() => Generate());
        Assert.False(Directory.Exists(Path.Combine(_root, "System", "source")));
    }

    [Fact]
    public void Never_silently_skips_an_unsupported_system_action()
    {
        Add("setup.msi");
        _project.Components.Add(new UnsupportedAction());
        Assert.Throws<NotSupportedException>(() => Generate());
    }

    private sealed class UnsupportedAction : PackageComponent
    {
        public override ComponentKind Kind => (ComponentKind)int.MaxValue;
        protected override IEnumerable<ValidationIssue> ValidateCore() => [];
    }

    public void Dispose() => Directory.Delete(_root, true);
}
