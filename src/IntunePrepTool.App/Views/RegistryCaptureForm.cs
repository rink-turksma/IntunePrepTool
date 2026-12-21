using System.Text;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using Microsoft.Win32;

namespace IntunePrepTool.App.Views;

internal sealed class RegistryCaptureForm : DialogForm
{
    private readonly ModernComboBox _hive = new() { Width = S(210), AccessibleName = "Registry hive" };
    private readonly ModernComboBox _view = new() { Width = S(130), AccessibleName = "Registry view" };
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, HideSelection = false };
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true,
        HideSelection = false, BorderStyle = BorderStyle.None, ShowItemToolTips = true
    };
    private readonly TextBox _path;
    private readonly ModernButton _before = new("1   Capture before", ButtonVariant.Primary);
    private readonly ModernButton _compare = new("2   Compare", ButtonVariant.Primary);
    private readonly ModernButton _reset = new("Reset");
    private readonly ModernButton _export = new("Export changes…");
    private readonly ModernButton _saveBefore = new("Save before…");
    private readonly ModernButton _saveAfter = new("Save after…");
    private readonly ModernButton _clear = new("Clear selection");
    private readonly ModernButton _select = new("Select added / changed");
    private readonly Label _status = Ui.Caption(@"Choose a key below Software or paste its path. Only the selected branch is read.", S(900));
    private readonly CancellationTokenSource _stop = new();
    private List<CapturedValue>? _first, _last;
    private bool _busy;

    private RegistryHive Hive => _hive.SelectedIndex == 0 ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
    private RegistryView Bitness => _view.Text == "64-bit" ? RegistryView.Registry64 : RegistryView.Registry32;

    private readonly PackageProject? _project;
    private readonly AppTarget? _fixedTarget;
    private readonly Label _destination = Ui.Caption("", S(840));
    private readonly ModernButton _install = new("Add to install", ButtonVariant.Primary);
    private readonly ModernButton _uninstall = new("Add to uninstall");
    private AppTarget Target => new(Hive == RegistryHive.CurrentUser ? InstallContext.User : InstallContext.System,
        Bitness == RegistryView.Registry64 ? PackageArchitecture.X64 : PackageArchitecture.X86);
    public List<RegistryEntry> Entries { get; private set; } = [];
    public AppTarget ResultTarget { get; private set; }

    public RegistryCaptureForm() : this(null) { }

    public RegistryCaptureForm(PackageProject? project, AppTarget? fixedTarget = null)
    {
        _project = project;
        _fixedTarget = fixedTarget;
        Text = "Capture registry  ·  IntunePrepTool";
        Font = Theme.Body;
        Icon = Theme.AppIcon;
        BackColor = Theme.Canvas;
        ForeColor = Theme.Text;
        ClientSize = new(S(1040), S(660));
        MinimumSize = new(S(930), S(520));
        StartPosition = FormStartPosition.CenterParent;
        Padding = new(S(22));
        _hive.Items.AddRange(["HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE"]);
        if (Environment.Is64BitOperatingSystem) _view.Items.Add("64-bit");
        _view.Items.Add("32-bit");
        var initial = fixedTarget ?? project?.Targets.FirstOrDefault();
        _hive.SelectedIndex = initial?.Context == InstallContext.System ? 1 : 0;
        _view.SelectedIndex = initial?.Architecture == PackageArchitecture.X86 ? _view.Items.Count - 1 : 0;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int i = 0; i < 7; i++) layout.RowStyles.Add(new(i == 4 ? SizeType.Percent : SizeType.AutoSize, 100));
        Controls.Add(layout);
        layout.Controls.Add(Ui.Section("Capture registry"), 0, 0);
        layout.Controls.Add(Ui.Caption("Capture an application key, change its settings, then compare. This tool never writes to the registry.", S(880)), 0, 1);
        var bar = Ui.Row(S(10));
        bar.Margin = new Padding(0, S(12), 0, S(10));
        foreach (var control in new Control[] { _hive, _view, _before, _compare, _reset })
        {
            control.Margin = new Padding(0, 0, S(10), 0);
            bar.Controls.Add(control);
        }
        layout.Controls.Add(bar, 0, 2);
        var input = InputFrame.ForText(out _path, placeholder: @"Software\Contoso\Reader");
        input.Dock = DockStyle.Top;
        _path.AccessibleName = "Application key";
        layout.Controls.Add(input, 0, 3);
        var split = new SplitContainer { Dock = DockStyle.Fill, Width = S(960), SplitterDistance = S(250), SplitterWidth = S(10) };
        split.Panel1.Controls.Add(_tree);
        split.Panel2.Controls.Add(_list);
        foreach (var c in new Control[] { _list, _tree }) { c.BackColor = Theme.Surface; c.ForeColor = Theme.Text; }
        _list.Columns.Add("Change", S(108));
        _list.Columns.Add("Key", S(180));
        _list.Columns.Add("Name", S(120));
        _list.Columns.Add("Before", S(132));
        _list.Columns.Add("After", S(132));
        _list.Resize += (_, _) => _list.Columns[1].Width = Math.Max(S(110), _list.ClientSize.Width - S(520));
        layout.Controls.Add(split, 0, 4);
        _status.Margin = new Padding(0, S(10), 0, S(10));
        layout.Controls.Add(_status, 0, 5);
        var actions = Ui.Row();
        var close = new ModernButton("Close");
        foreach (var button in new[] { _export, _saveBefore, _saveAfter, _select, _clear, close })
        {
            button.Margin = new Padding(0, 0, S(10), 0);
            actions.Controls.Add(button);
        }
        var footer = Ui.Stack();
        if (project != null)
        {
            var packageActions = Ui.Row(S(8));
            packageActions.Controls.AddRange([_install, _uninstall]);
            footer.Controls.Add(_destination);
            footer.Controls.Add(packageActions);
            _install.Click += (_, _) => AddToPackage(false);
            _uninstall.Click += (_, _) => AddToPackage(true);
        }
        footer.Controls.Add(actions);
        layout.Controls.Add(footer, 0, 6);
        close.Click += (_, _) => Close();
        _before.Click += async (_, _) => await CaptureAsync(true);
        _compare.Click += async (_, _) => await CaptureAsync(false);
        _export.Click += (_, _) => Save("Changes", _list.CheckedItems.Cast<ListViewItem>().Select(i => ((RegistryChange)i.Tag!).ExportValue));
        _saveBefore.Click += (_, _) => Save("PreChanges", _first!);
        _saveAfter.Click += (_, _) => Save("PostChanges", _last!);
        _select.Click += (_, _) => SelectChanges(true);
        _clear.Click += (_, _) => SelectChanges(false);
        _list.ItemChecked += (_, _) => { if (!_busy) RefreshSelection(); };
        _reset.Click += (_, _) =>
        {
            _first = _last = null;
            _list.Items.Clear();
            _status.Text = "Choose a branch and capture a new baseline.";
            RefreshButtons();
        };
        _hive.SelectedIndexChanged += (_, _) => LoadTree();
        _view.SelectedIndexChanged += (_, _) => LoadTree();
        _tree.BeforeExpand += (_, e) =>
        {
            if (e.Node is not { } node || node.Nodes.Count != 1 || node.Nodes[0].Text != "…") return;
            try
            {
                using var root = RegistryKey.OpenBaseKey(Hive, Bitness);
                using var key = root.OpenSubKey(node.FullPath, false);
                var children = key?.GetSubKeyNames() ?? [];
                node.Nodes.Clear();
                foreach (var child in children.Order(StringComparer.OrdinalIgnoreCase)) node.Nodes.Add(child).Nodes.Add("…");
            }
            catch (Exception ex) when (IsReadError(ex)) { e.Cancel = true; _status.Text = ex.Message; }
        };
        _tree.AfterSelect += (_, e) => { if (e.Node != null && _first == null && !_busy) _path.Text = e.Node.FullPath; };
        LoadTree();
        RefreshButtons();
    }

    private void LoadTree()
    {
        _path.Clear();
        _tree.Nodes.Clear();
        _tree.Nodes.Add("Software").Nodes.Add("…");
        RefreshSelection();
    }

    private void RefreshButtons()
    {
        _before.Enabled = _tree.Enabled = !_busy && _first == null;
        _view.Enabled = _hive.Enabled = _before.Enabled && _fixedTarget == null;
        _path.ReadOnly = !_before.Enabled;
        _compare.Enabled = _saveBefore.Enabled = !_busy && _first != null;
        _saveAfter.Enabled = !_busy && _last != null;
        _reset.Enabled = !_busy && _first != null;
        _select.Enabled = _clear.Enabled = !_busy && _list.Items.Count > 0;
        RefreshSelection();
        _list.Enabled = !_busy;
    }

    private void RefreshSelection()
    {
        int count = _list.CheckedItems.Count;
        _export.Enabled = !_busy && count > 0;
        if (_project == null) return;
        var target = Target;
        bool matches = (_fixedTarget == null || _fixedTarget == target) && _project.Targets.Contains(target);
        _install.Enabled = _uninstall.Enabled = matches && _export.Enabled;
        _destination.Text = matches
            ? $"{(_fixedTarget == null ? "New Registry action" : "Current Registry action")} · {_project.AppName(target)} · {target.DisplayName(true)} · {count} selected"
            : $"No matching {target.DisplayName(true)} in this package. Export the changes or choose another hive and view.";
    }

    private void SelectChanges(bool addedOrChanged)
    {
        _busy = true;
        _list.BeginUpdate();
        try
        {
            foreach (ListViewItem item in _list.Items)
                item.Checked = addedOrChanged && ((RegistryChange)item.Tag!).After != null;
        }
        finally
        {
            _list.EndUpdate();
            _busy = false;
            RefreshSelection();
        }
    }

    private void AddToPackage(bool uninstall)
    {
        var target = _fixedTarget ?? Target;
        if (_project == null || !_project.Targets.Contains(target) || _busy) return;
        try
        {
            var changes = _list.CheckedItems.Cast<ListViewItem>().Select(row => (RegistryChange)row.Tag!);
            Entries = RegistryCapture.ToEntries(changes, Target, target, uninstall);
            ResultTarget = target;
            DialogResult = DialogResult.OK;
        }
        catch (InvalidDataException ex) { _status.Text = ex.Message; }
    }

    private static bool IsReadError(Exception ex) => ex is IOException or InvalidDataException or ArgumentException
        or UnauthorizedAccessException or System.Security.SecurityException;

    private async Task CaptureAsync(bool first)
    {
        var hive = Hive;
        var view = Bitness;
        var path = _path.Text.Trim().TrimEnd('\\');
        foreach (var prefix in new[] { _hive.Text, hive == RegistryHive.CurrentUser ? "HKCU" : "HKLM" })
            if (path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)) path = path[(prefix.Length + 1)..];
        _busy = true;
        RefreshButtons();
        _status.Text = "Reading registry values…";
        try
        {
            var token = _stop.Token;
            var snapshot = await Task.Run(() => RegistryCapture.Read(hive, view, path, token), token);
            if (IsDisposed) return;
            SetSnapshot(first, snapshot);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsReadError(ex)) { if (!IsDisposed) _status.Text = ex.Message; }
        finally { _busy = false; if (!IsDisposed) RefreshButtons(); }
    }

    private void SetSnapshot(bool first, List<CapturedValue> snapshot)
    {
        if (first)
        {
            _first = snapshot;
            _status.Text = $"{snapshot.Count} values captured. Change the application settings, then click Compare.";
            return;
        }
        _last = snapshot;
        var changes = RegistryCapture.Compare(_first!, snapshot);
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var change in changes)
            {
                var value = change.ExportValue;
                var key = value.Key[(value.Key.IndexOf('\\') + 1)..];
                var name = value.Name.Length == 0 ? "(Default)" : value.Name;
                var row = new ListViewItem(new[] { change.Kind, key, name, change.Before?.Data ?? "", change.After?.Data ?? "" })
                {
                    Tag = change, Checked = change.After != null, ToolTipText = key + "\\" + name
                };
                _list.Items.Add(row);
            }
        }
        finally { _list.EndUpdate(); }
        _status.Text = $"{changes.Count} value changes. Removals start unchecked. Review selected values before adding or exporting.";
    }

    private void Save(string name, IEnumerable<CapturedValue> values)
    {
        using var dialog = new SaveFileDialog { Filter = "Registry export (*.reg)|*.reg", FileName = $"{name}_{DateTime.Now:yyyyMMdd-HHmmss}.reg" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dialog.FileName, RegistryCapture.Export(values), Encoding.Unicode);
            _status.Text = $"Saved {dialog.FileName}";
        }
        catch (Exception ex) when (IsReadError(ex)) { _status.Text = ex.Message; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed) { _stop.Cancel(); _stop.Dispose(); }
        base.Dispose(disposing);
    }
}
