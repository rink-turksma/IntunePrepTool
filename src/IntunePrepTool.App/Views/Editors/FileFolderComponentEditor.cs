using IntunePrepTool.App.UI;
using IntunePrepTool.App.Shell;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.App.Views.Editors;

internal sealed class FileFolderComponentEditor : SourceEditorBase
{
    private readonly FileFolderComponent _component;
    private readonly PackageProject _project;
    private readonly ActionTable _list = new("File actions", ("Phase", 82), ("Action", 108),
        ("Source", 125), ("Destination", 190), ("Existing", 80), ("Cleanup", 72), ("Detection", 104));
    private readonly FlowLayoutPanel _details = Ui.Stack();
    private readonly ModernButton _up = new("", ButtonVariant.Subtle, Icons.Up) { AccessibleName = "Move up" };
    private readonly ModernButton _down = new("", ButtonVariant.Subtle, Icons.Down) { AccessibleName = "Move down" };
    private readonly ModernButton _delete = new("Delete row", ButtonVariant.Subtle, Icons.Delete);
    private readonly ModernButton _change = new("Change source…", ButtonVariant.Subtle, Icons.FolderOpen);
    private readonly Label _message = Ui.Caption("", S(536));

    public FileFolderComponentEditor(FileFolderComponent component, PackageProject project)
    {
        _component = component;
        _project = project;
        AddSection(Header(Icons.FolderOpen, "File or folder",
            "Choose a file or folder to copy. The package keeps its own copy. Review the destination before testing.", component, project));
        AddActionName(component, project);
        var buttons = Ui.Row(S(6));
        var file = new ModernButton("Copy files…", ButtonVariant.Primary, Icons.Document);
        var folder = new ModernButton("Copy folder…", ButtonVariant.Primary, Icons.FolderOpen);
        var create = new ModernButton("Create empty folder");
        var remove = new ModernButton("Add removal");
        var capture = new ModernButton("Capture files…");
        buttons.Controls.AddRange([file, folder, capture]);
        capture.Click += (_, _) =>
        {
            using var form = new RegistryCaptureForm(project, component.Target, true)
            {
                RequestSave = () => { SaveSource(); return project.FilePath != null; }
            };
            if (form.ShowDialog(this) != DialogResult.OK || form.FileEntries.Count == 0) return;
            var first = component.Items.Count;
            component.Items.AddRange(form.FileEntries);
            RefreshRows(first);
            RefreshSourceButtons(project, component);
            project.MarkDirty();
        };
        AddSection(buttons);
        var other = Ui.Row(S(6));
        other.Controls.AddRange([create, remove]);
        AddSection(other);
        file.Click += (_, _) => Browse(false);
        folder.Click += (_, _) => Browse(true);
        create.Click += (_, _) => Add(new() { Action = FileFolderAction.CreateFolder });
        remove.Click += (_, _) => Add(new() { Action = FileFolderAction.Remove, OnUninstall = true });
        AddSection(_message);
        AddSection(_list);
        var commands = Ui.Row(S(6));
        commands.Controls.AddRange([_up, _down, _change, _delete]);
        AddSection(commands);
        AddSection(_details);
        AddSection(SubHeading("Package files"));
        AddSourceButtons(component, project);
        AddStatusSection(component.Validate);
        _list.RowPicked += ShowSelected;
        _up.Click += (_, _) => MoveRow(-1);
        _down.Click += (_, _) => MoveRow(1);
        _change.Click += (_, _) =>
        {
            var entry = component.Items[_list.Index];
            Browse(IsFolder(entry) ?? !Path.HasExtension(entry.SourcePath), entry);
        };
        _delete.Click += (_, _) =>
        {
            var index = _list.Index;
            if (index < 0) return;
            component.Items.RemoveAt(index);
            RefreshRows(index);
            _message.Text = "Action removed. Its source files remain in the package directory.";
            project.MarkDirty();
        };
        RefreshRows(0);
        LayoutSections();
    }

