using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Tests;

public sealed class RemediationTests
{
    [Fact]
    public async Task Rechecks_exact_id_before_upgrading_and_never_installs_a_missing_app()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("ipt-remediation");
        try
        {
            var folder = WingetRemediation.Save(root.FullName, "Contoso.Demo", InstallContext.User);
            var detect = Path.Combine(folder, "detection.ps1");
            var fix = Path.Combine(folder, "remediate.ps1");
            async Task Check(string path, string match, int queryExit, int expected, bool upgrade)
            {
                var code = File.ReadAllText(path);
                Assert.Contains("'--scope', 'user'", code);
                Assert.Contains("--upgrade-available", code);
                var stub = $$"""
                    $manager = 'mock'
                    function Test-Manager {
                        if ($args[0] -eq 'list') {
                            $global:LASTEXITCODE = {{queryExit}}
                            Write-Output 'Demo   {{match}}   1.0   2.0'
                        } else {
                            $global:LASTEXITCODE = 0
                            Write-Output 'Mock upgrade'
                        }
                    }
                    """;
                var sandbox = stub + Environment.NewLine + code[code.IndexOf("$options =", StringComparison.Ordinal)..]
                    .Replace("& $manager ", "Test-Manager ");
                Assert.DoesNotContain("& $manager", sandbox);
                var sample = Path.Combine(root.FullName, "test.ps1");
                File.WriteAllText(sample, sandbox);
                var result = await new PackageTestRunner(sample).RunAsync(false);
                Assert.True(expected == result.ExitCode, result.Output);
                Assert.Equal(upgrade, result.Output.Contains("Mock upgrade"));
            }
            await Check(detect, "Contoso.Demo", 0, 1, false);
            await Check(fix, "Contoso.Demo", 0, 0, true);
            await Check(fix, "Contoso.DemoPreview", 0, 0, false);
            await Check(fix, "Contoso.Demo", -1978335212, 0, false);
            await Check(fix, "Contoso.Demo", 55, 2, false);
            Assert.Throws<InvalidOperationException>(() => WingetRemediation.Generate("bad id", InstallContext.System, true));
        }
        finally { root.Delete(true); }
    }
}
