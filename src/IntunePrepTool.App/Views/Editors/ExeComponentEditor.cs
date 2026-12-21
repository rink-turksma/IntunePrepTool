using System.Diagnostics;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.App.Views.Editors;

internal sealed class ExeComponentEditor : EditorBase
{
    internal event Action? SavePackage;
    internal event Action<ExeComponent, bool>? TestAction;
    internal event Action<ExeComponent>? FindUninstall;

    public ExeComponentEditor(ExeComponent exe, PackageProject project)
    {
        AddSection(Header(Icons.For(exe.Kind), "EXE", "Configure the installer, run a test and review the uninstall entry.",
            exe, project));
        AddActionName(exe, project);
        AddSection(SubHeading("1   Installer"));
        var installer = InputFrame.ForText(out var file, exe.ExePath, "Select a setup executable");
        installer.Width = S(385);
        file.ReadOnly = true;
        file.AccessibleName = "EXE installer";
        var browse = new ModernButton("Browse…");
        var source = Ui.Row(S(8));
        source.Controls.AddRange([installer, browse]);
        AddSection(source);
        var prepare = new ModernButton("Create package directory");
        var open = new ModernButton("Open source directory");
        var help = new ModernButton("Run /? help");
        var actions = Ui.Row(S(12));
        actions.Controls.AddRange([prepare, open, help]);
        AddSection(actions);
        AddSection(Arguments("Install parameters", exe.InstallArguments, v => exe.InstallArguments = v, project,
            "Enter the vendor's unattended switches. Leave blank if no arguments are needed."));

        AddSection(SubHeading("2   Test & find uninstall command"));
        AddSection(Ui.Secondary("Test just this installer. The helper compares uninstall entries before and after the test. Review the proposed command before applying it.", S(530)));
        var test = new ModernButton("Test this EXE", ButtonVariant.Primary, Icons.Play);
        var find = new ModernButton("Find uninstall strings");
        find.Click += (_, _) => FindUninstall?.Invoke(exe);
        var tests = Ui.Row(S(8));
        tests.Controls.AddRange([test, find]);
        AddSection(tests);

        AddSection(SubHeading("3   Uninstall"));
        var mode = new ModernComboBox();
        mode.Items.AddRange(["Choose after testing", "Same setup EXE", "Installed uninstaller", "Windows Installer (MSI product code)"]);
        var modes = new[] { ExeUninstallMode.Unconfigured, ExeUninstallMode.SameExe, ExeUninstallMode.OtherExe, ExeUninstallMode.MsiExec };
        mode.SelectedIndex = Math.Max(0, Array.IndexOf(modes, exe.UninstallMode));
        AddSection(Field("Uninstall method", mode));
        var pathInput = BoundTextBox(exe.UninstallExePath ?? "", v => exe.UninstallExePath = v, project);
        var codeInput = BoundTextBox(exe.ProductCode ?? "", v => exe.ProductCode = v, project);
        var path = Field("Installed EXE path", pathInput, @"Path on the target device, e.g. %ProgramFiles%\Contoso\uninstall.exe");
        var code = Field("MSI product code", codeInput, "The script adds msiexec /x and the product code.");
        var args = Arguments("Uninstall parameters", exe.UninstallArguments, v => exe.UninstallArguments = v, project,
            "Check silent switches before testing. An uninstall string may show a dialog.");
        AddSection(path);
        AddSection(code);
        AddSection(args);
        var detection = Ui.Caption("", S(520));
        AddSection(detection);
        var remove = new ModernButton("Test uninstall", ButtonVariant.Secondary, Icons.Refresh);
        AddSection(remove);
        AddStatusSection(exe.Validate);

        void RefreshActions()
        {
            prepare.Enabled = help.Enabled = test.Enabled = !string.IsNullOrWhiteSpace(exe.ExePath);
            open.Enabled = Directory.Exists(project.SourceFolderFor(exe.Target));
            path.Visible = exe.UninstallMode == ExeUninstallMode.OtherExe;
            code.Visible = exe.UninstallMode == ExeUninstallMode.MsiExec;
            args.Visible = remove.Visible = exe.UninstallMode != ExeUninstallMode.Unconfigured;
            detection.Text = exe.DetectionKey == null ? "Detection uses a successful installation marker." :
                $"Detection uses {exe.DetectionView} · {exe.DetectionKey}";
        }
        void ResetDetection()
        {
            exe.DetectionKey = exe.DetectionView = null;
            RefreshActions();
        }

        pathInput.Controls.OfType<TextBox>().Single().TextChanged += (_, _) => ResetDetection();
        codeInput.Controls.OfType<TextBox>().Single().TextChanged += (_, _) => ResetDetection();
        mode.SelectedIndexChanged += (_, _) =>
        {
            if (mode.SelectedIndex < 0) return;
            exe.UninstallMode = modes[mode.SelectedIndex];
            ResetDetection();
            project.MarkDirty();
        };
        browse.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "Setup executable (*.exe)|*.exe", Title = "Select EXE installer" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            file.Text = exe.ExePath = dialog.FileName;
            ResetDetection();
            project.MarkDirty();
        };
        prepare.Click += async (_, _) =>
        {
            if (project.FilePath == null) SavePackage?.Invoke();
            if (project.FilePath == null) return;
            try
            {
                if (await PrepareSourcesAsync(project, exe) == null) return;
                file.Text = exe.ExePath;
                RefreshActions();
                SavePackage?.Invoke();
            }
            catch (Exception ex) { Warn(ex); }
        };
        open.Click += (_, _) =>
        {
            try
            {
                var folder = project.SourceFolderFor(exe.Target);
                if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Create the source folder first.");
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception ex) { Warn(ex); }
        };
        help.Click += (_, _) =>
        {
            if (MessageBox.Show(this, $"Run this program with /? on this PC?\n\n{exe.ExePath}\n\nSome installers start installation instead of showing help.",
                "Installer help", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try
            {
                if (!File.Exists(exe.ExePath) || !exe.ExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    throw new FileNotFoundException("Select an existing EXE first.");
                using var process = Process.Start(new ProcessStartInfo(Path.GetFullPath(exe.ExePath), "/?") { UseShellExecute = true });
            }
            catch (Exception ex) { Warn(ex); }
        };
        test.Click += (_, _) => TestAction?.Invoke(exe, false);
        remove.Click += (_, _) => TestAction?.Invoke(exe, true);
        RefreshActions();
        LayoutSections();
    }

    private void Warn(Exception ex) => MessageBox.Show(this, ex.Message, "EXE", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
