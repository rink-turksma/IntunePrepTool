using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.App.Views;

internal sealed class UninstallReviewForm : DialogForm
{
    internal ExeComponent? Target { get; private set; }
    internal UninstallSuggestion? Suggestion { get; private set; }

    internal UninstallReviewForm(ExeComponent[] actions, IReadOnlyList<UninstallSuggestion> matches, bool complete)
        : this(actions, matches, complete, false) { }

    internal UninstallReviewForm(ExeComponent[] actions, IReadOnlyList<UninstallSuggestion> matches, bool complete, bool search)
    {
        Text = search ? "Find uninstall strings" : "Review uninstall command";
        Icon = Theme.AppIcon;
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(S(22));
        var stack = Ui.Stack();
        stack.Location = new Point(S(22), S(22));
        Controls.Add(stack);
        stack.Controls.Add(Ui.Text(search ? Text : "Uninstall helper", Theme.Title));
        stack.Controls.Add(Ui.Secondary(search
            ? (complete ? "Local uninstall entries. " : "Some registry entries could not be read. ") +
                (actions.Length == 0 ? "Open a package with an EXE action to apply a suggestion." : "Check the publisher and command before updating the selected action.")
            : "Check the publisher and command. Other programs may also have changed during the test. Applying a suggestion only updates the package.", S(580)));
        stack.Controls.Add(Ui.Spacer(S(10)));
        var target = new ModernComboBox { AccessibleName = "EXE action" };
        foreach (var exe in actions) target.Items.Add($"{target.Items.Count + 1}   {exe.Title}   ·   {exe.Target.DisplayName(true)}");
        if (actions.Length == 1) target.SelectedIndex = 0;
        var list = new ModernComboBox { AccessibleName = "Uninstall changes", DropDownWidth = S(680) };
        if (actions.Length > 0) stack.Controls.Add(Ui.Field("EXE action", target, width: S(580)));
        else target.Dispose();
        var filtered = matches.ToList();
        TextBox? query = null;
        if (search)
        {
            var input = InputFrame.ForText(out query, placeholder: "Name, publisher, product code or command");
            query.AccessibleName = "Search installed apps";
            stack.Controls.Add(input);
            input.Width = S(580);
        }
        stack.Controls.Add(Ui.Field(search ? "Installed apps" : $"New or changed entries ({matches.Count})", list, width: S(580)));
        var details = InputFrame.ForText(out var data, multiline: true);
        data.ReadOnly = true;
        data.ScrollBars = ScrollBars.Vertical;
        details.Height = S(115);
        stack.Controls.Add(Ui.Field("Registry entry", details, width: S(580)));
        var preview = InputFrame.ForText(out var command, multiline: true);
        command.ReadOnly = true;
        command.ScrollBars = ScrollBars.Vertical;
        stack.Controls.Add(Ui.Field("Proposed uninstall command", preview, width: S(580)));
        var note = Ui.Caption("", S(580));
        stack.Controls.Add(note);
        stack.Controls.Add(Ui.Spacer(S(12)));
        var buttons = Ui.Row();
        var apply = new ModernButton("Use suggestion", ButtonVariant.Primary);
        apply.Visible = actions.Length > 0;
        var cancel = new ModernButton(search ? "Close" : "Keep current settings") { DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([apply, cancel]);
        stack.Controls.Add(buttons);
        CancelButton = cancel;

        void UpdateSelection()
        {
            Target = actions.Length == 0 || target.SelectedIndex < 0 ? null : actions[target.SelectedIndex];
            Suggestion = list.SelectedIndex < 0 ? null : filtered[list.SelectedIndex];
            apply.Enabled = false;
            command.Clear();
            data.Clear();
            if (Suggestion is not { } s)
            {
                note.Text = search ? $"{filtered.Count} entries found. Select an entry to review." :
                    matches.Count == 0 ? "No uninstall changes for this context. Configure manually or rescan after setup finishes." :
                    "Select an entry to review.";
                return;
            }
            var e = s.Entry;
            data.Text = $"{e.Name}  {e.Version}   ·   {e.Publisher}\r\n{e.Location}\r\nUninstallString: {e.Command}\r\nQuietUninstallString: {e.QuietCommand}";
            if (s.Mode == ExeUninstallMode.Unconfigured)
            {
                note.Text = "This command needs manual review. Configure it in the EXE editor.";
                return;
            }
            command.Text = s.Mode == ExeUninstallMode.MsiExec
                ? $"msiexec.exe /x {s.Target} {s.Arguments}" : $"\"{s.Target}\" {s.Arguments}";
            note.Text = actions.Length == 0 ? "Select text and press Ctrl+C to copy." :
                Target == null ? "Choose the matching EXE action first." :
                Target.Context != e.Context ? $"Choose an EXE action in the {e.Context} context." :
                !s.Quiet ? "The vendor supplied no quiet command. Check the unattended parameters in the editor." :
                "You can adjust the parameters in the EXE editor before testing removal.";
            apply.Enabled = Target != null && Target.Context == e.Context;
        }

        void Populate()
        {
            var term = query?.Text.Trim() ?? "";
            list.BeginUpdate();
            list.Items.Clear();
            filtered.Clear();
            foreach (var match in matches)
            {
                var e = match.Entry;
                if (term.Length > 0 && !$"{e.Name} {e.Version} {e.Publisher} {e.Location} {e.Command} {e.QuietCommand}"
                    .Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                filtered.Add(match);
                list.Items.Add(search ? $"{e.Name} {e.Version}   ·   {e.Context}   ·   {e.View}   ·   {e.Publisher}" : match.ToString());
            }
            list.EndUpdate();
            if (filtered.Count == 1 && (search || complete && actions.Length == 1)) list.SelectedIndex = 0;
            UpdateSelection();
        }
        list.SelectedIndexChanged += (_, _) => UpdateSelection();
        if (actions.Length > 0) target.SelectedIndexChanged += (_, _) => UpdateSelection();
        if (query != null) query.TextChanged += (_, _) => Populate();
        Populate();
        apply.Click += (_, _) =>
        {
            if (Target == null || Suggestion == null) return;
            if ((Target.UninstallMode != ExeUninstallMode.Unconfigured || !string.IsNullOrWhiteSpace(Target.UninstallArguments))
                && MessageBox.Show(this, $"Replace the uninstall settings for {Target.Title}?", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            DialogResult = DialogResult.OK;
        };
    }
}
