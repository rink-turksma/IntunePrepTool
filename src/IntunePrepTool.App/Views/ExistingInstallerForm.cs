using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.App.Views;

internal sealed class ExistingInstallerForm : DialogForm
{
    internal PackageProject Project { get; private set; } = null!;
    internal ExternalInstaller Installer { get; private set; } = null!;

    internal ExistingInstallerForm(IntuneWinFile archive)
    {
        Text = "Existing Win32 app";
        Icon = Theme.AppIcon;
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        ClientSize = new Size(S(700), S(690));
        MinimumSize = new Size(S(680), S(460));
        AutoScroll = true;
        var stack = Ui.Stack();
        stack.Location = new Point(S(20), S(18));
        Controls.Add(stack);
        stack.Controls.Add(Ui.Text("Review existing package", Theme.Title));
        stack.Controls.Add(Ui.Secondary($"Setup file: {archive.SetupFile}. Enter the commands used by this archive. Review the tenant and assignments on the next screen.", S(610)));
        stack.Controls.Add(Ui.Spacer(S(10)));
        TextBox Input(string label, string value = "")
        {
            var frame = InputFrame.ForText(out var box, value);
            box.AccessibleName = label;
            stack.Controls.Add(Ui.Field(label, frame, width: S(610)));
            return box;
        }
        var name = Input("Display name", Path.GetFileNameWithoutExtension(archive.Path));
        var publisher = Input("Publisher");
        var version = Input("Version");
        var target = new ModernComboBox { AccessibleName = "Install context and architecture" };
        var targets = new[] { new AppTarget(InstallContext.System, PackageArchitecture.X64),
            new AppTarget(InstallContext.System, PackageArchitecture.X86), new AppTarget(InstallContext.User, PackageArchitecture.X64),
            new AppTarget(InstallContext.User, PackageArchitecture.X86) };
        foreach (var t in targets) target.Items.Add(t.DisplayName(true));
        stack.Controls.Add(Ui.Field("Install context and architecture", target, width: S(610)));
        var install = Input("Install command");
        var uninstall = Input("Uninstall command");
        if (archive.SetupFile.Equals("install.ps1", StringComparison.OrdinalIgnoreCase))
        {
            var previous = ("", "");
            target.SelectedIndexChanged += (_, _) =>
            {
                if (target.SelectedIndex < 0) return;
                var app = new Win32AppDefinition(targets[target.SelectedIndex], "", "", "", [], []);
                if (install.Text == previous.Item1) install.Text = app.InstallCommand;
                if (uninstall.Text == previous.Item2) uninstall.Text = app.UninstallCommand;
                previous = (app.InstallCommand, app.UninstallCommand);
            };
        }
        var candidate = Directory.GetParent(archive.Path)?.Parent == null ? "" : IntuneUploader.DetectionScriptFor(archive.Path);
        var detection = Input("PowerShell detection script", File.Exists(candidate) ? candidate : "");
        var actions = Ui.Row(S(6));
        var browse = new ModernButton("Browse .ps1…", ButtonVariant.Secondary, Icons.FolderOpen);
        browse.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "Detection script (*.ps1)|*.ps1" };
            if (dialog.ShowDialog(this) == DialogResult.OK) detection.Text = dialog.FileName;
        };
        var next = new ModernButton("Review upload", ButtonVariant.Primary);
        var cancel = new ModernButton("Cancel") { DialogResult = DialogResult.Cancel };
        actions.Controls.AddRange([browse, next, cancel]);
        stack.Controls.Add(actions);
        CancelButton = cancel;
        var status = Ui.Text("", Theme.Body, Theme.Danger, S(610));
        stack.Controls.Add(status);
        next.Click += (_, _) =>
        {
            try
            {
                if (target.SelectedIndex < 0 || new[] { name, publisher, version }.Any(c => string.IsNullOrWhiteSpace(c.Text)))
                    throw new InvalidOperationException("Enter a name, publisher, version and install context.");
                Installer = new(archive.Path, detection.Text.Trim(), install.Text.Trim(), uninstall.Text.Trim());
                Installer.Validate();
                var app = new PackageApp { Key = targets[target.SelectedIndex].Key, LastIntuneWin = archive.Path,
                    LastBuildUtc = File.GetLastWriteTimeUtc(archive.Path) };
                Project = new PackageProject { Name = name.Text.Trim(), Version = version.Text.Trim(),
                    Publisher = publisher.Text.Trim(), Apps = [app] };
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                status.Text = ex.Message;
                ScrollControlIntoView(status);
            }
        };
    }
}
