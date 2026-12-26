using System.Diagnostics;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Sandbox;

namespace IntunePrepTool.Core.Tests;

public sealed class SandboxTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt sandbox & test ").FullName;
    private readonly List<string> _lines = [];
    private readonly Output _output;

    public SandboxTests() => _output = new(_lines);

    public void Dispose()
    {
        for (var i = 0; ; i++)
            try { Directory.Delete(_root, true); return; }
            catch (IOException) when (i < 20) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) when (i < 20) { Thread.Sleep(200); }
    }

    private sealed class Output(List<string> lines) : IProgress<string>
    {
        public void Report(string value) { lock (lines) lines.Add(value); }
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private SandboxSession Session(bool capture = false, bool network = true)
    {
        var source = Folder("source");
        File.WriteAllText(Path.Combine(source, "install.ps1"), "exit 0");
        return SandboxSession.Create(new SandboxOptions
        {
            Apps = [new("Contoso & <Sons>", InstallContext.System, source), new("Settings", InstallContext.User, source)],
            Network = network, CaptureToolFolder = capture ? Folder("tool") : null
        }, _root);
    }

    [Fact]
    public void Only_the_result_folder_is_writable_for_the_sandbox()
    {
        using var session = Session(network: false);
        var xml = System.Xml.Linq.XDocument.Load(session.ConfigurationFile).Root!;
        Assert.Equal("Disable", xml.Element("Networking")!.Value);
        Assert.Equal("Disable", xml.Element("ClipboardRedirection")!.Value);
        var maps = xml.Descendants("MappedFolder").Select(m => (Host: m.Element("HostFolder")!.Value, Guest: m.Element("SandboxFolder")!.Value, ReadOnly: m.Element("ReadOnly")!.Value)).ToArray();
        Assert.Equal([@"C:\IptInput", @"C:\IptResult", @"C:\IptApps\0", @"C:\IptApps\1"], maps.Select(m => m.Guest));
        Assert.Equal(session.ResultFolder, Assert.Single(maps, m => m.ReadOnly == "false").Host);
        var input = maps[0].Host;
        var job = JsonSerializer.Deserialize<SandboxJob>(File.ReadAllText(Path.Combine(input, "job.json")))!;
        Assert.False(job.Capture);
        Assert.Equal(["System", "User"], job.Apps.Select(a => a.Context));
        Assert.Equal("Contoso & <Sons>", job.Apps[0].Name);
        Assert.Contains("WDAGUtilityAccount", File.ReadAllText(Path.Combine(input, "agent.ps1")));
        Assert.Contains(@"-File C:\IptInput\agent.ps1", xml.Descendants("Command").Single().Value);
    }

    [Fact]
    public void Capture_adds_the_tool_and_the_clipboard_and_an_ended_session_leaves_nothing()
    {
        string file;
        using (var session = Session(capture: true))
        {
            file = session.ConfigurationFile;
            var xml = System.Xml.Linq.XDocument.Load(file).Root!;
            Assert.Equal("Enable", xml.Element("ClipboardRedirection")!.Value);
            Assert.Equal("true", xml.Descendants("MappedFolder").Single(m => m.Element("SandboxFolder")!.Value == @"C:\IptTool").Element("ReadOnly")!.Value);
        }
        Assert.False(Directory.Exists(Path.GetDirectoryName(file)));
    }

    // The other side of the channel: answers each command with a log and an exit code.
    private static async Task Guest(string commands, string results, Func<string, (string Log, string File, string Text)> answer, CancellationToken stop)
    {
        for (int beat = 1, next = 1; !stop.IsCancellationRequested; beat++)
        {
            await File.WriteAllTextAsync(Path.Combine(results, "alive.txt"), beat.ToString(), CancellationToken.None);
            var name = next.ToString("0000");
            var command = Path.Combine(commands, name + ".cmd");
            if (File.Exists(command))
            {
                // Windows can expose the new name before File.Move releases its rename handle.
                // The host closes the temporary file before publishing the command.
                using var reader = new StreamReader(new FileStream(command, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete));
                var (log, file, text) = answer(await reader.ReadToEndAsync(CancellationToken.None));
                await File.WriteAllTextAsync(Path.Combine(results, name + ".log"), log, CancellationToken.None);
                await File.WriteAllTextAsync(Path.Combine(results, name + file), text, CancellationToken.None);
                next++;
            }
            await Task.Delay(10, CancellationToken.None);
        }
    }

    private async Task<T> WithGuest<T>(Func<string, (string, string, string)> answer, Func<SandboxChannel, Task<T>> run)
    {
        string commands = Folder("commands"), results = Folder("results");
        using var stop = new CancellationTokenSource();
        var guest = Guest(commands, results, answer, stop.Token);
        try
        {
            var channel = new SandboxChannel(commands, results) { Poll = TimeSpan.FromMilliseconds(10), SilenceLimit = TimeSpan.FromSeconds(20) };
            await channel.WaitReadyAsync(TimeSpan.FromSeconds(20), default);
            return await run(channel);
        }
        finally { stop.Cancel(); await guest; }
    }

    [Theory]
    [InlineData(1, 0, 0, 0, 1, true, "Installed, detected and uninstalled.")]
    [InlineData(1, 3010, 0, 0, 1, true, "asks for a restart")]
    [InlineData(0, 0, 0, 0, 1, false, "before it is installed")]
    [InlineData(1, 1603, 0, 0, 1, false, "1603")]
    [InlineData(1, 0, 1, 0, 1, false, "does not find")]
    [InlineData(1, 0, 0, 5, 1, false, "exit code 5")]
    [InlineData(1, 0, 0, 0, 0, false, "still finds")]
    public async Task Test_follows_the_steps_of_intune(int before, int install, int after, int uninstall, int end, bool success, string text)
    {
        var detections = new Queue<int>([before, after, end]);
        var result = await WithGuest(command =>
        {
            Assert.EndsWith("|0", command);
            var action = command.Split('|')[0];
            var code = action switch { "install" => install, "uninstall" => uninstall, _ => detections.Dequeue() };
            return ($"log of {action} ünicode\r\nlast line without end", ".exit", code.ToString());
        }, async channel =>
        {
            var test = new SandboxTest(channel);
            var first = await test.InstallAsync(_output, default);
            return first.Success ? await test.UninstallAsync(_output, default) : first;
        });
        Assert.Equal(success, result.Success);
        Assert.Contains(text, result.Text);
        Assert.Contains("log of detection ünicode", _lines);
        Assert.Contains("last line without end", _lines);
    }

    [Fact]
    public async Task Closed_sandbox_and_agent_errors_are_reported()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WithGuest(_ => ("", ".error", "Unknown command"), c => c.RunAsync("install", 0, _output, default)));
        Assert.Contains("Unknown command", error.Message);

        string commands = Folder("c2"), results = Folder("r2");
        var channel = new SandboxChannel(commands, results) { Poll = TimeSpan.FromMilliseconds(10), SilenceLimit = TimeSpan.FromMilliseconds(200) };
        await Assert.ThrowsAsync<SandboxClosedException>(() => channel.WaitReadyAsync(TimeSpan.FromMilliseconds(100), default));
        File.WriteAllText(Path.Combine(results, "alive.txt"), "1");
        await channel.WaitReadyAsync(TimeSpan.FromSeconds(1), default);
        await Assert.ThrowsAsync<SandboxClosedException>(() => channel.RunAsync("install", 0, _output, default));
        using var stop = new CancellationTokenSource(50);
        File.WriteAllText(Path.Combine(results, "alive.txt"), "2");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.RunAsync("install", 0, _output, stop.Token));
    }

    /// <summary>
    /// The real agent with the real Windows PowerShell. The guard and the fixed C:\ are replaced, because this is not a Sandbox.
    /// </summary>
    private static async Task WithAgent(InstallContext context, Action<string> prepare, Func<SandboxChannel, Task> run, int commands = 9)
    {
        var drive = Directory.CreateTempSubdirectory("iptagent").FullName; // the agent uses paths without spaces
        try
        {
            string input = Path.Combine(drive, "IptInput"), results = Path.Combine(drive, "IptResult"), app = Path.Combine(drive, "IptApps", "0");
            foreach (var folder in new[] { Path.Combine(input, "commands"), results, app }) Directory.CreateDirectory(folder);
            prepare(app);
            File.WriteAllText(Path.Combine(input, "job.json"), JsonSerializer.Serialize(new SandboxJob(false, null, PackageArchitecture.X64, [new("Contoso", context.ToString())])));
            var script = SandboxSession.AgentScript();
            foreach (var (from, to) in new[] { (@"$root = 'C:\'", $@"$root = '{drive}\'"), ("$env:USERNAME -ne 'WDAGUtilityAccount'", "$false"), ("$env:USERNAME -eq 'WDAGUtilityAccount'", "$false") })
            {
                Assert.Contains(from, script);
                script = script.Replace(from, to);
            }
            File.WriteAllText(Path.Combine(input, "agent.ps1"), script);
            using var agent = Process.Start(new ProcessStartInfo(Prerequisites.LocalEnvironment.WindowsPowerShellPath,
                $"-NoProfile -ExecutionPolicy Bypass -File \"{input}\\agent.ps1\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
            var problem = agent.StandardError.ReadToEndAsync();
            try
            {
                var channel = new SandboxChannel(Path.Combine(input, "commands"), results);
                await channel.WaitReadyAsync(TimeSpan.FromSeconds(60), default);
                await run(channel);
                File.WriteAllText(Path.Combine(input, "close"), "");
                Assert.True(agent.WaitForExit(20_000));
                Assert.Equal("", await problem);
            }
            finally
            {
                if (!agent.HasExited) agent.Kill(true);
                if (context == InstallContext.System)
                    for (var i = 1; i <= commands; i++)
                        Process.Start(new ProcessStartInfo("schtasks.exe", $"/Delete /TN Ipt{i:0000} /F") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!.WaitForExit();
            }
        }
        finally { try { Directory.Delete(drive, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private static bool BuildServer => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

    /// <summary>The SYSTEM part needs administrator rights and runs on the build server.</summary>
    [Theory]
    [InlineData(InstallContext.User)]
    [InlineData(InstallContext.System)]
    public async Task Agent_runs_the_scripts_of_a_package(InstallContext context)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (context == InstallContext.System && !(Prerequisites.LocalEnvironment.IsElevated && BuildServer)) return;
        await WithAgent(context, app =>
        {
            Directory.CreateDirectory(Path.Combine(app, "sub"));
            File.WriteAllText(Path.Combine(app, "sub", "data.txt"), "from the package");
            File.WriteAllText(Path.Combine(app, "install.ps1"),
                "Write-Output \"as $([Security.Principal.WindowsIdentity]::GetCurrent().User.Value)\"; Write-Output (Get-Content .\\sub\\data.txt); Write-Output 'één'; Start-Sleep 2; Write-Warning 'late'; exit 3010", new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(app, "detection.ps1"), "throw 'broken'", new UTF8Encoding(true));
        }, async channel =>
        {
            var apps = await channel.ReadInstalledAsync(default);
            Assert.All(apps, a => Assert.True((a.Command + a.QuietCommand).Length > 0));
            if (BuildServer) Assert.Contains(apps, a => a.Context == InstallContext.System && a.View == "Registry64");
            Assert.Equal(3010, await channel.RunAsync("install", 0, _output, default));
            Assert.Contains("from the package", _lines);
            Assert.Contains("één", _lines);
            Assert.Contains(_lines, l => l.Contains("late"));
            Assert.Equal(context == InstallContext.System, _lines.Contains("as S-1-5-18"));
            Assert.NotEqual(0, await channel.RunAsync("detection", 0, _output, default));
            Assert.Contains(_lines, l => l.Contains("broken"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => channel.RunAsync("format", 0, _output, default));
        });
    }

    /// <summary>
    /// A real EXE that installs per user (a copy of cmd.exe that runs a small setup script), from an unknown uninstall command
    /// to a package that installs, is detected and is removed. Changes the profile, so only on the build server.
    /// </summary>
    [Fact]
    public async Task Per_user_exe_goes_from_suggestion_to_a_complete_test()
    {
        if (!OperatingSystem.IsWindows() || !BuildServer) return;
        var name = "IptTest" + Guid.NewGuid().ToString("N");
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), name);
        var key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + name;
        try
        {
            var setup = Path.Combine(_root, "Setup.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), setup);
            var remove = $"Remove-Item 'HKCU:\\{key}' -Recurse; Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'app.txt')";
            var script = Path.Combine(_root, "setup.ps1");
            File.WriteAllText(script, $$"""
                $ErrorActionPreference = 'Stop'
                $folder = Join-Path $env:LOCALAPPDATA '{{name}}'
                New-Item -ItemType Directory $folder -Force | Out-Null
                Copy-Item "$env:SystemRoot\System32\cmd.exe" "$folder\uninstall.exe" -Force
                Set-Content "$folder\app.txt" 'app'
                Set-Content "$folder\remove.ps1" @'
                {{remove}}
                '@
                New-Item 'HKCU:\{{key}}' -Force | Out-Null
                Set-ItemProperty 'HKCU:\{{key}}' DisplayName '{{name}}'
                Set-ItemProperty 'HKCU:\{{key}}' DisplayVersion '1.0'
                Set-ItemProperty 'HKCU:\{{key}}' UninstallString "`"$folder\uninstall.exe`" /d /c powershell -NoProfile -ExecutionPolicy Bypass -File `"$folder\remove.ps1`""
                """);
            var project = new PackageProject { Name = name, Version = "1.0", CustomerName = TestCustomer.New() };
            project.AddApp(new(InstallContext.User, PackageArchitecture.X64));
            foreach (var other in project.Targets.Where(t => t.Context == InstallContext.System).ToList()) project.RemoveApp(other);
            var exe = (ExeComponent)project.AddComponent(ComponentKind.Exe, InstallContext.User);
            exe.ExePath = setup;
            exe.InstallArguments = $"/d /c powershell -NoProfile -ExecutionPolicy Bypass -File \"{script}\"";
            var target = project.GetWin32Apps().Single(a => a.Components.Contains(exe));
            void Copy(Building.GeneratedApp app, string folder)
            {
                foreach (var file in Directory.GetFiles(app.SourceFolder)) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            }

            // 1. How to remove it is still unknown.
            await WithAgent(InstallContext.User, folder => Copy(new Building.ScriptGenerator().GenerateInstallTest(project, target, Folder("first")), folder), async channel =>
            {
                var test = new SandboxTest(channel) { CompareApps = true, Profile = Building.ProfileFolders.Current() };
                var result = await test.InstallAsync(_output, default);
                Assert.True(test.Installed, string.Join("\n", _lines));
                Assert.True(result.Success, result.Text + "\n" + string.Join("\n", _lines));
                var found = Assert.Single(await test.FindUninstallAsync(default));
                Assert.Equal($@"%LOCALAPPDATA%\{name}\uninstall.exe", found.Target);
                Assert.EndsWith($"-File \"%LOCALAPPDATA%\\{name}\\remove.ps1\"", found.Arguments);
                found.ApplyTo(exe);
            });
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key);
            Directory.Delete(installed, true);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"SOFTWARE\Intune_" + project.CustomerName, false);

            // 2. The complete test with the suggestion.
            await WithAgent(InstallContext.User, folder => Copy(new Building.ScriptGenerator().Generate(project, target, Folder("second")), folder), async channel =>
            {
                var test = new SandboxTest(channel);
                var result = await test.InstallAsync(_output, default);
                Assert.True(result.Success, result.Text + "\n" + string.Join("\n", _lines));
                Assert.True(File.Exists(Path.Combine(installed, "app.txt")));
                result = await test.UninstallAsync(_output, default);
                Assert.True(result.Success, result.Text + "\n" + string.Join("\n", _lines));
                Assert.False(File.Exists(Path.Combine(installed, "app.txt")));
                Assert.DoesNotContain(await channel.ReadInstalledAsync(default), a => a.Key == name);
            });
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, false);
            if (Directory.Exists(installed)) Directory.Delete(installed, true);
        }
    }

    [Fact]
    public async Task Installed_apps_become_suggestions_and_strange_items_are_left_out()
    {
        const string old = """{"Context":"System","View":"Registry64","Key":"Old","DisplayName":"Old","UninstallString":"C:\\Old\\u.exe /S"}""";
        const string added = """{"Context":"User","View":"Registry64","Key":"Acme","DisplayName":"Acme","UninstallString":"\"C:\\Users\\WDAGUT~1\\AppData\\Local\\Acme\\u.exe\" /S"}""";
        var lists = new Queue<string>([$"[{old}]", $"[{old},{added}]"]);
        var found = await WithGuest(command =>
        {
            if (command == "apps|0")
            {
                var name = lists.Count == 2 ? "0002" : "0005";
                File.WriteAllText(Path.Combine(_root, "results", name + ".json"), lists.Dequeue());
            }
            return ("", ".exit", command == "detection|0" && lists.Count == 2 ? "1" : "0");
        }, async channel =>
        {
            var test = new SandboxTest(channel) { CompareApps = true };
            Assert.True((await test.InstallAsync(_output, default)).Success);
            return await test.FindUninstallAsync(default);
        });
        Assert.Equal(@"%LOCALAPPDATA%\Acme\u.exe", Assert.Single(found).Target);

        Assert.Empty(SandboxChannel.ParseInstalled("""[null,{"Context":"Other","View":"Registry64","Key":"a"},{"Context":"User","View":"x","Key":"a"},{"Context":"User","View":"Registry64","Key":"a\\b"},{"Context":"User","View":"Registry64","Key":"a","UninstallString":"a\nb"}]"""));
        Assert.Single(SandboxChannel.ParseInstalled($"[{old},{old}]"));
        Assert.Throws<InvalidDataException>(() => SandboxChannel.ParseInstalled("no list"));
        Assert.Throws<InvalidDataException>(() => SandboxChannel.ParseInstalled(null));
    }

    // ---- Capture ----

    private const string Data = "\"x\"";
    private static RegistryChange Key(string key, string data = Data, bool removed = false) =>
        removed ? new(new CapturedValue(key, "Value", data), null) : new(null, new CapturedValue(key, "Value", data));

    [Theory]
    [InlineData(@"HKEY_CURRENT_USER\Software\Contoso\Reader", false)]
    [InlineData(@"HKEY_LOCAL_MACHINE\Software\WOW6432Node\Contoso", false)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Microsoft\Office\16.0\Word\Options", false)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run", false)]
    [InlineData(@"HKEY_LOCAL_MACHINE\Software\Policies\Microsoft\Edge", false)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Classes\.txt", false)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs", true)]
    [InlineData(@"HKEY_LOCAL_MACHINE\Software\WOW6432Node\Microsoft\Windows NT\CurrentVersion\Schedule", true)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Classes\AppXabc123", true)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Classes\Local Settings\MuiCache", true)]
    public void Windows_registry_noise_is_hidden(string key, bool noise) => Assert.Equal(noise, CaptureNoise.Is(Key(key)));

    [Fact]
    public void Windows_file_noise_is_hidden_and_sandbox_paths_are_flagged()
    {
        var folders = new CaptureFolders(@"C:\Users\WDAGUtilityAccount", @"C:\ProgramData", @"C:\Program Files", @"C:\Program Files (x86)");
        bool Noise(string path) => CaptureNoise.Is(new FileChange(null, new CapturedFile(path, false, 1, default, "")), folders);
        Assert.False(Noise(@"C:\Users\WDAGUtilityAccount\AppData\Roaming\Contoso\settings.ini"));
        Assert.False(Noise(@"C:\ProgramData\Contoso\license.dat"));
        Assert.False(Noise(@"C:\Program Files\Contoso\config.xml"));
        Assert.True(Noise(@"C:\Users\WDAGUtilityAccount\AppData\Local\Microsoft\Windows\x.dat"));
        Assert.True(Noise(@"C:\Users\WDAGUtilityAccount\AppData\Roaming\Contoso\Cache\1"));
        Assert.True(Noise(@"C:\Users\WDAGUtilityAccount\NTUSER.DAT"));
        Assert.True(Noise(@"C:\ProgramData\USOShared\a"));
        Assert.True(Noise(@"C:\ProgramData\Contoso\app.log"));

        var user = "WDAGUtilityAccount";
        Assert.True(CaptureNoise.OnlyHere(Key(@"HKEY_CURRENT_USER\Software\C", "\"C:\\\\Users\\\\WDAGUtilityAccount\\\\x\""), user));
        var hex = "hex(2):" + BitConverter.ToString(Encoding.Unicode.GetBytes(@"C:\Users\WDAGUtilityAccount" + '\0')).Replace('-', ',').ToLowerInvariant();
        Assert.True(CaptureNoise.OnlyHere(Key(@"HKEY_CURRENT_USER\Software\C", hex), user));
        Assert.False(CaptureNoise.OnlyHere(Key(@"HKEY_CURRENT_USER\Software\C"), user));
    }

    private string WriteResult(string files = "[]", string? user = null)
    {
        var results = Folder("results");
        var folder = Directory.CreateDirectory(Path.Combine(results, "capture")).FullName;
        File.WriteAllText(Path.Combine(folder, "files.json"), files);
        if (user != null) File.WriteAllText(Path.Combine(folder, "user.reg"), user);
        return results;
    }

    [Fact]
    public void Captured_changes_come_back_per_app()
    {
        if (!OperatingSystem.IsWindows()) return; // real Windows paths
        string profile = Folder("profile"), data = Folder("data"), results = Folder("results"), source = Folder("package");
        var folders = new CaptureFolders(profile, data, "", "");
        FileChange File1(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return new(null, FileCapture.Read(Path.GetDirectoryName(path)!, new CaptureStats(), default).Single(f => f.Path == path));
        }
        var files = new[] { File1(Path.Combine(profile, "Contoso", "settings.ini"), "a=1"), File1(Path.Combine(data, "Contoso", "license.dat"), "abc") };
        SandboxCapture.Write(results, [Key(@"HKEY_CURRENT_USER\Software\Contoso"), Key(@"HKEY_LOCAL_MACHINE\Software\Contoso", removed: true)], files, folders, default);
        Assert.True(SandboxCapture.IsReady(results));

        var back = SandboxCapture.Read(results);
        Assert.Equal("Value", Assert.Single(back.UserRegistry).ValueName);
        Assert.Equal(RegistryAction.RemoveValue, Assert.Single(back.MachineRegistry).Action);
        var entry = Assert.Single(back.MachineFiles);
        Assert.False(entry.Overwrite); // a user keeps his own file, unless chosen otherwise
        Assert.Equal(Path.Combine(data, "Contoso", "license.dat"), entry.DestinationPath);
        SandboxCapture.ImportFiles(results, false, back.MachineFiles, source, default);
        Assert.Equal("abc", File.ReadAllText(Path.Combine(source, entry.SourcePath!)));
        Assert.Single(back.UserFiles);
        Assert.Equal(2, back.UserCount);
        SandboxCapture.Write(results, [], files, folders, default, replaceExisting: true);
        Assert.All(SandboxCapture.Read(results).MachineFiles, e => Assert.True(e.Overwrite));
    }

    [Theory]
    [InlineData("""[{"User":true,"Action":0,"Destination":"C:\\Users\\x\\a.txt","Source":"..\\..\\secret.txt","Overwrite":false}]""")]
    [InlineData("""[{"User":true,"Action":0,"Destination":"C:\\Users\\x\\a.txt","Source":"C:\\Windows\\win.ini","Overwrite":false}]""")]
    [InlineData("""[{"User":true,"Action":0,"Destination":"..\\a.txt","Source":"a.txt","Overwrite":false}]""")]
    [InlineData("""[{"User":true,"Action":9,"Destination":"C:\\x\\a.txt","Source":"a.txt","Overwrite":false}]""")]
    [InlineData("[null]")]
    [InlineData("{ no json")]
    public void Unexpected_answers_of_the_sandbox_are_refused(string files) =>
        Assert.Throws<InvalidDataException>(() => SandboxCapture.Read(WriteResult(files)));

    [Fact]
    public void Registry_answers_for_another_hive_and_links_are_refused()
    {
        Assert.Throws<InvalidDataException>(() => SandboxCapture.Read(WriteResult(user: "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\Software\\X]\r\n\"a\"=\"b\"\r\n")));
        File.Delete(Path.Combine(_root, "results", "capture", "user.reg"));
        if (OperatingSystem.IsWindows()) return; // links need extra rights there
        var user = Folder(Path.Combine("results", "capture", "user"));
        File.WriteAllText(Path.Combine(_root, "secret.txt"), "secret");
        File.CreateSymbolicLink(Path.Combine(user, "a.txt"), Path.Combine(_root, "secret.txt"));
        Assert.Throws<InvalidDataException>(() => SandboxCapture.Read(WriteResult("""[{"User":true,"Action":0,"Destination":"C:\\x\\a.txt","Source":"a.txt","Overwrite":false}]""")));
        File.CreateSymbolicLink(Path.Combine(_root, "results", "0001.exit"), Path.Combine(_root, "secret.txt"));
        Assert.Null(SandboxChannel.ReadText(Path.Combine(_root, "results", "0001.exit"), 100));
    }
}
