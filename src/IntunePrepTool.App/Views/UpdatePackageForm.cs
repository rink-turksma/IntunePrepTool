using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.App.Views;

internal sealed class UpdatePackageForm : DialogForm
{
    public PackageProject? Result { get; private set; }

    /// <param name="folder">Parent folder for a package without its own folder, such as one from the library.</param>
    /// <param name="library">Folder of the library: a working copy never goes in there.</param>
    public UpdatePackageForm(PackageProject original, string? folder = null, string? library = null)
    {
        Text = library is null ? "Update existing package" : "New version from the library";
        Icon = Theme.AppIcon;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(S(24));
        var stack = Ui.Stack();
        stack.Location = new Point(S(24), S(24));
        Controls.Add(stack);
        stack.Controls.Add(Ui.Text(original.FullName, Theme.Title, Theme.Text, S(490)));
        stack.Controls.Add(Ui.Secondary("Create a new version with its own source files. Review the copied installers and scripts in the editor before building.", S(490)));
        stack.Controls.Add(Ui.Spacer(S(14)));
        var input = InputFrame.ForText(out var version, "", "New version");
        stack.Controls.Add(Ui.Field("New package version", input, width: S(490)));
        var parent = folder ?? Path.GetDirectoryName(Path.GetFullPath(original.FilePath!))!;
        if (folder is null && Path.GetFileName(parent).Equals(original.FullName, StringComparison.OrdinalIgnoreCase))
            parent = Directory.GetParent(parent)?.FullName ?? parent;
        var browse = new ModernButton("Choose parent folder…", ButtonVariant.Secondary, Icons.Folder);
        var path = Ui.Caption("", S(490));
        stack.Controls.Add(browse);
        stack.Controls.Add(path);
        stack.Controls.Add(Ui.Spacer(S(14)));
        var row = Ui.Row();
        var create = new ModernButton("Create new version", ButtonVariant.Primary);
        var cancel = new ModernButton("Cancel") { DialogResult = DialogResult.Cancel };
        row.Controls.AddRange([create, cancel]);
        stack.Controls.Add(row);
        AcceptButton = create;
        CancelButton = cancel;
        void RefreshDestination()
        {
            var value = version.Text.Trim();
            create.Enabled = value.Length > 0 && !value.Equals(original.Version.Trim(), StringComparison.OrdinalIgnoreCase);
            path.Text = Path.Combine(parent, $"{original.Name} {value}".Trim());
        }
        version.TextChanged += (_, _) => RefreshDestination();
        browse.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog { InitialDirectory = parent, Description = "Parent folder for the new version" };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            if (library != null && (picker.SelectedPath + Path.DirectorySeparatorChar).StartsWith(library + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "Choose a folder outside the library.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            parent = picker.SelectedPath;
            RefreshDestination();
        };
        CancellationTokenSource? active = null;
        void Stop()
        {
            if (active == null) return;
            cancel.Enabled = false;
            path.Text = "Cancelling and removing temporary files…";
            active.Cancel();
        }
        cancel.Click += (_, _) => Stop();
        FormClosing += (_, e) =>
        {
            if (active == null) return;
            e.Cancel = true;
            Stop();
        };
        create.Click += async (_, _) =>
        {
            if (active != null) return;
            var value = version.Text.Trim();
            using var operation = new CancellationTokenSource();
            active = operation;
            cancel.DialogResult = DialogResult.None;
            create.Enabled = browse.Enabled = input.Enabled = false;
            path.Text = "Copying package and source files…";
            var progress = new Progress<string>(text =>
            {
                if (active == operation && !operation.IsCancellationRequested) path.Text = text;
            });
            try { Result = await Task.Run(() => PackageUpdate.Create(original, value, parent, operation.Token, progress)); }
            catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally
            {
                active = null;
                cancel.DialogResult = DialogResult.Cancel;
                cancel.Enabled = browse.Enabled = input.Enabled = true;
                RefreshDestination();
            }
            if (Result != null) DialogResult = DialogResult.OK;
            else if (operation.IsCancellationRequested) path.Text = "Cancelled. No new version created.\r\n" + path.Text;
        };
        RefreshDestination();
        Shown += (_, _) => version.Focus();
    }
}
