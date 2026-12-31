using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Zones of the package library: their order on the left, the organization and the zones of every tenant on the right.
/// Each change is saved at once. Nothing here changes Intune.
/// </summary>
internal sealed class TenantZonesView : AppView
{
    private const string None = "None";

    /// <param name="Known">In the library already.</param>
    /// <param name="Here">This PC has an app registration for it.</param>
    private sealed record Row(Guid Id, string Name, string? Organization, IReadOnlyList<Guid> Zones, bool Known, bool Here);

    private readonly LibraryLocation? _location;
    private readonly LibraryEditing _editing;
    private readonly Func<IReadOnlyList<Tenant>> _tenants;
    private readonly Func<IReadOnlyList<Customer>> _customers;
    private readonly InfoBar _message = new() { Visible = false };
    private readonly Label _status = Ui.Secondary("");
    private readonly TableLayoutPanel _page = new() { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, BackColor = Color.Transparent, Margin = Padding.Empty };
    private LibrarySnapshot? _snapshot;
    private Row[] _rows = [];
    private Guid? _zone, _tenant;
    private bool _loading;
    private ModernButton? _edit;

    internal readonly ActionTable Zones = new("Zones", ("Zone", 190), ("Tenants", 80)) { Dock = DockStyle.Fill, Margin = Padding.Empty };
    internal readonly ActionTable Tenants = new("Tenants", ("Tenant", 190), ("Organization", 150), ("Zones", 140)) { Dock = DockStyle.Fill, Margin = Padding.Empty };
    internal readonly TextBox ZoneName;
    internal readonly ModernButton Add = new("Add", ButtonVariant.Primary, Icons.Add);
    internal readonly ModernButton Rename = new("Rename");
    internal readonly ModernButton Up = new(string.Empty, ButtonVariant.Secondary, Icons.Up) { AccessibleName = "Move up" };
    internal readonly ModernButton Down = new(string.Empty, ButtonVariant.Secondary, Icons.Down) { AccessibleName = "Move down" };
    internal readonly ModernButton Delete = new("Delete", ButtonVariant.Subtle, Icons.Delete);
    internal readonly ModernComboBox Organization = new() { AccessibleName = "Organization of the tenant" };
    /// <summary>One box per zone: a tenant can be in several.</summary>
    internal readonly FlowLayoutPanel ZoneList = new()
    {
        AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Top, Height = S(88), BackColor = Color.Transparent, AccessibleName = "Zones of the tenant"
    };
    internal ModernCheckBox[] ZoneChecks => [.. ZoneList.Controls.OfType<ModernCheckBox>()];
    internal readonly ModernButton Forget = new("Remove from library", ButtonVariant.Subtle, Icons.Delete);
    internal bool Busy { get; private set; }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<string, string, bool> ConfirmForget { get; init; } = (question, text) =>
        MessageBox.Show(text, question, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;

    public override string Title => "Tenant zones";
    public override string Subtitle => "Group the tenants that get packages together. A tenant can be in more than one zone, with its own groups in each. Changes here do not change anything in Intune.";
    public override string NavKey => "tenant-zones";

    internal TenantZonesView(LibraryLocation? location, LibraryEditing editing, Func<IReadOnlyList<Tenant>> tenants,
        Func<IReadOnlyList<Customer>> customers, Action settings)
    {
        (_location, _editing, _tenants, _customers) = (location, editing, tenants, customers);
        _editing.Changed += ShowState;
        _page.ColumnStyles.Add(new(SizeType.Absolute, S(300)));
        _page.ColumnStyles.Add(new(SizeType.Percent, 100));
        _page.RowStyles.Add(new(SizeType.AutoSize));
        _page.RowStyles.Add(new(SizeType.AutoSize));
        _page.RowStyles.Add(new(SizeType.Percent, 100));
        Controls.Add(_page);
        _message.Dock = DockStyle.Top;
        _page.Controls.Add(_message, 0, 0);
        _page.SetColumnSpan(_message, 2);
        _status.Margin = new Padding(0, 0, 0, S(10));
        _page.Controls.Add(_status, 0, 1);
        _page.SetColumnSpan(_status, 2);

        var name = InputFrame.ForText(out ZoneName, placeholder: "e.g. Update zone A");
        ZoneName.AccessibleName = "Zone name";
        ZoneName.MaxLength = LibraryZones.MaximumName;
        name.Dock = DockStyle.Top;
        name.Margin = new Padding(0, 0, 0, S(8));
        var naming = Ui.Row();
        naming.Controls.AddRange([Add, Rename]);
        naming.Margin = new Padding(0, 0, 0, S(8));
        var order = Ui.Row();
        order.Controls.AddRange([Up, Down, Delete]);
        _page.Controls.Add(Card("Zones", Zones, new Padding(0, 0, S(16), 0), name, naming, order), 0, 2);

        Organization.Dock = DockStyle.Top;
        var fields = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty, BackColor = Color.Transparent };
        fields.ColumnStyles.Add(new(SizeType.Percent, 50));
        fields.ColumnStyles.Add(new(SizeType.Percent, 50));
        foreach (var (label, box, column) in new (string, Control, int)[] { ("Organization", Organization, 0), ("Zones", ZoneList, 1) })
        {
            fields.Controls.Add(new Label { Text = label, AutoSize = true, Font = Theme.BodyStrong, ForeColor = Theme.Text, Margin = new Padding(0, 0, 0, S(4)) }, column, 0);
            box.Margin = new Padding(0, 0, column == 0 ? S(10) : 0, S(4));
            fields.Controls.Add(box, column, 1);
        }
        _page.Controls.Add(Card("Tenants", Tenants, Padding.Empty, fields, Forget), 1, 2);

        Zones.RowPicked += () => Pick(() => _zone = _snapshot!.Zones[Zones.Index].ZoneId);
        Tenants.RowPicked += () => Pick(() => _tenant = _rows[Tenants.Index].Id);
        ZoneName.TextChanged += (_, _) => ShowState();
        ZoneName.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            Add.PerformClick();
        };
        Add.Click += async (_, _) =>
        {
            var before = _snapshot!.Zones.Select(z => z.ZoneId).ToHashSet();
            var text = ZoneName.Text;
            await SaveAsync((library, writer) => LibraryZones.Add(library, text, writer), library => _zone = library.Zones.First(z => !before.Contains(z.ZoneId)).ZoneId);
        };
        Rename.Click += async (_, _) => { var text = ZoneName.Text; await OnZoneAsync((library, id, writer) => LibraryZones.Rename(library, id, text, writer)); };
        Up.Click += async (_, _) => await OnZoneAsync((library, id, writer) => LibraryZones.Move(library, id, -1, writer));
        Down.Click += async (_, _) => await OnZoneAsync((library, id, writer) => LibraryZones.Move(library, id, 1, writer));
        Delete.Click += async (_, _) => await OnZoneAsync(LibraryZones.Delete);
        Organization.SelectedIndexChanged += async (_, _) => await TenantChangedAsync();
        Forget.Click += async (_, _) =>
        {
            if (_tenant is not { } id) return;
            var packages = _snapshot!.Targets.Where(t => t.TenantId == id).Select(t => t.PackageId).Distinct().Count();
            if (packages == 0 || ConfirmForget("Remove tenant from the library?", $"The groups that were chosen for {packages} {(packages == 1 ? "package" : "packages")} in this tenant are removed from the library too. Nothing changes in Intune."))
                await SaveAsync((library, writer) => LibraryZones.RemoveTenant(library, id, writer));
        };
        if (location == null)
        {
            var open = new ModernButton("Library settings", ButtonVariant.Primary, Icons.Settings);
            open.Click += (_, _) => settings();
            _message.SetActions(open);
            _message.Show(StatusKind.Info, "Choose or create a library first", "Zones are saved in the package library, so everyone who uses it sees the same ones.");
        }
        Show(null);
    }

    private static Card Card(string title, ActionTable table, Padding margin, params Control[] footer)
    {
        var card = new Card { Dock = DockStyle.Fill, Margin = margin, Padding = new Padding(S(16), S(14), S(16), S(12)) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 + footer.Length, BackColor = Color.Transparent };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.Controls.Add(Ui.Section(title).With(l => l.Margin = new Padding(0, 0, 0, S(8))), 0, 0);
        table.Margin = new Padding(0, 0, 0, S(12));
        layout.Controls.Add(table, 0, 1);
        for (var i = 0; i < footer.Length; i++)
        {
            layout.RowStyles.Add(new(SizeType.AutoSize));
            layout.Controls.Add(footer[i], 0, 2 + i);
        }
        card.Controls.Add(layout);
        return card;
    }

    public override IEnumerable<Control> CreateHeaderActions()
    {
        if (_location is not { Mode: LibraryMode.NetworkShare }) yield break;
        _edit = new ModernButton("Edit library", ButtonVariant.Primary, Icons.Edit);
        _edit.Click += async (_, _) => await RunAsync(() =>
        {
            _editing.Start(_location);
            return LibraryStore.Open(_location.Folder, _location.LibraryId, _location.Mode);
        });
        yield return _edit;
        ShowState();
    }

    public override async void OnActivated()
    {
        if (_location == null || Busy) return;
        await RunAsync(() =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { return BlockingIo.Run(() => LibraryStore.Open(_location.Folder, _location.LibraryId, _location.Mode), timeout.Token); }
            catch (OperationCanceledException) { throw new LibraryStorageException(LibraryError.Unavailable, "The library did not respond in time. Check the connection and try again."); }
        });
    }

    private Task OnZoneAsync(Func<LibraryLocation, Guid, LibraryWriter?, LibrarySnapshot> change) =>
        _zone is { } id ? SaveAsync((library, writer) => change(library, id, writer)) : Task.CompletedTask;

    private Task SaveAsync(Func<LibraryLocation, LibraryWriter?, LibrarySnapshot> change, Action<LibrarySnapshot>? saved = null) =>
        RunAsync(() => change(_location!, _editing.For(_location)), saved);

    private async Task RunAsync(Func<LibrarySnapshot> work, Action<LibrarySnapshot>? done = null)
    {
        if (Busy || _location == null) return;
        Busy = true;
        _message.Visible = false;
        ShowState();
        try
        {
            var snapshot = await Task.Run(work);
            if (IsDisposed) return;
            done?.Invoke(snapshot);
            Busy = false;
            Show(snapshot);
        }
        catch (LibraryStorageException ex)
        {
            if (IsDisposed) return;
            Busy = false;
            Show(_snapshot); // puts the lists back to what is saved
            _message.Show(StatusKind.Warning, _snapshot == null ? "The library could not be opened" : "Not saved", ex.Message);
        }
        finally { Busy = false; }
    }

    private void Pick(Action select)
    {
        if (_loading || _snapshot == null) return;
        select();
        ShowSelection(); // never the tables themselves: they are still handling the click
    }

    private async Task TenantChangedAsync()
    {
        if (_loading || _rows.FirstOrDefault(r => r.Id == _tenant) is not { } row || Organization.SelectedIndex < 0) return;
        var tenant = new LibraryTenant(row.Id, row.Name, Organization.SelectedIndex == 0 ? null : Organization.Text).WithZones(ZoneChecks.Where(c => c.Checked).Select(c => (Guid)c.Tag!));
        foreach (var left in row.Zones.Except(tenant.Zones))
        {
            var packages = LibraryZones.PackagesWithGroups(_snapshot!, row.Id, left);
            if (packages == 0 || ConfirmForget($"Take {row.Name} out of {_snapshot!.Zones.First(z => z.ZoneId == left).Name}?",
                    $"The groups that were chosen in this zone for {packages} {(packages == 1 ? "package" : "packages")} are removed from the library too. Nothing changes in Intune.")) continue;
            ShowSelection();
            return;
        }
        await SaveAsync((library, writer) => LibraryZones.SetTenant(library, tenant, writer));
    }

    private void Show(LibrarySnapshot? snapshot)
    {
        _snapshot = snapshot;
        _loading = true;
        try
        {
            var zones = snapshot?.Zones ?? [];
            var known = snapshot?.Tenants ?? [];
            var customers = _customers();
            var here = _tenants().Select(t => (Tenant: t, Id: Guid.TryParse(t.TenantId, out var id) ? id : Guid.Empty)).ToArray();
            // An organization that names this tenant as its default is a good first suggestion. It is saved with the zone.
            string? Suggest(string tenant) => customers.Where(c => string.Equals(c.DefaultTenantName, tenant, StringComparison.OrdinalIgnoreCase)).ToArray() is [var one] ? one.Name : null;
            _rows = known.Select(t => new Row(t.TenantId, t.Name, t.Organization, t.Zones, true, here.Any(h => h.Id == t.TenantId)))
                .Concat(here.Where(h => h.Id != Guid.Empty && known.All(t => t.TenantId != h.Id)).DistinctBy(h => h.Id)
                    .Select(h => new Row(h.Id, h.Tenant.Name, Suggest(h.Tenant.Name), [], false, true)))
                .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

            var zone = zones.ToList().FindIndex(z => z.ZoneId == _zone);
            if (zone < 0) zone = zones.Count > 0 ? 0 : -1;
            _zone = zone < 0 ? null : zones[zone].ZoneId;
            Zones.Reload(zones.Select(z => new[] { z.Name, known.Count(t => t.Zones.Contains(z.ZoneId)).ToString() }), zone);
            var row = Array.FindIndex(_rows, r => r.Id == _tenant);
            if (row < 0) row = _rows.Length > 0 ? 0 : -1;
            _tenant = row < 0 ? null : _rows[row].Id;
            Tenants.Reload(_rows.Select(r => new[] { r.Here ? r.Name : r.Name + "  (not on this PC)", r.Known ? r.Organization ?? "—" : "—", r.Zones.Count == 0 ? "—" : string.Join(", ", zones.Where(z => r.Zones.Contains(z.ZoneId)).Select(z => z.Name)) }), row);
            var unusable = here.Where(h => h.Id == Guid.Empty).Select(h => h.Tenant.Name).ToArray();
            if (snapshot != null && unusable.Length > 0)
                _message.Show(StatusKind.Info, "Not every tenant is listed", $"The tenant ID is not known for {string.Join(", ", unusable)}. Add the tenant again on the Tenants page.");
        }
        finally { _loading = false; }
        ShowSelection();
    }

    private void ShowSelection()
    {
        _loading = true;
        try
        {
            var zones = _snapshot?.Zones ?? [];
            ZoneName.Text = zones.FirstOrDefault(z => z.ZoneId == _zone)?.Name ?? "";
            var selected = _rows.FirstOrDefault(r => r.Id == _tenant);
            ShowZones(zones, selected);
            Organization.Items.Clear();
            string[] names = [.. _customers().Select(c => c.Name).Concat((_snapshot?.Tenants ?? []).Select(t => t.Organization).OfType<string>()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase)];
            Organization.Items.AddRange([None, .. names]);
            Organization.SelectedIndex = selected == null ? -1 : 1 + Array.FindIndex(names, n => n.Equals(selected.Organization, StringComparison.OrdinalIgnoreCase));
        }
        finally { _loading = false; }
        ShowState();
    }

    private void ShowZones(IReadOnlyList<LibraryZone> zones, Row? selected)
    {
        var old = ZoneChecks;
        if (!old.Select(c => (Guid)c.Tag!).SequenceEqual(zones.Select(z => z.ZoneId)))
        {
            ZoneList.Controls.Clear();
            foreach (var check in old) check.Dispose();
            foreach (var zone in zones)
            {
                var check = new ModernCheckBox { Tag = zone.ZoneId, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, S(4)) };
                check.CheckedChanged += async (_, _) => await TenantChangedAsync();
                ZoneList.Controls.Add(check);
            }
        }
        foreach (var (check, zone) in ZoneChecks.Zip(zones))
        {
            check.Text = zone.Name;
            check.Checked = selected?.Zones.Contains(zone.ZoneId) == true;
        }
    }

    private void ShowState()
    {
        if (IsDisposed || _loading) return;
        var shared = _location is { Mode: LibraryMode.NetworkShare };
        var write = _snapshot != null && !Busy && (!shared || _editing.CanSave(_location));
        var zones = _snapshot?.Zones ?? [];
        var index = zones.ToList().FindIndex(z => z.ZoneId == _zone);
        var name = ZoneName.Text.Trim();
        ZoneName.ReadOnly = !write;
        Add.Enabled = write && name.Length > 0 && !zones.Any(z => z.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        Rename.Enabled = write && index >= 0 && name.Length > 0 && name != zones[index].Name;
        Up.Enabled = write && index > 0;
        Down.Enabled = write && index >= 0 && index < zones.Count - 1;
        Delete.Enabled = write && index >= 0;
        var row = _rows.FirstOrDefault(r => r.Id == _tenant);
        Organization.Enabled = ZoneList.Enabled = write && row != null;
        Forget.Enabled = write && row is { Known: true };
        if (_edit is { IsDisposed: false })
        {
            _edit.Visible = !_editing.CanSave(_location);
            _edit.Enabled = _snapshot != null && !Busy;
        }
        _page.Enabled = _location != null || _message.Visible;
        _status.Visible = _location != null;
        _status.Text = Busy ? "One moment…" : _snapshot == null ? _location?.Folder ?? "" :
            !write ? $"{_location!.Folder}    ·    Read-only. Choose Edit library to make changes." :
            zones.Count == 0 ? "Start with a zone, for example Test tenant or Update zone A. Then choose one or more zones for each tenant." :
            $"{_location!.Folder}    ·    Every change is saved at once.";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _editing.Changed -= ShowState;
        base.Dispose(disposing);
    }
}