    // Null: the location of the package doesn't answer yet.
    private bool? IsFolder(FileFolderEntry entry) => !string.IsNullOrWhiteSpace(entry.SourcePath)
        && _project.SourceFolderFor(_component.Target) is { } source ? PathProbe.Folder(Path.Combine(source, entry.SourcePath)) : false;

    private async void Browse(bool folder, FileFolderEntry? replace = null)
    {
        if (folder)
        {
            using var dialog = new FolderBrowserDialog { Description = "Select a folder to copy into the package" };
            if (dialog.ShowDialog(this) == DialogResult.OK) await ImportAsync([dialog.SelectedPath], replace);
        }
        else
        {
            using var dialog = new OpenFileDialog { Title = "Select files to copy into the package", Multiselect = replace == null };
            if (dialog.ShowDialog(this) == DialogResult.OK) await ImportAsync(dialog.FileNames, replace);
        }
    }

    internal async Task<bool> ImportAsync(string[] selected, FileFolderEntry? replace)
    {
        if (_project.FilePath == null) SaveSource();
        if (_project.FilePath == null || selected.Length == 0) return false;
        try
        {
            var target = _component.Target;
            var root = _project.SourceFolderFor(target) ?? PackageSources.DefaultFolder(_project, target);
            var heading = selected.Length == 1 ? $"Importing {Path.GetFileName(selected[0])}" : $"Importing {selected.Length} files";
            string[] sources = [];
            if (FindForm() is IShell shell)
            {
                using var form = new ProgressForm("Import", heading, async (progress, token) =>
                {
                    progress.Report("Copying to the package source…");
                    sources = await Task.Run(() => PackageSources.ImportFiles(root, selected, token, progress), token);
                    return "Import complete.";
                });
                await shell.RunBuildAsync(form);
                if (!form.Succeeded)
                {
                    shell.SetStatus(form.ResultText ?? "Import stopped.");
                    return false;
                }
            }
            else sources = await Task.Run(() => PackageSources.ImportFiles(root, selected, default, null));
            if (IsDisposed) return false;

            _project.SetSourceFolder(target, root);
            for (int i = 0; i < sources.Length; i++)
            {
                var source = sources[i];
                var dest = FileFolderEntry.SuggestedDestination(selected[i], _component.Context);
                if (Path.GetFullPath(selected[i]).StartsWith(Path.TrimEndingDirectorySeparator(root) + "\\", StringComparison.OrdinalIgnoreCase))
                    dest = (_component.Context == InstallContext.User ? @"%LOCALAPPDATA%\" : @"%ProgramData%\") + source;
                if (replace == null) _component.Items.Add(new() { SourcePath = source, DestinationPath = dest });
                else
                {
                    replace.SourcePath = source;
                    if (string.IsNullOrWhiteSpace(replace.DestinationPath)) replace.DestinationPath = dest;
                }
            }
            RefreshRows(replace == null ? _component.Items.Count - 1 : _component.Items.IndexOf(replace));
            if (replace != null) _message.Text = "Source updated. Check the destination. Previous files remain in the package directory.";
            _project.MarkDirty();
            RefreshSourceButtons(_project, _component);
            SaveSource();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _message.Text = ex.Message;
            return false;
        }
    }

    private void Add(FileFolderEntry entry)
    {
        _component.Items.Add(entry);
        RefreshRows(_component.Items.Count - 1);
        _project.MarkDirty();
    }

    private void MoveRow(int delta)
    {
        int i = _list.Index, next = i + delta;
        var items = _component.Items;
        if (i < 0 || next < 0 || next >= items.Count) return;
        (items[i], items[next]) = (items[next], items[i]);
        RefreshRows(next);
        _project.MarkDirty();
    }

    private string[] Summary(FileFolderEntry entry)
    {
        var phase = entry.OnUninstall ? "Uninstall" : "Install";
        var action = entry.Action switch
        {
            FileFolderAction.Copy => IsFolder(entry) switch { true => "Copy folder", false => "Copy file", null => "Copy" },
            FileFolderAction.CreateFolder => "Create folder",
            _ => "Remove"
        };
        return [phase, action, Path.GetFileName(entry.SourcePath) ?? "—",
            string.IsNullOrEmpty(entry.DestinationPath) ? "Choose a path" : entry.DestinationPath,
            entry.Action == FileFolderAction.Copy ? entry.Overwrite ? "Replace" : "Skip" : "—",
            entry.RemoveOnUninstall ? "Yes" : "—",
            entry.OnUninstall ? "—" : entry.EffectiveDetection switch
            {
                DetectionRule.None => "—",
                DetectionRule.Content => "Content",
                _ => entry.Action == FileFolderAction.Remove ? "Is removed" : "Exists"
            }];
    }

    private void RefreshRows(int selected)
    {
        _list.Reload(_component.Items.Select(Summary), selected);
        ShowSelected();
        RefreshStatus();
    }

    private void ShowSelected()
    {
        var index = _list.Index;
        _up.Enabled = index > 0;
        _down.Enabled = index >= 0 && index < _component.Items.Count - 1;
        _delete.Enabled = index >= 0;
        _change.Enabled = index >= 0 && _component.Items[index].Action == FileFolderAction.Copy;
        _message.Text = index < 0 ? "Copy an item, create an empty folder or schedule a removal." :
            $"Editing row {index + 1} of {_component.Items.Count}. Select a row to edit it below. Delete row only removes the action.";
        _details.SuspendLayout();
        foreach (var control in _details.Controls.Cast<Control>().ToArray()) control.Dispose();
        if (index >= 0) Edit(_component.Items[index]);
        _details.ResumeLayout(true);
    }

    private void Edit(FileFolderEntry entry)
    {
        var copying = entry.Action == FileFolderAction.Copy;
        var folder = copying ? IsFolder(entry) : false;
        var install = new ModernRadioButton("Install") { Checked = !entry.OnUninstall };
        var uninstall = new ModernRadioButton("Uninstall") { Checked = entry.OnUninstall };
        var line = Ui.Row(S(8));
        line.Controls.AddRange([install, uninstall]);
        var title = copying ? (folder switch { true => "Folder", false => "File", null => "Source" }) + " · " + entry.SourcePath :
            entry.Action == FileFolderAction.Remove ? "Remove file or empty folder" : "Create empty folder";
        line.Controls.Add(Ui.Text(title, Theme.BodyStrong, Theme.Text, S(290)).With(l => l.Margin = new Padding(0, S(6), 0, 0)));
        _details.Controls.Add(line);
        var frame = InputFrame.ForText(out var destination, entry.DestinationPath);
        destination.AccessibleName = "Destination path";
        _details.Controls.Add(Ui.Field(copying && folder != true ? "Destination including filename" : "Destination path", frame, width: S(530)));
        var cleanup = new ModernCheckBox("Remove on uninstall") { Checked = entry.RemoveOnUninstall };
        var note = Ui.Caption("", S(530));
        string[] locations = _component.Context == InstallContext.User
            ? ["%LOCALAPPDATA%", "%APPDATA%", "%USERPROFILE%", @"%USERPROFILE%\Desktop", @"%USERPROFILE%\Documents"]
            : ["%ProgramData%", "%ProgramFiles%", "%ProgramFiles(x86)%", @"%PUBLIC%\Desktop", "%SystemRoot%"];
        var browse = new ModernButton("Browse…", ButtonVariant.Secondary, Icons.FolderOpen);
        var paths = Ui.Row(S(8));
        void SetLocation(string path)
        {
            destination.Text = entry.InFolder(path);
            destination.Focus();
            destination.SelectionStart = destination.TextLength;
        }
        foreach (var location in locations.Take(2))
        {
            var quick = new ModernButton(location);
            quick.Click += (_, _) => SetLocation(location);
            paths.Controls.Add(quick);
        }
        var more = new ModernButton("More…");
        more.Click += (_, _) =>
        {
            var menu = new ContextMenuStrip { Renderer = Theme.CreateMenuRenderer(), Font = Theme.Body };
            foreach (var location in locations.Skip(2))
                menu.Items.Add(location, null, (_, _) => SetLocation(location));
            menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
            menu.Show(more, new Point(0, more.Height));
        };
        paths.Controls.AddRange([more, browse]);
        _details.Controls.Add(paths);
        browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = copying && folder != true ? "Select the folder for this file" : "Select the exact destination directory" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            destination.Text = copying && folder != true ? entry.InFolder(dialog.SelectedPath) : dialog.SelectedPath;
        };
        var rules = copying ? new[] { DetectionRule.Default, DetectionRule.Content, DetectionRule.None } : [DetectionRule.Default, DetectionRule.None];
        var rule = new ModernComboBox { AccessibleName = "Detection", Width = S(300) };
        rule.Items.AddRange(copying ? ["Must exist", "Same content as in the package", "Don't check"]
            : [entry.Action == FileFolderAction.Remove ? "Must be removed" : "Must exist", "Don't check"]);
        rule.SelectedIndex = Math.Max(0, Array.IndexOf(rules, entry.Detection));
        var ruleHint = Ui.Caption("", S(530));
        var detection = Ui.Field("Detection", rule);
        if (copying)
        {
            var policy = Ui.Row(S(4));
            var skip = new ModernRadioButton("Skip existing files") { Checked = !entry.Overwrite };
            var replace = new ModernRadioButton("Overwrite existing files") { Checked = entry.Overwrite };
            policy.Controls.AddRange([skip, replace]);
            _details.Controls.Add(policy);
            replace.CheckedChanged += (_, _) => { entry.Overwrite = replace.Checked; Changed(); };
        }
        _details.Controls.Add(cleanup);
        _details.Controls.Add(detection);
        _details.Controls.Add(ruleHint);
        _details.Controls.Add(note);
        void Explain()
        {
            cleanup.Visible = !entry.OnUninstall && entry.Action != FileFolderAction.Remove;
            detection.Visible = ruleHint.Visible = !entry.OnUninstall;
            ruleHint.Text = entry.Detection == DetectionRule.Content
                ? entry.Overwrite ? "If someone changes the file, Intune installs the app again. Of files above 20 MB only the size is compared."
                    : "Works only with Overwrite existing files. Until then detection checks that the file exists."
                : "The package version is always checked as well.";
            note.Text = entry.RemoveOnUninstall ? "Only new, unchanged copies and empty folders are removed. Overwritten files stay in place and are not restored." :
                entry.Action == FileFolderAction.Remove ? "Only a single file or an empty directory will be removed." :
                folder == true ? "The contents of the source folder go directly into this destination." :
                copying ? "Check the proposed path. You can rename the file in the destination field." : "Missing parent directories will be created.";
        }
        void Changed()
        {
            _list.UpdateCurrent(Summary(entry));
            Explain();
            RefreshStatus();
            _project.MarkDirty();
        }
        rule.SelectedIndexChanged += (_, _) => { entry.Detection = rules[rule.SelectedIndex]; Changed(); };
        uninstall.CheckedChanged += (_, _) =>
        {
            entry.OnUninstall = uninstall.Checked;
            if (entry.OnUninstall) cleanup.Checked = false;
            Changed();
        };
        destination.TextChanged += (_, _) => { entry.DestinationPath = destination.Text; Changed(); };
        cleanup.CheckedChanged += (_, _) => { entry.RemoveOnUninstall = cleanup.Checked; Changed(); };
        Explain();
    }
}
