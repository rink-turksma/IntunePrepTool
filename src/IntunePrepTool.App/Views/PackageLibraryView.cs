using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Library;

namespace IntunePrepTool.App.Views;

internal sealed class PackageLibraryView : AppView
{
    private const int PageSize = 25;
    private readonly LibraryLocation? _location;
    private readonly Func<Guid, LibraryIndex> _index;
    private readonly Func<string, Guid?, LibraryMode, LibrarySnapshot> _open;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Pill _status = new();
    private readonly Label _sync = Ui.Secondary("");
    private readonly Label _range = Ui.Secondary("");
    private readonly Label _empty = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.BodyStrong,
        ForeColor = Theme.TextSecondary, UseMnemonic = false
    };
    private readonly TableLayoutPanel _filters = new() { Dock = DockStyle.Top, Margin = Padding.Empty };
    private readonly FlowLayoutPanel _pager = Ui.Row();
    private bool _ready, _refreshing, _offline;
    private int _offset, _request;
    private LibrarySort _sort;
    private bool _descending;

    internal readonly TextBox Search;
    internal readonly ModernComboBox Organization = new() { AccessibleName = "Organization" };
    internal readonly ModernComboBox Publisher = new() { AccessibleName = "Publisher" };
    internal readonly ModernButton ClearFilters = new("Clear");
    internal readonly ModernButton Settings = new("Library settings", ButtonVariant.Secondary, Icons.Settings);
    internal readonly ModernButton RefreshLibrary = new("Refresh", ButtonVariant.Secondary, Icons.Refresh);
    private readonly Func<bool>? _add;
    internal readonly ModernButton Next = new("Next");
    internal readonly ModernButton Previous = new("Previous");
    internal readonly ActionTable Grid = new("Packages", ("Package", 300), ("Version", 125), ("Publisher", 190), ("Organization", 185))
        { Dock = DockStyle.Fill, Margin = Padding.Empty };
    internal bool Busy { get; private set; }

    public override string Title => "Package Library";
    public override string NavKey => "package-library";
    public override string Subtitle => _location == null ? "Browse packages by organization and publisher." :
        $"{(_location.Mode == LibraryMode.Local ? "Local" : "Network share")}    ·    {_location.Folder}";

    internal PackageLibraryView(LibraryLocation? location, Action settings,
        Func<string, Guid?, LibraryMode, LibrarySnapshot>? open = null, Func<Guid, LibraryIndex>? index = null,
        Func<bool>? add = null)
    {
        _add = add;
        _location = location;
        _open = open ?? ((path, id, mode) => LibraryStore.Open(path, id, mode));
        _index = index ?? (id => new LibraryIndex(id));
        var card = new Card { Dock = DockStyle.Fill };
        Controls.Add(card);
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        card.Controls.Add(page);
        page.ColumnStyles.Add(new(SizeType.Percent, 100));
        page.RowStyles.Add(new(SizeType.Absolute, S(50)));
        page.RowStyles.Add(new(SizeType.AutoSize));
        page.RowStyles.Add(new(SizeType.Percent, 100));
        page.RowStyles.Add(new(SizeType.AutoSize));

        var header = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var actions = Ui.Row();
        actions.Dock = DockStyle.Right;
        RefreshLibrary.Margin = Padding.Empty;
        actions.Controls.AddRange([Settings, RefreshLibrary]);
        var state = Ui.Row();
        state.Padding = new Padding(0, S(4), 0, 0);
        _sync.Margin = new Padding(S(4), S(4), 0, 0);
        state.Controls.AddRange([_status, _sync]);
        header.Controls.AddRange([state, actions]);
        page.Controls.Add(header, 0, 0);
        Settings.Click += (_, _) => settings();
        RefreshLibrary.Click += (_, _) => OnActivated();
        RefreshLibrary.Visible = location != null;

        _filters.Height = S(50);
        _filters.ColumnStyles.Add(new(SizeType.Percent, 46));
        _filters.ColumnStyles.Add(new(SizeType.Percent, 28));
        _filters.ColumnStyles.Add(new(SizeType.Percent, 26));
        _filters.ColumnStyles.Add(new(SizeType.AutoSize));
        var input = InputFrame.ForText(out Search, placeholder: "Search packages…");
        input.Padding = new Padding(S(34), input.Padding.Top, input.Padding.Right, input.Padding.Bottom);
        input.Paint += (_, e) => Icons.Draw(e.Graphics, Icons.Search, 10f, Theme.TextSecondary,
            new Rectangle(S(6), 0, S(24), input.Height));
        Search.AccessibleName = "Search packages";
        Control[] fields = [input, Organization, Publisher, ClearFilters];
        foreach (var field in fields)
        {
            field.Margin = field == ClearFilters ? Padding.Empty : new Padding(0, 0, S(10), 0);
            if (field != ClearFilters) field.Dock = DockStyle.Top;
            _filters.Controls.Add(field, _filters.Controls.Count, 0);
        }
        page.Controls.Add(_filters, 0, 1);
        Search.TextChanged += (_, _) => Query(delay: true);
        Organization.SelectedIndexChanged += (_, _) => Query();
        Publisher.SelectedIndexChanged += (_, _) => Query();
        ClearFilters.Click += (_, _) =>
        {
            _ready = false;
            Search.Clear();
            Organization.SelectedIndex = Publisher.SelectedIndex = 0;
            _ready = true;
            Query();
            Search.Focus();
        };

        var body = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        body.Controls.AddRange([Grid, _empty]);
        page.Controls.Add(body, 0, 2);
        foreach (DataGridViewColumn column in Grid.Columns) column.SortMode = DataGridViewColumnSortMode.Programmatic;
        Grid.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.ColumnIndex >= 0) SortBy((LibrarySort)e.ColumnIndex);
        };
        _pager.Padding = new Padding(0, S(14), 0, 0);
        _range.Margin = new Padding(S(8), S(8), 0, 0);
        _pager.Controls.AddRange([Previous, Next, _range]);
        page.Controls.Add(_pager, 0, 3);
        Previous.Click += (_, _) => Query(Math.Max(0, _offset - PageSize));
        Next.Click += (_, _) => Query(_offset + PageSize);
        ResetView();
    }

    /// <summary>Only for a local library: a share has no writer yet.</summary>
    public override IEnumerable<Control> CreateHeaderActions()
    {
        if (_add == null || _location is not { Mode: LibraryMode.Local }) return [];
        var add = new ModernButton("Add existing package", ButtonVariant.Primary, Icons.Add);
        add.Click += (_, _) =>
        {
            if (_add() && !IsDisposed) OnActivated();
        };
        return [add];
    }

    private void Status(StatusKind kind, string text)
    {
        var (_, fore, back) = StatusIcon.Style(kind);
        _status.Set(text, fore, back);
    }

    private void ResetView()
    {
        _ready = false;
        _request++;
        Grid.Visible = _filters.Visible = _pager.Visible = false;
        Grid.Rows.Clear();
        Organization.Items.Clear();
        Publisher.Items.Clear();
        _sync.Text = "";
        _empty.Visible = true;
        _empty.Text = _location == null ? "Choose or create a library in Library settings." : "Checking library access…";
        Status(StatusKind.Neutral, _location == null ? "Not configured" : "Checking…");
    }

    private void Error(string message)
    {
        ResetView();
        Search.Clear();
        Status(StatusKind.Warning, _offline ? "Offline" : "Unavailable");
        _empty.Text = message;
        Busy = false;
    }

    public override async void OnActivated()
    {
        if (_location == null || _refreshing || IsDisposed) return;
        var unscoped = Organization.SelectedIndex == 1;
        var organization = Organization.SelectedIndex >= 2 ? Organization.Text : null;
        var publisher = Publisher.SelectedIndex >= 1 ? Publisher.Text : null;
        _refreshing = Busy = true;
        RefreshLibrary.Enabled = _offline = false;
        ResetView();
        var token = _lifetime.Token;
        try
        {
            var id = _location.LibraryId;
            var cache = _index(id);
            LibrarySnapshot? snapshot = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var read = timeout.Token;
            try
            {
                snapshot = await Task.Run(() => LibraryAccess.Check(_location, _index, () => BlockingIo.Run(
                    () => _open(_location.Folder, id, _location.Mode), read)), read).WaitAsync(read);
            }
            catch (Exception ex) when (_location.Mode == LibraryMode.NetworkShare && !token.IsCancellationRequested &&
                ex is LibraryStorageException { Error: LibraryError.Unavailable } or OperationCanceledException)
            {
                _offline = true;
            }
            var options = await Task.Run(() =>
            {
                if (snapshot != null) cache.Synchronize(snapshot, token);
                return cache.Filters();
            }, token);
            if (token.IsCancellationRequested) return;
            Organization.Items.AddRange(["All organizations", "No organization", .. options.Organizations]);
            Publisher.Items.AddRange(["All publishers", .. options.Publishers]);
            var orgIndex = Array.IndexOf(options.Organizations, organization);
            Organization.SelectedIndex = unscoped ? 1 : orgIndex < 0 ? 0 : orgIndex + 2;
            Publisher.SelectedIndex = Array.IndexOf(options.Publishers, publisher) + 1;
            _ready = true;
            Query();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) Error(ex is LibraryStorageException ? ex.Message :
                _offline ? "No verified offline data available. Reconnect to the share and refresh." :
                "Could not update the local index. Check Library settings and refresh.");
        }
        finally
        {
            _refreshing = false;
            if (!IsDisposed) RefreshLibrary.Enabled = true;
        }
    }

    internal void SortBy(LibrarySort column)
    {
        _descending = column == _sort && !_descending;
        _sort = column;
        Query();
    }

    private async void Query(int offset = 0, bool delay = false)
    {
        if (!_ready || _location == null || IsDisposed) return;
        var request = ++_request;
        var token = _lifetime.Token;
        Busy = true;
        Next.Enabled = Previous.Enabled = false;
        try
        {
            if (delay) await Task.Delay(180, token);
            if (request != _request || token.IsCancellationRequested) return;
            var text = Search.Text;
            var org = Organization.SelectedIndex switch { 0 => null, 1 => "", _ => Organization.Text };
            var publisher = Publisher.SelectedIndex == 0 ? null : Publisher.Text;
            var sort = _sort;
            var descending = _descending;
            var page = await Task.Run(() => _index(_location.LibraryId).Search(text, sort, descending,
                offset, PageSize, org, publisher), token);
            if (request != _request || token.IsCancellationRequested) return;
            if (offset > 0 && page.Entries.Count == 0) { Query(); return; }
            _offset = offset;
            Status(_offline ? StatusKind.Warning : StatusKind.Success, _offline ? "Offline · Read-only" : "Connected");
            _sync.Text = $"Last sync   {page.SyncedUtc.ToLocalTime():g}";
            var filtered = !string.IsNullOrWhiteSpace(text) || org != null || publisher != null;
            ClearFilters.Enabled = filtered;
            _filters.Visible = filtered || page.Total > 0;
            _pager.Visible = Grid.Visible = page.Total > 0;
            _empty.Visible = page.Total == 0;
            _empty.Text = filtered ? "No matching packages. Clear the filters to see all packages." :
                _offline ? "The last synchronized library was empty." : _add != null && _location.Mode == LibraryMode.Local ? "This library is empty. Choose Add existing package to start." : "This library is empty.";
            Grid.Rows.Clear();
            foreach (var entry in page.Entries)
                Grid.Rows.Add(entry.Name, entry.Version ?? "—", entry.Publisher ?? "—", entry.Organization ?? "—");
            foreach (DataGridViewColumn column in Grid.Columns)
                column.HeaderCell.SortGlyphDirection = column.Index != (int)sort ? SortOrder.None :
                    descending ? SortOrder.Descending : SortOrder.Ascending;
            Previous.Enabled = offset > 0;
            var end = offset + page.Entries.Count;
            Next.Enabled = end < page.Total;
            _range.Text = $"{offset + 1}–{end} of {page.Total} {(page.Total == 1 ? "package" : "packages")}";
            Busy = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (request == _request && !token.IsCancellationRequested)
                Error("The local index is unavailable. Reconnect and refresh.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
