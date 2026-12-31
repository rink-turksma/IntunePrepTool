using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.App.Views;

/// <summary>The assignments of one Win32 app for one tenant: list with Add, Edit and Remove.</summary>
internal sealed class AssignmentsForm : DialogForm
{
    private readonly IntuneDirectory _directory;
    private readonly IReadOnlyList<AssignmentFilter> _filters;
    private readonly string? _filterProblem;
    private readonly List<AppAssignment> _items;
    private readonly ListBox _list = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false, Font = Theme.Body,
        BackColor = Theme.Surface, ForeColor = Theme.Text, ItemHeight = S(28), DrawMode = DrawMode.OwnerDrawFixed, AccessibleName = "Assignments"
    };
    private readonly ModernButton _edit = new("Edit…", ButtonVariant.Secondary);
    private readonly ModernButton _remove = new("Remove", ButtonVariant.Subtle, Icons.Delete);

    public IReadOnlyList<AppAssignment> Result => _items;

    public AssignmentsForm(string appName, string tenantName, IReadOnlyList<AppAssignment> current, IntuneDirectory directory,
        IReadOnlyList<AssignmentFilter> filters, string? filterProblem, bool inIntune = false, string? intro = null)
    {
        _directory = directory;
        _filters = filters;
        _filterProblem = filterProblem;
        _items = current.Select(a => a.Clone()).ToList();
        Text = "Assignments  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(860), S(520));
        MinimumSize = new Size(S(700), S(420));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var heading = Ui.Stack();
        heading.Controls.Add(Ui.Text(intro is null ? $"Assignments of {appName}" : appName, Theme.Title, Theme.Text, S(800)).With(l => l.UseMnemonic = false));
        heading.Controls.Add(Ui.Secondary((intro is not null ? intro + " " : inIntune ? $"The current assignments in {tenantName}. Nothing changes until you save. "
                                            : $"Set in {tenantName} after each upload, and saved in the package for the next upload to this tenant. ") +
                                        "Device groups and all devices can use a device filter.", S(800)).With(l => l.Margin = new Padding(0, S(4), 0, S(10))));
        layout.Controls.Add(heading, 0, 0);

        var add = new ModernButton("Add assignment…", ButtonVariant.Primary, Icons.Add);
        var bar = Ui.Row(S(8));
        bar.Controls.AddRange([add, _edit.With(b => b.Margin = new Padding(S(8), 0, 0, 0)), _remove.With(b => b.Margin = new Padding(S(8), 0, 0, 0))]);
        layout.Controls.Add(bar, 0, 1);

        var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(6)) };
        card.Controls.Add(_list);
        layout.Controls.Add(card, 0, 2);

        var ok = new ModernButton(inIntune ? "Save in Intune…" : "Apply", ButtonVariant.Primary);
        var cancel = new ModernButton("Cancel");
        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(12), 0, 0) };
        footer.Controls.Add(cancel);
        footer.Controls.Add(ok.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        layout.Controls.Add(footer, 0, 3);

        _list.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var selected = (e.State & DrawItemState.Selected) != 0;
            using var back = new SolidBrush(selected ? Theme.AccentSubtle : Theme.Surface);
            e.Graphics.FillRectangle(back, e.Bounds);
            var item = _items[e.Index];
            TextRenderer.DrawText(e.Graphics, item.Description, Theme.Body, Rectangle.Inflate(e.Bounds, -S(8), 0),
                item.Exclude ? Theme.Danger : Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
        };
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.DoubleClick += (_, _) => Edit();
        add.Click += (_, _) =>
        {
            using var editor = new AssignmentEditForm(new AppAssignment(), _directory, _filters, _filterProblem);
            if (editor.ShowDialog(this) != DialogResult.OK) return;
            _items.Add(editor.Result);
            Fill(_items.Count - 1);
        };
        _edit.Click += (_, _) => Edit();
        _remove.Click += (_, _) =>
        {
            if (_list.SelectedIndex < 0) return;
            _items.RemoveAt(_list.SelectedIndex);
            Fill(Math.Min(_list.SelectedIndex, _items.Count - 1));
        };
        ok.Click += (_, _) => DialogResult = DialogResult.OK;
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        Fill(0);
    }

    private void Edit()
    {
        if (_list.SelectedIndex < 0 || _items[_list.SelectedIndex].IsUnknownTarget) return;
        var index = _list.SelectedIndex;
        using var editor = new AssignmentEditForm(_items[index], _directory, _filters, _filterProblem);
        if (editor.ShowDialog(this) != DialogResult.OK) return;
        _items[index] = editor.Result;
        Fill(index);
    }

    private void Fill(int select)
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var item in _items) _list.Items.Add(item.Description);
        _list.EndUpdate();
        if (select >= 0 && select < _items.Count) _list.SelectedIndex = select;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        _remove.Enabled = _list.SelectedIndex >= 0;
        _edit.Enabled = _remove.Enabled && !_items[_list.SelectedIndex].IsUnknownTarget;
    }
}

