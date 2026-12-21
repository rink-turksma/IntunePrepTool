using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.App.Views.Editors;

internal sealed class PowerShellComponentEditor : SourceEditorBase
{
    private readonly Font _codeFont = new("Consolas", 10f);


    public PowerShellComponentEditor(PowerShellScriptComponent component, PackageProject project)
    {
        AddSection(Header(Icons.For(component.Kind), "PowerShell script",
            "Import a copy or paste code. Leave either action blank to skip it.",
            component, project));
        AddActionName(component, project);
        AddSection(Ui.Caption("Code is saved in the package. Editing a copy does not change the original file.", S(540)));
        var x64 = new ModernCheckBox("Use 64-bit Windows PowerShell when available")
        {
            Checked = component.Force64BitPowerShell, Margin = new Padding(0, S(10), 0, S(8))
        };
        x64.CheckedChanged += (_, _) => { component.Force64BitPowerShell = x64.Checked; project.MarkDirty(); };
        AddSection(x64);
        AddSourceButtons(component, project);
        AddAction(component, project, false);
        AddAction(component, project, true);
        AddStatusSection(component.Validate);
        LayoutSections();
    }

    private void AddAction(PowerShellScriptComponent component, PackageProject project, bool uninstall)
    {
        var title = uninstall ? "Uninstall" : "Install";
        var row = Ui.Row(S(6));
        row.Margin = new Padding(0, S(14), 0, S(6));
        row.Controls.Add(Ui.Section(title).With(l => l.Margin = new Padding(0, S(5), S(16), 0)));
        var import = new ModernButton("Import .ps1…") { AccessibleName = $"Import {title.ToLowerInvariant()} script" };
        var clear = new ModernButton("Clear") { AccessibleName = $"Clear {title.ToLowerInvariant()} script" };
        row.Controls.AddRange([import, clear]);
        AddSection(row);

        var box = new PowerShellCodeBox
        {
            AccessibleName = title + " code",
            Text = uninstall ? component.UninstallCode : component.InstallCode
        };
        var frame = new InputFrame(box, S(212)) { Width = S(540), BackColor = PowerShellCodeBox.Canvas };
        box.BackColor = PowerShellCodeBox.Canvas;
        box.ForeColor = PowerShellCodeBox.Plain;
        box.Font = _codeFont;
        AddSection(frame);

        // Older projects may have a path without embedded code. Read only on explicit import.
        var linked = uninstall ? component.UninstallScriptPath : component.InstallScriptPath;
        var hint = Ui.Caption("", S(540));
        AddSection(hint);
        void UpdateHint()
        {
            hint.Text = !string.IsNullOrWhiteSpace(linked) ? $"Linked file: {linked}. Import to edit a copy." :
                string.IsNullOrWhiteSpace(box.Text) ? $"No {title.ToLowerInvariant()} action." : "Saved with the package.";
            clear.Enabled = component.HasAction(uninstall);
        }
        void Changed()
        {
            linked = null;
            component.SetCode(uninstall, box.Text);
            UpdateHint();
            project.MarkDirty();
        }
        bool CanReplace() => !component.HasAction(uninstall) || MessageBox.Show(this,
            $"Replace the current {title.ToLowerInvariant()} action?", "PowerShell script",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        box.TextChanged += (_, _) => Changed();
        import.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog
            {
                Title = $"Import {title.ToLowerInvariant()} script", Filter = "PowerShell script (*.ps1)|*.ps1",
                FileName = linked ?? ""
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                var text = PowerShellScriptComponent.ReadScript(dialog.FileName);
                if (!CanReplace()) return;
                if (uninstall) component.UninstallFileName = Path.GetFileName(dialog.FileName);
                else component.InstallFileName = Path.GetFileName(dialog.FileName);
                if (box.Text == text) Changed();
                else box.Text = text;
                box.Select(0, 0);
                box.Focus();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                MessageBox.Show(this, ex.Message, "Import PowerShell script", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        clear.Click += (_, _) =>
        {
            if (!CanReplace()) return;
            if (box.TextLength == 0) Changed();
            else box.Clear();
        };
        UpdateHint();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _codeFont.Dispose();
    }
}
