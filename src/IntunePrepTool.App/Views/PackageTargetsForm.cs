using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.App.Views;

/// <summary>Read access to a tenant.</summary>
/// <param name="LocalName">What the tenant is called on this PC.</param>
internal sealed record TenantDirectory(IntuneDirectory Directory, IReadOnlyList<AssignmentFilter> Filters, string? FilterProblem, string? LocalName = null,
    IReadOnlyList<string>? MissingPermissions = null);

/// <summary>
/// The groups of one package: a tenant at the top, once for each of its zones, and Test and Production below it. Every change is saved in the library at once.
/// Reads groups from the tenant, writes nothing to it.
/// </summary>
internal sealed class PackageTargetsForm : DialogForm
{
    /// <summary>One of the two columns.</summary>
    internal sealed class Audience
    {
        public required LibraryAudience Kind { get; init; }
        public ListBox List { get; } = new()
        {
            Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false, Font = Theme.Body, BackColor = Theme.Surface, ForeColor = Theme.Text,
            SelectionMode = SelectionMode.None, HorizontalScrollbar = true
        };
        public Label State { get; } = new() { Dock = DockStyle.Fill, AutoSize = true, Font = Theme.Caption, UseMnemonic = false, Margin = new Padding(0, S(6), 0, S(8)) };
        public ModernButton Edit { get; } = new("Choose groups…", ButtonVariant.Secondary, Icons.People);
        public ModernButton Follow { get; } = new("Same as the package", ButtonVariant.Subtle);
    }

