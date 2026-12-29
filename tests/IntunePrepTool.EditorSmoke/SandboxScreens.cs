using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Sandbox;

/// <summary>
/// The screens for Windows Sandbox. The capture window runs for real with an agent that this test plays:
/// install, a change by the "user", compare, choose, and the result that the PC reads.
/// </summary>
internal static class SandboxScreens
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static IEnumerable<Control> All(Control root) => root.Controls.Cast<Control>().SelectMany(c => All(c).Prepend(c));

    private static void Click(Control root, string start)
    {
        var button = All(root).Single(c => c.Text.StartsWith(start, StringComparison.Ordinal) && c.GetType().Name == "ModernButton");
        if (!button.Enabled) throw new InvalidOperationException($"Disabled: {start}");
        button.GetType().GetMethod("PerformClick")!.Invoke(button, null);
    }

    private static string _step = "";
    private static void WaitFor(string what, Func<bool> ready, int seconds = 90)
    {
        _step = what;
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!ready())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException(what + ": " + string.Join(" | ", Application.OpenForms.Cast<Form>().SelectMany(f => All(f)).OfType<Label>().Select(l => l.Text)));
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    private delegate bool WindowCallback(nint window, nint data);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, WindowCallback callback, nint data);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int InternalGetWindowText(nint window, System.Text.StringBuilder text, int size);

    private static List<string> WindowTexts()
    {
        var texts = new List<string>();
        bool Add(nint window, nint _)
        {
            var text = new System.Text.StringBuilder(300);
            if (InternalGetWindowText(window, text, 300) > 0) texts.Add(text.ToString());
            return true;
        }
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var process);
            if (process == Environment.ProcessId && IsWindowVisible(window)) { Add(window, 0); EnumChildWindows(window, Add, 0); }
            return true;
        }, 0);
        return texts;
    }

    private static void Render(Form form, string name)
    {
        Application.DoEvents();
        if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } dir) return;
        using var image = new Bitmap(form.Width, form.Height);
        for (var i = 0; i < 40; i++) { Application.DoEvents(); Thread.Sleep(10); }
        using (var screen = Graphics.FromImage(image)) screen.CopyFromScreen(form.Location, Point.Empty, form.Size);
        image.Save(Path.Combine(dir, name + ".png"));
    }

    public static void Check(Assembly app)
    {
        // Without a message loop, DoEvents removes the context and async code would continue on another thread.
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        // An unexpected dialog would wait for a click that never comes.
        using var watchdog = new System.Threading.Timer(_ =>
        {
            Console.Error.WriteLine($"Sandbox screens hang after: {_step}. Open windows: {string.Join(" | ", WindowTexts())}");
            Environment.Exit(3);
        }, null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
        var root = Directory.CreateTempSubdirectory("ipt-sandbox-");
        var key = "IptSandbox_" + Guid.NewGuid().ToString("N");
        try { Capture(app, root, key); Host(app, root); Request(app, root); }
        finally
        {
            WindowsFormsSynchronizationContext.AutoInstall = true;
            SynchronizationContext.SetSynchronizationContext(null);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\" + key, false);
            try { root.Delete(true); } catch (IOException) { }
        }
    }

    private static void Capture(Assembly app, DirectoryInfo root, string key)
    {
        string Folder(string name) => root.CreateSubdirectory(name).FullName;
        string commands = Folder("commands"), agentResults = Folder("agent"), results = Folder("result"), profile = Folder("profile"), data = Folder("data"), programs = Folder("programs");
        var settings = Path.Combine(root.CreateSubdirectory(@"profile\AppData\Roaming\Contoso").FullName, "settings.ini");
        File.WriteAllText(settings, "theme=light");
        using var stop = new CancellationTokenSource();
        var agent = Task.Run(async () =>
        {
            for (var beat = 1; !stop.IsCancellationRequested; beat++)
            {
                try { File.WriteAllText(Path.Combine(agentResults, "alive.txt"), beat.ToString()); } catch (IOException) { }
                if (File.Exists(Path.Combine(commands, "0001.cmd")) && !File.Exists(Path.Combine(agentResults, "0001.exit")))
                {
                    File.WriteAllText(Path.Combine(agentResults, "0001.log"), "[1/2] MSI: Contoso Reader\r\nWindows Installer exit code: 0\r\n");
                    await Task.Delay(600);
                    File.WriteAllText(Path.Combine(agentResults, "0001.exit"), "0");
                }
                await Task.Delay(100);
            }
        });
        var type = app.GetType("IntunePrepTool.App.Views.SandboxCaptureForm", true)!;
        var channel = new SandboxChannel(commands, agentResults);
        var folders = new CaptureFolders(profile, data, programs, "");
        var job = new SandboxJob(true, null, PackageArchitecture.X64, [new("Contoso Reader", "System")], Chat: true);
        var input = Folder("input"); // what the user says in the chat
        using var form = (Form)Activator.CreateInstance(type, job, channel, results, folders, input)!;
        CaptureState? State() => CaptureState.Read(results);
        form.Show();
        WaitFor("install output", () => All(form).OfType<TextBox>().Any(t => t.Text.Contains("exit code: 0")));
        Render(form, "sandbox-1-install");
        WaitFor("setup", () => State()?.Name == CaptureState.Setup);
        Render(form, "sandbox-2-setup");

        using (var test = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\" + key + @"\Reader"))
        {
            test.SetValue("ShowWelcome", 0);
            test.SetValue("Theme", "Dark");
            test.SetValue("Recent", Path.Combine(profile, "x.pdf"));
        }
        File.WriteAllText(settings, "theme=dark");
        File.WriteAllText(Path.Combine(root.CreateSubdirectory(@"data\Contoso").FullName, "license.dat"), "demo");
        File.WriteAllText(Path.Combine(root.CreateSubdirectory(@"profile\AppData\Local\Microsoft").FullName, "noise.dat"), "x");
        new CaptureStep(CaptureStep.Show, 1).Write(input); // instead of Show my changes
        WaitFor("review", () => State()?.Name == CaptureState.Review);
        var first = State()!;
        // Changed something more: the same request again gives a new list and a new state.
        new CaptureStep(CaptureStep.Show, 2).Write(input);
        WaitFor("second review", () => State() is { Name: CaptureState.Review } again && again.Number > first.Number);
        if (State()!.Proposed != All(form).OfType<ListView>().Single().CheckedItems.Count) throw new InvalidOperationException("Wrong number of proposed changes.");
        var list = All(form).OfType<ListView>().Single();
        ListViewItem[] Rows() => [.. list.Items.Cast<ListViewItem>()];
        ListViewItem Row(string text) => Rows().Single(i => i.Text.EndsWith(text, StringComparison.Ordinal) && (i.Group!.Header.Contains(key) || i.Group.Header.StartsWith("Files")));
        if (!Row("Theme").Checked || Row("Theme").SubItems[1].Text != "Dark" || Row("ShowWelcome").SubItems[1].Text != "0" || Row("Recent").Checked ||
            !Row("settings.ini").Checked || !Row("license.dat").Checked || Rows().Any(i => i.Text.Contains("noise")))
            throw new InvalidOperationException("Wrong selection of captured changes: " + string.Join(" | ", Rows().Select(i => $"{i.Checked} {i.Group?.Header} {i.Text}")));
        // This is a normal Windows: leave out what other software changed in the meantime.
        foreach (var row in Rows().Where(i => !i.Group!.Header.Contains(key) && !i.Group.Header.StartsWith("Files"))) row.Checked = false;
        Render(form, "sandbox-3-review");
        Row("ShowWelcome").Checked = false;
        var all = All(form).OfType<CheckBox>().Single(c => c.Text.StartsWith("Show Windows"));
        all.Checked = true;
        if (!Rows().Any(i => i.Text.Contains("noise")) || Row("ShowWelcome").Checked) throw new InvalidOperationException("Show everything lost the selection.");
        all.Checked = false;
        All(form).OfType<CheckBox>().Single(c => c.Text.StartsWith("Replace files")).Checked = true;
        new CaptureStep(CaptureStep.Add, 3).Write(input); // instead of Add to package
        WaitFor("result", () => SandboxCapture.IsReady(results) || All(form).OfType<Label>().Any(l => l.Text == "Not added yet"));
        if (!SandboxCapture.IsReady(results)) throw new InvalidOperationException(string.Join(" ", All(form).OfType<Label>().Select(l => l.Text)));
        WaitFor("done", () => All(form).OfType<Label>().Any(l => l.Text == "Done"));
        Render(form, "sandbox-4-done");
        form.Close();
        stop.Cancel();
        agent.Wait();

        var result = SandboxCapture.Read(results);
        if (result.UserRegistry.Count != 1 || result.UserRegistry[0].ValueName != "Theme" || result.UserFiles.Count != 1 || !result.UserFiles[0].Overwrite || result.MachineFiles.Count != 1 || !result.MachineFiles[0].Overwrite)
            throw new InvalidOperationException($"Wrong result: {result.UserRegistry.Count} {result.UserFiles.Count} {result.MachineRegistry.Count} {result.MachineFiles.Count}");
        var source = Folder("package");
        SandboxCapture.ImportFiles(results, true, result.UserFiles, source, default);
        if (File.ReadAllText(Path.Combine(source, result.UserFiles[0].SourcePath!)) != "theme=dark") throw new InvalidOperationException("Captured file differs.");
        Console.WriteLine("Capture in the Sandbox: install, set up, choose and return OK.");
    }

    private static void Host(Assembly app, DirectoryInfo root)
    {
        var project = new PackageProject { Name = "Contoso Reader", Version = "2.1" };
        var registry = (RegistryComponent)project.AddComponent(ComponentKind.Registry, project.Targets.Single());
        registry.Entries.Add(new RegistryEntry { KeyPath = @"Software\Contoso", ValueName = "Mode" });
        project.FilePath = Path.Combine(root.FullName, "reader.iptpkg");
        var generated = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), Path.Combine(root.FullName, "build"));
        var settings = new AppSettings();
        using (var test = (Form)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.PackageTestForm", true)!, generated, false, false, settings)!)
        {
            test.StartPosition = FormStartPosition.Manual;
            test.Location = new Point(10, 10);
            test.Show();
            Render(test, "sandbox-test-pc");
            All(test).OfType<RadioButton>().Single(r => r.Text.StartsWith("Windows Sandbox")).Checked = true;
            var available = IntunePrepTool.Core.Prerequisites.WindowsSandboxPrerequisite.IsAvailable;
            if (All(test).Single(c => c.Text == "Set up Windows Sandbox…").Visible == available || All(test).Single(c => c.Text == "Test in Sandbox").Enabled != available)
                throw new InvalidOperationException("Wrong choices without Windows Sandbox.");
            Render(test, "sandbox-test");
            All(test).OfType<RadioButton>().Single(r => r.Text == "This PC").Checked = true;
            if (!All(test).Single(c => c.Text == "Run install").Enabled) throw new InvalidOperationException("Test on this PC is blocked.");
        }
        // Only captured settings: nothing to undo, but the uninstall removes the registration and can be tested.
        using (var remove = (Form)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.PackageTestForm", true)!, generated, true, false, settings)!)
        {
            remove.StartPosition = FormStartPosition.Manual;
            remove.Location = new Point(10, 10);
            remove.Show();
            Render(remove, "sandbox-uninstall");
        }
        using var capture = (Form)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.CaptureInSandboxForm", true)!,
            new List<GeneratedApp> { generated }, settings, PackageArchitecture.X64, null)!;
        capture.StartPosition = FormStartPosition.Manual;
        capture.Location = new Point(10, 10);
        capture.Show();
        Render(capture, "sandbox-host");
        capture.GetType().GetMethod("Step", Flags)!.Invoke(capture, [2, Enum.Parse(app.GetType("IntunePrepTool.App.UI.StatusKind", true)!, "Busy"), null]);
        Render(capture, "sandbox-host-busy");
        capture.Close();
        Console.WriteLine("Sandbox choices in the test and capture windows OK.");
    }

    /// <summary>The window of a request without its Sandbox: what comes back goes into the saved package.</summary>
    private static void Request(Assembly app, DirectoryInfo root)
    {
        var project = new PackageProject { Name = "Contoso Writer", Version = "3.0", FilePath = Path.Combine(root.FullName, "writer.iptpkg") };
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, project.Targets.Single())).InstallCode = "exit 0";
        PackageProjectSerializer.Save(project, project.FilePath);
        var folder = root.CreateSubdirectory("request").FullName;
        var type = app.GetType("IntunePrepTool.App.Shell.RequestedCapture", true)!;
        var window = app.GetType("IntunePrepTool.App.Views.CaptureInSandboxForm", true)!;
        var services = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(app.GetType("IntunePrepTool.App.Shell.AppServices", true)!);
        services.GetType().GetProperty("Settings")!.SetValue(services, new AppSettings());
        services.GetType().GetProperty("Customers")!.SetValue(services, new IntunePrepTool.Core.Customers.JsonCustomerRepository(Path.Combine(root.FullName, "customers.json")));
        CaptureOutcome Open(string digest, Func<Form, DialogResult> show)
        {
            var parameter = System.Linq.Expressions.Expression.Parameter(window);
            var callback = System.Linq.Expressions.Expression.Lambda(typeof(Func<,>).MakeGenericType(window, typeof(DialogResult)),
                System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(show), parameter), parameter).Compile();
            return (CaptureOutcome)type.GetMethod("Open", Flags | BindingFlags.Static)!.Invoke(null,
                [services, new CaptureRequest(project.FilePath!, digest, [project.Targets.Single().Key]), folder, callback])!;
        }
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(project.FilePath)));
        if (Open("other", _ => throw new InvalidOperationException("No window for a changed package.")).State != CaptureOutcome.Changed) throw new InvalidOperationException("A changed package must not be captured.");
        if (Open(digest, _ => DialogResult.Cancel).State != CaptureOutcome.Stopped) throw new InvalidOperationException("Closing the window adds nothing.");
        var outcome = Open(digest, form =>
        {
            var session = SandboxSession.Create(new SandboxOptions { Apps = [new("Contoso Writer", InstallContext.System, root.FullName)] }, root.CreateSubdirectory("session").FullName);
            var profile = root.CreateSubdirectory("writer-profile").FullName;
            var file = Path.Combine(profile, "writer.ini");
            File.WriteAllText(file, "x");
            var captured = IntunePrepTool.Core.Persistence.FileCapture.Read(profile, new(), default).Single(f => f.Path == file);
            var key = @"HKEY_CURRENT_USER\Software\Contoso Writer";
            var values = new RegistryChange[] { new(null, new(key, "Server", "\"writer.example.test\"")), new(null, new(key, "ShowWelcome", "dword:00000000")) };
            SandboxCapture.Write(session.ResultFolder, values, [new(null, captured)], new CaptureFolders(profile, "", "", ""), default);
            window.GetProperty("Session")!.SetValue(form, session);
            window.GetProperty("Result")!.SetValue(form, SandboxCapture.Read(session.ResultFolder));
            return DialogResult.OK;
        });
        var saved = PackageProjectSerializer.Load(project.FilePath);
        if (outcome is not { State: CaptureOutcome.Added, Apps: [{ IsNew: true, Files: 1, Registry: 2 }] } || saved.Apps.Count != 2 || !saved.Components.OfType<FileFolderComponent>().Any(c => c.Context == InstallContext.User))
            throw new InvalidOperationException("The captured changes are not in the package: " + outcome);
        Console.WriteLine("Capture for an AI client: changed package, closed window and added changes OK.");
    }
}
