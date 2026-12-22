using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.App.Views.Editors;

internal sealed class MsiComponentEditor : EditorBase
{
    internal event Action? SavePackage;

    public MsiComponentEditor(MsiComponent msi, PackageProject project)
    {
        var context = msi.Context.DisplayName();
        AddSection(Header(Icons.For(msi.Kind), "MSI", msi.Context == InstallContext.User
            ? "Per-user installation requires a compatible MSI. The app supplies ALLUSERS=2 and MSIINSTALLPERUSER=1."
            : "One action in the System install and uninstall scripts.",
            msi, project));
        AddActionName(msi, project);
        string? SourceFolder() => project.SourceFolderFor(msi.Target);

        var code = BoundTextBox(msi.ProductCode ?? "", v => msi.ProductCode = v, project);
        var version = BoundTextBox(msi.ProductVersion ?? "", v => msi.ProductVersion = v, project);
        var name = BoundTextBox(project.Name, v => project.Name = v, project);
        var packageVersion = BoundTextBox(project.Version, v => project.Version = v, project);
        var publisher = BoundTextBox(project.Publisher, v => project.Publisher = v, project);
        var details = Ui.Caption("", FieldWidth);
        var useMetadata = new ModernButton("Use MSI details for package") { Enabled = false };
        MsiMetadata? metadata = null;

        void ReadMetadata(string path)
        {
            metadata = null;
            useMetadata.Enabled = false;
            TextOf(code).Clear();
            TextOf(version).Clear();
            try
            {
                metadata = MsiMetadata.Read(path);
                TextOf(code).Text = metadata.Code;
                TextOf(version).Text = metadata.Version;
                details.Text = $"{metadata.Name}   {metadata.Version}   {metadata.Manufacturer}";
                useMetadata.Enabled = true;
            }
            catch (Exception ex)
            {
                details.Text = $"Cannot read MSI details. {ex.Message} Enter the ProductCode manually.";
            }
        }

        useMetadata.Click += (_, _) =>
        {
            if (metadata is null) return;
            if (metadata.Name.Length > 0) TextOf(name).Text = metadata.Name;
            if (metadata.Version.Length > 0) TextOf(packageVersion).Text = metadata.Version;
            if (metadata.Manufacturer.Length > 0) TextOf(publisher).Text = metadata.Manufacturer;
        };

        var prepare = new ModernButton("Create package directory") { Enabled = !string.IsNullOrWhiteSpace(msi.MsiPath) };
        var open = new ModernButton("Open source directory") { Enabled = false };
        PathProbe.Folder(this, SourceFolder(), exists => open.Enabled = exists);
        bool IsSourceCopy() => SourceFolder() is { } source && !string.IsNullOrWhiteSpace(msi.MsiPath) &&
            string.Equals(Path.GetDirectoryName(Path.GetFullPath(msi.MsiPath)), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase) &&
            PathProbe.File(msi.MsiPath) == true;
        var orca = new ModernButton("Open in Orca") { Enabled = IsSourceCopy() };
        orca.Click += (_, _) =>
        {
            if (IsSourceCopy()) OrcaLauncher.Open(this, msi.MsiPath);
            else MessageBox.Show(this, "Create the package directory for this MSI first.", "Open in Orca");
        };
        var sourceInfo = Ui.Caption(SourceFolder() ?? "Save the package and copy its installer files to an editable source folder.", S(500));
        TextBox FileField(string label, string extension, string? value, Action<string> assign, Action<string>? selected = null)
        {
            var row = Ui.Row(S(12));
            var frame = InputFrame.ForText(out var box, value, $"Choose a .{extension} file");
            frame.Width = S(348);
            box.ReadOnly = true;
            box.AccessibleName = label;
            var browse = new ModernButton("Browse…");
            browse.Click += (_, _) =>
            {
                using var dialog = new OpenFileDialog { Filter = $"{extension.ToUpperInvariant()} files|*.{extension}", Title = label };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                box.Text = dialog.FileName;
                assign(box.Text);
                selected?.Invoke(box.Text);
                prepare.Enabled = true;
                orca.Enabled = IsSourceCopy();
                project.MarkDirty();
            };
            row.Controls.AddRange([frame, browse]);
            if (selected is null)
            {
                var clear = new ModernButton("Clear");
                clear.Click += (_, _) => { box.Clear(); assign(""); project.MarkDirty(); };
                row.Controls.Add(clear);
            }
            AddSection(Ui.Text(label, Theme.BodyStrong));
            AddSection(row);
            return box;
        }

        var installer = FileField("MSI installer", "msi", msi.MsiPath, v => msi.MsiPath = v, ReadMetadata);
        AddSection(details);
        AddSection(useMetadata);
        AddSection(Ui.Spacer(S(12)));
        var transform = FileField("MST transform (optional)", "mst", msi.MstPath, v => msi.MstPath = v);
        var patch = FileField("MSP patch (optional)", "msp", msi.MspPath, v => msi.MspPath = v);
        var buttons = Ui.Row(S(6));
        buttons.Controls.AddRange([prepare, open, orca]);
        AddSection(buttons);
        AddSection(sourceInfo);
        AddSection(Ui.Caption($"Add extra files and folders here. Everything in this folder is included in each {context} build.", S(500)));
        AddSection(Ui.Spacer(S(14)));
        prepare.Click += async (_, _) =>
        {
            if (project.FilePath is null) SavePackage?.Invoke();
            if (project.FilePath is null) return;
            try
            {
                if (await PrepareSourcesAsync(project, msi) is not { } prepared) return;
                sourceInfo.Text = prepared;
                installer.Text = msi.MsiPath;
                transform.Text = msi.MstPath;
                patch.Text = msi.MspPath;
                open.Enabled = true;
                orca.Enabled = IsSourceCopy();
                SavePackage?.Invoke();
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Create package directory", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        open.Click += (_, _) =>
        {
            try
            {
                var folder = SourceFolder();
                if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Create the source folder first.");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Open source folder", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        AddSection(Field("ProductCode", code, "Used for /x and detection. Check this value if a transform changes it."));
        AddSection(Field("MSI product version", version));
        var checkVersion = new ModernCheckBox("Require this version or newer for detection") { Checked = msi.DetectProductVersion };
        checkVersion.CheckedChanged += (_, _) => { msi.DetectProductVersion = checkVersion.Checked; project.MarkDirty(); };
        AddSection(checkVersion);
        AddSection(Ui.Caption("Use when upgrades keep the same ProductCode. The installed DisplayVersion must be numeric.", FieldWidth));
        AddStatusSection(msi.Validate);

        AddSection(SubHeading("Windows Installer"));
        var level = new ModernComboBox();
        level.Items.AddRange(["Verbose", "Status messages", "Off"]);
        level.SelectedIndex = (int)msi.LogLevel;
        level.SelectedIndexChanged += (_, _) => { msi.LogLevel = (MsiLogLevel)level.SelectedIndex; project.MarkDirty(); };
        AddSection(Field("Log level", level, $"Uses the customer's {context} log folder or the default {context} log folder."));
        AddSection(Arguments("Install parameters", msi.InstallArguments, v => msi.InstallArguments = v, project,
            "Extra arguments only. The script adds msiexec /i, TRANSFORMS, PATCH and logging."));
        AddSection(Arguments("Uninstall parameters", msi.UninstallArguments, v => msi.UninstallArguments = v, project,
            "The script adds msiexec /x, the ProductCode and logging."));

        AddSection(SubHeading("Shared package details"));
        AddSection(Field("Package name", name));
        AddSection(Field("Package version", packageVersion));
        AddSection(Field("Publisher", publisher));
        LayoutSections();
    }

    private static TextBox TextOf(InputFrame frame) => frame.Controls.OfType<TextBox>().Single();
}
