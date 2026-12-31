using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.App.Views;

/// <summary>Which version of a package is assigned in each tenant. Reads Intune, changes nothing there.</summary>
internal sealed class PackageStatusForm : DialogForm
{
    private readonly LibraryLocation _location;
    private readonly LibraryEntry _entry;
    private readonly LibraryEditing _editing;
    private readonly (string Key, string Name)[] _apps;
    private readonly Func<LibraryTenant, CancellationToken, Task<TenantDirectory?>> _connect;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Top };
    private readonly Label _state = Ui.Secondary("", S(560));
    private LibrarySnapshot _library;
    private StatusLine[] _lines = [];
    private bool _loading;

    internal readonly ActionTable Lines = new("Versions in tenants", ("Tenant", 150), ("Zone", 110), ("App", 170), ("Library", 80), ("In Intune", 100), ("Test", 120),
        ("Production", 120), ("On devices", 90), ("Read", 150)) { Dock = DockStyle.Fill, Margin = Padding.Empty };
    internal readonly Label Details = new() { Dock = DockStyle.Fill, Font = Theme.Body, ForeColor = Theme.Text, UseMnemonic = false, AutoEllipsis = true };
    internal readonly ModernButton Read = new("Read this tenant", ButtonVariant.Secondary, Icons.Refresh);
    internal readonly ModernButton ReadAll = new("Read all tenants", ButtonVariant.Primary, Icons.Refresh);
    internal bool Busy { get; private set; }
    public bool Changed { get; private set; }

    public PackageStatusForm(LibraryLocation location, LibrarySnapshot library, LibraryEntry entry, IReadOnlyList<(string Key, string Name)> apps,
        LibraryEditing editing, Func<LibraryTenant, CancellationToken, Task<TenantDirectory?>> connect)
    {
        (_location, _library, _entry, _editing, _connect) = (location, library, entry, editing, connect);
        _apps = [.. apps];
        Text = "Versions in tenants  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(1080), S(600));
        MinimumSize = new Size(S(860), S(560));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var (type, size) in new[] { (SizeType.AutoSize, 0f), (SizeType.AutoSize, 0f), (SizeType.Percent, 100f), (SizeType.Absolute, S(92)), (SizeType.AutoSize, 0f) })
            layout.RowStyles.Add(new(type, size));
        Controls.Add(layout);
        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text(entry.Name, Theme.Title, Theme.Text, S(1000)).With(l => l.UseMnemonic = false));
        intro.Controls.Add(Ui.Secondary("The version that your Test and Production groups have in Intune, at the time it was read. Reading changes nothing.", S(1000))
            .With(l => l.Margin = new Padding(0, S(4), 0, S(12))));
        layout.Controls.Add(intro, 0, 0);
        layout.Controls.Add(_message, 0, 1);
        var table = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(8)), Margin = new Padding(0, 0, 0, S(12)) };
        table.Controls.Add(Lines);
        layout.Controls.Add(table, 0, 2);
        var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(16), S(12), S(16), S(10)), Margin = Padding.Empty };
        card.Controls.Add(Details);
        layout.Controls.Add(card, 0, 3);

        var close = new ModernButton("Close") { DialogResult = DialogResult.OK };
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4, Margin = new Padding(0, S(12), 0, 0) };
        footer.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (var i = 0; i < 3; i++) footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.Controls.Add(_state.With(l => l.Anchor = AnchorStyles.Left), 0, 0);
        footer.Controls.Add(Read.With(b => b.Margin = new Padding(0, 0, S(8), 0)), 1, 0);
        footer.Controls.Add(ReadAll.With(b => b.Margin = new Padding(0, 0, S(8), 0)), 2, 0);
        footer.Controls.Add(close, 3, 0);
        layout.Controls.Add(footer, 0, 4);
        CancelButton = close;

        Lines.RowPicked += () => { if (!_loading) ShowDetails(); };
        Read.Click += async (_, _) => { if (Selected is { } line) await ReadAsync([line.Tenant.Tenant]); };
        ReadAll.Click += async (_, _) => await ReadAsync([.. _lines.Select(l => l.Tenant.Tenant).DistinctBy(t => t.TenantId)]);
        Fill();
    }

    private StatusLine? Selected => Lines.Index >= 0 && Lines.Index < _lines.Length ? _lines[Lines.Index] : null;

    private void Fill()
    {
        var index = Math.Max(0, Lines.Index);
        _loading = true;
        try
        {
            _lines = [.. LibraryStatus.Overview(_library, _entry.PackageId, _apps)];
            // Devices report their apps with another permission. Until then this stays unknown instead of guessed.
            Lines.Reload(_lines.Select(l => new[] { l.Tenant.Tenant.Name, _library.Zones.FirstOrDefault(z => z.ZoneId == l.Tenant.Tenant.ZoneId)?.Name ?? "—", l.AppName,
                l.LibraryVersion, l.InIntune, l.Test.Text, l.Production.Text, "Unknown", l.ReadUtc?.ToLocalTime().ToString("g") ?? "Never" }), index);
        }
        finally { _loading = false; }
        if (_lines.Length == 0) _message.Show(StatusKind.Info, "No tenants for this package yet", "Add tenants to the library in Settings → Tenant zones.");
        ShowDetails();
    }

    private void ShowDetails()
    {
        if (IsDisposed) return;
        var line = Selected;
        Read.Enabled = !Busy && line != null;
        ReadAll.Enabled = !Busy && _lines.Length > 0;
        Details.Text = line == null ? "" :
            $"Test:  {line.Test.Detail.Replace("\n", "   ·   ")}\nProduction:  {line.Production.Detail.Replace("\n", "   ·   ")}\n" +
            "On devices:  not read. An assigned version does not prove that every device has it.";
        if (!Busy) _state.Text = _lines.Any(l => l.ReadUtc == null) ? "Not every tenant has been read yet." : "";
    }

    private async Task ReadAsync(LibraryTenant[] tenants)
    {
        if (Busy) return;
        Busy = true;
        _message.Visible = false;
        ShowDetails();
        var problems = new List<string>();
        var readings = new List<LibraryTenantApp>();
        foreach (var tenant in tenants)
        {
            if (_lifetime.IsCancellationRequested) return;
            _state.Text = $"Reading {tenant.Name}…";
            try
            {
                if (await _connect(tenant, _lifetime.Token) is not { } directory)
                {
                    problems.Add($"{tenant.Name}: not on this PC.");
                    continue;
                }
                var library = _library;
                var known = await Task.Run(() => LibraryStatus.Known(library, _entry.PackageId, tenant.TenantId, [tenant.Name, .. directory.LocalName is { } name ? new[] { name } : []]));
                if (known.Count == 0) problems.Add($"{tenant.Name}: no app in Intune is linked to this package.");
                readings.AddRange(await LibraryStatus.ReadAsync(_entry.PackageId, tenant.TenantId, known, directory.Directory, directory.Filters, _lifetime.Token));
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is GraphException or HttpRequestException or InvalidOperationException or OperationCanceledException or IOException or InvalidDataException
                                           or Microsoft.Identity.Client.MsalException or System.Security.Cryptography.CryptographicException)
            {
                problems.Add($"{tenant.Name}: {ex.Message}"); // the other tenants still count
            }
        }
        if (IsDisposed) return;
        // Everyone may read. Only an editor can also save it for the others.
        _library = LibraryStatus.With(_library, readings);
        if (readings.Count > 0 && (_location.Mode == LibraryMode.Local || _editing.CanSave(_location)))
            try
            {
                _library = await Task.Run(() => LibraryStatus.Save(_location, readings, _editing.For(_location)));
                Changed = true;
            }
            catch (LibraryStorageException ex) { problems.Add("Not saved in the library: " + ex.Message); }
        Busy = false;
        if (IsDisposed) return;
        Fill();
        if (problems.Count > 0) _message.Show(StatusKind.Warning, readings.Count > 0 ? "Not everything could be read" : "Nothing could be read", string.Join(Environment.NewLine, problems.Take(4)) +
            (problems.Count > 4 ? $"{Environment.NewLine}… and {problems.Count - 4} more" : ""));
        _message.Parent?.PerformLayout(); // the height of the bar follows its text
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_lifetime.IsCancellationRequested) _lifetime.Cancel();
        base.Dispose(disposing);
    }
}
