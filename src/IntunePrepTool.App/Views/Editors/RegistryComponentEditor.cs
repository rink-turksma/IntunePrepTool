using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.App.Views.Editors;

internal sealed class RegistryComponentEditor : EditorBase
{
    public RegistryComponentEditor(RegistryComponent component, PackageProject project)
    {
        AddSection(Header(Icons.For(component.Kind), $"Registry · {component.Hive}",
            "Add separate rows for install and uninstall. Key removal requires an empty key.", component, project));
        var import = new ModernButton("Import .reg…", ButtonVariant.Secondary, Icons.FolderOpen);
        var capture = new ModernButton("Capture registry…");
        AddActionName(component, project);
        var add = new ModernButton("Add registry action", ButtonVariant.Primary, Icons.Add);
        var tools = Ui.Row(S(6));
        tools.Controls.AddRange([add, import, capture]);
        AddSection(tools);
        var table = new ActionTable("Registry actions", ("Phase", 84), ("Action", 110),
            ("Key", 178), ("Name", 104), ("Type", 84), ("Data", 100), ("Detection", 98));
        AddSection(table);
        var up = new ModernButton("", ButtonVariant.Subtle, Icons.Up) { AccessibleName = "Move up" };
        var down = new ModernButton("", ButtonVariant.Subtle, Icons.Down) { AccessibleName = "Move down" };
        var delete = new ModernButton("Delete row", ButtonVariant.Subtle, Icons.Delete);
        var commands = Ui.Row(S(6));
        commands.Controls.AddRange([up, down, delete]);
        AddSection(commands);
        var status = Ui.Caption("", S(530));
        AddSection(status);
        var editor = Ui.Stack();
        AddSection(editor);
        var entries = component.Entries;
        string[] Summary(RegistryEntry e) => [e.OnUninstall ? "Uninstall" : "Install",
            e.Action switch { RegistryAction.SetValue => "Set value", RegistryAction.RemoveValue => "Remove value", _ => "Remove key" },
            string.IsNullOrWhiteSpace(e.KeyPath) ? "Enter key" : e.KeyPath,
            e.Action == RegistryAction.RemoveKey ? "—" : e.ValueName.Length == 0 ? "(Default)" : e.ValueName,
            e.Action == RegistryAction.SetValue ? e.ValueKind.ToString() : "—",
            e.Action == RegistryAction.SetValue ? e.Value.ReplaceLineEndings(" · ") : "—",
            e.OnUninstall || e.Detection == DetectionRule.None ? "—" : e.Action != RegistryAction.SetValue ? "Is removed" : e.Detection == DetectionRule.Exists ? "Exists" : "Equal value"];
        void SelectRow()
        {
            var i = table.Index;
            up.Enabled = i > 0;
            down.Enabled = i >= 0 && i < entries.Count - 1;
            delete.Enabled = i >= 0;
            status.Text = i < 0 ? "Add a row, import a .reg file or capture changes." :
                $"Editing row {i + 1} of {entries.Count}. Select a row to edit it below. Delete row only removes the action.";
            editor.SuspendLayout();
            foreach (var c in editor.Controls.Cast<Control>().ToArray()) c.Dispose();
            if (i >= 0) editor.Controls.Add(Fields(entries[i]));
            editor.ResumeLayout(true);
        }
        void Reload(int i)
        {
            table.Reload(entries.Select(Summary), i);
            SelectRow();
        }
        void append(IEnumerable<RegistryEntry> incoming)
        {
            var first = entries.Count;
            entries.AddRange(incoming);
            Reload(first);
            project.MarkDirty();
        }
        void MoveRow(int step)
        {
            var i = table.Index;
            if (i < 0 || i + step < 0 || i + step >= entries.Count) return;
            (entries[i], entries[i + step]) = (entries[i + step], entries[i]);
            Reload(i + step);
            project.MarkDirty();
        }
        table.RowPicked += SelectRow;
        add.Click += (_, _) => append([new()]);
        up.Click += (_, _) => MoveRow(-1);
        down.Click += (_, _) => MoveRow(1);
        delete.Click += (_, _) =>
        {
            var i = table.Index;
            if (i < 0) return;
            entries.RemoveAt(i);
            Reload(i);
            project.MarkDirty();
        };
        Control Fields(RegistryEntry item)
        {
            void Update() => table.UpdateCurrent(Summary(item));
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
            row.Controls.Add(Field($"Key below {component.Hive}", BoundTextBox(item.KeyPath, v => { item.KeyPath = v; Update(); }, project,
                placeholder: @"SOFTWARE\Contoso\Reader")));
            var name = Field("Value name", BoundTextBox(item.ValueName, v => { item.ValueName = v; Update(); }, project),
                "Leave blank for the default value.");
            row.Controls.Add(name);
            var kind = new ModernComboBox { AccessibleName = "Value type" };
            foreach (var type in Enum.GetValues<RegistryValueKind>()) kind.Items.Add(type);
            kind.SelectedItem = item.ValueKind;
            var details = Ui.Stack();
            details.Controls.Add(Field("Type", kind));
            details.Controls.Add(Field("Data", BoundTextBox(item.Value, v => { item.Value = v; Update(); }, project, multiline: true),
                "DWord and QWord use unsigned decimal. Enter one line per MultiString item or hex bytes for Binary (01 FF 0A)."));
            row.Controls.Add(details);
            var rules = new[] { DetectionRule.Default, DetectionRule.Exists, DetectionRule.None };
            var rule = new ModernComboBox { AccessibleName = "Detection" };
            rule.Items.AddRange(["Must have this result", "Value must exist, data may differ", "Don't check"]);
            rule.SelectedIndex = Math.Max(0, Array.IndexOf(rules, item.Detection));
            rule.SelectedIndexChanged += (_, _) => { item.Detection = rules[rule.SelectedIndex]; Update(); project.MarkDirty(); };
            var detection = Field("Detection", rule, "Choose a looser rule for data that users or the app change. The package version is always checked.");
            row.Controls.Add(detection);
            void ShowFields()
            {
                detection.Visible = !item.OnUninstall;
                name.Visible = item.Action != RegistryAction.RemoveKey;
                details.Visible = item.Action == RegistryAction.SetValue;
            }
            ShowFields();
            phase.SelectedIndexChanged += (_, _) => { item.OnUninstall = phase.SelectedIndex == 1; ShowFields(); Update(); project.MarkDirty(); };
            kind.SelectedIndexChanged += (_, _) =>
            {
                if (kind.SelectedItem is RegistryValueKind type) { item.ValueKind = type; Update(); project.MarkDirty(); }
            };
            action.SelectedIndexChanged += (_, _) =>
            {
                item.Action = (RegistryAction)action.SelectedIndex;
                ShowFields();
                Update();
                project.MarkDirty();
            };
            return row;
        }
        Reload(0);
        AddStatusSection(component.Validate);
        LayoutSections();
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
