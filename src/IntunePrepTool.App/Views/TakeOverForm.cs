using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Library;

namespace IntunePrepTool.App.Views;

/// <summary>Emergency: replace the editing session of someone else. Shows who it is and what can be lost.</summary>
internal sealed class TakeOverForm : DialogForm
{
    internal readonly TextBox Reason;
    internal readonly ModernCheckBox Confirm;
    internal readonly ModernButton Go = new("Take over", ButtonVariant.Danger);

    public static string? Ask(IWin32Window owner, LibraryHolder? holder)
    {
        using var form = new TakeOverForm(holder);
        return form.ShowDialog(owner) == DialogResult.OK ? form.Reason.Text.Trim() : null;
    }

    internal TakeOverForm(LibraryHolder? holder)
    {
        Text = "Take over editing  ·  IntunePrepTool";
        Icon = Theme.AppIcon;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(S(24));
        var width = S(520);
        var stack = Ui.Stack();
        stack.Location = new Point(S(24), S(24));
        Controls.Add(stack);
        stack.Controls.Add(Ui.Text(holder is null ? "Take over editing?" : $"Take over from {holder.User}?", Theme.Title, Theme.Text, width).With(l => l.UseMnemonic = false));
        stack.Controls.Add(Ui.Spacer(S(8)));
        stack.Controls.Add(Ui.Text(holder is null ? "It is not clear who is editing, because writer.json cannot be read." : holder.Describe(), Theme.Body, Theme.Text, width).With(l => l.UseMnemonic = false));
        stack.Controls.Add(Ui.Spacer(S(10)));
        stack.Controls.Add(Ui.Secondary((holder?.Activity is { Length: > 0 }
                ? "That session is busy. What it is adding now will not be saved. "
                : "Whatever that session has not saved yet will not reach the library. ") +
            "Packages that are already in the library stay. The time it was last seen comes from the other PC: it says nothing certain about whether someone is still working. Ask first if you can.", width));
        stack.Controls.Add(Ui.Spacer(S(14)));
        var input = InputFrame.ForText(out Reason, placeholder: "e.g. The PC of a colleague has crashed");
        Reason.MaxLength = 300;
        stack.Controls.Add(Ui.Field("Reason", input, "Saved in the library with your name, this PC and the time.", width));
        Confirm = new ModernCheckBox(holder is null ? "I know that nobody else is editing" : $"End the session of {holder.User} on {holder.Computer}") { UseMnemonic = false };
        stack.Controls.Add(Confirm);
        stack.Controls.Add(Ui.Spacer(S(14)));
        var row = Ui.Row();
        var cancel = new ModernButton("Cancel") { DialogResult = DialogResult.Cancel };
        row.Controls.AddRange([Go, cancel]);
        stack.Controls.Add(row);
        CancelButton = cancel; // no AcceptButton: Enter must not be enough
        void Check() => Go.Enabled = Confirm.Checked && Reason.Text.Trim().Length >= LibraryWriter.MinimumReason;
        Reason.TextChanged += (_, _) => Check();
        Confirm.CheckedChanged += (_, _) => Check();
        Go.Click += (_, _) => DialogResult = DialogResult.OK;
        Check();
        Shown += (_, _) => Reason.Focus();
    }
}
