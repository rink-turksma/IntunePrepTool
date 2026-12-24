using System.Reflection;
using System.Security.Cryptography;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

internal static partial class Program
{
    // Only the pinned fixture in a disposable Windows Sandbox is eligible for execution.
    private static void CheckSandboxExe()
    {
        const string work = @"C:\IptExeWork";
        const string setup = work + @"\npp.8.6.7.Installer.x64.exe";
        const string expected = "81470EB5917705FA0DF03181B8112422671842BDCEC5252A7894975B38058C91";
        const string installed = @"C:\Program Files\Notepad++\notepad++.exe";
        const string remover = @"C:\Program Files\Notepad++\uninstall.exe";
        if (Environment.UserName != "WDAGUtilityAccount" || AppContext.BaseDirectory.TrimEnd('\\') != work ||
            !Directory.Exists(@"C:\IptExeInput") || File.Exists(installed) || File.Exists(remover) ||
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(setup))) != expected)
            throw new InvalidOperationException("Requires the clean Notepad++ test sandbox.");

        static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("FAIL " + label);
            Console.WriteLine("PASS " + label);
        }

        static void Run(string path, int code, string label)
        {
            var result = Task.Run(() => new PackageTestRunner(path).RunAsync(false)).GetAwaiter().GetResult();
            if (result.ExitCode != code) throw new InvalidOperationException($"{label} ({result.ExitCode}) {result.Output}");
            Check(code != 0 ? result.Output.Contains("Not detected:") :
                Path.GetFileName(path) != "detection.ps1" || result.Output.Contains("Installed"), label);
        }

        var project = new PackageProject { Name = "EXE Probe", Version = "8.6.7", CustomerName = "Sandbox",
            ContextMode = PackageContextMode.System, ArchitectureMode = ArchitectureMode.X64 };
        var exe = (ExeComponent)project.AddComponent(ComponentKind.Exe, project.Targets.Single());
        exe.ExePath = setup;
        exe.InstallArguments = "/S";
        var generator = new ScriptGenerator();
        var probe = generator.GenerateInstallTest(project, project.GetWin32Apps().Single(), Path.Combine(work, "test"));
        var app = Assembly.Load("IntunePrepTool");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var snapshotType = app.GetType("IntunePrepTool.App.Shell.UninstallSnapshot", true)!;
        var snapshot = Activator.CreateInstance(snapshotType, flags, null, [Path.Combine(work, "inventory")], null)!;
        void Capture(bool after) => snapshotType.GetMethod("Capture")!.Invoke(snapshot, [after]);
        Capture(false);
        Run(probe.InstallScript, 0, "install script");
        Check(File.Exists(installed), "Notepad++ executable installed");
        Capture(true);
        var changes = (IReadOnlyList<UninstallSuggestion>)snapshotType.GetMethod("Compare")!.Invoke(snapshot, null)!;
        var matches = changes.Where(c => c.Entry.Context == InstallContext.System).ToArray();
        var suggestion = matches.Single(c => c.Entry.Name.StartsWith("Notepad++", StringComparison.OrdinalIgnoreCase));
        Check(suggestion is { IsNew: true, Mode: ExeUninstallMode.OtherExe } &&
            string.Equals(suggestion.Target, remover, StringComparison.OrdinalIgnoreCase) && File.Exists(remover) &&
            suggestion.Arguments is "" or "/S", $"registry comparison ({suggestion.Entry.View}, quiet={suggestion.Quiet})");

        var reviewType = app.GetType("IntunePrepTool.App.Views.UninstallReviewForm", true)!;
        using var review = (Form)Activator.CreateInstance(reviewType, flags, null, [new[] { exe }, matches, true], null)!;
        var choices = Descendants(review).OfType<ComboBox>().Single(c => c.AccessibleName == "Uninstall changes");
        if (matches.Length > 1) choices.SelectedIndex = Array.IndexOf(matches, suggestion);
        Check(Descendants(review).Single(c => c.Text == "Use suggestion").Enabled &&
            Equals(reviewType.GetProperty("Suggestion", flags)!.GetValue(review), suggestion) &&
            ReferenceEquals(reviewType.GetProperty("Target", flags)!.GetValue(review), exe), "review selection");
        suggestion.ApplyTo(exe);

        var file = Path.Combine(work, "probe.iptpkg");
        PackageProjectSerializer.Save(project, file);
        var reopened = PackageProjectSerializer.Load(file);
        var action = (ExeComponent)reopened.Components.Single();
        var factory = app.GetType("IntunePrepTool.App.Views.Editors.ComponentEditorFactory", true)!;
        using var editor = (UserControl)factory.GetMethod("Create")!.Invoke(null, [action, reopened])!;
        editor.Size = new Size(620, 480);
        editor.CreateControl();
        editor.GetType().GetMethod("ShowUninstall", flags)!.Invoke(editor, null);
        var boxes = Descendants(editor).OfType<TextBox>().ToList();
        var path = boxes.Single(b => b.AccessibleName == "Installed EXE path");
        var args = boxes.Single(b => b.AccessibleName == "Uninstall parameters");
        var preview = boxes.Single(b => b.AccessibleName == "Effective uninstall command");
        Check(path.Visible && path.Text == suggestion.Target && args.Visible && args.Text == suggestion.Arguments &&
            preview.Visible && preview.Text == $"\"{path.Text}\" {args.Text}".TrimEnd(), "saved editor fields and command");
        // Only this known NSIS fixture uses /S when no quiet switch was registered.
        if (args.Text.Length == 0)
        {
            Console.WriteLine("Fixture supplied /S in the editor (vendor entry had no switch)");
            args.Text = "/S";
        }
        Check(action.UninstallArguments == "/S" && preview.Text.EndsWith("\" /S") &&
            action.DetectionKey == suggestion.Entry.Key && action.DetectionView == suggestion.Entry.View, "silent arguments and detection");
        var final = generator.Generate(reopened, reopened.GetWin32Apps().Single(), Path.Combine(work, "final"));
        Run(final.DetectionScript, 0, "detection before uninstall");
        Run(final.UninstallScript, 0, "uninstall script");
        Check(!File.Exists(installed) && !File.Exists(remover), "product and uninstaller removed");
        Capture(true);
        var remaining = (IReadOnlyList<UninstallSuggestion>)snapshotType.GetMethod("Compare")!.Invoke(snapshot, null)!;
        Check(remaining.All(c => c.Entry.Location != suggestion.Entry.Location), "vendor uninstall entry removed");
        Run(final.DetectionScript, 1, "detection after uninstall");
    }
}
