using System.Diagnostics;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

/// <summary>Runs the generated scripts against an imitation of winget and choco. Outside Windows this needs IPT_PWSH.</summary>
public sealed class PackageManagerDetectionTests : IDisposable
{
    private static readonly string? Shell = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")
        : Environment.GetEnvironmentVariable("IPT_PWSH");
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-managers-").FullName;

    [Theory]
    [InlineData("2.0", "2.0", true)]
    [InlineData("2.0.0", "2.0", true)]
    [InlineData("2.10.1", "2.9", true)]
    [InlineData("2.9", "2.10", false)]
    [InlineData("v3.1", "3.0", true)]
    [InlineData("2.0-beta", "2.0", false)]
    [InlineData("2.0", "2.0-beta", true)]
    [InlineData("1.1.1w", "1.1.1", true)]
    [InlineData("1.1.1", "1.1.1w", false)]
    [InlineData("20261226123456789012.1", "20261226123456789011.9", true)]
    public void Versions_are_compared_as_numbers(string installed, string needed, bool detected)
    {
        AssertDetected(detected, Winget(needed), Table(installed));
        AssertDetected(detected, Chocolatey(needed), nuspec: installed);
    }

    [Theory]
    [InlineData("Unknown", true)]   // no version known: the app is there
    [InlineData("< 2.0", true)]     // may be anything below 2.0, 1.9 included
    [InlineData("< 1.5", false)]
    [InlineData("> 1.0", true)]
    public void Winget_limits_and_unknown_versions_are_understood(string installed, bool detected) =>
        AssertDetected(detected, Winget("1.8"), Table(installed));

    [Fact]
    public void An_app_that_is_absent_is_not_detected()
    {
        AssertDetected(false, Winget("2.0"), "Er is geen pakket gevonden.", -1978335212);
        AssertDetected(false, Winget(null), "Er is geen pakket gevonden.", -1978335212);
        AssertDetected(false, Chocolatey(null));
    }

    [Fact]
    public void Without_a_version_or_with_any_version_the_presence_is_enough()
    {
        AssertDetected(true, Winget(null), Table("1.0"));
        AssertDetected(true, Winget("9.0", any: true), Table("1.0"));
        AssertDetected(true, Chocolatey(null), nuspec: "1.0");
        AssertDetected(true, Chocolatey("9.0", any: true), nuspec: "1.0");
    }

