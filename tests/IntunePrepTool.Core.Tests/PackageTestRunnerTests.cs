using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class PackageTestRunnerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ipt runner's ").FullName;

    [Theory]
    [InlineData(0)]
    [InlineData(3010)]
    [InlineData(1603)]
    public async Task Runs_file_with_source_folder_and_real_exit_code(int code)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_folder, "sample.ps1");
        File.WriteAllText(path, $"Write-Output $PSScriptRoot\nWrite-Output 'sample output'\nexit {code}");
        var test = new PackageTestRunner(path);
        Assert.Contains("sample output", test.Preview);
        var result = await test.RunAsync(false);
        Assert.Contains(_folder, result.Output);
        Assert.Contains("sample output", result.Output);
        Assert.Equal(code, result.ExitCode);
        Assert.Contains(code.ToString(), PackageTestRunner.Describe(result));
    }

    [Fact]
    public async Task Timeout_prevents_continuing_to_next_action()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = new ScriptBuilder();
        ProcessTreeWait.WriteFunction(script);
        // The script's own process is guaranteed to be alive. Poll it without waiting.
        script.Line("$ErrorActionPreference = 'Stop'")
            .Line("Wait-IptProcessTree -Process ([Diagnostics.Process]::GetCurrentProcess()) -TimeoutMinutes 0")
            .Line("Write-Output 'unexpected continuation'")
            .Line("exit 0");
        var file = Path.Combine(_folder, "timeout.ps1");
        File.WriteAllText(file, script.ToString());
        var result = await new PackageTestRunner(file).RunAsync(false);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("still running after 0 minutes", result.Output);
        Assert.DoesNotContain("unexpected continuation", result.Output);
    }

    [Fact]
    public async Task Child_still_running_at_deadline_fails_the_step()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = new ScriptBuilder();
        ProcessTreeWait.WriteFunction(script);
        // Simulate an exited setup and a live child without starting an installer.
        var fixture = """
            $ErrorActionPreference = 'Stop'
            $now = Get-Date
            $setup = [pscustomobject]@{ Id = 101; StartTime = $now.AddSeconds(-1); ExitTime = $now }
            $setup | Add-Member ScriptMethod WaitForExit { return $true }
            function Get-CimInstance {
                [pscustomobject]@{ ProcessId = 102; ParentProcessId = 101; CreationDate = $now; Name = 'demo-child.exe' }
            }
            Wait-IptProcessTree -Process $setup -TimeoutMinutes 0
            exit 0
            """;
        var file = Path.Combine(_folder, "child-timeout.ps1");
        File.WriteAllText(file, script.ToString().Replace("[System.Diagnostics.Process]$Process", "$Process") +
            Environment.NewLine + fixture);
        var result = await new PackageTestRunner(file).RunAsync(false);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Stopped waiting after 0 minutes", result.Output);
        Assert.Contains("demo-child.exe", result.Output);
    }

    [Fact]
    public async Task Generated_install_reports_output_and_preserves_restart_across_actions()
    {
        if (!OperatingSystem.IsWindows()) return;
        var project = new PackageProject { Name = "Example", CustomerName = TestCustomer.New() };
        foreach (var name in new[] { "first setup.msi", "second.msi" })
        {
            var msi = (MsiComponent)project.AddComponent(ComponentKind.Msi, InstallContext.System);
            msi.ProductCode = Guid.NewGuid().ToString("B");
            msi.MsiPath = Path.Combine(_folder, name);
            File.WriteAllText(msi.MsiPath, "fixture only");
            Assert.Equal(name, msi.Title);
        }
        var generated = new ScriptGenerator(_folder).Generate(project, project.GetWin32Apps().Single(), _folder);
        // Replace the process invocation itself. Never launch Windows Installer in a test.
        var script = File.ReadAllText(generated.InstallScript).Replace("Start-Process", "Invoke-FakeInstaller")
            .Replace("OpenBaseKey('LocalMachine'", "OpenBaseKey('CurrentUser'"); // no administrator rights needed
        Assert.DoesNotContain("Start-Process", script);
        var stub = """
            function Invoke-FakeInstaller($FilePath, $ArgumentList, [switch]$Wait, [switch]$PassThru) {
                if ($ArgumentList -like '*first setup.msi*') { return [pscustomobject]@{ ExitCode = 3010 } }
                return [pscustomobject]@{ ExitCode = 0 }
            }
            """;
        File.WriteAllText(generated.InstallScript, stub + Environment.NewLine + script, System.Text.Encoding.UTF8);
        var lines = new TestOutput();
        var result = await new PackageTestRunner(generated.InstallScript).RunAsync(false, lines);
        Assert.Contains("Windows Installer exit code: 3010", lines.Messages);
        Assert.Contains("Windows Installer exit code: 0", lines.Messages);
        Assert.Equal(3010, result.ExitCode);
    }

    private sealed class TestOutput : IProgress<string>
    {
        public List<string> Messages { get; } = [];
        public void Report(string value) => Messages.Add(value);
    }

    [Fact]
    public async Task Rejects_modified_preview()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_folder, "sample.ps1");
        File.WriteAllText(path, "exit 0");
        var test = new PackageTestRunner(path);
        File.WriteAllText(path, "Write-Output 'unexpected'");
        var result = await test.RunAsync(false);
        Assert.Contains("changed after preview", result.Output);
        Assert.DoesNotContain("unexpected", result.Output);
        Assert.False(result.Success);
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