/// <summary>
/// One assignment. First choose Devices or Users; the list then starts with "All devices" / "All users" followed by
/// the Entra groups of the tenant (search by name). Include or exclude, and for devices an optional device filter
/// (shown above the list so it is always visible).
/// </summary>
internal sealed class AssignmentEditForm : DialogForm
{
    /// <summary>A row in the target list: the built-in "All devices/users" target, or an Entra group.</summary>
    private sealed record TargetItem(EntraGroup? Group, bool Devices)
    {
        public bool IsAll => Group is null;

        public override string ToString() => Group is null
            ? Devices ? "★ All devices   (every Intune-managed device)" : "★ All users   (all licensed users)"
            : $"{Group.DisplayName}    ({Group.Kind})";
    }

    private sealed record NoFilter
    {
        public override string ToString() => "(no filter)";
    }

    private readonly IntuneDirectory _directory;
    private readonly ModernComboBox _intent = new() { Width = S(250) };
    private readonly ModernRadioButton _devices = new() { Text = "Devices", AutoSize = true, Checked = true };
    private readonly ModernRadioButton _users = new() { Text = "Users", AutoSize = true, Margin = new Padding(S(16), S(3), 0, 0) };
    private readonly ModernRadioButton _include = new() { Text = "Include", AutoSize = true, Checked = true };
    private readonly ModernRadioButton _exclude = new() { Text = "Exclude", AutoSize = true, Margin = new Padding(S(16), S(3), 0, 0) };
    private readonly ModernComboBox _filter = new() { Width = S(380) };
    private readonly ModernComboBox _filterMode = new() { Width = S(220) };
    private readonly Label _filterInfo = Ui.Caption(string.Empty, S(700));
    private readonly ModernComboBox _notifications = new() { Width = S(380) };
    private readonly ModernButton _more = new("Schedule, restart, download…", ButtonVariant.Secondary);
    private readonly TextBox _search;
    private readonly ModernButton _find = new("Search groups", ButtonVariant.Secondary, Icons.Search);
    private readonly ListBox _list = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false, Font = Theme.Body,
        BackColor = Theme.Surface, ForeColor = Theme.Text, ItemHeight = S(26), DrawMode = DrawMode.OwnerDrawFixed, AccessibleName = "Targets"
    };
    private readonly Label _state = Ui.Caption(string.Empty, S(700));
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Top };
    private readonly Control _filterRow;
    private readonly int _filterCount;
    private readonly bool _userFilter;
    private List<EntraGroup> _groups = [];
    private CancellationTokenSource? _searchCts;

    public AppAssignment Result { get; private set; }

    public AssignmentEditForm(AppAssignment value, IntuneDirectory directory, IReadOnlyList<AssignmentFilter> filters, string? filterProblem)
    {
        _directory = directory;
        // A filter that could not be loaded stays available, so an edit doesn't drop it.
        if (value.FilterId is { } filterId && filters.All(f => f.Id != filterId))
            filters = [.. filters, new AssignmentFilter(filterId, value.FilterName ?? filterId, null)];
        _filterCount = filters.Count;
        _userFilter = value.HasIntuneFilter;
        Result = value.Clone();
        Text = "Assignment  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(780), S(720));
        MinimumSize = new Size(S(700), S(600));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        _intent.Items.AddRange(["Required", "Available", "Uninstall"]);
        _filterMode.Items.AddRange(["Include filtered devices", "Exclude filtered devices"]);
        _notifications.Items.AddRange(["Show all toast notifications", "Show only restart notifications", "Hide all toast notifications"]);
        _filter.Items.Add(new NoFilter());
        foreach (var filter in filters) _filter.Items.Add(filter);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 8; i++) layout.RowStyles.Add(new RowStyle(i == 5 ? SizeType.Percent : SizeType.AutoSize, 100));
        Controls.Add(layout);

        // 0: type + devices/users + include/exclude
        var top = new TableLayoutPanel
        {
            ColumnCount = 3, RowCount = 1, Dock = DockStyle.Top, AutoSize = true,
            Margin = new Padding(0, 0, 0, S(6))
        };
        foreach (var width in new[] { 36f, 32f, 32f })
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, width));
        top.Controls.Add(Ui.Field("Assignment type", _intent, null, S(200)), 0, 0);
        top.Controls.Add(Options("Assign to", _devices, _users), 1, 0);
        top.Controls.Add(Options("Mode", _include, _exclude), 2, 0);
        layout.Controls.Add(top, 0, 0);

        static Control Options(string heading, ModernRadioButton first, ModernRadioButton second)
        {
            var group = Ui.Stack(S(14));
            group.Controls.Add(Ui.Text(heading, Theme.BodyStrong, Theme.Text));
            var choices = Ui.Row();
            first.Margin = new Padding(0, S(5), 0, 0);
            second.Margin = new Padding(S(12), S(5), 0, 0);
            choices.Controls.AddRange([first, second]);
            group.Controls.Add(choices);
            return group;
        }

        // 1: device filter (devices only)
        var filterInputs = Ui.Row();
        filterInputs.Controls.Add(_filter);
        filterInputs.Controls.Add(_filterMode.With(c => c.Margin = new Padding(S(10), 0, 0, S(4))));
        var filterStack = Ui.Stack();
        filterStack.Controls.Add(filterInputs);
        filterStack.Controls.Add(_filterInfo);
        _filterRow = Ui.Field("Device filter", filterStack, null, S(720));
        layout.Controls.Add(_filterRow, 0, 1);
        _filterInfo.Text = filterProblem ?? (filters.Count == 0
            ? "No Windows device filters in this tenant (Intune → Tenant administration → Filters)."
            : $"{filters.Count} Windows device filter(s). A filter applies to All devices and to device groups.");
        if (filterProblem is not null) _filterInfo.ForeColor = Theme.Danger;

        // 2: notifications
        var notify = Ui.Row();
        notify.Controls.Add(_notifications);
        notify.Controls.Add(_more.With(b => b.Margin = new Padding(S(10), 0, 0, S(4))));
        layout.Controls.Add(Ui.Field("End user notifications", notify, null, S(720)), 0, 2);

        // 3: section title, 4: search
        layout.Controls.Add(Ui.Section("Target").With(l => l.Margin = new Padding(0, S(6), 0, S(4))), 0, 3);
        var searchFrame = InputFrame.ForText(out _search, placeholder: "Search Entra groups by name (starts with)…");
        searchFrame.Width = S(460);
        var searchRow = Ui.Row(S(6));
        searchRow.Controls.Add(searchFrame);
        searchRow.Controls.Add(_find.With(b => b.Margin = new Padding(S(8), 0, 0, 0)));
        layout.Controls.Add(searchRow, 0, 4);

        // 5: list (fills), 6: state + message, 7: footer
        var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(4)) };
        card.Controls.Add(_list);
        layout.Controls.Add(card, 0, 5);
        var info = Ui.Stack();
        info.Controls.Add(_state.With(l => l.Margin = new Padding(0, S(6), 0, S(4))));
        info.Controls.Add(_message);
        layout.Controls.Add(info, 0, 6);
        var ok = new ModernButton("OK", ButtonVariant.Primary);
        var cancel = new ModernButton("Cancel");
        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(10), 0, 0) };
        footer.Controls.Add(cancel);
        footer.Controls.Add(ok.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        layout.Controls.Add(footer, 0, 7);

        // Current value
        _intent.SelectedIndex = (int)value.Intent;
        _users.Checked = value.Target is AssignmentTargetKind.UserGroup or AssignmentTargetKind.AllUsers;
        _devices.Checked = !_users.Checked;
        _exclude.Checked = value.Exclude;
        _include.Checked = !value.Exclude;
        _filterMode.SelectedIndex = (int)value.FilterMode;
        _notifications.SelectedIndex = (int)value.Notifications;
        _filter.SelectedItem = filters.FirstOrDefault(f => f.Id == value.FilterId) is { } current ? current : _filter.Items[0];
        if (value.GroupId is not null) _groups = [new EntraGroup(value.GroupId, value.GroupName ?? value.GroupId, null, false, true, false)];
        FillList(selectAll: !value.IsGroup, selectGroupId: value.GroupId);

        _list.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var item = (TargetItem)_list.Items[e.Index];
            var selected = (e.State & DrawItemState.Selected) != 0;
            using var back = new SolidBrush(selected ? Theme.AccentSubtle : Theme.Surface);
            e.Graphics.FillRectangle(back, e.Bounds);
            TextRenderer.DrawText(e.Graphics, item.ToString(), item.IsAll ? Theme.BodyStrong : Theme.Body, Rectangle.Inflate(e.Bounds, -S(8), 0),
                item.IsAll ? Theme.Accent : Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
        };
        _devices.CheckedChanged += (_, _) => FillList(selectAll: (_list.SelectedItem as TargetItem)?.IsAll ?? true, selectGroupId: (_list.SelectedItem as TargetItem)?.Group?.Id);
        _include.CheckedChanged += (_, _) => UpdateState();
        _list.SelectedIndexChanged += (_, _) => UpdateState();
        _filter.SelectedIndexChanged += (_, _) => UpdateState();
        _intent.SelectedIndexChanged += (_, _) => UpdateState();
        _filterMode.SelectedIndexChanged += (_, _) => UpdateState();
        _more.Click += (_, _) =>
        {
            var draft = Result.Clone();
            draft.Intent = (AssignmentIntent)Math.Max(0, _intent.SelectedIndex);
            draft.Exclude = false;
            draft.FitIntent();
            using var more = new AssignmentSettingsForm(draft);
            if (more.ShowDialog(this) == DialogResult.OK) Result = more.Result;
            UpdateState();
        };
        _find.Click += async (_, _) => await SearchAsync();
        _search.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await SearchAsync();
        };
        ok.Click += (_, _) => Accept();
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        CancelButton = cancel;
        FormClosed += (_, _) => _searchCts?.Cancel();
        Shown += async (_, _) =>
        {
            UpdateState();
            await SearchAsync();
        };
    }

    private TargetItem? Selected => _list.SelectedItem as TargetItem;

    private void FillList(bool selectAll, string? selectGroupId)
    {
        var devices = _devices.Checked;
        _list.BeginUpdate();
        _list.Items.Clear();
        _list.Items.Add(new TargetItem(null, devices));
        foreach (var group in _groups) _list.Items.Add(new TargetItem(group, devices));
        _list.EndUpdate();
        var match = selectGroupId is null ? null : _list.Items.Cast<TargetItem>().FirstOrDefault(i => i.Group?.Id == selectGroupId);
        if (match is not null) _list.SelectedItem = match;
        else if (selectAll) _list.SelectedIndex = 0;
        UpdateState();
    }

    private void UpdateState()
    {
        _message.Visible = false; // a previous validation message no longer applies after a change
        var devices = _devices.Checked;
        var all = Selected?.IsAll == true;
        // "All devices/users" cannot be excluded.
        _exclude.Enabled = !all;
        _more.Enabled = !_exclude.Checked;
        if (all && _exclude.Checked) _include.Checked = true;
        _filterRow.Visible = devices || _userFilter;
        var canFilter = _filterRow.Visible && !_exclude.Checked && _filterCount > 0;
        _filter.Enabled = canFilter;
        if (!canFilter) _filter.SelectedIndex = 0;
        _filterMode.Enabled = canFilter && _filter.SelectedItem is AssignmentFilter;
        if (Selected is { } item)
            _state.Text = $"Selected: {(item.IsAll ? devices ? "All devices" : "All users" : item.Group!.DisplayName)}" +
                          (_filter.SelectedItem is AssignmentFilter f ? $" · filter {(_filterMode.SelectedIndex == 0 ? "include" : "exclude")}: {f.DisplayName}" : string.Empty);
    }

    private async Task SearchAsync()
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var keep = Selected;
        _find.Enabled = false;
        _state.Text = "Searching Entra groups…";
        try
        {
            var groups = await _directory.SearchGroupsAsync(_search.Text, cts.Token);
            if (cts.IsCancellationRequested || IsDisposed) return;
            // Keep the chosen group in the list even when the new search does not return it.
            if (keep?.Group is { } chosen && groups.All(g => g.Id != chosen.Id)) groups = [chosen, .. groups];
            _groups = groups.ToList();
            FillList(selectAll: keep is null || keep.IsAll, selectGroupId: keep?.Group?.Id);
            _state.Text = (groups.Count == 0 ? "No groups found." : $"{groups.Count} group(s){(groups.Count >= 100 ? " (first 100; type more of the name)" : string.Empty)}.")
                          + "  " + _state.Text;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is GraphException or HttpRequestException)
        {
            _state.Text = "Searching groups failed: " + ex.Message +
                          (ex is GraphException { Status: System.Net.HttpStatusCode.Forbidden } ? " Use Tenants → Update permissions." : string.Empty);
        }
        finally
        {
            if (!IsDisposed) _find.Enabled = true;
        }
    }

    private void Accept()
    {
        var devices = _devices.Checked;
        var item = Selected;
        if (item is null)
        {
            _message.Show(StatusKind.Danger, "Choose a target", devices ? "Select All devices or a device group." : "Select All users or a user group.");
            return;
        }
        var result = new AppAssignment
        {
            Intent = (AssignmentIntent)Math.Max(0, _intent.SelectedIndex),
            Target = item.IsAll
                ? devices ? AssignmentTargetKind.AllDevices : AssignmentTargetKind.AllUsers
                : devices ? AssignmentTargetKind.DeviceGroup : AssignmentTargetKind.UserGroup,
            GroupId = item.Group?.Id,
            GroupName = item.Group?.DisplayName,
            Exclude = !item.IsAll && _exclude.Checked,
            Notifications = (AssignmentNotifications)Math.Max(0, _notifications.SelectedIndex),
            FilterMode = (AssignmentFilterMode)Math.Max(0, _filterMode.SelectedIndex),
            Source = Result.Source,
            Edited = Result.Source is not null,
            Foreground = Result.Foreground, DeviceTime = Result.DeviceTime, AvailableFrom = Result.AvailableFrom, Deadline = Result.Deadline,
            RestartGrace = Result.RestartGrace, RestartCountdown = Result.RestartCountdown, RestartSnooze = Result.RestartSnooze
        };
        result.FitIntent();
        if (_filter.SelectedItem is AssignmentFilter filter && result.CanUseFilter)
        {
            result.FilterId = filter.Id;
            result.FilterName = filter.DisplayName;
        }
        var errors = result.Validate().ToList();
        if (errors.Count > 0)
        {
            _message.Show(StatusKind.Danger, "Check the assignment", string.Join(Environment.NewLine, errors));
            return;
        }
        Result = result;
        DialogResult = DialogResult.OK;
    }
}