    [Fact]
    public void The_reason_names_both_versions()
    {
        if (Shell is null) return;
        Assert.Contains("(version 1.0, needs 2.0)", Run(Detection(Winget("2.0")), Table("1.0")).Output);
        Assert.Contains("(version 1.0, needs 2.0)", Run(Detection(Chocolatey("2.0")), nuspec: "1.0").Output);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1978335189, 0)]    // no applicable update
    [InlineData(-1978335135, 0)]    // already installed
    [InlineData(-1978334962, 0)]    // a newer version is installed
    [InlineData(-1978334967, 3010)] // restart to finish
    [InlineData(3010, 3010)]
    [InlineData(1603, 1603)]
    public void Winget_exit_codes_are_translated_for_Intune(int code, int expected)
    {
        if (Shell is null) return;
        // Outside Windows only the last byte of an exit code arrives.
        Assert.Equal(OperatingSystem.IsWindows() ? expected : expected & 0xFF, Run(Install(Winget("2.0")), "", code).ExitCode);
    }

    [Fact]
    public void Removing_an_absent_app_succeeds()
    {
        if (Shell is null) return;
        Assert.Equal(0, Run(Uninstall(Winget("2.0")), "", -1978335212).ExitCode);
        var choco = Run(Uninstall(Chocolatey("2.0")), "", 1);
        Assert.Equal(0, choco.ExitCode);
        Assert.DoesNotContain("CALLED", choco.Output);
    }

    [Theory]
    [InlineData(null, "CALLED install demo-app")]
    [InlineData("1.0", "CALLED upgrade demo-app")]
    [InlineData("2.0", null)]
    [InlineData("3.0", null)]
    public void Chocolatey_upgrades_an_older_version_and_leaves_a_newer_one(string? installed, string? call)
    {
        if (Shell is null) return;
        var result = Run(Install(Chocolatey("2.0")), "", 0, installed);
        Assert.True(result.ExitCode == 0, result.Output);
        if (call is null) Assert.DoesNotContain("CALLED", result.Output);
        else
        {
            Assert.Contains(call, result.Output);
            Assert.Contains("--version=2.0", result.Output);
        }
    }

    [Fact]
    public void The_detection_option_survives_saving_and_only_when_used()
    {
        var project = new PackageProject { Name = "Demo" };
        project.Components.Add(Winget("2.0", any: true));
        project.Components.Add(Chocolatey("2.0"));
        var file = Path.Combine(_root, "demo.iptpkg");
        PackageProjectSerializer.Save(project, file);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), "detectAnyVersion", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        var loaded = PackageProjectSerializer.Load(file).Components;
        Assert.True(loaded.OfType<WingetComponent>().Single().DetectAnyVersion);
        Assert.Equal("2.0", loaded.OfType<ChocolateyComponent>().Single().MinimumVersion);
    }

    private static WingetComponent Winget(string? version, bool any = false) =>
        new() { PackageId = "Vendor.Demo", Version = version, DetectAnyVersion = any };

    private static ChocolateyComponent Chocolatey(string? version, bool any = false) =>
        new() { PackageId = "demo-app", Version = version, DetectAnyVersion = any };

    // The headers are translated on the device. The name holds a number that must not be taken for the version.
    private static string Table(string version) => $"""
        Naam                 Id           Versie    Beschikbaar Bron
        ------------------------------------------------------------
        Demo 9.9 for Windows Vendor.Demo  {version}  10.0  winget
        """;

    private void AssertDetected(bool expected, PackageComponent component, string output = "", int code = 0, string? nuspec = null)
    {
        if (Shell is null) return;
        var result = Run(Detection(component), output, code, nuspec);
        Assert.True(result.ExitCode == (expected ? 0 : 1), $"{result.ExitCode}: {result.Output}");
        Assert.Contains(expected ? "Installed" : "Not detected", result.Output);
    }

    // The parts around an action are those of ScriptGenerator, without the registration in the registry.
    private static string Detection(PackageComponent component) => Write((writer, script) =>
    {
        script.Line("$ErrorActionPreference = 'Stop'").Line("$check = 'the app'")
            .Line("function Exit-NotDetected { Write-Output \"Not detected: $check\"; exit 1 }");
        writer.WriteDetection(script, component, new PackageProject());
        script.Line("Write-Output 'Installed'").Line("exit 0");
    });

    private static string Install(PackageComponent component) => Action((writer, script) => writer.WriteInstall(script, component, new PackageProject()));
    private static string Uninstall(PackageComponent component) => Action((writer, script) => writer.WriteUninstall(script, component, new PackageProject()));

    private static string Action(Action<PackageManagerScriptWriter, ScriptBuilder> write) => Write((writer, script) =>
    {
        script.Line("$ErrorActionPreference = 'Stop'").Line("$restartRequired = $false");
        write(writer, script);
        script.Line("if ($restartRequired) { exit 3010 }").Line("exit 0");
    });

    private static string Write(Action<PackageManagerScriptWriter, ScriptBuilder> write)
    {
        var script = new ScriptBuilder();
        write(new PackageManagerScriptWriter(ComponentKind.Winget), script);
        return script.ToString();
    }

    private (int ExitCode, string Output) Run(string script, string output = "", int code = 0, string? nuspec = null)
    {
        var device = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        var manager = Path.Combine(device, "manager.ps1");
        File.WriteAllText(manager, $"'CALLED ' + ($args -join ' ')\n@'\n{output}\n'@ -split \"`r?`n\"\nexit {code}\n");
        if (nuspec is not null)
        {
            var folder = Directory.CreateDirectory(Path.Combine(device, "lib", "demo-app")).FullName;
            File.WriteAllText(Path.Combine(folder, "demo-app.nuspec"), $"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2015/06/nuspec.xsd"><metadata><id>demo-app</id><version>{nuspec}</version></metadata></package>
                """, new System.Text.UTF8Encoding(true));
        }
        // Only the search for the program is replaced: everything after it is the script that goes to the device.
        const string check = "if (-not $manager -or";
        const string checkChoco = "[IO.Path]::Combine($chocoRoot, 'bin', 'choco.exe')";
        var fake = ScriptBuilder.Quote(manager);
        var text = script.Replace(checkChoco, fake).Replace(check, $"$manager = {fake}\n{check}");
        var copy = Path.Combine(device, "script.ps1");
        File.WriteAllText(copy, "function Get-AppxPackage { }\n" + text, System.Text.Encoding.UTF8);
        var start = new ProcessStartInfo(Shell!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in (string[])["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", copy]) start.ArgumentList.Add(argument);
        start.Environment["ChocolateyInstall"] = device;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var text2 = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, text2 + error.Result);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
