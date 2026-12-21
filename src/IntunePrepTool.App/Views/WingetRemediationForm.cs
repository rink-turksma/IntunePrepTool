using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views;

internal sealed class WingetRemediationForm : DialogForm
{
    public WingetRemediationForm()
    {
        Text = "WinGet remediation";
        Font = Theme.Body;
        Icon = Theme.AppIcon;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(S(622), S(410));
        AutoScroll = true;
        var stack = Ui.Stack();
        stack.Location = new Point(S(24), S(20));
        Controls.Add(stack);
        stack.Controls.Add(Ui.Text(Text, Theme.Title));
        stack.Controls.Add(Ui.Secondary("Generate detection.ps1 and remediate.ps1 for one installed application. The scripts use the selected scope and require WinGet to work without prompts.", S(550)));
        stack.Controls.Add(Ui.Spacer(S(10)));
        var input = InputFrame.ForText(out var id, placeholder: "Vendor.Application");
        var search = new ModernButton("Search catalog…", ButtonVariant.Secondary, Icons.Search);
        var row = Ui.Row(S(12));
        input.Width = S(355);
        row.Controls.AddRange([input, search]);
        stack.Controls.Add(row);
        search.Click += (_, _) =>
        {
            using var dialog = new PackageSearchForm(CatalogSource.Winget, true, id.Text);
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Selected != null) id.Text = dialog.Selected.Id;
        };
        var scope = new ModernComboBox { AccessibleName = "Remediation context" };
        scope.Items.AddRange(["System · machine", "User · signed-in user"]);
        scope.SelectedIndex = 0;
        stack.Controls.Add(Ui.Field("Run context", scope, width: S(520)));
        var generate = new ModernButton("Generate scripts", ButtonVariant.Primary, Icons.Code);
        var open = new ModernButton("Output", ButtonVariant.Secondary, Icons.FolderOpen) { Enabled = false };
        var close = new ModernButton("Close") { DialogResult = DialogResult.Cancel };
        var controls = Ui.Row(S(12));
        controls.Controls.AddRange([generate, open, close]);
        stack.Controls.Add(controls);
        var status = Ui.Caption("Choose a parent directory when generating. No scripts will be run or uploaded.", S(550));
        stack.Controls.Add(status);
        string? folder = null;
        generate.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(id.Text)) { status.Text = "Choose a WinGet ID."; return; }
            using var picker = new FolderBrowserDialog { Description = "Select the output parent folder" };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                folder = WingetRemediation.Save(picker.SelectedPath, id.Text.Trim(), scope.SelectedIndex == 0 ? InstallContext.System : InstallContext.User);
                status.Text = $"Scripts saved in {folder}";
                open.Enabled = true;
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        open.Click += (_, _) =>
        {
            if (!Directory.Exists(folder)) { status.Text = "Folder no longer available."; return; }
            try { using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true }); }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        CancelButton = close;
    }
}
