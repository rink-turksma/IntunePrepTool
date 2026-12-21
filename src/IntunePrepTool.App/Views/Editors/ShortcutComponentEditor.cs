using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.App.Views.Editors;

internal abstract class EntryEditor<T> : EditorBase where T : new()
{
    protected Action<IEnumerable<T>> AddEntries(PackageComponent component, PackageProject project, List<T> entries,
        string addText, Func<T, Control> fields, Control? extra = null, int pageSize = int.MaxValue)
    {
        AddActionName(component, project);
        var add = new ModernButton(addText, ButtonVariant.Secondary, Icons.Add);
        var commands = Ui.Row(S(6));
        commands.Controls.Add(add);
        if (extra != null) commands.Controls.Add(extra);
        AddSection(commands);
        var page = 0;
        var navigation = Ui.Row(S(6));
        var previous = new ModernButton("Previous");
        var next = new ModernButton("Next");
        var position = Ui.Text("", Theme.Body, Theme.Text);
        position.Margin = new Padding(S(12), S(7), S(12), 0);
        navigation.Controls.AddRange([previous, position, next]);
        AddSection(navigation);
        var rows = Ui.Stack();
        AddSection(rows);
        void ShowPage(int index)
        {
            int last = Math.Max(0, entries.Count - 1) / pageSize;
            page = Math.Clamp(index, 0, last);
            navigation.Visible = last > 0;
            previous.Enabled = page > 0;
            next.Enabled = page < last;
            var start = page * pageSize;
            position.Text = $"Rows {start + 1}–{Math.Min(start + pageSize, entries.Count)} of {entries.Count}";
            rows.SuspendLayout();
            try
            {
                foreach (var old in rows.Controls.Cast<Control>().ToArray()) old.Dispose();
                rows.Controls.AddRange(entries.Skip(start).Take(pageSize).Select(Row).ToArray());
            }
            finally { rows.ResumeLayout(true); }
        }
        previous.Click += (_, _) => ShowPage(page - 1);
        next.Click += (_, _) => ShowPage(page + 1);
        Control Row(T entry)
        {
            var row = Ui.Stack();
            row.Margin = new Padding(0, S(18), 0, S(14));
            var remove = new ModernButton("Delete row", ButtonVariant.Subtle, Icons.Delete);
            remove.Click += (_, _) =>
            {
                entries.Remove(entry);
                if (pageSize == int.MaxValue) row.Dispose();
                else ShowPage(page);
                project.MarkDirty();
            };
            row.Controls.Add(fields(entry));
            row.Controls.Add(remove);
            return row;
        }
        ShowPage(0);
        void Append(IEnumerable<T> items)
        {
            var incoming = items.ToArray();
            if (incoming.Length == 0) return;
            var first = entries.Count;
            entries.AddRange(incoming);
            if (pageSize == int.MaxValue) rows.Controls.AddRange(incoming.Select(Row).ToArray());
            else ShowPage(first / pageSize);
            project.MarkDirty();
            ScrollControlIntoView(rows.Controls[first % pageSize]);
        }
        add.Click += (_, _) => Append([new T()]);
        AddStatusSection(component.Validate);
        LayoutSections();
        return Append;
    }
}

internal sealed class ShortcutComponentEditor : EntryEditor<ShortcutEntry>
{
    public ShortcutComponentEditor(ShortcutComponent component, PackageProject project)
    {
        AddSection(Header(Icons.For(component.Kind), "Shortcuts",
            "Link to a local application, file or website. Uninstall removes matching links.", component, project));
        AddEntries(component, project, component.Shortcuts, "Add shortcut", link =>
        {
            var row = Ui.Stack();
            row.Controls.Add(Field("Name", BoundTextBox(link.Name, v => link.Name = v, project), "Omit the .lnk or .url extension."));
            var target = BoundTextBox(link.Target, v => link.Target = v, project, placeholder: @"%ProgramFiles%\Contoso\Reader.exe or https://example.com");
            row.Controls.Add(Field("Target", target));
            var location = new ModernComboBox { AccessibleName = "Shortcut location" };
            location.Items.AddRange(["Desktop", "Start menu", "Startup"]);
            location.SelectedIndex = Enum.IsDefined(link.Location) ? (int)link.Location : -1;
            row.Controls.Add(Field("Location", location, component.Context == InstallContext.User ? "Current user" : "All users"));
            var folder = Field("Start menu folder (optional)", BoundTextBox(link.StartMenuFolder ?? "", v => link.StartMenuFolder = v, project));
            row.Controls.Add(folder);
            var options = Ui.Stack();
            options.Controls.Add(Field("Arguments (optional)", BoundTextBox(link.Arguments ?? "", v => link.Arguments = v, project)));
            options.Controls.Add(Field("Working directory (optional)", BoundTextBox(link.WorkingDirectory ?? "", v => link.WorkingDirectory = v, project)));
            options.Controls.Add(Field("Icon path (optional)", BoundTextBox(link.IconPath ?? "", v => link.IconPath = v, project),
                "Use the path on the device. A File or folder action can deploy a custom icon."));
            row.Controls.Add(options);
            void UpdateFields()
            {
                folder.Visible = link.Location == ShortcutLocation.StartMenu;
                options.Visible = !link.IsWebLink;
            }
            location.SelectedIndexChanged += (_, _) =>
            {
                link.Location = (ShortcutLocation)location.SelectedIndex;
                UpdateFields();
                project.MarkDirty();
            };
            target.Controls.OfType<TextBox>().Single().TextChanged += (_, _) => UpdateFields();
            UpdateFields();
            return row;
        });
    }
}
