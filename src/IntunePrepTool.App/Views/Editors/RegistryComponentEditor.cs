using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.App.Views.Editors;

internal sealed class RegistryComponentEditor : EntryEditor<RegistryEntry>
{
    public RegistryComponentEditor(RegistryComponent component, PackageProject project)
    {
        AddSection(Header(Icons.For(component.Kind), $"Registry · {component.Hive}",
            "Add separate rows for install and uninstall. Key removal requires an empty key.", component, project));
        var import = new ModernButton("Import .reg…", ButtonVariant.Secondary, Icons.FolderOpen);
        var capture = new ModernButton("Capture registry…");
        var tools = Ui.Row();
        tools.Controls.AddRange([import, capture]);
        var append = AddEntries(component, project, component.Entries, "Add registry action", item =>
        {
            var row = Ui.Stack();
            var header = Ui.Row(S(12));
            var phase = new ModernComboBox { AccessibleName = "Run during", Width = S(140) };
            phase.Items.AddRange(["Install", "Uninstall"]);
            phase.SelectedIndex = item.OnUninstall ? 1 : 0;
            var action = new ModernComboBox { AccessibleName = "Registry action", Width = S(220) };
            action.Items.AddRange(["Set value", "Remove value", "Remove empty key"]);
            action.SelectedIndex = Enum.IsDefined(item.Action) ? (int)item.Action : -1;
            header.Controls.AddRange([phase, action]);
            row.Controls.Add(header);
            row.Controls.Add(Field($"Key below {component.Hive}", BoundTextBox(item.KeyPath, v => item.KeyPath = v, project,
                placeholder: @"SOFTWARE\Contoso\Reader")));
            var name = Field("Value name", BoundTextBox(item.ValueName, v => item.ValueName = v, project),
                "Leave blank for the default value.");
            row.Controls.Add(name);
            var kind = new ModernComboBox { AccessibleName = "Value type" };
            foreach (var type in Enum.GetValues<RegistryValueKind>()) kind.Items.Add(type);
            kind.SelectedItem = item.ValueKind;
            var details = Ui.Stack();
            details.Controls.Add(Field("Type", kind));
            details.Controls.Add(Field("Data", BoundTextBox(item.Value, v => item.Value = v, project, multiline: true),
                "DWord and QWord use unsigned decimal. Enter one line per MultiString item or hex bytes for Binary (01 FF 0A)."));
            row.Controls.Add(details);
            void ShowFields()
            {
                name.Visible = item.Action != RegistryAction.RemoveKey;
                details.Visible = item.Action == RegistryAction.SetValue;
            }
            ShowFields();
            phase.SelectedIndexChanged += (_, _) => { item.OnUninstall = phase.SelectedIndex == 1; project.MarkDirty(); };
            kind.SelectedIndexChanged += (_, _) =>
            {
                if (kind.SelectedItem is RegistryValueKind type) { item.ValueKind = type; project.MarkDirty(); }
            };
            action.SelectedIndexChanged += (_, _) =>
            {
                item.Action = (RegistryAction)action.SelectedIndex;
                ShowFields();
                project.MarkDirty();
            };
            return row;
        }, tools, pageSize: 8);
        capture.Click += (_, _) =>
        {
            using var form = new RegistryCaptureForm(project, component.Target);
            if (form.ShowDialog(this) == DialogResult.OK) append(form.Entries);
        };
        import.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "Registry export (*.reg)|*.reg", Title = $"Import {component.Hive} values" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                var entries = RegistryImport.Read(dialog.FileName, component.Context, false);
                var install = new TaskDialogButton("Add to install");
                var uninstall = new TaskDialogButton("Add to uninstall");
                var removals = entries.Count(e => e.Action != RegistryAction.SetValue);
                var choice = TaskDialog.ShowDialog(this, new TaskDialogPage
                {
                    Caption = "Import registry actions", Heading = $"{entries.Count} actions for {component.Hive}",
                    Text = $"{entries.Count - removals} set values and {removals} removals. Review the rows before building. Import only edits this package.",
                    Buttons = { install, uninstall, TaskDialogButton.Cancel }
                });
                if (choice != install && choice != uninstall) return;
                foreach (var entry in entries) entry.OnUninstall = choice == uninstall;
                append(entries);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                MessageBox.Show(this, ex.Message, "Cannot import registry export", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
    }
}