    private readonly LibraryLocation _location;
    private readonly LibraryEntry _entry;
    private readonly LibraryEditing _editing;
    private readonly PackageAppInfo[] _apps;
    private readonly Func<LibraryTenant, CancellationToken, Task<TenantDirectory?>> _connect;
    private readonly Dictionary<Guid, TenantDirectory> _connected = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Label _status = Ui.Secondary("", S(620));
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Top };
    private LibrarySnapshot _library;
    private PackageTenant[] _rows = [];
    private Guid? _tenant, _zone;
    private bool _loading;

    internal readonly ActionTable Tenants = new("Tenants", ("Tenant", 190), ("Zone", 130), ("Test", 190), ("Production", 190)) { Dock = DockStyle.Fill, Margin = Padding.Empty };
    internal readonly ModernComboBox App = new() { AccessibleName = "App" };
    internal readonly Audience[] Audiences = [new() { Kind = LibraryAudience.Test }, new() { Kind = LibraryAudience.Production }];
    internal readonly ModernButton CheckGroups = new("Check groups", ButtonVariant.Secondary, Icons.Refresh);
    /// <summary>Which apps get the groups, and which ones Intune installs for them.</summary>
    internal readonly Label Apps = Ui.Secondary("", S(840));
    internal bool Busy { get; private set; }
    public bool Changed { get; private set; }

    /// <summary>Shows the list of assignments to edit. Null = cancelled.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<string, IReadOnlyList<AppAssignment>, TenantDirectory, IReadOnlyList<AppAssignment>?> AskAssignments { get; set; }

    public PackageTargetsForm(LibraryLocation location, LibrarySnapshot library, LibraryEntry entry, IReadOnlyList<PackageAppInfo> apps,
        LibraryEditing editing, Func<LibraryTenant, CancellationToken, Task<TenantDirectory?>> connect)
    {
        (_location, _library, _entry, _editing, _connect) = (location, library, entry, editing, connect);
        _apps = [.. apps];
        AskAssignments = (title, items, tenant) =>
        {
            using var form = new AssignmentsForm(title, "", items, tenant.Directory, tenant.Filters, tenant.FilterProblem,
                intro: "Saved in the library for a later rollout. Nothing changes in Intune now.");
            return form.ShowDialog(this) == DialogResult.OK ? form.Result : null;
        };
        Text = "Targets & groups  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(900), S(660));
        MinimumSize = new Size(S(760), S(560));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var (type, size) in new[] { (SizeType.AutoSize, 0f), (SizeType.AutoSize, 0f), (SizeType.Percent, 42f), (SizeType.AutoSize, 0f), (SizeType.Percent, 58f), (SizeType.AutoSize, 0f) })
            layout.RowStyles.Add(new(type, size));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text(entry.Name, Theme.Title, Theme.Text, S(840)).With(l => l.UseMnemonic = false));
        intro.Controls.Add(Ui.Secondary((entry.Organization is { } owner ? $"Only for tenants of {owner}. " : "Shared package. ") +
            "Choose who gets it for Test and for Production, for each zone of a tenant. This changes nothing in Intune. " +
            "When you promote a version, these groups get it, it supersedes older versions, and those lose their assignments for these groups.", S(840)).With(l => { l.UseMnemonic = false; l.Margin = new Padding(0, S(4), 0, S(12)); }));
        layout.Controls.Add(intro, 0, 0);
        layout.Controls.Add(_message, 0, 1);
        var top = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(8)), Margin = new Padding(0, 0, 0, S(12)) };
        top.Controls.Add(Tenants);
        layout.Controls.Add(top, 0, 2);

        var multi = Ui.Stack();
        multi.Margin = new Padding(0, 0, 0, S(10));
        var choice = Ui.Row();
        choice.Margin = new Padding(0, 0, 0, S(4));
        choice.Controls.Add(new Label { Text = "App", AutoSize = true, Font = Theme.BodyStrong, ForeColor = Theme.Text, Margin = new Padding(0, S(7), S(10), 0) });
        App.Width = S(420);
        App.Items.AddRange(["The package", .. _apps.Select(a => (object)(NeededBy(a).Length == 0 ? $"Only {a.Name}" : $"{a.Name}  ·  dependency"))]);
        App.SelectedIndex = 0;
        choice.Controls.Add(App);
        multi.Controls.Add(choice);
        multi.Controls.Add(Apps.With(l => { l.UseMnemonic = false; l.Margin = Padding.Empty; }));
        Apps.Text = Explain(_apps);
        multi.Visible = _apps.Length > 1;
        layout.Controls.Add(multi, 0, 3);

        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        columns.RowStyles.Add(new(SizeType.Percent, 100));
        foreach (var audience in Audiences)
        {
            columns.ColumnStyles.Add(new(SizeType.Percent, 50));
            var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(16), S(12), S(16), S(10)), Margin = new Padding(audience.Kind == LibraryAudience.Test ? 0 : S(6), 0, audience.Kind == LibraryAudience.Test ? S(6) : 0, 0) };
            var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Color.Transparent };
            body.ColumnStyles.Add(new(SizeType.Percent, 100));
            foreach (var type in new[] { SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize }) body.RowStyles.Add(new(type, 100));
            body.Controls.Add(Ui.Section(audience.Kind.ToString()), 0, 0);
            body.Controls.Add(audience.List, 0, 1);
            body.Controls.Add(audience.State, 0, 2);
            var buttons = Ui.Row();
            buttons.Controls.AddRange([audience.Edit, audience.Follow]);
            body.Controls.Add(buttons, 0, 3);
            card.Controls.Add(body);
            columns.Controls.Add(card, (int)audience.Kind, 0);
            audience.List.AccessibleName = audience.Edit.AccessibleName = $"{audience.Kind} groups";
            audience.Edit.Click += async (_, _) => await EditAsync(audience);
            audience.Follow.Click += async (_, _) => await SaveAsync(writer => LibraryTargets.Follow(_location, _entry.PackageId, _tenant!.Value, _zone, audience.Kind, AppKey!, writer));
        }
        layout.Controls.Add(columns, 0, 4);

        var close = new ModernButton("Close") { DialogResult = DialogResult.OK };
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, S(12), 0, 0) };
        footer.ColumnStyles.Add(new(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.Controls.Add(_status.With(l => { l.Anchor = AnchorStyles.Left; l.UseMnemonic = false; }), 0, 0);
        footer.Controls.Add(CheckGroups.With(b => b.Margin = new Padding(0, 0, S(8), 0)), 1, 0);
        footer.Controls.Add(close, 2, 0);
        layout.Controls.Add(footer, 0, 5);
        CancelButton = close;

        Tenants.RowPicked += () =>
        {
            if (_loading) return;
            (_tenant, _zone) = (_rows[Tenants.Index].Tenant.TenantId, _rows[Tenants.Index].ZoneId);
            _message.Visible = false;
            ShowSelection();
        };
        App.SelectedIndexChanged += (_, _) => ShowSelection();
        CheckGroups.Click += async (_, _) => await CheckAsync();
        _editing.Changed += ShowSelection;
        Fill();
    }

    private string? AppKey => App.SelectedIndex > 0 ? _apps[App.SelectedIndex - 1].Key : null;
    private LibraryTargetSet? Current(PackageTenant row, LibraryAudience audience, string? key) => key is null
        ? LibraryTargets.Find(_library, _entry.PackageId, row.Tenant.TenantId, row.ZoneId, audience, null)
        : LibraryTargets.Effective(_library, _entry.PackageId, row.Tenant.TenantId, row.ZoneId, audience, _apps, key);
    private string[] NeededBy(PackageAppInfo app) => [.. LibraryTargets.NeededBy(_apps, app.Key).Select(a => a.Name)];

    /// <summary>One or two lines: the last app of every chain gets the groups.</summary>
    internal static string Explain(IReadOnlyList<PackageAppInfo> apps)
    {
        var last = LibraryTargets.Last(apps);
        var first = apps.Except(last).ToArray();
        static string List(IEnumerable<PackageAppInfo> some) => string.Join(", ", some.Select(a => a.Name));
        return first.Length == 0 ? "Every app gets the groups: no app depends on another one."
            : $"{List(last)} {(last.Count == 1 ? "gets" : "get")} the groups. Intune installs {List(first)} first, as a dependency, so {(first.Length == 1 ? "that app needs" : "those apps need")} no assignment.";
    }
    private PackageTenant? Selected => _rows.FirstOrDefault(r => r.Tenant.TenantId == _tenant && r.ZoneId == _zone);
    private string? NameOf(Guid? zone) => _library.Zones.FirstOrDefault(z => z.ZoneId == zone)?.Name;

    private void Fill()
    {
        _loading = true;
        try
        {
            _rows = [.. LibraryTargets.Tenants(_library, _entry.PackageId)];
            var index = Array.FindIndex(_rows, r => r.Tenant.TenantId == _tenant && r.ZoneId == _zone);
            if (index < 0) index = _rows.Length > 0 ? 0 : -1;
            (_tenant, _zone) = index < 0 ? default((Guid?, Guid?)) : (_rows[index].Tenant.TenantId, _rows[index].ZoneId);
            Tenants.Reload(_rows.Select(r => new[] { r.Tenant.Name, NameOf(r.ZoneId) ?? "—",
                r.OwnVariant is not null ? "Own variant" : Summary(r, LibraryAudience.Test), r.OwnVariant is null ? Summary(r, LibraryAudience.Production) : "" }), index);
        }
        finally { _loading = false; }
        if (_rows.Length == 0)
            _message.Show(StatusKind.Info, "No tenants for this package yet", _entry.Organization is { } owner
                ? $"Choose {owner} as the organization of a tenant in Settings → Tenant zones." : "Add tenants to the library in Settings → Tenant zones.");
        ShowSelection();
    }

    private string Summary(PackageTenant row, LibraryAudience audience)
    {
        var sets = _library.Targets.Where(t => t.PackageId == _entry.PackageId && t.TenantId == row.Tenant.TenantId && t.ZoneId == row.ZoneId && t.Audience == audience).ToArray();
        if (sets.Length == 0) return "—";
        var blockers = LibraryTargets.Blockers(_library, _entry.PackageId, row.Tenant.TenantId, row.ZoneId, audience, _apps);
        if (blockers.Count > 0) return "Blocked";
        var count = sets.SelectMany(s => s.Items).Where(a => !a.Exclude).Select(a => a.TargetText).Distinct().Count();
        return $"{count} {(count == 1 ? "target" : "targets")}";
    }

    private void ShowSelection()
    {
        if (IsDisposed || _loading) return;
        var row = Selected;
        var write = !Busy && row is { OwnVariant: null } && (_location.Mode == LibraryMode.Local || _editing.CanSave(_location));
        App.Enabled = row != null;
        CheckGroups.Enabled = write && _library.Targets.Any(t => t.PackageId == _entry.PackageId && t.TenantId == _tenant);
        foreach (var audience in Audiences)
        {
            audience.List.Items.Clear();
            audience.Edit.Enabled = write;
            audience.Follow.Visible = false;
            audience.State.Text = "";
            if (row == null) continue;
            if (row.OwnVariant is { } variant)
            {
                audience.State.ForeColor = Theme.TextSecondary;
                audience.State.Text = $"{row.Tenant.Organization} has its own variant: {variant}. Choose the groups there.";
                continue;
            }
            var own = LibraryTargets.Find(_library, _entry.PackageId, row.Tenant.TenantId, row.ZoneId, audience.Kind, AppKey);
            var set = Current(row, audience.Kind, AppKey);
            audience.List.Items.AddRange([.. (set?.Items ?? []).Select(a => (object)(a.Description + (IsMissing(set!, a) ? "  (no longer in the tenant)" : "")))]);
            if (set is { Items.Length: 0 }) audience.List.Items.Add("No assignment for this app");
            audience.Follow.Visible = AppKey != null && own != null;
            audience.Follow.Enabled = write;
            var dependency = AppKey is { } chosen ? NeededBy(_apps.First(a => a.Key == chosen)) : [];
            audience.Follow.Text = dependency.Length > 0 ? "Remove its own groups" : "Same as the package";
            if (dependency.Length > 0 && own is null)
            {
                audience.Edit.Enabled = false;
                audience.State.ForeColor = Theme.TextSecondary;
                audience.State.Text = $"No assignment needed. Intune installs it for {string.Join(" and ", dependency)}.";
                continue;
            }
            var blockers = LibraryTargets.Blockers(_library, _entry.PackageId, row.Tenant.TenantId, row.ZoneId, audience.Kind, _apps, AppKey);
            var empty = _library.Targets.All(t => t.PackageId != _entry.PackageId || t.TenantId != row.Tenant.TenantId || t.ZoneId != row.ZoneId || t.Audience != audience.Kind);
            var noneHere = AppKey != null && set is { Items.Length: 0 };
            audience.State.ForeColor = empty || noneHere || blockers.Count == 0 ? Theme.TextSecondary : Theme.Danger;
            audience.State.Text = empty ? "Nothing chosen yet." : noneHere ? "Only this app is left out." : blockers.Count > 0 ? string.Join("\n", blockers) :
                (dependency.Length > 0 ? "Not needed: this app is a dependency. " : AppKey != null && own == null ? "Same as the package. " : "") + (set?.CheckedUtc is { } at ? $"Found in the tenant on {at.ToLocalTime():g}." : "Not checked in the tenant yet.");
        }
        _status.Text = Busy ? "One moment…" : row is { OwnVariant: null } && !write ? "Read-only. Choose Edit library in the Package Library to make changes." : "Every change is saved in the library at once.";
    }

    private static bool IsMissing(LibraryTargetSet set, AppAssignment item) =>
        set.Missing is { } missing && (item.GroupId is { } group && missing.Contains(group) || item.FilterId is { } filter && missing.Contains(filter));

    private async Task EditAsync(Audience audience)
    {
        if (Selected is not { } row) return;
        var key = AppKey;
        TenantDirectory? directory = null;
        await RunAsync("Not connected", async () => directory = await ConnectAsync(row.Tenant));
        if (directory == null || IsDisposed) return;
        var current = Current(row, audience.Kind, key)?.Items ?? [];
        var title = $"{audience.Kind} of {(key == null ? _entry.Name : _apps.First(a => a.Key == key).Name)} in {row.Tenant.Name}" + (NameOf(row.ZoneId) is { } zone ? $"  ·  {zone}" : "");
        if (AskAssignments(title, current, directory) is not { } items) return;
        await RunAsync("Not saved", async () =>
        {
            var set = new LibraryTargetSet(_entry.PackageId, row.Tenant.TenantId, audience.Kind, key, [.. items], ZoneId: row.ZoneId);
            // Asked again right away: the list can hold a group from before that is gone now.
            var saved = (await LibraryTargets.CheckAsync([set], directory.Directory, _lifetime.Token))[0];
            _library = await Task.Run(() => LibraryTargets.Set(_location, saved, _editing.For(_location)));
            Changed = true;
        });
    }

    private async Task CheckAsync()
    {
        if (Selected is not { } row) return;
        await RunAsync("The groups were not checked", async () =>
        {
            if (await ConnectAsync(row.Tenant) is not { } directory) return;
            var before = _library.Targets.Where(t => t.PackageId == _entry.PackageId && t.TenantId == row.Tenant.TenantId).ToArray();
            var after = await LibraryTargets.CheckAsync(before, directory.Directory, _lifetime.Token);
            _library = await Task.Run(() => LibraryTargets.SaveCheck(_location, before, after, _editing.For(_location)));
            Changed = true;
        });
    }

    private Task SaveAsync(Func<LibraryWriter?, LibrarySnapshot> change) => RunAsync("Not saved", async () =>
    {
        _library = await Task.Run(() => change(_editing.For(_location)));
        Changed = true;
    });

    private async Task<TenantDirectory?> ConnectAsync(LibraryTenant tenant)
    {
        if (_connected.TryGetValue(tenant.TenantId, out var known)) return known;
        if (await _connect(tenant, _lifetime.Token) is { } directory) return _connected[tenant.TenantId] = directory;
        _message.Show(StatusKind.Info, $"{tenant.Name} is not on this PC", "Add the tenant in Settings → Tenants to search its groups. You can see what was chosen on another PC.");
        return null;
    }

    private async Task RunAsync(string failure, Func<Task> work)
    {
        if (Busy) return;
        Busy = true;
        _message.Visible = false;
        ShowSelection();
        try { await work(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is LibraryStorageException or GraphException or HttpRequestException or InvalidOperationException or OperationCanceledException
                                       or Microsoft.Identity.Client.MsalException or System.Security.Cryptography.CryptographicException)
        {
            // A token can expire while the window is open: connect again next time.
            if (ex is GraphException && _tenant is { } id) _connected.Remove(id);
            if (!IsDisposed) _message.Show(StatusKind.Danger, failure, ex is GraphException { Status: System.Net.HttpStatusCode.Forbidden } ? ex.Message + " Use Tenants → Update permissions." : ex.Message);
        }
        finally { Busy = false; }
        if (!IsDisposed && !_lifetime.IsCancellationRequested) Fill();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_lifetime.IsCancellationRequested)
        {
            _editing.Changed -= ShowSelection;
            _lifetime.Cancel();
        }
        base.Dispose(disposing);
    }
}
