using System.IO.Compression;
using System.Reflection;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Upload;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Wizard;

internal static partial class Program
{
    // Optional read-only check on a Windows machine with Calculator installed.
    private static async Task CheckCalculatorDetectionAsync()
    {
        var temp = Directory.CreateTempSubdirectory("ipt-msix-probe-");
        try
        {
            var probe = Path.Combine(temp.FullName, "inventory.ps1");
            File.WriteAllText(probe, """
                $ErrorActionPreference = 'Stop'
                $pkg = Get-AppxPackage -Name Microsoft.WindowsCalculator | Select-Object -First 1
                if (-not $pkg) { throw 'Windows Calculator is required for this check.' }
                $manifest = Get-AppxPackageManifest -Package $pkg.PackageFullName
                $manifest.Save((Join-Path $PSScriptRoot 'AppxManifest.xml'))
                Write-Output "$($pkg.PackageFamilyName)|$($pkg.Version)"
                """, System.Text.Encoding.UTF8);
            var inventory = await new PackageTestRunner(probe).RunAsync(false);
            if (inventory.ExitCode != 0) throw new InvalidOperationException(inventory.Output);
            var path = Path.Combine(temp.FullName, "calculator.msix");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                zip.CreateEntryFromFile(Path.Combine(temp.FullName, "AppxManifest.xml"), "AppxManifest.xml");
            var metadata = MsixMetadata.Read(path);
            if (!inventory.Output.Contains(metadata.FamilyName + "|" + metadata.Version))
                throw new InvalidOperationException($"Unexpected identity {metadata}. Inventory: {inventory.Output}");

            var project = new PackageProject { Name = "Calculator", ContextMode = PackageContextMode.User };
            var action = (MsixComponent)project.AddComponent(ComponentKind.Msix, InstallContext.User);
            action.SelectPackage(path, metadata);
            foreach (var expected in new[] { 0, 1 })
            {
                if (expected == 1)
                {
                    // Legacy manual entry allows a higher threshold than the source.
                    action.Metadata = null;
                    action.MinimumVersion = "65535.65535.65535.65535";
                }
                var build = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(),
                    Path.Combine(temp.FullName, $"check-{expected}"));
                // Calculator is not installed by a package, so there is no registered version to find.
                File.WriteAllText(build.DetectionScript, File.ReadAllText(build.DetectionScript)
                    .Replace("if ($null -eq $registeredVersion) { Exit-NotDetected }", "$registeredVersion = $packageVersion"), System.Text.Encoding.UTF8);
                var result = await new PackageTestRunner(build.DetectionScript).RunAsync(false);
                if (result.ExitCode != expected || (expected == 0) != result.Output.Contains("Installed"))
                    throw new InvalidOperationException($"Detection exit {result.ExitCode}: {result.Output}");
                Console.WriteLine($"{metadata.FamilyName} minimum {action.MinimumVersion}: exit {result.ExitCode}");
            }
        }
        finally { temp.Delete(true); }
    }

    // Slow file operations: the window closes by itself, and Cancel ends a call that never answers.
    private static void CheckWaitForm(Assembly app)
    {
        var type = app.GetType("IntunePrepTool.App.UI.WaitForm", true)!;
        var run = type.GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == "Run" && !m.IsGenericMethod);
        Exception? Run(Action work)
        {
            try { run.Invoke(null, [null, "Opening Demo.iptpkg", (Action<CancellationToken>)(_ => work())]); return null; }
            catch (TargetInvocationException ex) { return ex.InnerException; }
        }
        var shown = 0;
        using var timer = new System.Windows.Forms.Timer { Interval = 700 };
        var press = false;
        timer.Tick += (_, _) =>
        {
            if (Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.GetType() == type) is not { } form) return;
            shown++;
            if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is { } dir && shown == 1)
            {
                using var image = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                image.Save(Path.Combine(dir, "wait.png"));
            }
            if (press && Descendants(form).Single(c => c.Text == "Cancel") is { Enabled: true } cancel)
                cancel.GetType().GetMethod("PerformClick")!.Invoke(cancel, null);
        };
        timer.Start();
        if (Run(() => { }) is { } unexpected) throw unexpected;
        if (shown != 0) throw new InvalidOperationException("The wait window appeared for a fast operation.");
        if (Run(() => Thread.Sleep(2000)) is { } slow) throw slow;
        if (shown == 0) throw new InvalidOperationException("The wait window did not appear.");
        if (Run(() => { Thread.Sleep(600); throw new IOException("Share offline"); }) is not IOException { Message: "Share offline" })
            throw new InvalidOperationException("The wait window lost the error.");

        var name = "ipt-" + Guid.NewGuid().ToString("N");
        using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1);
        using var client = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut);
        client.Connect(5000);
        server.WaitForConnection();
        press = true;
        using var release = new System.Threading.Timer(_ => server.Dispose(), null, 15000, Timeout.Infinite); // never hang the check itself
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = Run(() => client.ReadByte());
        if (result is not OperationCanceledException || watch.Elapsed > TimeSpan.FromSeconds(10))
            throw new InvalidOperationException($"Cancel did not end a hanging call ({watch.Elapsed}, {result?.GetType().Name}).");
        // 192.0.2.0/24 is reserved for documentation, so nothing answers. Some networks refuse the address at once.
        var share = System.Diagnostics.Stopwatch.StartNew();
        result = Run(() => File.Exists(@"\\192.0.2.1\packages\setup.exe"));
        if (result is not (null or OperationCanceledException) || share.Elapsed > TimeSpan.FromSeconds(10))
            throw new InvalidOperationException($"Cancel waited for an unreachable share ({share.Elapsed}, {result?.GetType().Name}).");
        Console.WriteLine($"Unreachable share: {(result == null ? "answered" : "cancelled")} after {share.Elapsed.TotalSeconds:F1} s.");
        Console.WriteLine($"Wait window closes by itself; Cancel ended a hanging call in {watch.Elapsed.TotalSeconds:F1} s.");
    }

    private static void MeasureCaptureMemory()
    {
        const int count = 1_000_000;
        static CapturedValue Sample(int i, bool changed = false) =>
            new($@"HKEY_LOCAL_MACHINE\Software\Demo\Settings\{i}", "Mode", changed ? "dword:00000002" : "dword:00000001");
        var before = new List<CapturedValue>(count);
        for (int i = 0; i < count; i++) before.Add(Sample(i));
        var index = new RegistryCapture.BaselineIndex(before);
        var after = new List<CapturedValue>(count);
        for (int i = 1; i <= count; i++) after.Add(index.Reuse(Sample(i, i == 42)));
        var result = index.Compare(after);
        if (result.Count != 3 || result[0].After != Sample(42, true) || result[0].Before != Sample(42) ||
            result[1].After != Sample(count) || result[2].Before != Sample(0))
            throw new InvalidOperationException("Unexpected differences.");
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Console.WriteLine($"2 x {count:N0} values, 1 added, 1 changed, 1 removed. Peak working set {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
        GC.KeepAlive(before);
        GC.KeepAlive(after);
    }

    // Opt-in, read-only. Report aggregate measurements only, never paths, names or data.
    private static void MeasureLiveCaptureMemory()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var first = new CaptureStats();
        var last = new CaptureStats();
        const Microsoft.Win32.RegistryHive hive = Microsoft.Win32.RegistryHive.LocalMachine;
        const Microsoft.Win32.RegistryView view = Microsoft.Win32.RegistryView.Registry64;
        void Report(string phase, CaptureStats stats, int count)
        {
            process.Refresh();
            Console.WriteLine($"{phase}: {stats.Scanned} keys, {count} values, {stats.Skipped} skipped, " +
                $"{timer.Elapsed.TotalSeconds:F2}s, peak working set {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
            if (count == 0) throw new InvalidOperationException("Empty snapshot.");
        }

        var before = RegistryCapture.Read(hive, view, "Software", default, first);
        Report("Baseline", first, before.Count);
        timer.Restart();
        var index = new RegistryCapture.BaselineIndex(before);
        var after = RegistryCapture.Read(hive, view, "Software", default, last, baseline: index);
        Report("Index and second scan", last, after.Count);
        timer.Restart();
        var changes = index.Compare(after);
        var visible = changes.Where(c => first.Includes(c.ExportValue.Key, c.ExportValue.Name) &&
            last.Includes(c.ExportValue.Key, c.ExportValue.Name)).ToList();
        var added = visible.Count(c => c.Before == null);
        var removed = visible.Count(c => c.After == null);
        process.Refresh();
        Console.WriteLine($"Comparison: {added} added, {visible.Count - added - removed} changed, {removed} removed, " +
            $"{changes.Count - visible.Count} excluded, {timer.Elapsed.TotalSeconds:F2}s, peak working set {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
        if (after.Count - before.Count != changes.Count(c => c.Before == null) - changes.Count(c => c.After == null))
            throw new InvalidOperationException("Snapshot counts do not match the differences.");
        GC.KeepAlive(before);
        GC.KeepAlive(after);
    }

    [STAThread]
    private static void Main(string[] args)
    {
        // Without this, an error in an event waits for a click in a dialog that nobody sees, and says nothing about where it happened.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        if (args is ["--library-add"]) { CheckLibraryAdd(); return; }
        if (args is ["--promote"]) { CheckPromote(); return; }
        if (args is ["--package-status"]) { CheckPackageStatus(); return; }
        if (args is ["--package-targets"]) { CheckPackageTargets(); return; }
        if (args is ["--tenant-zones"]) { CheckTenantZones(); return; }
        if (args is ["--navigation"]) { CheckNavigation(Assembly.Load("IntunePrepTool")); return; }
        if (args is ["--library-settings" or "--library-browser"])
        {
            try
            {
                ApplicationConfiguration.Initialize();
                if (args[0] == "--library-browser") CheckLibraryBrowser();
                else CheckLibrarySettings();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args is ["--ai-skills" or "--ai-access", var appDirectory])
        {
            try
            {
                ApplicationConfiguration.Initialize();
                CheckAiSkills(Path.GetFullPath(appDirectory), accessOnly: args[0] == "--ai-access");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args is ["--upload-request"])
        {
            try
            {
                ApplicationConfiguration.Initialize();
                CheckUploadRequest();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args is ["--customers"])
        {
            try
            {
                ApplicationConfiguration.Initialize();
                CheckCustomers();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args is ["--existing-tenant"])
        {
            try
            {
                ApplicationConfiguration.Initialize();
                CheckExistingTenant();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args is ["--sandbox-exe"])
        {
            try
            {
                ApplicationConfiguration.Initialize();
                CheckSandboxExe();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.GetBaseException().Message);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args is ["--prepare-system-probe", var msi, var probeFolder])
        {
            PrepareSystemProbe(msi, probeFolder);
            return;
        }
        if (args is ["--sandbox-screens"])
        {
            ApplicationConfiguration.Initialize();
            SandboxScreens.Check(Assembly.Load("IntunePrepTool"));
            return;
        }
        if (args is ["--large-archive"])
        {
            LargeArchiveProbe.Run(Environment.GetEnvironmentVariable("IPT_CONTENT_TOOL")
                ?? throw new InvalidOperationException("Set IPT_CONTENT_TOOL to the Microsoft Content Prep Tool."));
            return;
        }
        if (args is ["--hklm-memory"])
        {
            try { MeasureLiveCaptureMemory(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"HKLM measurement failed ({ex.GetType().Name}).");
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args is ["--capture-memory"]) { MeasureCaptureMemory(); return; }
        if (args is ["--software-counts"])
        {
            foreach (var hive in new[] { Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryHive.CurrentUser })
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var stats = new CaptureStats();
                var count = RegistryCapture.Read(hive, Microsoft.Win32.RegistryView.Registry64, "Software", default, stats).Count;
                Console.WriteLine($"{hive}: {stats.Scanned} keys, {count} values, {stats.Skipped} skipped in {elapsed.Elapsed.TotalSeconds:F1}s.");
                if (count < 1) throw new InvalidOperationException("Empty Software snapshot.");
            }
            return;
        }
        if (args is ["--calculator-detection"])
        {
            CheckCalculatorDetectionAsync().GetAwaiter().GetResult();
            return;
        }
        if (args is ["--ipt-probe", var value])
        {
            Console.WriteLine(value);
            Environment.ExitCode = value == "remove demo" ? 0 : value == "install demo" ? 3010 : 1;
            return;
        }
        ApplicationConfiguration.Initialize();
        if (Environment.GetEnvironmentVariable("IPT_CONTENT_TOOL") is { Length: > 0 } tool)
            CheckRealBuild(tool);
        CheckRepeatedVariants(Assembly.Load("IntunePrepTool"));
        CheckNavigation(Assembly.Load("IntunePrepTool"));
        var project = new PackageProject { Name = "MSI Demo" };
        var component = (MsiComponent)project.AddComponent(ComponentKind.Msi, InstallContext.System);
        var app = Assembly.Load("IntunePrepTool");
        var buildBar = app.GetType("IntunePrepTool.App.Views.PackageEditorView", true)!
            .GetMethod("CreateBuildBar", BindingFlags.Static | BindingFlags.NonPublic)!;
        using var tips = new ToolTip();
        using var barHost = new Panel { Height = 300 };
        var wrapper = (Control)buildBar.Invoke(null, [null, tips, new Label { Width = 160, Text = "Package is complete" }])!;
        barHost.Controls.Add(wrapper);
        barHost.CreateControl();
        foreach (var width in new[] { 1080, 760, 1300 })
        {
            barHost.Width = width;
            barHost.PerformLayout();
            foreach (var label in new[] { "Source", "Output", "Documentation", "5  Upload", "Package is complete" })
            {
                var button = Descendants(wrapper).Single(b => b.Text == label);
                for (Control? child = button; child != wrapper; child = child!.Parent)
                    if (!child!.Parent!.ClientRectangle.Contains(child.Bounds))
                        throw new InvalidOperationException($"Build bar clips {label} at {width}: {child.Bounds} in {child.Parent.ClientRectangle}");
            }
        }
        Console.WriteLine("Build bar fits narrow and wide layouts.");
        var progressType = app.GetType("IntunePrepTool.App.Views.ProgressForm", true)!;
        Func<IProgress<string>, CancellationToken, Task<string>> work = (reporter, token) =>
        {
            token.ThrowIfCancellationRequested();
            reporter.Report("Generating test files");
            return Task.FromResult("Built");
        };
        using (var progress = (UserControl)Activator.CreateInstance(progressType, "Build", "Test build", work)!)
        {
            barHost.Controls.Add(progress);
            progress.CreateControl();
            var completed = (Task)progressType.GetMethod("RunAsync")!.Invoke(progress, null)!;
            if (!completed.IsCompletedSuccessfully || progressType.GetProperty("ResultText")!.GetValue(progress) as string != "Built")
                throw new InvalidOperationException("Successful embedded build waited for acknowledgement.");
        }
        Console.WriteLine("Embedded build completes without confirmation.");
        Func<IProgress<string>, CancellationToken, Task<string>> waiting = async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return "Unexpected completion";
        };
        using (var progress = (UserControl)Activator.CreateInstance(progressType, "Import", "Cancel probe", waiting)!)
        {
            barHost.Controls.Add(progress);
            progress.CreateControl();
            var running = (Task)progressType.GetMethod("RunAsync")!.Invoke(progress, null)!;
            var cancel = Descendants(progress).Single(c => c.Text == "Cancel");
            cancel.GetType().GetMethod("PerformClick")!.Invoke(cancel, null);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!running.IsCompleted && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(5); }
            if (!running.IsCompletedSuccessfully || progressType.GetProperty("ResultText")!.GetValue(progress) as string != "Cancelled.")
                throw new InvalidOperationException("Embedded cancellation failed.");
        }
        Console.WriteLine("Embedded cancellation returns without a second click.");
        CheckWaitForm(app);
        SandboxScreens.Check(app);
        var factory = app.GetType("IntunePrepTool.App.Views.Editors.ComponentEditorFactory", true)!;
        var filesProject = new PackageProject { Name = "Files" };
        var files = (FileFolderComponent)filesProject.AddComponent(ComponentKind.FileFolder, InstallContext.System);
        using (var filesEditor = (UserControl)factory.GetMethod("Create")!.Invoke(null, [files, filesProject])!)
        {
            void Click(string text)
            {
                var button = Descendants(filesEditor).Single(c => c.Text == text);
                button.GetType().GetMethod("PerformClick")!.Invoke(button, null);
            }
            filesEditor.Size = new Size(714, 850);
            filesEditor.CreateControl();
            Click("Add removal");
            Descendants(filesEditor).OfType<TextBox>().Single(b => b.AccessibleName == "Destination path").Text = @"%ProgramData%\Demo\test.ini";
            if (files.Items.Single() is not { OnUninstall: true, Action: FileFolderAction.Remove } || files.Validate().Any())
                throw new InvalidOperationException("File editor failed to bind the uninstall action.");
            Click("Delete row");
            if (files.Items.Count != 0) throw new InvalidOperationException("File row was not removed.");
            var scratch = Directory.CreateTempSubdirectory("ipt-file-editor");
            try
            {
                filesProject.FilePath = Path.Combine(scratch.FullName, "Demo.iptpkg");
                var input = Path.Combine(scratch.FullName, "settings.ini");
                File.WriteAllText(input, "demo");
                var import = filesEditor.GetType().GetMethod("ImportAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                bool Import(string[] paths, FileFolderEntry? replace)
                {
                    // This standalone probe pumps messages without the main application's Application.Run.
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                    var task = (Task<bool>)import.Invoke(filesEditor, [paths, replace])!;
                    var deadline = DateTime.UtcNow.AddSeconds(20);
                    while (!task.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        Application.DoEvents();
                        Thread.Sleep(5);
                    }
                    if (!task.IsCompleted) throw new TimeoutException("Import did not return to the editor.");
                    if (!task.GetAwaiter().GetResult())
                        throw new InvalidOperationException(string.Join(" ", Descendants(filesEditor).OfType<Label>().Select(l => l.Text)));
                    return true;
                }
                if (!Import([input], null) || files.Items.Single().DestinationPath != input)
                    throw new InvalidOperationException("Automatic destination missing.");
                Click("%ProgramData%");
                Descendants(filesEditor).OfType<RadioButton>().Single(c => c.Text == "Overwrite existing files").Checked = true;
                Descendants(filesEditor).OfType<CheckBox>().Single(c => c.Text == "Remove on uninstall").Checked = true;
                if (files.Items.Single() is not { DestinationPath: @"%ProgramData%\settings.ini", Overwrite: true, RemoveOnUninstall: true })
                    throw new InvalidOperationException("File options did not bind.");
                var tree = Directory.CreateDirectory(Path.Combine(scratch.FullName, "Contoso")).FullName;
                var replacement = Path.Combine(scratch.FullName, "replacement.ini");
                File.WriteAllText(replacement, "new");
                if (!Import([replacement], files.Items.Single()) ||
                    files.Items.Single() is not { SourcePath: "replacement.ini", DestinationPath: @"%ProgramData%\settings.ini", RemoveOnUninstall: true })
                    throw new InvalidOperationException($"Change source lost settings: {files.Items.Single().SourcePath} / {files.Items.Single().DestinationPath} / {files.Items.Single().RemoveOnUninstall}");
                Import([tree], null);
                Click("%ProgramData%");
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is { } outputDir)
                {
                    using var view = new Bitmap(filesEditor.Width, filesEditor.Height);
                    filesEditor.DrawToBitmap(view, filesEditor.ClientRectangle);
                    view.Save(Path.Combine(outputDir, "files.png"));
                }
                var up = Descendants(filesEditor).Single(c => c.AccessibleName == "Move up");
                up.GetType().GetMethod("PerformClick")!.Invoke(up, null);
                if (files.Items.First().SourcePath != "Contoso") throw new InvalidOperationException("Reordering failed.");
                Click("Delete row");
                if (!File.Exists(input) || !Directory.Exists(tree)) throw new InvalidOperationException("Original source changed.");
                var previous = files.Items.Count;
                Import([input, replacement], null);
                if (files.Items.Count != previous + 2) throw new InvalidOperationException("Batch import lost a row.");
            }
            finally { scratch.Delete(true); }
            Console.WriteLine("File and folder selection, destination, policy, cleanup and sorting OK.");
        }
        var labelMethod = factory.GetMethod("SelectionLabel")!;
        var generator = new ScriptGenerator();
        foreach (var descriptor in ComponentCatalog.All)
        {
            var title = (string)labelMethod.Invoke(null, [descriptor])!;
            if (title.Contains("draft only") == generator.Supports(descriptor.Kind))
                throw new InvalidOperationException($"Unexpected component status for {descriptor.Kind}.");
            var sampleProject = new PackageProject { Name = "Editor test" };
            var item = sampleProject.AddComponent(descriptor.Kind, InstallContext.System);
            using var screen = (UserControl)factory.GetMethod("Create")!.Invoke(null, [item, sampleProject])!;
            screen.Size = new Size(704, 510);
            screen.CreateControl();
            screen.PerformLayout();
            CheckWidths(screen, descriptor.Kind.ToString());
            if (item is ShortcutComponent or RegistryComponent)
            {
                var button = Descendants(screen).Single(c => c.Text is "Add registry action" or "Add shortcut");
                button.GetType().GetMethod("PerformClick")!.Invoke(button, null);
                if (!Descendants(screen).OfType<ComboBox>().Any())
                    throw new InvalidOperationException("Entry editor did not add fields.");
            }
        }
        Console.WriteLine("All catalog editors and draft labels checked.");
        // The pages of the package and of every Win32 app: simple, and multi with dependencies.
        foreach (var multi in new[] { false, true })
        {
            var package = new PackageProject { Name = "Page test" };
            package.AddComponent(ComponentKind.Msi, InstallContext.System);
            if (multi)
                foreach (var target in PackageProject.AllVariants.Where(v => !package.Targets.Contains(v)).ToArray())
                    package.AddApp(target);
            using (var page = (UserControl)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.Editors.PackageDetailsEditor", true)!,
                package, Array.Empty<string>())!)
                CheckWidths(page, "Package details");
            foreach (var target in package.Targets.ToArray())
                using (var page = (UserControl)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.Editors.Win32AppEditor", true)!,
                    package, target)!)
                    CheckWidths(page, $"Win32 app {target}");
        }
        Console.WriteLine("Package and Win32 app pages open and resize OK.");
        using (var remediation = (Form)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.WingetRemediationForm", true)!)!)
        {
            if (!Descendants(remediation).Any(c => c.Text == "Generate scripts"))
                throw new InvalidOperationException("Remediation controls missing.");
        }
        var archive = new IntunePrepTool.Core.Upload.IntuneWinFile(Path.Combine(Path.GetTempPath(), "example.intunewin"),
            "install.ps1", "fixture", 0, new("", "", "", "", "", "", ""));
        using (var external = (Form)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.ExistingInstallerForm", true)!,
            BindingFlags.Instance | BindingFlags.NonPublic, null, [archive], null)!)
        {
            Descendants(external).OfType<ComboBox>().Single().SelectedIndex = 1;
            if (!Descendants(external).OfType<TextBox>().Any(b => b.Text.Contains("install.ps1") && b.Text.Contains("System32")))
                throw new InvalidOperationException("Missing x86 install command.");
        }
        var catalogType = app.GetType("IntunePrepTool.App.Views.PackageSearchForm", true)!;
        foreach (var source in Enum.GetValues<CatalogSource>())
        {
            using var catalog = (Form)Activator.CreateInstance(catalogType, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [source, true, ""], null)!;
            if (!Descendants(catalog).Any(c => c.Text == "Use package"))
                throw new InvalidOperationException("Catalog picker incomplete.");
            if (source == CatalogSource.Chocolatey) continue;
            using var download = (Form)Activator.CreateInstance(catalogType, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [source, false, "", Path.GetTempPath()], null)!;
            download.CreateControl();
            download.PerformLayout();
            if (Descendants(download).SingleOrDefault(c => c.Text == "Use in a package…") is not { Enabled: false } ||
                !Descendants(download).Any(c => c.Text == "Download") ||
                Descendants(download).OfType<CheckBox>().Any(c => c.Checked))
                throw new InvalidOperationException("Unexpected download defaults.");
        }
        if (Environment.GetEnvironmentVariable("IPT_QUERY_PROBE") == "1")
        {
            foreach (var source in new[] { CatalogSource.Winget, CatalogSource.Chocolatey })
            {
                var result = PackageSearch.RunAsync(source, "7zip", false, default).GetAwaiter().GetResult();
                var id = source == CatalogSource.Winget ? "7zip.7zip" : "7zip";
                if (!result.Items.Any(i => i.Id == id))
                    throw new InvalidOperationException($"Missing {id}. " + result.Output[..Math.Min(result.Output.Length, 650)]);
                var versions = PackageSearch.RunAsync(source, id, true, default).GetAwaiter().GetResult();
                if (!versions.Items.Any(i => i.Id == id))
                    throw new InvalidOperationException($"Missing versions for {id}. " + versions.Output[..Math.Min(versions.Output.Length, 650)]);
                Console.WriteLine($"{source} live lookup OK. {result.Items.Count} products, {versions.Items.Count} versions.");
            }
        }
        using var editor = (UserControl)factory.GetMethod("Create")!.Invoke(null, [component, project])!;
        editor.Size = new Size(700, 590);
        editor.CreateControl();
        editor.PerformLayout();
        var controls = Descendants(editor).ToList();
        if (controls.Any(c => c.Text is "Display name" or "Notes"))
            throw new InvalidOperationException("MSI should not show generic component fields.");
        string[] labels = ["MSI installer", "MST transform (optional)", "MSP patch (optional)", "ProductCode",
            "Install parameters", "Uninstall parameters", "Package name", "Package version", "Log level",
            "Create package directory", "Open source directory", "Open in Orca", "Require this version or newer for detection"];
        var versionCheck = controls.OfType<CheckBox>().Single(c => c.Text == labels.Last());
        versionCheck.Checked = true;
        if (!component.DetectProductVersion) throw new InvalidOperationException("MSI version detection did not bind.");
        versionCheck.Checked = false;
        foreach (var label in labels)
            if (!controls.Any(c => c.Text == label && c.Width > 0 && c.Height > 0))
                throw new InvalidOperationException($"Missing field: {label}");
        if (controls.Count(c => c.Text == "Browse…") != 3 || !editor.VerticalScroll.Visible)
            throw new InvalidOperationException("File selectors or scroll area missing.");
        Console.WriteLine($"{editor.GetType().Name}: {labels.Length} labels, three selectors, vertical scroll OK");
        var ps = (PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, InstallContext.System);
        using var psEditor = (UserControl)factory.GetMethod("Create")!.Invoke(null, [ps, project])!;
        psEditor.Size = new Size(700, 590);
        psEditor.CreateControl();
        psEditor.PerformLayout();
        var fields = Descendants(psEditor).ToList();
        var install = fields.OfType<RichTextBox>().Single(c => c.AccessibleName == "Install code");
        var uninstall = fields.OfType<RichTextBox>().Single(c => c.AccessibleName == "Uninstall code");
        if (fields.Count(c => c.Text == "Import .ps1…") != 2 || !install.Multiline || !uninstall.Multiline)
            throw new InvalidOperationException("PowerShell editor missing controls.");
        install.Text = "Write-Output \"install demo\"";
        uninstall.Text = "Write-Output 'remove demo'";
        if (ps.InstallCode != install.Text || ps.UninstallCode != uninstall.Text || ps.Validate().Any())
            throw new InvalidOperationException("PowerShell editor did not update both actions.");
        Console.WriteLine("PowerShell editor: both import buttons and code bindings OK");
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var highlight = install.GetType().GetMethod("Highlight", flags)!;
        var literal = install.GetType().GetMethod("TryInsertLiteral", flags)!;
        foreach (var layout in new[] { "00020409", "00000409" })
        {
            install.Text = "Write-Output ";
            install.Select(install.TextLength, 0);
            literal.Invoke(install, [layout, Keys.Shift | Keys.OemQuotes]);
            install.SelectedText = "install demo";
            literal.Invoke(install, [layout, Keys.Shift | Keys.OemQuotes]);
            if (ps.InstallCode != "Write-Output \"install demo\"")
                throw new InvalidOperationException("Quote key mapping failed.");
            uninstall.Clear();
            literal.Invoke(uninstall, [layout, Keys.OemQuotes]);
            literal.Invoke(uninstall, [layout, Keys.Oemtilde]);
            if (ps.UninstallCode != "'`") throw new InvalidOperationException("Literal keys failed.");
        }
        uninstall.Text = "$name = \"Demo\"\n# cleanup\nWrite-Output \"Removing $name\"";
        highlight.Invoke(uninstall, null);
        var json = IntunePrepTool.Core.Persistence.PackageProjectSerializer.Serialize(project);
        var restored = IntunePrepTool.Core.Persistence.PackageProjectSerializer.Deserialize(json);
        var saved = restored.Components.OfType<PowerShellScriptComponent>().Single();
        if (saved.UninstallCode != uninstall.Text || saved.InstallCode != install.Text)
            throw new InvalidOperationException("Code changed during save and reload.");
        install.Select(13, 3);
        highlight.Invoke(install, null);
        if (install.SelectionStart != 13 || install.SelectionLength != 3 || ps.InstallCode != "Write-Output \"install demo\"")
            throw new InvalidOperationException("Formatting changed code or selection.");
        var quoteColor = install.SelectionColor;
        install.Select(0, 5);
        if (quoteColor == install.SelectionColor) throw new InvalidOperationException("Missing syntax colors.");
        install.Select(install.TextLength, 0);
        install.SelectedText = "\"";
        highlight.Invoke(install, null);
        install.Undo();
        if (install.Text != "Write-Output \"install demo\"") throw new InvalidOperationException("Formatting broke Undo.");
        Console.WriteLine("PowerShell quotes, selection, syntax colors and undo OK");
        var msiName = controls.OfType<TextBox>().Single(c => c.AccessibleName == "Action name (optional)");
        var psName = fields.OfType<TextBox>().Single(c => c.AccessibleName == "Action name (optional)");
        msiName.Text = "Install application";
        psName.Text = "Configure profile";
        if (ps.Title != psName.Text || component.Title != msiName.Text) throw new InvalidOperationException("Action names missing.");
        msiName.Clear();
        psName.Clear();
        var folder = Directory.CreateTempSubdirectory("ipt-form-").FullName;
        try
        {
            var exeProject = new PackageProject { Name = "EXE Demo", ContextMode = PackageContextMode.User };
            var exe = (ExeComponent)exeProject.AddComponent(ComponentKind.Exe, InstallContext.User);
            exe.ExePath = Path.Combine(AppContext.BaseDirectory, "IntunePrepTool.EditorSmoke.exe");
            exe.InstallArguments = "--ipt-probe \"install demo\"";
            using var exeEditor = (UserControl)factory.GetMethod("Create")!.Invoke(null, [exe, exeProject])!;
            var exeControls = Descendants(exeEditor).ToList();
            foreach (var label in new[] { "Create package directory", "Open source directory" })
                if (!fields.Any(c => c.Text == label) || !exeControls.Any(c => c.Text == label))
                    throw new InvalidOperationException("Source controls missing.");
            foreach (var parameter in new[] { "Install parameters", "Uninstall parameters" })
                if (!controls.OfType<TextBox>().Single(b => b.AccessibleName == parameter).Multiline)
                    throw new InvalidOperationException("MSI argument editor must wrap.");
            var candidate = new UninstallEntry(InstallContext.User, "Registry64", "Demo", "EXE Demo", "2.0", "Example",
                @"C:\Program Files\Demo\remove.exe", @"""C:\Program Files\Demo\remove.exe"" /quiet");
            var snapshotType = app.GetType("IntunePrepTool.App.Shell.UninstallSnapshot", true)!;
            var snapshots = Activator.CreateInstance(snapshotType, flags, null, [Path.Combine(folder, "registry")], null)!;
            var write = snapshotType.GetMethod("WriteEntries", flags)!;
            var unchanged = candidate with { Key = "unchanged" };
            var machine = candidate with { Context = InstallContext.System };
            write.Invoke(snapshots, [false, new[] { unchanged }]);
            write.Invoke(snapshots, [true, new[] { unchanged, candidate, candidate with { View = "Registry32" },
                machine, machine with { View = "Registry32" } }]);
            var delta = (IReadOnlyList<UninstallSuggestion>)snapshotType.GetMethod("Compare")!.Invoke(snapshots, null)!;
            if (delta.Count != 3 || delta.Count(x => x.Entry.Context == InstallContext.System) != 2)
                throw new InvalidOperationException("Registry exports lost distinct entries.");
            var matches = delta.Where(x => x.Entry.Context == InstallContext.User).ToArray();
            var reviewType = app.GetType("IntunePrepTool.App.Views.UninstallReviewForm", true)!;
            using var review = (Form)Activator.CreateInstance(reviewType, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [new[] { exe }, matches, true], null)!;
            if (!Descendants(review).OfType<TextBox>().Any(b => b.Text.EndsWith(" /quiet")) ||
                !Descendants(review).Single(c => c.Text == "Use suggestion").Enabled)
                throw new InvalidOperationException("Single uninstall suggestion not prefilled.");
            using var multiple = (Form)Activator.CreateInstance(reviewType, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [new[] { exe }, new[] { matches[0], matches[0] }, true], null)!;
            if (Descendants(multiple).Single(c => c.Text == "Use suggestion").Enabled)
                throw new InvalidOperationException("Ambiguous uninstall should require a choice.");
            if (!exeControls.Any(c => c.Text == "Find uninstall strings"))
                throw new InvalidOperationException("EXE search action missing.");
            foreach (var actions in new[] { Array.Empty<ExeComponent>(), new[] { exe } })
            {
                using var search = (Form)Activator.CreateInstance(reviewType, BindingFlags.Instance | BindingFlags.NonPublic,
                    null, [actions, delta, true, true], null)!;
                var views = Descendants(search).ToArray();
                var query = views.OfType<TextBox>().Single(b => b.AccessibleName == "Search installed apps");
                var apply = views.Single(c => c.Text == "Use suggestion");
                var found = views.OfType<ComboBox>().Single(c => c.AccessibleName == "Uninstall changes");
                query.Text = "hKcu";
                if (found.Items.Count != 1 || apply.Enabled != (actions.Length > 0) ||
                    !views.OfType<TextBox>().Any(b => b.Text.EndsWith(" /quiet")))
                    throw new InvalidOperationException("Lookup in current user failed.");
                query.Text = "HKLM";
                found.SelectedIndex = 0;
                if (apply.Enabled || found.Items.Count != 2) throw new InvalidOperationException("Context mismatch.");
                query.Text = "absent";
                if (found.Items.Count != 0 || views.OfType<TextBox>().Any(b => b.Text.EndsWith(" /quiet")))
                    throw new InvalidOperationException("Stale uninstall proposal.");
            }
            foreach (var suggestion in new[] { matches[0], matches[0] with { Mode = ExeUninstallMode.MsiExec,
                Target = "{1177A8AD-2E30-4300-9003-9A4EADDB983D}", Arguments = "/qn /norestart" } })
            {
                suggestion.ApplyTo(exe);
                var reopened = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(exeProject));
                using var updated = (UserControl)factory.GetMethod("Create")!.Invoke(null, [reopened.Components.Single(), reopened])!;
                updated.Size = new Size(620, 480);
                updated.CreateControl();
                updated.GetType().GetMethod("ShowUninstall", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(updated, null);
                var boxes = Descendants(updated).OfType<TextBox>().ToList();
                var preview = boxes.Single(b => b.AccessibleName == "Effective uninstall command");
                if (!preview.Visible || !preview.Text.Contains(suggestion.Target) || !preview.Text.EndsWith(suggestion.Arguments)
                    || !boxes.Any(b => b.Visible && b.Text == suggestion.Target)
                    || !boxes.Any(b => b.Visible && b.Text == suggestion.Arguments))
                    throw new InvalidOperationException("Applied uninstall suggestion not visible in EXE editor.");
            }
            exe.DetectionKey = exe.DetectionView = exe.ProductCode = null;
            Console.WriteLine("EXE editor, MSI argument fields, directory buttons, lookup and uninstall proposals OK");
            exe.UninstallMode = ExeUninstallMode.SameExe;
            exe.UninstallArguments = "--ipt-probe \"remove demo\"";
            var probe = new ScriptGenerator().Generate(exeProject, exeProject.GetWin32Apps().Single(), Path.Combine(folder, "probe"));
            foreach (var suffix in new[] { "*.dll", "*.json" })
                foreach (var dependency in Directory.GetFiles(AppContext.BaseDirectory, suffix))
                    File.Copy(dependency, Path.Combine(probe.SourceFolder, Path.GetFileName(dependency)));
            foreach (var script in new[] { probe.InstallScript, probe.UninstallScript })
            {
                File.WriteAllText(script, File.ReadAllText(script).Replace("$env:LOCALAPPDATA", "$PSScriptRoot"), System.Text.Encoding.UTF8);
                var result = new PackageTestRunner(script).RunAsync(false).GetAwaiter().GetResult();
                if (result.ExitCode != (script == probe.InstallScript ? 3010 : 0))
                    throw new InvalidOperationException("EXE process failed: " + result.Output);
            }
            Console.WriteLine("Harmless EXE install and uninstall probe received quoted arguments and returned 3010 / 0");
            var import = app.GetType("IntunePrepTool.App.Views.Editors.PortalLogo", true)!
                .GetMethod("Import", BindingFlags.NonPublic | BindingFlags.Static)!;
            using var sample = new Bitmap(24, 24);
            sample.SetPixel(12, 12, Color.Teal);
            sample.Save(Path.Combine(folder, "sample.jpg"), System.Drawing.Imaging.ImageFormat.Jpeg);
            sample.Save(Path.Combine(folder, "sample.png"), System.Drawing.Imaging.ImageFormat.Png);
            File.WriteAllBytes(Path.Combine(folder, "sample.webp"), Convert.FromBase64String("UklGRiIAAABXRUJQVlA4IBYAAAAwAQCdASoBAAEADsD+JaQAA3AAAAAA"));
            foreach (var ext in new[] { "jpg", "png", "webp" })
            {
                if (ext == "webp" && !File.Exists(Path.Combine(IntunePrepTool.Core.Configuration.AppPaths.ToolsFolder, "libwebp", "dwebp.exe")))
                {
                    Console.WriteLine("WebP skipped (libwebp not installed).");
                    continue;
                }
                var bytes = (byte[])import.Invoke(null, [Path.Combine(folder, "sample." + ext)])!;
                using var png = Image.FromStream(new MemoryStream(bytes));
                if (!png.RawFormat.Equals(System.Drawing.Imaging.ImageFormat.Png))
                    throw new InvalidOperationException("Logo was not converted to PNG.");
                project.CompanyPortalLogoPng = bytes;
                Console.WriteLine($"{ext} to PNG OK ({png.Width} x {png.Height})");
            }
            using var details = (UserControl)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.Editors.PackageDetailsEditor", true)!,
                project, Array.Empty<string>())!;
            if (Descendants(details).OfType<PictureBox>().Single().Image is null) throw new InvalidOperationException("Missing portal preview.");
            project.MarkSaved(Path.Combine(folder, "Example project.iptpkg"));
            using var update = (Form)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.UpdatePackageForm", true)!,
                project, null, null)!;
            if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") == null)
                CheckCapture(app, (form, _) =>
                {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(-10000, -10000);
                    form.ShowInTaskbar = false;
                    form.Show();
                    form.PerformLayout();
                    form.Hide();
                });
            if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is { } previewDir)
            {
                void Render(Form form, string name)
                {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(-10000, -10000);
                    form.ShowInTaskbar = false;
                    form.Show();
                    form.PerformLayout();
                    using var bitmap = new Bitmap(form.Width, form.Height);
                    form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
                    bitmap.Save(Path.Combine(previewDir, name + ".png"));
                    form.Hide();
                }
                Render(update, "update");
                using var capture = (Form)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.RegistryCaptureForm", true)!)!;
                Render(capture, "capture");
                CheckCapture(app, Render);
                CheckMsix(app, folder, Render);
                Render(review, "uninstall-review");
                using var host = new Form { ClientSize = new Size(710, 790) };
                host.Controls.Add(exeEditor);
                Render(host, "exe");
                host.Controls.Remove(exeEditor);
                host.Controls.Add(psEditor);
                Render(host, "powershell");
                host.Controls.Remove(psEditor);
                host.Controls.Add(details);
                Render(host, "details");
                host.Controls.Remove(details);
                host.Controls.Add(editor);
                Render(host, "msi");
                host.Controls.Remove(editor);
                const string portalLabel = "Description (Company Portal)";
                if (Descendants(editor).Concat(Descendants(details)).Any(c => c.Text == portalLabel))
                    throw new InvalidOperationException("Portal description outside Win32 app.");
                using var win32 = (UserControl)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.Editors.Win32AppEditor", true)!,
                    project, component.Target)!;
                host.Controls.Add(win32);
                var portalText = Descendants(win32).OfType<TextBox>().Single(t => t.AccessibleName == portalLabel);
                portalText.Text = "Portal preview";
                if (project.FindApp(component.Target)!.CompanyPortalDescription != portalText.Text)
                    throw new InvalidOperationException("Description binding failed.");
                Render(host, "win32");
                host.Controls.Remove(win32);
                using var offline = new HttpClient();
                using var assignment = (Form)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.AssignmentEditForm", true)!,
                    new AppAssignment(), new IntuneDirectory(offline, "offline"), Array.Empty<AssignmentFilter>(), null)!;
                foreach (var width in new[] { 780, 684, 960 })
                {
                    assignment.ClientSize = new Size(width, 720);
                    Render(assignment, "assignment-" + width);
                    int X(string name) => Descendants(assignment).Single(c => c.Text == name).PointToScreen(Point.Empty).X;
                    var exclude = Descendants(assignment).Single(c => c.Text == "Exclude");
                    if (Math.Abs(X("Assign to") - X("Devices")) > 3 || Math.Abs(X("Mode") - X("Include")) > 3 || X("Users") >= X("Mode")
                        || X("Exclude") + exclude.Width > assignment.PointToScreen(new Point(width, 0)).X)
                        throw new InvalidOperationException("Assignment columns misaligned.");
                }
                host.ClientSize = new Size(240, 630);
                host.Controls.Add(CreateNavigation(app));
                Render(host, "brand");
            }
            component.MsiPath = Path.Combine(folder, "example.msi");
            component.ProductCode = Guid.NewGuid().ToString("B");
            File.WriteAllText(component.MsiPath, "fixture only");
            if (controls.Single(c => c.Text == "Open in Orca").Enabled) throw new InvalidOperationException("Orca enabled before preparation.");
            project.MarkSaved(Path.Combine(folder, "Example project.iptpkg"));
            PackageSources.Prepare(project, component);
            using var prepared = (UserControl)factory.GetMethod("Create")!.Invoke(null, [component, project])!;
            if (!Descendants(prepared).Single(c => c.Text == "Open in Orca").Enabled) throw new InvalidOperationException("Orca disabled after preparation.");
            var startInfo = app.GetType("IntunePrepTool.App.UI.OrcaLauncher", true)!.GetMethod("StartInfo", BindingFlags.Static | BindingFlags.NonPublic)!;
            var start = (System.Diagnostics.ProcessStartInfo)startInfo.Invoke(null, [component.MsiPath])!;
            if (start.ArgumentList.Single() != component.MsiPath || !start.FileName.EndsWith("Orca.exe"))
                throw new InvalidOperationException("Incorrect Orca command.");
            Console.WriteLine("Orca enabled only for the working copy. Launch arguments OK.");
            var generated = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), folder);
            var type = app.GetType("IntunePrepTool.App.Views.PackageTestForm", true)!;
            foreach (var remove in new[] { false, true })
            {
                using var dialog = (Form)Activator.CreateInstance(type, generated, remove)!;
                dialog.PerformLayout();
                var views = Descendants(dialog).ToList();
                var preview = views.OfType<RichTextBox>().Single(c => c.AccessibleName == "Script preview");
                _ = preview.Handle;
                highlight.Invoke(preview, null);
                var output = views.OfType<RichTextBox>().Single(c => c.AccessibleName == "Live output");
                var list = views.OfType<ListBox>().Single(c => c.AccessibleName == "Execution order");
                var actionCode = remove ? ps.UninstallCode : ps.InstallCode;
                if (!preview.ReadOnly || !preview.Text.Contains(remove ? "/x " : "/i ") ||
                    !preview.Text.TrimEnd().EndsWith("exit 0") || preview.Text.Contains(actionCode) ||
                    !output.Text.Contains(generated.SourceFolder) ||
                    !views.Any(c => c.Text == (remove ? "Run uninstall" : "Run install")))
                    throw new InvalidOperationException("Incorrect script or missing test controls.");
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is { } dir)
                {
                    dialog.StartPosition = FormStartPosition.Manual;
                    dialog.Location = new Point(-10000, -10000);
                    dialog.Show();
                    dialog.PerformLayout();
                    highlight.Invoke(preview, null);
                    using var bitmap = new Bitmap(dialog.Width, dialog.Height);
                    dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, dialog.Size));
                    bitmap.Save(Path.Combine(dir, remove ? "remove.png" : "install.png"));
                }
                list.SelectedIndex = remove ? 1 : 2;
                if (preview.Text != actionCode) throw new InvalidOperationException("PowerShell step not shown separately.");
                list.SelectedIndex = remove ? 2 : 1;
                if (!preview.SelectedText.Contains("example.msi")) throw new InvalidOperationException("MSI step not selected.");
                Console.WriteLine($"{dialog.Text}: preview and output OK");
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void CheckRepeatedVariants(Assembly app)
    {
        var state = new PackageWizardState { MultiMode = true, Name = "Suite" };
        state.SetMultiTargets(PackageProject.AllVariants);
        using var step = (UserControl)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Wizard.ContextStep", true)!)!;
        step.Size = new Size(880, 710);
        step.CreateControl();
        step.GetType().GetMethod("LoadState")!.Invoke(step, [state]);
        var more = Descendants(step).First(c => c.Text == "Add another");
        more.GetType().GetMethod("PerformClick")!.Invoke(more, null);
        Application.DoEvents();
        step.GetType().GetMethod("SaveState")!.Invoke(step, [state]);
        if (state.AppCount != 5 || state.Targets[1].Key != "System-x86-2")
            throw new InvalidOperationException("Wizard did not add another System 32-bit app.");
        using var grid = (UserControl)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Wizard.ComponentsStep", true)!)!;
        grid.Size = step.Size;
        grid.CreateControl();
        grid.GetType().GetMethod("LoadState")!.Invoke(grid, [state]);
        var boxes = Descendants(grid).OfType<CheckBox>().Where(c => c.Enabled).ToList();
        var extra = boxes.First(b => b.AccessibleName?.Contains("#2") == true);
        extra.Checked = true;
        foreach (var caption in new[] { "Next apps", "Previous apps" })
        {
            var button = Descendants(grid).Single(c => c.Text == caption);
            button.GetType().GetMethod("PerformClick")!.Invoke(button, null);
        }
        if (!Descendants(grid).OfType<CheckBox>().Any(b => b.Checked && b.AccessibleName?.Contains("#2") == true))
            throw new InvalidOperationException("Wizard lost the selection on the previous page.");
        Console.WriteLine("Repeated wizard variant and selection across five apps OK.");
    }

    // Generate the same source as the editor. Nothing is installed by this process.
    private static void PrepareSystemProbe(string path, string folder)
    {
        var type = Assembly.Load("IntunePrepTool").GetType("IntunePrepTool.App.Views.Editors.MsiMetadata", true)!;
        var metadata = type.GetMethod("Read")!.Invoke(null, [Path.GetFullPath(path)])!;
        string Property(string name) => (string)type.GetProperty(name)!.GetValue(metadata)!;
        if (Property("Name") != "IntunePrepTool Preview") throw new InvalidDataException("Expected a preview MSI.");
        var project = new PackageProject { Name = "Probe", Version = Property("Version"), CustomerName = "Sandbox",
            Publisher = Property("Manufacturer"), ContextMode = PackageContextMode.System, ArchitectureMode = ArchitectureMode.X64 };
        var target = project.Targets.Single();
        var msi = (MsiComponent)project.AddComponent(ComponentKind.Msi, target);
        msi.MsiPath = Path.GetFullPath(path);
        msi.ProductCode = Property("Code");
        msi.ProductVersion = project.Version;
        msi.DetectProductVersion = true;
        var source = Directory.CreateDirectory(Path.Combine(folder, "inputs")).FullName;
        File.WriteAllText(Path.Combine(source, "probe.ini"), "original");
        project.SetSourceFolder(target, source);
        var files = (FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, target);
        files.Items.Add(new() { SourcePath = "probe.ini", DestinationPath = @"%ProgramData%\IptProbe\probe.ini",
            Overwrite = true, RemoveOnUninstall = true, Detection = DetectionRule.Content });
        var registry = (RegistryComponent)project.AddComponent(ComponentKind.Registry, target);
        const string key = @"SOFTWARE\Intune_Sandbox\Settings";
        registry.Entries.Add(new() { KeyPath = key, ValueName = "Mode", Value = "test" });
        registry.Entries.Add(new() { KeyPath = key, ValueName = "Mode", Action = RegistryAction.RemoveValue, OnUninstall = true });
        registry.Entries.Add(new() { KeyPath = key, Action = RegistryAction.RemoveKey, OnUninstall = true });
        var generated = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), folder);
        File.WriteAllText(Path.Combine(folder, "source.txt"), generated.SourceFolder);
        File.WriteAllText(Path.Combine(folder, "version.txt"), project.Version);
    }

    private static void CheckRealBuild(string tool)
    {
        var temp = Directory.CreateTempSubdirectory("ipt multi app ");
        try
        {
            var project = new PackageProject { Name = "Local demo", Version = "1.0", ContextMode = PackageContextMode.SystemAndUser };
            var path = Path.Combine(temp.FullName, "Local demo.iptpkg");
            project.AddApp(project.Targets.First());
            IntunePrepTool.Core.Persistence.PackageProjectSerializer.Save(project, path);
            foreach (var target in project.Targets.ToArray())
            {
                var action = (FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, target);
                var input = Path.Combine(temp.FullName, "demo.ini");
                File.WriteAllText(input, target.Key);
                var original = PackageSources.Import(project, target, input);
                action.Items.Add(new() { SourcePath = original, RemoveOnUninstall = true,
                    DestinationPath = target.Context == InstallContext.User ? @"%LOCALAPPDATA%\IptDemo\demo.ini" : @"%ProgramData%\IptDemo\demo.ini" });
            }
            var run = Path.Combine(Path.ChangeExtension(path, ".build"), "20261221-090000-000");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            foreach (var app in project.GetWin32Apps())
            {
                var fingerprint = BuildFingerprint.Inputs(project, app);
                var generated = new ScriptGenerator().Generate(project, app, run);
                var output = Path.Combine(run, app.SourceFolderName, "output");
                var archive = new IntuneWinBuilder(tool).BuildAsync(generated.SourceFolder, "install.ps1", output, null, timeout.Token)
                    .GetAwaiter().GetResult();
                var metadata = IntunePrepTool.Core.Upload.IntuneWinFile.Read(archive);
                if (!metadata.SetupFile.Equals("install.ps1", StringComparison.OrdinalIgnoreCase) || metadata.UnencryptedSize <= 0 ||
                    File.ReadAllText(Path.Combine(generated.SourceFolder, "demo.ini")) != app.Key)
                    throw new InvalidOperationException("Unexpected real package content.");
                var entry = project.FindApp(app.Target)!;
                entry.LastIntuneWin = archive;
                entry.LastBuildUtc = DateTime.UtcNow;
                entry.LastBuildFingerprint = BuildFingerprint.Complete(fingerprint, archive, generated.DetectionScript);
                Console.WriteLine($"Real build OK. {app.Key}, {new FileInfo(archive).Length} bytes.");
            }
            IntunePrepTool.Core.Persistence.PackageProjectSerializer.Save(project, path);
            var saved = IntunePrepTool.Core.Persistence.PackageProjectSerializer.Load(path);
            if (BuildFolders.Latest(saved, false).Count != 3 || BuildFolders.Latest(saved, true).Count != 3 ||
                IntunePrepTool.Core.Upload.IntuneUploader.Plan(saved, saved.Targets).Count != 3)
                throw new InvalidOperationException("Saved multi-app build is incomplete.");
            Console.WriteLine("Reopened three apps including two System-x64. Source, output and local upload plan OK.");
        }
        finally { temp.Delete(true); }
    }

    private static void CheckMsix(Assembly app, string folder, Action<Form, string> render)
    {
        var type = app.GetType("IntunePrepTool.App.Views.Editors.MsixComponentEditor", true)!;
        var project = new PackageProject { Name = "Reader", Version = "2.0", Publisher = "Demo", ContextMode = PackageContextMode.User };
        var msix = (MsixComponent)project.AddComponent(ComponentKind.Msix, InstallContext.User);
        using var editor = (UserControl)Activator.CreateInstance(type, msix, project)!;
        using var host = new Form { ClientSize = new Size(740, 920) };
        host.Controls.Add(editor);
        var path = Path.Combine(folder, "Reader.msixbundle");
        using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
        using (var output = new StreamWriter(zip.CreateEntry("AppxMetadata/AppxBundleManifest.xml").Open()))
            output.Write("""
                <Bundle xmlns="http://schemas.microsoft.com/appx/2013/bundle">
                  <Identity Name="Contoso.Reader" Publisher="CN=Contoso" Version="2.4.0.0"/>
                  <Packages>
                    <Package Type="application" Architecture="x64" Version="2.4.0.0"/>
                    <Package Type="application" Architecture="arm64" Version="2.4.0.0"/>
                  </Packages>
                </Bundle>
                """);
        void Load(string archive)
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            var task = (Task)type.GetMethod("LoadPackageAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(editor, [archive])!;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!task.IsCompleted && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(5); }
            if (!task.IsCompletedSuccessfully) throw new InvalidOperationException("MSIX editor failed to read manifest.", task.Exception);
        }
        Load(path);
        var boxes = Descendants(editor).OfType<TextBox>().ToList();
        var minimum = boxes.Single(c => c.AccessibleName == "Minimum detected version");
        var family = boxes.Single(c => c.AccessibleName == "Package family name");
        if (minimum.Text != "2.4.0.0" || !family.Text.StartsWith("Contoso.Reader_") || family.Text != msix.PackageFamilyName ||
            !family.ReadOnly || project.Version != "2.0" || project.Publisher != "Demo" || msix.Validate().Any())
            throw new InvalidOperationException("MSIX manifest values not transferred correctly.");
        render(host, "msix");
        minimum.Clear();
        if (!string.IsNullOrEmpty(msix.MinimumVersion)) throw new InvalidOperationException("Cannot clear minimum version.");
        var broken = Path.Combine(folder, "broken.msix");
        File.WriteAllText(broken, "not a package");
        Load(broken);
        if (msix.PackagePath != path || !editor.Enabled || !Descendants(editor).Any(c => c.Text.Contains("Selection unchanged")))
            throw new InvalidOperationException("Invalid package changed the MSIX selection.");
        Console.WriteLine("MSIX identity, minimum version, shared details and invalid selection OK.");
    }

    private static void CheckCapture(Assembly app, Action<Form, string> render)
    {
        var type = app.GetType("IntunePrepTool.App.Views.RegistryCaptureForm", true)!;
        var project = new PackageProject { Name = "Reader", Version = "2.0" };
        var target = project.Targets.Single();
        const string key = @"HKEY_LOCAL_MACHINE\Software\Contoso\Reader";
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        static void Click(Control root, string caption)
        {
            var button = Descendants(root).Single(c => c.Text == caption);
            if (!button.Enabled) throw new InvalidOperationException($"Disabled: {caption}");
            button.GetType().GetMethod("PerformClick")!.Invoke(button, null);
        }
        using var form = (Form)Activator.CreateInstance(type, project, (AppTarget?)target)!;
        if (Descendants(form).OfType<ComboBox>().Any(c => c.Enabled))
            throw new InvalidOperationException("Capture allowed changing the action target.");
        var set = type.GetMethod("ShowChanges", flags)!;
        Descendants(form).OfType<TextBox>().Single(c => c.AccessibleName == "Application key").Text = @"Software\Contoso\Reader";
        var changes = RegistryCapture.Compare([new(key, "Theme", "\"Light\""), new(key, "Old", "\"old\"")],
            [new(key, "Theme", "\"Dark\""), new(key, "Welcome", "dword:00000000")]);
        set.Invoke(form, [changes, new List<FileChange>(), false]);
        type.GetMethod("RefreshButtons", flags)!.Invoke(form, null);
        render(form, "capture-action");
        Click(form, "Clear selection");
        if (Descendants(form).Single(c => c.Text == "Add to install").Enabled)
            throw new InvalidOperationException("No values selected.");
        Click(form, "Select added / changed");
        Click(form, "Add to uninstall");
        var entries = (List<RegistryEntry>)type.GetProperty("Entries")!.GetValue(form)!;
        if (entries.Count != 2 || entries.Any(e => !e.OnUninstall || e.Action != RegistryAction.SetValue))
            throw new InvalidOperationException("Wrong selection or phase.");
        using var tools = (Form)Activator.CreateInstance(type, project, null)!;
        var hive = Descendants(tools).OfType<ComboBox>().Single(c => c.AccessibleName == "Registry hive");
        hive.SelectedIndex = 0;
        if (!Descendants(tools).OfType<Label>().Any(l => l.Text.Contains("No matching")))
            throw new InvalidOperationException("Missing target warning.");
        var scratch = Directory.CreateTempSubdirectory("ipt-combined-");
        try
        {
            var user = new PackageProject { Name = "Profile settings", ContextMode = PackageContextMode.User };
            var second = user.AddApp(user.Targets.Single()).Target;
            user.FilePath = Path.Combine(scratch.FullName, "profile.iptpkg");
            var folder = scratch.CreateSubdirectory("settings").FullName;
            var config = Path.Combine(folder, "preferences.ini");
            File.WriteAllText(config, "Light");
            using var combined = (Form)Activator.CreateInstance(type, user, null)!;
            combined.StartPosition = FormStartPosition.Manual;
            combined.Location = new Point(-10000, -10000);
            combined.Show();
            var controls = Descendants(combined).ToArray();
            controls.OfType<CheckBox>().Single(c => c.Text == "Files and folders").Checked = true;
            controls.OfType<TextBox>().Single(c => c.AccessibleName == "Application key").Text = @"HKCU\Software\IptMissing_" + Guid.NewGuid().ToString("N");
            controls.OfType<TextBox>().Single(c => c.AccessibleName == "Capture folder").Text = folder;
            controls.OfType<ComboBox>().Single(c => c.AccessibleName == "File destination").SelectedIndex = 1;
            controls.OfType<ComboBox>().Single(c => c.AccessibleName == "Registry destination").SelectedIndex = 1;
            void Run(string method, bool value)
            {
                var task = (Task)type.GetMethod(method, flags)!.Invoke(combined, [value])!;
                var until = DateTime.UtcNow.AddSeconds(20);
                while (!task.IsCompleted && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(5); }
                if (!task.IsCompletedSuccessfully) throw new InvalidOperationException(method, task.Exception);
            }
            Run("CaptureAsync", true);
            // Inject a synthetic baseline value so both kinds of differences are tested without writing the registry.
            var baseline = (List<CapturedValue>?)type.GetField("_first", flags)!.GetValue(combined);
            if (baseline == null) throw new InvalidOperationException("Combined baseline missing.");
            baseline.Add(new(@"HKEY_CURRENT_USER\Software\Example", "OldSetting", "\"old\""));
            File.WriteAllText(config, "Dark");
            Directory.CreateDirectory(Path.Combine(folder, "Themes"));
            Run("CaptureAsync", false);
            var list = controls.OfType<ListView>().Single();
            if (list.Items.Count != 3 || list.CheckedItems.Count != 0)
                throw new InvalidOperationException($"Unexpected combined result: {list.Items.Count}");
            Click(combined, "Select added / changed");
            if (list.CheckedItems.Count != 2) throw new InvalidOperationException("Unexpected file selection.");
            list.Items[0].Checked = true;
            render(combined, "combined");
            Run("AddToPackage", false);
            var imports = (List<FileFolderEntry>)type.GetProperty("FileEntries")!.GetValue(combined)!;
            if (imports.Count != 2 || !imports.Any(i => i.Overwrite && i.DestinationPath == FileFolderEntry.SuggestedDestination(config, InstallContext.User)) ||
                (AppTarget)type.GetProperty("FileTarget")!.GetValue(combined)! != second ||
                (AppTarget)type.GetProperty("ResultTarget")!.GetValue(combined)! != second ||
                ((List<RegistryEntry>)type.GetProperty("Entries")!.GetValue(combined)!).Count != 1)
                throw new InvalidOperationException("Combined capture lost a file, registry value or selected app.");
            var captured = (FileFolderComponent)user.AddComponent(ComponentKind.FileFolder, second);
            captured.Items.AddRange(imports);
            var capturedRegistry = (RegistryComponent)user.AddComponent(ComponentKind.Registry, second);
            capturedRegistry.Entries.AddRange((List<RegistryEntry>)type.GetProperty("Entries")!.GetValue(combined)!);
            var saved = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(user));
            var output = new ScriptGenerator().Generate(saved, saved.GetWin32Apps().Single(a => a.Target == second),
                Path.Combine(scratch.FullName, "build"));
            string install = File.ReadAllText(output.InstallScript);
            if (!install.Contains("OldSetting") || !install.Contains("preferences.ini") ||
                File.ReadAllText(Path.Combine(output.SourceFolder, imports.Single(i => i.Overwrite).SourcePath!)) != "Dark")
                throw new InvalidOperationException("Combined capture did not survive generation.");
            Console.WriteLine("Combined capture, selection, import, reopen and script generation in a second User app OK.");
        }
        finally { scratch.Delete(true); }
        var component = (RegistryComponent)project.AddComponent(ComponentKind.Registry, target);
        for (int i = 1; i <= 12; i++) component.Entries.Add(new() { KeyPath = @"Software\Contoso", ValueName = $"Setting {i}" });
        using var editor = (UserControl)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Views.Editors.RegistryComponentEditor", true)!,
            component, project)!;
        using var host = new Form { ClientSize = new Size(710, 790) };
        host.Controls.Add(editor);
        render(host, "registry");
        var table = Descendants(editor).OfType<DataGridView>().Single();
        if (table.Rows.Count != 12 || table.Columns.Count != 7 || table.Rows[0].Cells[6].Value as string != "Equal value") throw new InvalidOperationException("Missing registry table.");
        table.CurrentCell = table.Rows[10].Cells[0];
        Descendants(editor).OfType<TextBox>().Single(b => b.Text == "Setting 11").Text = "Updated";
        if (table.Rows[10].Cells[3].Value as string != "Updated" || component.Entries[10].ValueName != "Updated")
            throw new InvalidOperationException("Registry table out of sync.");
        Click(editor, "Delete row");
        if (component.Entries.Count != 11 || table.Rows.Count != 11) throw new InvalidOperationException("Wrong registry row removed.");
        Console.WriteLine("Capture selection, phase, context, architecture and registry table OK.");
    }

    /// <summary>Narrow window, such as a laptop at 150%: the fields give way instead of a horizontal scroll bar, and grow back.</summary>
    private static void CheckWidths(UserControl screen, string name)
    {
        var scale = screen.DeviceDpi / 96f;
        void Resize(int width)
        {
            screen.Size = new Size((int)(width * scale), (int)(510 * scale));
            screen.CreateControl();
            screen.PerformLayout();
        }
        Resize(704);
        var normal = FieldWidths(screen);
        Resize(440);
        if (FieldWidths(screen).Any(w => w > screen.Width))
            throw new InvalidOperationException($"{name}: a field is wider than a narrow editor.");
        Resize(704);
        if (!FieldWidths(screen).SequenceEqual(normal))
            throw new InvalidOperationException($"{name}: fields did not return to their own width.");
    }

    private static int[] FieldWidths(Control root) =>
        Descendants(root).Where(c => c.GetType().Name == "InputFrame" || c is ComboBox or ListBox or DataGridView).Select(c => c.Width).ToArray();

    private static IEnumerable<Control> Descendants(Control root) =>
        root.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));
}
