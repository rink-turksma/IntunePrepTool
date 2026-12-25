using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class ExeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt exe ").FullName;
    private readonly PackageProject _project = new() { Name = "Example" };
    private ExeComponent Setup()
    {
        var exe = (ExeComponent)_project.AddComponent(ComponentKind.Exe, InstallContext.System);
        exe.ExePath = Path.Combine(_root, "Setup O'Brien.exe");
        File.WriteAllText(exe.ExePath, "test fixture, never executed");
        exe.InstallArguments = "/silent\r\n/path=\"C:\\Two words\"";
        return exe;
    }

    private GeneratedApp Build() => new ScriptGenerator().Generate(_project, _project.GetWin32Apps().Single(), _root);

    private static UninstallEntry Sample(string command) =>
        new(InstallContext.System, "Registry64", "Contoso", "Contoso", "1.0", "Example", command, "");

    [Fact]
    public void Msi_parameters_wrap_and_keep_quotes_in_both_directions()
    {
        var msi = (MsiComponent)_project.AddComponent(ComponentKind.Msi, InstallContext.System);
        msi.MsiPath = Path.Combine(_root, "a.msi");
        File.WriteAllText(msi.MsiPath, "fixture");
        msi.ProductCode = Guid.NewGuid().ToString();
        var value = new string('A', 6000);
        msi.InstallArguments = $"/qn\r\nTARGET=\"O'Brien  Tools\" ID={value}";
        msi.UninstallArguments = $"/quiet\nID={value} REMOVE=ALL";
        var copy = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(_project));
        var app = new ScriptGenerator().Generate(copy, copy.GetWin32Apps().Single(), _root);
        Assert.Contains($"/qn TARGET=\"O''Brien  Tools\" ID={value}", File.ReadAllText(app.InstallScript));
        Assert.Contains($"/quiet ID={value} REMOVE=ALL", File.ReadAllText(app.UninstallScript));
    }

    [Fact]
    public void Installation_can_be_tested_before_removal_is_configured()
    {
        var exe = Setup();
        Assert.Empty(exe.ValidateInstall());
        Assert.Throws<InvalidOperationException>(() => Build());
        var test = new ScriptGenerator().GenerateInstallTest(_project, _project.GetWin32Apps().Single(), _root);
        Assert.False(File.Exists(Path.Combine(test.SourceFolder, "uninstall.ps1")));
        var script = File.ReadAllText(test.InstallScript);
        Assert.Contains("Setup O''Brien.exe", script);
        Assert.Contains("/silent /path=\"C:\\Two words\"", script);
        Assert.Contains("Start-Process @options", script);
        Assert.Contains("exit 3010", script);
    }

    [Fact]
    public void Changes_preserve_scope_view_and_full_quiet_command()
    {
        var a = Sample(@"""C:\Program Files\Acme\uninstall.exe"" /remove");
        var b = a with { View = "Registry32" };
        var changed = b with { QuietCommand = @"""C:\Program Files\Acme\uninstall.exe"" /S /path=""A B""" };
        var user = a with { Context = InstallContext.User, Command = @"%LOCALAPPDATA%\Acme\remove.exe /quiet" };
        var delta = UninstallDiscovery.Compare([a, b, a with { Key = "removed" }], [a, changed, user]);
        Assert.Equal(2, delta.Count);
        Assert.True(delta[0].IsNew);
        Assert.False(delta[1].IsNew);
        Assert.True(delta[1].Quiet);
        Assert.Equal(@"C:\Program Files\Acme\uninstall.exe", delta[1].Target);
        Assert.Equal("/S /path=\"A B\"", delta[1].Arguments);
        var exe = Setup();
        Assert.Throws<InvalidOperationException>(() => delta[0].ApplyTo(exe));
        delta[1].ApplyTo(exe);
        var built = Build();
        Assert.Contains("Registry32", File.ReadAllText(built.DetectionScript));
        Assert.Contains("Contoso", File.ReadAllText(built.DetectionScript));
        Assert.Contains("uninstall.exe", File.ReadAllText(built.UninstallScript));
        Assert.False(File.Exists(Path.Combine(built.SourceFolder, "uninstall.exe")));
    }

    [Theory]
    [InlineData("MsiExec.exe /I{1177A8AD-2E30-4300-9003-9A4EADDB983D}", "/qn /norestart")]
    [InlineData("\"C:\\Windows\\System32\\msiexec.exe\" /X {1177A8AD-2E30-4300-9003-9A4EADDB983D} /quiet", "/norestart /quiet")]
    [InlineData("msiexec /x {1177A8AD-2E30-4300-9003-9A4EADDB983D} /qn /norestart CONFIG=\"Data Folder\"", "/qn /norestart CONFIG=\"Data Folder\"")]
    public void Msi_wrappers_become_product_code_removal(string command, string options)
    {
        var exe = Setup();
        var proposal = Assert.Single(UninstallDiscovery.Compare([], [Sample(command)]));
        proposal.ApplyTo(exe);
        Assert.Equal(ExeUninstallMode.MsiExec, exe.UninstallMode);
        Assert.Equal(options, exe.UninstallArguments);
        Assert.Contains("/x {1177A8AD-2E30-4300-9003-9A4EADDB983D} " + options, File.ReadAllText(Build().UninstallScript));
    }

    [Fact]
    public void Restart_request_is_not_proposed_as_a_silent_removal()
    {
        var candidate = Sample("msiexec.exe /X {1177A8AD-2E30-4300-9003-9A4EADDB983D} /forcerestart");
        Assert.Equal(ExeUninstallMode.Unconfigured, Assert.Single(UninstallDiscovery.Compare([], [candidate])).Mode);
    }

    [Fact]
    public void Embedded_msiexec_does_not_replace_the_actual_command()
    {
        const string tail = @"C:\Windows\System32\msiexec.exe /X {1177A8AD-2E30-4300-9003-9A4EADDB983D}";
        var commands = new[] { Sample(@"C:\Windows\System32\cmd.exe /c " + tail),
            Sample(@"C:\App\remove.exe /log " + tail) with { Key = "second" } };
        var results = UninstallDiscovery.Compare([], commands);
        Assert.Contains(results, x => x.Mode == ExeUninstallMode.Unconfigured);
        Assert.Contains(results, x => x.Target == @"C:\App\remove.exe" && x.Arguments == "/log " + tail);
    }

    [Fact]
    public void Setup_and_child_timeouts_fail_before_writing_a_success_marker()
    {
        var exe = Setup();
        exe.UninstallMode = ExeUninstallMode.SameExe;
        exe.UninstallArguments = "/remove";
        var app = Build();
        foreach (var file in new[] { app.InstallScript, app.UninstallScript })
        {
            var script = File.ReadAllText(file);
            Assert.Contains("if (-not $Process.WaitForExit($TimeoutMinutes * 60000))", script);
            Assert.Contains("throw \"Stopped waiting after", script);
            Assert.DoesNotContain("$Process.WaitForExit()", script);
        }
    }

    [Fact]
    public void User_suggestion_works_in_every_profile()
    {
        var user = Sample(@"""C:\Users\Rink\AppData\Local\Acme\un.exe"" /S _?=C:\Users\RINK\AppData\Roaming\Acme /log=C:\Users\Rinko\x") with { Context = InstallContext.User };
        var profile = ProfileFolders.Of(@"C:\Users\Rink");
        var suggestion = Assert.Single(UninstallDiscovery.Suggest([], [user, user with { View = "Registry32" }], profile));
        Assert.Equal(@"%LOCALAPPDATA%\Acme\un.exe", suggestion.Target);
        Assert.Equal(@"/S _?=%APPDATA%\Acme /log=C:\Users\Rinko\x", suggestion.Arguments);
        Assert.Contains(@"C:\Users\Rink\", suggestion.Entry.Command);
        // For a System app the path is a real path on the device.
        Assert.StartsWith(@"C:\Users\Rink", Assert.Single(UninstallDiscovery.Suggest([], [user with { Context = InstallContext.System }], profile)).Target);

        _project.AddApp(new(InstallContext.User, PackageArchitecture.X64));
        foreach (var other in _project.Targets.Where(t => t.Context == InstallContext.System).ToList()) _project.RemoveApp(other);
        var exe = (ExeComponent)_project.AddComponent(ComponentKind.Exe, InstallContext.User);
        exe.ExePath = Path.Combine(_root, "setup.exe");
        File.WriteAllText(exe.ExePath, "fixture");
        exe.InstallArguments = "/S /x=%APPDATA%";
        suggestion.ApplyTo(exe);
        Assert.DoesNotContain(exe.Validate(), i => i.Message.Contains("profile of one user"));
        var app = Build();
        Assert.Contains("$options.ArgumentList.Replace('%APPDATA%', $env:APPDATA)", File.ReadAllText(app.UninstallScript));
        Assert.DoesNotContain("ArgumentList.Replace", File.ReadAllText(app.InstallScript));
        exe.UninstallExePath = @"C:\Users\Rink\AppData\Local\Acme\un.exe";
        Assert.Contains(exe.Validate(), i => i.Message.Contains("profile of one user"));
        exe.UninstallExePath = @"C:\Users\Public\Acme\un.exe";
        Assert.DoesNotContain(exe.Validate(), i => i.Message.Contains("profile of one user"));
    }

    [Fact]
    public void No_change_and_unsupported_commands_do_not_guess()
    {
        var a = Sample(@"C:\Windows\System32\cmd.exe /c other-command");
        Assert.Empty(UninstallDiscovery.Compare([a], [a]));
        var proposal = Assert.Single(UninstallDiscovery.Compare([], [a]));
        Assert.Equal(ExeUninstallMode.Unconfigured, proposal.Mode);
        Assert.Throws<InvalidOperationException>(() => proposal.ApplyTo(Setup()));
    }

    [Fact]
    public void Script_and_exe_share_sources_and_update_keeps_a_private_copy()
    {
        var ps = (PowerShellScriptComponent)_project.AddComponent(ComponentKind.PowerShellScript, InstallContext.System);
        ps.SetCode(false, "Write-Output 'test'");
        PackageProjectSerializer.Save(_project, Path.Combine(_root, "test.iptpkg"));
        var source = PackageSources.Prepare(_project, ps);
        File.WriteAllText(Path.Combine(source, "support.txt"), "shared");
        var exe = Setup();
        exe.UninstallMode = ExeUninstallMode.SameExe;
        exe.UninstallArguments = "/remove /quiet";
        Assert.Equal(source, PackageSources.Prepare(_project, exe));
        var app = Build();
        Assert.Contains("/remove /quiet", File.ReadAllText(app.UninstallScript));
        Assert.True(File.Exists(Path.Combine(app.SourceFolder, "support.txt")));
        var copy = PackageUpdate.Create(_project, "2", _root);
        var newExe = copy.Components.OfType<ExeComponent>().Single();
        Assert.NotEqual(exe.ExePath, newExe.ExePath);
        Assert.True(File.Exists(newExe.ExePath));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
