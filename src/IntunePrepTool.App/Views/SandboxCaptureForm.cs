using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Sandbox;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Runs inside Windows Sandbox (IntunePrepTool.exe --sandbox-capture). One window that leads the user through it:
/// the package installs by itself, the user sets up the app, and the changes are ready to choose.
/// </summary>
internal sealed class SandboxCaptureForm : DialogForm
{
    public const string Argument = "--sandbox-capture";
    private const int MaxRows = 5000;

    private readonly SandboxJob _job;
    private readonly SandboxChannel _channel;
    private readonly string _results;
    private readonly CaptureFolders _folders;
    private readonly CancellationTokenSource _stop = new();
    private readonly Label _title = Ui.Text("", Theme.Title, Theme.Text, S(400));
    private readonly Label _text = Ui.Text("", Theme.Body, Theme.TextSecondary, S(400));
    private readonly StatusIcon _icon = new(S(26));
    private readonly TableLayoutPanel _layout = new() { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
    private readonly Panel _body = new() { Dock = DockStyle.Fill, Margin = new Padding(0, S(10), 0, S(10)) };
    private readonly FlowLayoutPanel _footer = Ui.Row();
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill,
        BackColor = Theme.Surface, ForeColor = Theme.TextSecondary, AccessibleName = "Installation output"
    };
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, HideSelection = false,
        BorderStyle = BorderStyle.None, ShowItemToolTips = true, ShowGroups = true, BackColor = Theme.Surface, ForeColor = Theme.Text, AccessibleName = "Changes"
    };
    private readonly ModernCheckBox _all = new("Show Windows changes too");
    // Off by default: a user who worked with the app before keeps his own settings.
    private readonly ModernCheckBox _replace = new("Replace files that users already have");
    private readonly ModernButton _add = new("Add to package", ButtonVariant.Primary, Icons.Check);
    private CaptureSnapshot? _baseline;
    private CaptureChanges? _changes;
    private readonly HashSet<object> _unchecked = [];
    private readonly HashSet<object> _checked = [];
    private bool _filling, _finished;
    private readonly string? _input;
    private readonly System.Windows.Forms.Timer _steps = new() { Interval = 500 };
    private string[] _shortcuts = [];
    private int _reports, _step;
    private bool _busy = true;

    internal static void Run()
    {
        // Only useful, and only allowed, in the Sandbox that IntunePrepTool started.
        var file = Path.Combine(SandboxSession.InputFolder, "job.json");
        if (Environment.UserName != "WDAGUtilityAccount" || !File.Exists(file)) return;
        var job = JsonSerializer.Deserialize<SandboxJob>(File.ReadAllText(file))!;
        Theme.Apply(job.Theme ?? Core.Configuration.AppSettings.DefaultThemeName);
        var channel = new SandboxChannel(Path.Combine(SandboxSession.WorkFolder, "commands"), Path.Combine(SandboxSession.WorkFolder, "result"));
        Application.Run(new SandboxCaptureForm(job, channel, SandboxSession.GuestResultFolder, CaptureFolders.Current(), SandboxSession.InputFolder));
    }

    public SandboxCaptureForm(SandboxJob job, SandboxChannel channel, string results, CaptureFolders folders, string? input = null)
    {
        _job = job;
        _channel = channel;
        _results = results;
        _folders = folders;
        _input = job.Chat ? input : null;
        Text = "Capture settings  ·  IntunePrepTool";
        Font = Theme.Body;
        Icon = Theme.AppIcon;
        BackColor = Theme.Canvas;
        ForeColor = Theme.Text;
        StartPosition = FormStartPosition.Manual;
        MaximizeBox = false;
        Padding = new Padding(S(22), S(18), S(22), S(16));
        _layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        _layout.RowStyles.Add(new(SizeType.AutoSize));
        _layout.RowStyles.Add(new(SizeType.Percent, 100));
        _layout.RowStyles.Add(new(SizeType.AutoSize));
        var head = Ui.Row();
        _icon.Margin = new Padding(0, S(3), S(12), 0);
        var words = Ui.Stack();
        words.Controls.AddRange([_title, _text]);
        head.Controls.AddRange([_icon, words]);
        _layout.Controls.Add(head, 0, 0);
        _layout.Controls.Add(_body, 0, 1);
        _layout.Controls.Add(_footer, 0, 2);
        Controls.Add(_layout);

        _list.Columns.Add("What", S(420));
        _list.Columns.Add("New value", S(250));
        _list.Columns.Add("Before", S(170));
        // From the outer width: the inner width changes with the scroll bars, and those depend on the columns.
        _list.SizeChanged += (_, _) => FitColumns();
        _list.ItemChecked += (_, e) =>
        {
            if (_filling || e.Item.Tag is not { } change) return;
            (e.Item.Checked ? _checked : _unchecked).Add(change);
            (e.Item.Checked ? _unchecked : _checked).Remove(change);
            RefreshAdd();
        };
        _all.CheckedChanged += (_, _) => Fill();
        _add.Click += async (_, _) => await SendAsync();
        Compact();
        _steps.Tick += async (_, _) => await FollowAsync();
        _steps.Enabled = _input is not null;
    }

    /// <summary>What the user said in the chat does the same as the button here.</summary>
    private async Task FollowAsync()
    {
        if (_busy || CaptureStep.Read(_input!) is not { } step || step.Number <= _step) return;
        _step = step.Number;
        if (step.Name == CaptureStep.Show) await CompareAsync(_shortcuts);
        else if (_add.Enabled && _changes != null && _list.Parent != null) await SendAsync();
    }

    private void FitColumns()
    {
        // While the window closes, the list can still change size after its columns are gone.
        if (_list.Columns.Count == 0) return;
        var width = Math.Max(S(200), _list.Width - SystemInformation.VerticalScrollBarWidth - S(424));
        if (_list.Columns[0].Width != width) _list.Columns[0].Width = width;
    }

    private string AppNames => string.Join(" and ", _job.Apps.Select(a => a.Name).Distinct());

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try { await PrepareAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!IsDisposed) { Problem("Something went wrong", ex.Message); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_finished && e.CloseReason == CloseReason.UserClosing)
        {
            var stop = new TaskDialogButton("Stop capture");
            var back = new TaskDialogButton("Go on");
            if (TaskDialog.ShowDialog(this, new TaskDialogPage
            {
                Caption = "IntunePrepTool", Heading = "Stop without adding anything?", Text = "The Sandbox closes and the package stays as it is.", Buttons = { stop, back }, DefaultButton = back
            }) != stop) { e.Cancel = true; return; }
            Report(CaptureState.Stopped);
        }
        _stop.Cancel();
        base.OnFormClosing(e);
    }

    private void Report(string state, int proposed = 0) => new CaptureState(state, proposed, ++_reports).Write(_results);

    // ---- 1. Install ----

    private async Task PrepareAsync()
    {
        Report(CaptureState.Install);
        Head(StatusKind.Busy, $"Installing {AppNames}", "Your package installs by itself. You don't have to do anything yet.");
        Show(_log);
        var before = Shortcuts().ToHashSet(StringComparer.OrdinalIgnoreCase);
        await _channel.WaitReadyAsync(TimeSpan.FromMinutes(2), _stop.Token);
        var output = new Progress<string>(line => _log.AppendText((_log.TextLength > 0 ? Environment.NewLine : "") + line));
        for (var i = 0; i < _job.Apps.Count; i++)
        {
            var code = await _channel.RunAsync("install", i, output, _stop.Token);
            if (code is 0 or 3010 or 1641) continue;
            if (!await AskAsync($"{_job.Apps[i].Name} did not install (exit code {code})", "Read the output below. You can go on and capture settings without this app, or stop and correct the package first."))
                return;
        }
        Head(StatusKind.Busy, "Almost ready", "Remembering how Windows looks now, to find your changes later…");
        _baseline = await Task.Run(() => CaptureSnapshot.TakeAsync(_folders, _job.MachineView, _stop.Token));
        ShowSetup([.. Shortcuts().Where(s => !before.Contains(s))]);
    }

    private Task<bool> AskAsync(string title, string text)
    {
        var answer = new TaskCompletionSource<bool>();
        var next = new ModernButton("Go on without it");
        var stop = new ModernButton("Stop capture", ButtonVariant.Primary);
        next.Click += (_, _) => { Footer(); answer.TrySetResult(true); };
        stop.Click += (_, _) => Close();
        _stop.Token.Register(() => answer.TrySetResult(false));
        Head(StatusKind.Warning, title, text);
        Footer(stop, next);
        return answer.Task;
    }

    private static IEnumerable<string> Shortcuts()
    {
        foreach (var place in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.DesktopDirectory })
        {
            string[] files;
            try { files = Directory.GetFiles(Environment.GetFolderPath(place), "*.lnk", SearchOption.AllDirectories); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
            foreach (var file in files) yield return file;
        }
    }

    // ---- 2. The user sets up the app ----

    private void ShowSetup(string[] shortcuts)
    {
        _shortcuts = shortcuts;
        _busy = false;
        Report(CaptureState.Setup);
        Compact();
        Head(StatusKind.Success, "Now set up the app", "1.  Open the app and change the settings the way you want them.\n2.  Close the app, because many apps save their settings only then. Leave this Sandbox open.\n3.  Click Show my changes" + (_job.Chat ? ", or say in the chat that you are ready." : "."));
        var stack = Ui.Stack();
        var names = shortcuts.GroupBy(s => Path.GetFileNameWithoutExtension(s), StringComparer.OrdinalIgnoreCase)
            .Where(g => !g.Key.Contains("uninstall", StringComparison.OrdinalIgnoreCase)).Take(6).ToArray();
        foreach (var shortcut in names)
        {
            var open = new ModernButton($"Open {shortcut.Key}", ButtonVariant.Secondary, Icons.Play) { Margin = new Padding(0, 0, 0, S(8)) };
            open.Click += (_, _) => Open(shortcut.First());
            stack.Controls.Add(open);
        }
        if (names.Length == 0) stack.Controls.Add(Ui.Secondary("The app has no new shortcut. Open it from the Start menu or from its folder.", S(400)));
        var folder = new ModernButton("Browse Program Files", ButtonVariant.Secondary, Icons.FolderOpen);
        folder.Click += (_, _) => Open(_folders.ProgramFiles);
        stack.Controls.Add(folder);
        Show(stack);
        var show = new ModernButton("Show my changes", ButtonVariant.Primary, Icons.Search);
        show.Click += async (_, _) => await CompareAsync(shortcuts);
        Footer(show);
    }

    private void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException) { Head(StatusKind.Warning, "Could not open it", ex.Message); }
    }

    // ---- 3. Choose the changes ----

    private async Task CompareAsync(string[] shortcuts)
    {
        _busy = true;
        Footer();
        Report(CaptureState.Compare);
        Head(StatusKind.Busy, "Looking for your changes", "This takes a few seconds…");
        try
        {
            var now = await Task.Run(() => CaptureSnapshot.TakeAsync(_folders, _job.MachineView, _stop.Token));
            _changes = await Task.Run(() => _baseline!.Compare(now, _stop.Token));
            ShowReview(shortcuts, _changes);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Problem("The changes could not be read", ex.Message, () => ShowSetup(shortcuts)); }
    }

    internal void ShowReview(string[] shortcuts, CaptureChanges changes)
    {
        _changes = changes;
        Wide();
        Show(_list);
        Fill();
        var more = new ModernButton("Change more settings");
        more.Click += (_, _) => ShowSetup(shortcuts);
        _replace.Visible = changes.Files.Any(f => f.Before == null);
        Footer(_add, more, _replace.With(a => a.Margin = new Padding(S(14), S(7), 0, 0)), _all.With(a => a.Margin = new Padding(S(14), S(7), 0, 0)));
        _busy = false;
        Report(CaptureState.Review, _list.CheckedItems.Count);
    }

    private void Fill()
    {
        if (_changes == null) return;
        var rows = new List<(string Group, string What, string New, string Before, object Change, bool Check, string Tip)>();
        var hidden = 0;
        foreach (var change in _changes.Registry)
        {
            var noise = CaptureNoise.Is(change);
            if (noise && !_all.Checked) { hidden++; continue; }
            var value = change.ExportValue;
            var user = value.Key.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase);
            var parts = value.Key.Split('\\').Skip(2).ToArray();
            var depth = parts.Length > 0 && parts[0].Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            if (parts.Length > depth && parts[depth].ToUpperInvariant() is "MICROSOFT" or "CLASSES" or "POLICIES") depth++;
            depth = Math.Min(depth + 1, parts.Length);
            var here = CaptureNoise.OnlyHere(change, Path.GetFileName(_folders.Profile));
            rows.Add(($"Registry  ·  {(user ? "user" : "computer")}  ·  {string.Join('\\', parts.Take(depth))}",
                string.Join('\\', parts.Skip(depth).Append(value.Name.Length == 0 ? "(Default)" : value.Name)),
                change.After == null ? "(removed)" : (here ? "⚠ path of this Sandbox: " : "") + Readable(change.After.Data), Readable(change.Before?.Data), change,
                !noise && !here && change.After != null, value.Key + "\\" + value.Name));
        }
        // A new folder comes along with its files; list it only when it is empty.
        var filled = _changes.Files.Where(f => f.After is { Folder: false }).SelectMany(f => Parents(f.Item.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var change in _changes.Files)
        {
            var item = change.Item;
            if (item.Folder && change.After != null && filled.Contains(item.Path)) continue;
            var noise = CaptureNoise.Is(change, _folders);
            if (noise && !_all.Checked) { hidden++; continue; }
            var root = _folders.All.OrderByDescending(f => f.Length).FirstOrDefault(f => item.Path.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase)) ?? "";
            if (root.Length == 0) throw new InvalidOperationException($"{item.Path} is outside {string.Join(", ", _folders.All)}");
            var parts = Path.GetRelativePath(root, item.Path).Split('\\');
            var depth = Math.Min(parts[0].Equals("AppData", StringComparison.OrdinalIgnoreCase) ? 3 : 1, parts.Length - 1);
            var user = SandboxCapture.IsUser(change, _folders);
            static string Describe(CapturedFile? file) => file == null ? "" : file.Folder ? "Folder" : $"{file.Size:N0} bytes";
            rows.Add(($"Files  ·  {(user ? "user" : "computer")}  ·  {string.Join('\\', parts.Take(depth).Prepend(user ? "Profile" : Path.GetFileName(root)))}",
                string.Join('\\', parts.Skip(depth)), change.After == null ? "(removed)" : Describe(change.After), Describe(change.Before), change,
                !noise && change.After != null, item.Path));
        }

        _filling = true;
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            _list.Groups.Clear();
            var groups = new Dictionary<string, ListViewGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows.OrderBy(r => r.Group, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.What, StringComparer.OrdinalIgnoreCase).Take(MaxRows))
            {
                if (!groups.TryGetValue(row.Group, out var group)) _list.Groups.Add(groups[row.Group] = group = new ListViewGroup(row.Group));
                _list.Items.Add(new ListViewItem([row.What, Short(row.New), Short(row.Before)], group)
                {
                    Tag = row.Change, Checked = _checked.Contains(row.Change) || row.Check && !_unchecked.Contains(row.Change), ToolTipText = row.Tip
                });
            }
        }
        finally { _list.EndUpdate(); _filling = false; }
        var skipped = (_changes.Skipped > 0 ? $" {_changes.Skipped:N0} items could not be read." : "") +
            (_changes.Unreadable.Count > 0 ? $" Not checked: {string.Join(", ", _changes.Unreadable)}." : "");
        var more = rows.Count > MaxRows ? $" Only the first {MaxRows:N0} are shown." : "";
        if (rows.Count == 0) Head(StatusKind.Info, "No changes found yet", "Some apps save their settings only when you close them. Click Change more settings, close the app and try again." + skipped);
        else Head(StatusKind.Success, "These are your changes", $"Clear what you don't want in the package. Hidden, because Windows does it by itself: {hidden:N0}.{more}{skipped}");
        RefreshAdd();
    }

    private static IEnumerable<string> Parents(string path)
    {
        while (Path.GetDirectoryName(path) is { Length: > 3 } parent) yield return path = parent;
    }

    private static string Short(string text) => text.Length > 200 ? text[..200] + "…" : text;

    /// <summary>Values are kept as .reg text; show them the way people read them.</summary>
    internal static string Readable(string? data)
    {
        if (data is null or "") return "";
        if (data.StartsWith("dword:", StringComparison.OrdinalIgnoreCase) && uint.TryParse(data.AsSpan(6), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number))
            return number.ToString(CultureInfo.InvariantCulture);
        if (data.Length > 1 && data[0] == '"') return data[1..^1].Replace("\\\"", "\"").Replace(@"\\", @"\");
        if (!data.StartsWith("hex(1):", StringComparison.Ordinal) && !data.StartsWith("hex(2):", StringComparison.Ordinal) && !data.StartsWith("hex(7):", StringComparison.Ordinal)) return data;
        try { return System.Text.Encoding.Unicode.GetString(Convert.FromHexString(data[7..].Replace(",", ""))).TrimEnd('\0').Replace("\0", " · "); }
        catch (FormatException) { return data; }
    }

    private void RefreshAdd()
    {
        var count = _list.CheckedItems.Count;
        _add.Text = count == 0 ? "Add to package" : $"Add {count:N0} change{(count == 1 ? "" : "s")} to package";
        _add.Enabled = count > 0;
    }

    private async Task SendAsync()
    {
        var chosen = _list.CheckedItems.Cast<ListViewItem>().Select(i => i.Tag).ToArray();
        var replace = _replace.Checked;
        Enabled = false;
        _busy = true;
        Head(StatusKind.Busy, "Adding your changes", "The files and settings go to IntunePrepTool on your PC…");
        try
        {
            await Task.Run(() => SandboxCapture.Write(_results, chosen.OfType<RegistryChange>(), chosen.OfType<FileChange>(), _folders, _stop.Token, replace));
            _finished = true;
            Compact();
            Show(new Panel());
            Footer();
            Head(StatusKind.Success, "Done", (_job.Chat ? "Go back to the chat to finish." : "Go back to IntunePrepTool on your PC to finish.") + " This Sandbox closes by itself.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Head(StatusKind.Warning, "Not added yet", ex.Message);
            _busy = false;
            Report(CaptureState.Review, _list.CheckedItems.Count);
        }
        finally { Enabled = true; }
    }

    // ---- Window ----

    private void Problem(string title, string text, Action? back = null)
    {
        Report(CaptureState.Problem);
        Head(StatusKind.Danger, title, text);
        var close = new ModernButton("Stop capture");
        close.Click += (_, _) => Close();
        if (back == null) { Footer(close); return; }
        var again = new ModernButton("Back", ButtonVariant.Primary);
        again.Click += (_, _) => back();
        Footer(again, close);
    }

    private void Head(StatusKind kind, string title, string text)
    {
        _icon.Kind = kind;
        _title.Text = title;
        _text.Text = text;
    }

    private void Show(Control content)
    {
        foreach (Control old in _body.Controls)
            if (old != content && old != _list && old != _log) old.Dispose();
        _body.Controls.Clear();
        content.Dock = DockStyle.Fill;
        _body.Controls.Add(content);
    }

    private void Footer(params Control[] buttons)
    {
        _footer.Controls.Clear();
        _footer.Controls.AddRange(buttons);
    }

    /// <summary>Small and on top, in the corner: the app needs the space.</summary>
    private void Compact()
    {
        TopMost = true;
        MinimumSize = Size.Empty;
        _title.MaximumSize = _text.MaximumSize = new Size(S(400), 0);
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, S(1024), S(768));
        ClientSize = new Size(S(490), Math.Min(S(470), area.Height - S(60)));
        Location = new Point(area.Right - Width - S(16), area.Bottom - Height - S(16));
    }

    private void Wide()
    {
        TopMost = false;
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, S(1024), S(768));
        ClientSize = new Size(Math.Min(S(980), area.Width - S(40)), Math.Min(S(680), area.Height - S(70)));
        _title.MaximumSize = _text.MaximumSize = new Size(ClientSize.Width - S(100), 0);
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _steps.Dispose(); _list.Dispose(); _log.Dispose(); _all.Dispose(); _replace.Dispose(); _add.Dispose(); }
        base.Dispose(disposing);
    }
}
