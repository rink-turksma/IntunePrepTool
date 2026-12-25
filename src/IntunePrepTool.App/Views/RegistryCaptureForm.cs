using System.Text;
using IntunePrepTool.Core.Building;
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
    private readonly ModernButton _before = new("1   Start capture", ButtonVariant.Primary);
    private readonly ModernButton _compare = new("2   Compare", ButtonVariant.Primary);
    private readonly ModernButton _reset = new("Reset");
    private readonly ModernButton _export = new("Export .reg…");
    private readonly ModernButton _saveBefore = new("Save before…");
    private readonly ModernButton _saveAfter = new("Save after…");
    private readonly ModernButton _clear = new("Clear selection");
    private readonly ModernButton _select = new("Select added / changed");
    private readonly Label _status = Ui.Text("Choose sources, start capture, change your app settings and click Compare.", Theme.BodyStrong, Theme.Accent, S(895));
    private CancellationTokenSource? _stop;
    private List<CapturedValue>? _first, _last;
    private bool _busy;

    private RegistryHive Hive => _hive.SelectedIndex == 0 ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
    private RegistryView Bitness => _view.Text == "64-bit" ? RegistryView.Registry64 : RegistryView.Registry32;

    private readonly PackageProject? _project;
    private readonly AppTarget? _fixedTarget;
    private readonly Label _destination = Ui.Caption("", S(840));
    private readonly ModernButton _install = new("Add to install", ButtonVariant.Primary);
    private readonly ModernButton _uninstall = new("Add to uninstall");
    private AppTarget Variant => new(Hive == RegistryHive.CurrentUser ? InstallContext.User : InstallContext.System,
        Bitness == RegistryView.Registry64 ? PackageArchitecture.X64 : PackageArchitecture.X86);
    public List<RegistryEntry> Entries { get; private set; } = [];
    public AppTarget ResultTarget { get; private set; }

    private readonly ModernCheckBox _registry = new("Registry") { Checked = true };
    private readonly ModernCheckBox _files = new("Files and folders");
    private readonly ModernButton _browse = new("Browse…");
    private readonly ModernButton _cancel = new("Cancel");
    private readonly ModernButton _report = new("Save report…");
    private readonly TextBox _folder;
    private readonly FlowLayoutPanel _locations = Ui.Row(S(6));
    private readonly ModernComboBox _apps = new() { AccessibleName = "Registry destination", Width = S(345) };
    private readonly ModernComboBox _fileApps = new() { AccessibleName = "File destination", Width = S(345) };
    private readonly List<AppTarget> _targets = [];
    private readonly List<AppTarget> _fileTargets = [];
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, Width = S(990), SplitterDistance = S(230), SplitterWidth = S(8) };
    private readonly Label _selection = Ui.Caption("", S(910));
    private Snapshot? _baseline;
    private string _root = "";
    private sealed record Snapshot(List<CapturedValue> Registry, List<CapturedFile> Files, CaptureStats Keys, CaptureStats Paths)
    {
        public int Skipped => Keys.Skipped + Paths.Skipped;
    }

    public List<FileFolderEntry> FileEntries { get; private set; } = [];
    public AppTarget FileTarget { get; private set; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<bool>? RequestSave { get; set; }

    /// <summary>Shows the button that captures in Windows Sandbox instead of on this PC.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool OfferSandbox { get => _useSandbox.Visible; init => _useSandbox.Visible = value && _project != null; }
    internal bool UseSandbox { get; private set; }
    private readonly ModernButton _useSandbox = new("Capture in Windows Sandbox…", ButtonVariant.Secondary, Icons.Computer) { Visible = false };
    public RegistryCaptureForm() : this(null) { }
    public RegistryCaptureForm(PackageProject? project, AppTarget? fixedTarget = null) : this(project, fixedTarget, false) { }

    public RegistryCaptureForm(PackageProject? project, AppTarget? fixedTarget, bool filesOnly)
    {
        _project = project;
        _fixedTarget = fixedTarget;
        Text = "Capture registry and files  ·  IntunePrepTool";
        Font = Theme.Body;
        Icon = Theme.AppIcon;
        BackColor = Theme.Canvas;
        ForeColor = Theme.Text;
        ClientSize = new(S(1080), S(735));
        MinimumSize = new(S(960), S(620));
        StartPosition = FormStartPosition.CenterParent;
        Padding = new(S(18));
        _hive.Items.AddRange(["HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE"]);
        if (Environment.Is64BitOperatingSystem) _view.Items.Add("64-bit");
        _view.Items.Add("32-bit");
        var initial = fixedTarget ?? project?.Targets.FirstOrDefault();
        _hive.SelectedIndex = initial?.Context == InstallContext.System ? 1 : 0;
        _view.SelectedIndex = initial?.Architecture == PackageArchitecture.X86 ? _view.Items.Count - 1 : 0;
        _registry.Checked = !filesOnly;
        _files.Checked = filesOnly;
        _registry.Enabled = _files.Enabled = fixedTarget == null;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        Controls.Add(layout);
        var top = Ui.Stack();
        layout.Controls.Add(top, 0, 0);
        var bar = Ui.Row(S(10));
        bar.Controls.AddRange([Ui.Section("Capture changes"), _registry, _files, _before, _compare, _reset, _cancel, _useSandbox]);
        top.Controls.Add(bar);
        var input = InputFrame.ForText(out _path, placeholder: @"Software or Software\Contoso\Reader");
        input.Width = S(495);
        _path.AccessibleName = "Application key";
        var registryLine = Ui.Row(S(8));
        registryLine.Controls.AddRange([_hive, _view, input]);
        top.Controls.Add(registryLine);
        var fileInput = InputFrame.ForText(out _folder, placeholder: @"%APPDATA%\Contoso\Reader");
        _folder.AccessibleName = "Capture folder";
        fileInput.Width = S(365);
        _locations.Controls.AddRange([fileInput, _browse]);
        foreach (var name in new[] { "%APPDATA%", "%LOCALAPPDATA%", "%ProgramData%" })
        {
            var quick = new ModernButton(name);
            quick.Click += (_, _) => { _folder.Text = name + "\\"; _folder.Focus(); _folder.SelectionStart = _folder.TextLength; };
            _locations.Controls.Add(quick);
        }
        top.Controls.Add(_locations);
        var hint = Ui.Caption(@"Examples   %APPDATA%\Vendor\App  ·  %LOCALAPPDATA%\Vendor\App  ·  %ProgramData%\Vendor\App. Choose a specific folder to limit noise.", S(900));
        top.Controls.Add(hint);
        if (project != null && fixedTarget == null)
        {
            var destinations = Ui.Row(S(12));
            destinations.Controls.AddRange([Ui.Field("Registry destination", _apps, width: S(385)), Ui.Field("File destination", _fileApps, width: S(385))]);
            top.Controls.Add(destinations);
        }
        void Sources()
        {
            registryLine.Visible = _registry.Checked;
            hint.Visible = _locations.Visible = _files.Checked;
            RefreshButtons();
        }
        _registry.CheckedChanged += (_, _) => Sources();
        _files.CheckedChanged += (_, _) => Sources();
        _browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Choose a settings folder",
                InitialDirectory = Environment.ExpandEnvironmentVariables(_folder.Text.Trim()) };
            if (dialog.ShowDialog(this) == DialogResult.OK) _folder.Text = dialog.SelectedPath;
        };
        _split.Panel1.Controls.Add(_tree);
        _split.Panel2.Controls.Add(_list);
        foreach (var c in new Control[] { _list, _tree }) { c.BackColor = Theme.Surface; c.ForeColor = Theme.Text; }
        _list.Columns.Add("Change", S(108));
        _list.Columns.Add("Type", S(78));
        _list.Columns.Add("Key or path", S(200));
        _list.Columns.Add("Name", S(124));
        _list.Columns.Add("Before", S(135));
        _list.Columns.Add("After", S(135));
        _list.SizeChanged += (_, _) => // from the outer width, so that scroll bars and columns don't change each other
            _list.Columns[2].Width = Math.Max(S(142), _list.Width - SystemInformation.VerticalScrollBarWidth - S(608));
        layout.Controls.Add(_split, 0, 1);
        _status.Margin = new Padding(0, S(6), 0, S(4));
        top.Controls.Add(_status);
        var footer = Ui.Stack();
        layout.Controls.Add(footer, 0, 2);
        footer.Controls.Add(_selection);
        var selection = Ui.Row(S(8));
        selection.Controls.AddRange([_select, _clear, _report, _export, _saveBefore, _saveAfter]);
        footer.Controls.Add(selection);
        var actions = Ui.Row(S(8));
        if (project != null)
        {
            footer.Controls.Add(_destination);
            actions.Controls.AddRange([_install, _uninstall]);
            _install.Click += async (_, _) => await AddToPackage(false);
            _uninstall.Click += async (_, _) => await AddToPackage(true);
        }
        var close = new ModernButton("Close");
        actions.Controls.Add(close);
        footer.Controls.Add(actions);
        close.Click += (_, _) => Close();
        _useSandbox.Click += (_, _) => { UseSandbox = true; Close(); };
        FormClosing += (_, e) => { if (_busy) { _stop?.Cancel(); e.Cancel = true; } };
        _cancel.Click += (_, _) => { _stop?.Cancel(); _status.Text = "Cancelling…"; };
        _before.Click += async (_, _) => await CaptureAsync(true);
        _compare.Click += async (_, _) => await CaptureAsync(false);
        _export.Click += async (_, _) => await SaveAsync("Changes", Checked<RegistryChange>().Select(i => i.ExportValue).ToArray());
        _saveBefore.Click += async (_, _) => await SaveAsync("PreChanges", _first!);
        _saveAfter.Click += async (_, _) => await SaveAsync("PostChanges", _last!);
        _report.Click += (_, _) => SaveReport();
        _select.Click += (_, _) => SelectChanges(true);
        _clear.Click += (_, _) => SelectChanges(false);
        _list.ItemChecked += (_, _) => { if (!_busy) RefreshSelection(); };
        _reset.Click += (_, _) =>
        {
            _first = _last = null;
            _baseline = null;
            _list.Items.Clear();
            _status.Text = "Ready for a new capture.";
            RefreshButtons();
        };
        _hive.SelectedIndexChanged += (_, _) =>
        {
            var parts = _path.Text.Split('\\', 2);
            if (parts.Length == 2 && parts[0].ToUpperInvariant() is "HKCU" or "HKLM" or "HKEY_CURRENT_USER" or "HKEY_LOCAL_MACHINE")
                _path.Text = parts[1];
            LoadTree();
        };
        _view.SelectedIndexChanged += (_, _) => LoadTree();
        _apps.SelectedIndexChanged += (_, _) => RefreshSelection();
        _fileApps.SelectedIndexChanged += (_, _) => RefreshSelection();
        _folder.TextChanged += (_, _) => LoadDestinations();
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
        Sources();
    }

    private void LoadTree()
    {
        if (string.IsNullOrWhiteSpace(_path.Text)) _path.Text = "Software";
        _tree.Nodes.Clear();
        _tree.Nodes.Add("Software").Nodes.Add("…");
        LoadDestinations();
    }

    private void LoadDestinations()
    {
        if (_project == null) return;
        var folder = Environment.ExpandEnvironmentVariables(_folder.Text.Trim()).TrimEnd('\\');
        try { if (Path.IsPathFullyQualified(folder)) folder = Path.GetFullPath(folder); }
        catch (Exception ex) when (IsReadError(ex)) { folder = ""; }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool inProfile = new[] { profile, Environment.GetEnvironmentVariable("APPDATA"), Environment.GetEnvironmentVariable("LOCALAPPDATA") }
            .Any(root => !string.IsNullOrEmpty(root) && (folder.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ||
                folder.Equals(root, StringComparison.OrdinalIgnoreCase)));
        void Fill(ModernComboBox box, List<AppTarget> list, IEnumerable<AppTarget> candidates)
        {
            AppTarget? previous = box.SelectedIndex < 0 ? null : list[box.SelectedIndex];
            box.Items.Clear();
            list.Clear();
            list.AddRange(candidates.Where(t => _fixedTarget == null || t == _fixedTarget));
            foreach (var t in list) box.Items.Add($"{_project.AppName(t)} · {t.DisplayName(true)}");
            if (list.Count > 0) box.SelectedIndex = previous.HasValue && list.Contains(previous.Value) ? list.IndexOf(previous.Value) : 0;
        }
        Fill(_apps, _targets, _project.Targets.Where(t => t.Variant == Variant));
        Fill(_fileApps, _fileTargets, _project.Targets.Where(t => !inProfile || t.Context == InstallContext.User));
        RefreshSelection();
    }

    private void RefreshButtons()
    {
        bool setup = !_busy && _first == null;
        _split.Panel1Collapsed = !_registry.Checked || _first != null;
        _before.Enabled = setup && (_registry.Checked || _files.Checked);
        _registry.Enabled = _files.Enabled = setup && _fixedTarget == null;
        _view.Enabled = _hive.Enabled = setup && _fixedTarget == null;
        _path.ReadOnly = !setup;
        _tree.Enabled = _locations.Enabled = setup;
        _apps.Enabled = !_busy && _registry.Checked;
        _fileApps.Enabled = !_busy && _files.Checked;
        _compare.Enabled = _reset.Enabled = !_busy && _first != null;
        _saveBefore.Enabled = !_busy && _registry.Checked && _first != null;
        _saveAfter.Enabled = !_busy && _registry.Checked && _last != null;
        _cancel.Visible = _busy;
        _select.Enabled = _clear.Enabled = !_busy && _list.Items.Count > 0;
        _list.Enabled = !_busy;
        RefreshSelection();
    }

    private IEnumerable<T> Checked<T>() => _list.CheckedItems.Cast<ListViewItem>().Select(row => row.Tag).OfType<T>();

    private void RefreshSelection()
    {
        int registry = Checked<RegistryChange>().Count();
        int files = _list.CheckedItems.Count - registry;
        _report.Enabled = !_busy && registry + files > 0;
        _export.Enabled = !_busy && registry > 0;
        _selection.Text = _list.Items.Count == 0 ? "" :
            $"Selected {registry + files} of {_list.Items.Count}   ·   {registry} registry   ·   {files} files/folders. Review personal data before adding or exporting.";
        if (_project == null) return;
        bool missing = _registry.Checked && _apps.SelectedIndex < 0;
        bool fileMissing = _files.Checked && _fileApps.SelectedIndex < 0;
        _install.Enabled = _uninstall.Enabled = !_busy && registry + files > 0 &&
            (!missing || registry == 0) && (!fileMissing || files == 0);
        _destination.Text = missing ? $"No matching {Variant.DisplayName(true)}. Choose another hive or app, or export the changes." :
            fileMissing ? "No matching app for these files. Profile settings need a User app." :
            _fixedTarget != null ? $"Add to the current action in {_project.AppName(_fixedTarget.Value)}." :
            "Add selected rows to the chosen apps. Changed files replace existing files. Removals are opt-in.";
    }

    private void SelectChanges(bool addedOrChanged)
    {
        _busy = true;
        _list.BeginUpdate();
        try
        {
            foreach (ListViewItem item in _list.Items)
                item.Checked = addedOrChanged && item.Tag is RegistryChange { After: not null } or FileChange { After: not null };
        }
        finally { _list.EndUpdate(); _busy = false; RefreshSelection(); }
    }

    private async Task AddToPackage(bool uninstall)
    {
        if (_project == null || _busy) return;
        var changes = Checked<RegistryChange>().ToArray();
        var files = Checked<FileChange>().ToArray();
        if (changes.Length + files.Length == 0) return;
        try
        {
            if (changes.Length > 0)
            {
                ResultTarget = _targets[_apps.SelectedIndex];
                Entries = RegistryCapture.ToEntries(changes, Variant, ResultTarget.Variant, uninstall);
            }
            else Entries = [];
            if (files.Length > 0)
            {
                FileTarget = _fileTargets[_fileApps.SelectedIndex];
                bool copies = files.Any(c => c.After is { Folder: false });
                if (copies && _project.FilePath == null && RequestSave?.Invoke() != true)
                {
                    _status.Text = "Save your package before importing files.";
                    return;
                }
                var source = copies ? _project.SourceFolderFor(FileTarget) ?? PackageSources.DefaultFolder(_project, FileTarget) : null;
                _busy = true;
                RefreshButtons();
                _status.Text = "Preparing selected files…";
                using var stop = _stop = new();
                FileEntries = await Task.Run(() => FileCapture.Prepare(files, FileTarget.Context, uninstall, source, stop.Token));
                if (source != null) _project.SetSourceFolder(FileTarget, source);
            }
            _busy = false;
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException) { _status.Text = "Import cancelled."; }
        catch (Exception ex) when (IsReadError(ex)) { _status.Text = ex.Message; }
        finally { _stop = null; _busy = false; if (!IsDisposed) RefreshButtons(); }
    }

    private static bool IsReadError(Exception ex) => ex is IOException or InvalidDataException or ArgumentException
        or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException;

    private async Task CaptureAsync(bool first)
    {
        if (_busy) return;
        bool registry = _registry.Checked, files = _files.Checked;
        var path = _path.Text.Trim();
        if (first && registry && _fixedTarget == null)
        {
            var prefix = path.Split('\\')[0].ToUpperInvariant();
            if (prefix is "HKCU" or "HKEY_CURRENT_USER") _hive.SelectedIndex = 0;
            if (prefix is "HKLM" or "HKEY_LOCAL_MACHINE") _hive.SelectedIndex = 1;
            _path.Text = path;
        }
        var hive = Hive;
        var view = Bitness;
        _root = Environment.ExpandEnvironmentVariables(_folder.Text.Trim());
        _busy = true;
        _last = null;
        _list.Items.Clear();
        RefreshButtons();
        using var stop = _stop = new CancellationTokenSource();
        var token = stop.Token;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _status.ForeColor = Theme.Accent;
        var phase = first ? "Reading baseline" : "Comparing with baseline";
        _status.Text = phase + "…";
        string regProgress = registry ? "Reading registry…" : "", fileProgress = files ? "Scanning files…" : "";
        void ShowProgress()
        {
            if (_stop == stop && !IsDisposed) _status.Text = $"{phase}   {regProgress}   {fileProgress}   {watch.Elapsed.TotalSeconds:N0}s";
        }
        using var elapsed = new System.Windows.Forms.Timer { Interval = 500 };
        elapsed.Tick += (_, _) => ShowProgress();
        elapsed.Start();
        var regReport = new Progress<string>(text => { regProgress = text; ShowProgress(); });
        var fileReport = new Progress<string>(text => { fileProgress = text; ShowProgress(); });
        try
        {
            if (registry) path = RegistryCapture.NormalizePath(hive, path);
            if (files && !Directory.Exists(_root)) throw new IOException("Choose an existing folder to capture.");
            var keys = new CaptureStats();
            var paths = new CaptureStats();
            RegistryCapture.BaselineIndex? index = null;
            var scanKeys = Task.Run<List<CapturedValue>>(() =>
            {
                if (!registry) return [];
                if (!first) index = new RegistryCapture.BaselineIndex(_baseline!.Registry, token);
                return RegistryCapture.Read(hive, view, path, token, keys, regReport, index);
            }, token);
            var scanFiles = Task.Run<List<CapturedFile>>(() => files ? FileCapture.Read(_root, paths, token, fileReport) : [], token);
            await Task.WhenAll(scanKeys, scanFiles);
            token.ThrowIfCancellationRequested();
            var current = new Snapshot(scanKeys.Result, scanFiles.Result, keys, paths);
            var counts = (registry ? $"{keys.Scanned:N0} keys · {current.Registry.Count:N0} values · " : "") +
                (files ? $"{current.Files.Count:N0} files/folders · " : "") + $"{current.Skipped:N0} skipped";
            _status.ForeColor = current.Skipped > 0 ? Theme.Warning : Theme.Success;
            if (first)
            {
                _baseline = current;
                _first = current.Registry;
                _status.Text = $"Baseline ready in {watch.Elapsed.TotalSeconds:N1}s · {counts}. Change your app settings, then click Compare.";
            }
            else
            {
                var before = _baseline!;
                phase = "Finding changes";
                var result = await Task.Run(() =>
                {
                    var allKeys = index?.Compare(current.Registry, token) ?? [];
                    var reg = allKeys.Where(c => before.Keys.Includes(c.ExportValue.Key, c.ExportValue.Name) &&
                        current.Keys.Includes(c.ExportValue.Key, c.ExportValue.Name)).ToList();
                    var diffs = FileCapture.Compare(before.Files, current.Files, before.Paths, paths);
                    return (reg, diffs);
                }, token);
                token.ThrowIfCancellationRequested();
                _last = current.Registry;
                ShowChanges(result.reg, result.diffs, path.Equals("Software", StringComparison.OrdinalIgnoreCase) || files);
                _status.Text += $"  {watch.Elapsed.TotalSeconds:N1}s · {counts}.";
            }
        }
        catch (OperationCanceledException) { _status.Text = first ? "Capture cancelled." : "Comparison cancelled. Your baseline is still available."; }
        catch (Exception ex) when (IsReadError(ex)) { _status.ForeColor = Theme.Danger; _status.Text = $"Capture failed. {ex.Message}"; }
        finally { _stop = null; _busy = false; if (!IsDisposed) RefreshButtons(); }
    }

    private void ShowChanges(List<RegistryChange> registry, List<FileChange> files, bool reviewAll)
    {
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            static string Short(string? text) => text is { Length: > 240 } ? text[..240] + "…" : text ?? "";
            foreach (var change in registry)
            {
                var value = change.ExportValue;
                var key = value.Key[(value.Key.IndexOf('\\') + 1)..];
                var name = value.Name.Length == 0 ? "(Default)" : value.Name;
                _list.Items.Add(new ListViewItem(new[] { change.Kind, "Registry", key, name, Short(change.Before?.Data), Short(change.After?.Data) })
                {
                    Tag = change, Checked = !reviewAll && change.After != null, ToolTipText = key + "\\" + name
                });
            }
            foreach (var change in files)
            {
                var item = change.Item;
                string Describe(CapturedFile? f) => f == null ? "" : f.Folder ? "Folder" :
                    $"{f.Size:N0} B · {f.ModifiedUtc.ToLocalTime():HH:mm:ss}";
                _list.Items.Add(new ListViewItem(new[] { change.Kind, item.Folder ? "Folder" : "File",
                    Path.GetDirectoryName(item.Path) ?? "", Path.GetFileName(item.Path),
                    Describe(change.Before), Describe(change.After) }) { Tag = change,
                    ToolTipText = $"{item.Path}\nBefore   {change.Before?.Summary}\nAfter   {change.After?.Summary}" });
            }
        }
        finally { _list.EndUpdate(); }
        var kinds = registry.Select(c => c.Kind).Concat(files.Select(c => c.Kind)).ToList();
        _status.Text = kinds.Count == 0 ? "No changes found." :
            $"{registry.Count} registry · {files.Count} file/folder changes   |   {kinds.Count(k => k == "Added")} added · {kinds.Count(k => k == "Changed")} changed · {kinds.Count(k => k == "Removed")} removed.";
    }

    private void SaveReport()
    {
        using var dialog = new SaveFileDialog { Filter = "Selected changes (*.json)|*.json", FileName = "Capture.json" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var report = new { RegistryView = _view.Text, Registry = Checked<RegistryChange>(), Files = Checked<FileChange>() };
            File.WriteAllText(dialog.FileName, System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            _status.Text = $"Saved {_list.CheckedItems.Count} selected changes.";
        }
        catch (Exception ex) when (IsReadError(ex)) { _status.Text = ex.Message; }
    }

    private async Task SaveAsync(string name, IEnumerable<CapturedValue> values)
    {
        using var dialog = new SaveFileDialog { Filter = "Registry export (*.reg)|*.reg", FileName = $"{name}_{DateTime.Now:yyyyMMdd-HHmmss}.reg" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var target = dialog.FileName;
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using var stop = _stop = new CancellationTokenSource();
        _busy = true;
        RefreshButtons();
        _status.Text = "Writing registry export…";
        try
        {
            await Task.Run(() =>
            {
                using (var output = new StreamWriter(temp, false, Encoding.Unicode))
                    RegistryCapture.WriteExport(output, values, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                File.Move(temp, target, true);
            });
            _status.Text = $"Saved {target}";
        }
        catch (OperationCanceledException) { _status.Text = "Export cancelled."; }
        catch (Exception ex) when (IsReadError(ex)) { _status.Text = ex.Message; }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (IsReadError(ex)) { _status.Text = $"Check temporary file {temp}. {ex.Message}"; }
            _stop = null;
            _busy = false;
            if (!IsDisposed) RefreshButtons();
        }
    }

}
