using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class RegistryActionTests
{
    [Fact]
    public async Task Round_trip_all_types_in_memory_without_opening_windows_registry()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("ipt-registry");
        try
        {
            var project = new PackageProject { Name = "Settings", ContextMode = PackageContextMode.User };
            var action = (RegistryComponent)project.AddComponent(ComponentKind.Registry, InstallContext.User);
            string[] data = ["O'Brien", "%TEMP%", "4294967295", "18446744073709551615", "first\r\nsecond", "00 FF 08"];
            foreach (var type in Enum.GetValues<RegistryValueKind>())
            {
                action.Entries.Add(new() { KeyPath = @"SOFTWARE\Demo", ValueName = type.ToString(), ValueKind = type, Value = data[(int)type] });
                action.Entries.Add(new() { KeyPath = @"SOFTWARE\Demo", ValueName = type.ToString(), Action = RegistryAction.RemoveValue, OnUninstall = true });
            }
            var app = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), root.FullName);
            string Isolate(string path)
            {
                const string call = "[Microsoft.Win32.RegistryKey]::OpenBaseKey('CurrentUser', 'Registry64')";
                var code = File.ReadAllText(path);
                Assert.Contains(call, code);
                code = code.Replace(call, "$mock").Replace("exit 0", "return");
                Assert.DoesNotContain("OpenBaseKey", code);
                return "& {" + Environment.NewLine + code + Environment.NewLine + "}" + Environment.NewLine;
            }
            var setup = """
                $ErrorActionPreference = 'Stop'
                $mock = [pscustomobject]@{ Data = @{}; Kinds = @{} }
                $mock | Add-Member ScriptMethod Dispose {}
                $registration = [pscustomobject]@{ Data = @{}; SubKeyCount = 0; ValueCount = 0 }
                $registration | Add-Member ScriptMethod Dispose {}
                $registration | Add-Member ScriptMethod SetValue { $this.Data[$args[0]] = $args[1] }
                $registration | Add-Member ScriptMethod GetValue { $this.Data[$args[0]] }
                $mock | Add-Member ScriptMethod CreateSubKey { if ($args[0] -like 'SOFTWARE\IntunePrepTool*') { return $registration }; return $this }
                $mock | Add-Member ScriptMethod OpenSubKey { if ($args[0] -like 'SOFTWARE\IntunePrepTool*') { return $registration }; return $this }
                $mock | Add-Member ScriptMethod DeleteSubKeyTree { $registration.Data.Clear() }
                $mock | Add-Member ScriptMethod DeleteSubKey {}
                $mock | Add-Member ScriptMethod SetValue { $this.Data[$args[0]] = $args[1]; $this.Kinds[$args[0]] = $args[2] }
                $mock | Add-Member ScriptMethod GetValueKind { $this.Kinds[$args[0]] }
                $mock | Add-Member ScriptMethod GetValueNames { $this.Data.Keys }
                $mock | Add-Member ScriptMethod GetValue { return ,$this.Data[$args[0]] }
                $mock | Add-Member ScriptMethod DeleteValue { $this.Data.Remove($args[0]) }
                """;
            var test = Path.Combine(root.FullName, "test.ps1");
            var code = setup + Environment.NewLine + Isolate(app.InstallScript) +
                "if ($mock.Data.Count -ne 6 -or $registration.Data['Version'] -ne '1.0.0') { throw 'Set failed' }\n" + Isolate(app.DetectionScript) +
                Isolate(app.UninstallScript) + "if ($mock.Data.Count -or $registration.Data.Count) { throw 'Remove failed' }\nWrite-Output 'Round trip complete'";
            File.WriteAllText(test, code, System.Text.Encoding.UTF8);
            var result = await new PackageTestRunner(test).RunAsync(false);
            Assert.True(result.ExitCode == 0 && result.Output.Contains("Round trip complete"), result.Output);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Invalid_hive_and_malformed_data_block_generation()
    {
        var action = new RegistryComponent();
        action.Entries.Add(new() { KeyPath = @"HKCU\SOFTWARE\Test", ValueKind = RegistryValueKind.Binary, Value = "00 F" });
        action.Entries.Add(new() { KeyPath = @"SOFTWARE\Test", ValueKind = RegistryValueKind.DWord, Value = "-1" });
        Assert.Equal(3, action.Validate().Count());
    }
}
