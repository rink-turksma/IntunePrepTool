using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Library;

namespace IntunePrepTool.App.Views;

internal sealed class PackageLibraryView : AppView
{
    private const int PageSize = 25;
    private const string Shared = Core.Customers.Customer.AllName + " (shared)";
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
    private readonly Action<LibrarySnapshot, Guid>? _newVersion;
    private readonly LibraryEditing? _editing;
    private LibraryHolder? _other;
    private string? _problem;
    private bool _switching, _unreadable;
    internal ModernButton? Edit, AddPackage, TakeOver;
    /// <summary>Asks for the reason. Null = cancelled.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Func<LibraryHolder?, string?> AskReason { get; init; } = _ => null;
    internal readonly Label Editor = new()
    {
        AutoSize = true, Dock = DockStyle.Fill, Visible = false, Font = Theme.Caption, ForeColor = Theme.TextSecondary,
        Margin = new Padding(0, 0, 0, S(12)), UseMnemonic = false
    };
    private LibrarySnapshot? _snapshot;
    private IReadOnlyList<LibraryEntry> _entries = [];
    private LibraryVersion[] _versions = [];
    private readonly Panel _details = new() { Dock = DockStyle.Right, Visible = false, Margin = Padding.Empty };
    private readonly Label _detailsTitle = new()
    {
        Dock = DockStyle.Top, Font = Theme.BodyStrong, ForeColor = Theme.Text, AutoEllipsis = true, UseMnemonic = false
    };
    internal readonly Label DetailsScope = new()
    {
        Dock = DockStyle.Top, Font = Theme.Caption, ForeColor = Theme.TextSecondary, AutoEllipsis = true, UseMnemonic = false
    };
    internal readonly ActionTable Versions = new("Versions", ("Version", 110), ("Added", 110)) { Dock = DockStyle.Fill, Margin = Padding.Empty };
    internal readonly ModernButton Groups = new("Targets & groups…", ButtonVariant.Secondary, Icons.People);
    internal readonly ModernButton TenantStatus = new("Versions in tenants…", ButtonVariant.Secondary, Icons.Cloud);
    private readonly Func<LibrarySnapshot, LibraryEntry, bool>? _groups, _tenantStatus;
    internal readonly ModernButton NewVersion = new("New version…");
    internal readonly ModernButton Promote = new("Promote…", ButtonVariant.Primary);
    private readonly Func<LibrarySnapshot, LibraryEntry, Guid, bool>? _promote;
    internal readonly ModernButton OpenFolder = new("Folder", ButtonVariant.Secondary, Icons.FolderOpen);
    internal readonly ModernButton CreateBuild = new("Create .intunewin", ButtonVariant.Secondary, Icons.Package) { Visible = false };
    private readonly ToolTip _tip = new();
    private readonly Action<LibrarySnapshot, Guid>? _openFolder;
    private readonly Func<LibrarySnapshot, Guid, bool, Task<bool>>? _createBuild;
    internal readonly ModernButton OpenDocument = new("Document") { Enabled = false };
    internal readonly ModernButton Remove = new("Remove from library…", ButtonVariant.Subtle, Icons.Delete);
    internal readonly ModernButton History = new("History");
    private readonly Func<LibrarySnapshot, LibraryEntry, bool>? _history;
    private readonly Action<string>? _openDocument;
    private readonly Func<LibrarySnapshot, LibraryEntry, Guid, bool>? _remove;
    private string? _document;
    private bool _documentOnly, _missing;
    private readonly Label _supersedes = new()
    {
        Text = "Promoting a version supersedes older ones.", Font = Theme.Caption, ForeColor = Theme.TextSecondary, AutoEllipsis = true, UseMnemonic = false
    };
    private Panel _detailsFooter = null!;
    private string _scopeText = "";
    private int _contents;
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
        Func<bool>? add = null, Action<LibrarySnapshot, Guid>? newVersion = null,
        LibraryEditing? editing = null, Func<LibrarySnapshot, LibraryEntry, bool>? groups = null,
        Func<LibrarySnapshot, LibraryEntry, bool>? status = null, Func<LibrarySnapshot, LibraryEntry, Guid, bool>? promote = null,
        Action<LibrarySnapshot, Guid>? openFolder = null, Func<LibrarySnapshot, Guid, bool, Task<bool>>? createBuild = null,
        Action<string>? openDocument = null, Func<LibrarySnapshot, LibraryEntry, Guid, bool>? remove = null, Func<LibrarySnapshot, LibraryEntry, bool>? history = null)
    {
        _history = history;
        (_openFolder, _createBuild, _openDocument, _remove) = (openFolder, createBuild, openDocument, remove);
        _promote = promote;
        _tenantStatus = status;
        _groups = groups;
        _editing = editing;
        if (editing != null) editing.Changed += EditingChanged;
        _add = add;
        _newVersion = newVersion;
        _location = location;
        _open = open ?? ((path, id, mode) => LibraryStore.Open(path, id, mode));
        _index = index ?? (id => new LibraryIndex(id));
        var card = new Card { Dock = DockStyle.Fill };
        Controls.Add(card);
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        card.Controls.Add(page);
        page.ColumnStyles.Add(new(SizeType.Percent, 100));
        page.RowStyles.Add(new(SizeType.Absolute, S(50)));
        page.RowStyles.Add(new(SizeType.AutoSize));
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
        page.Controls.Add(Editor, 0, 1);
        Settings.Click += (_, _) => settings();
        RefreshLibrary.Click += (_, _) =>
        {
            _problem = null;
            OnActivated();
        };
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
        page.Controls.Add(_filters, 0, 2);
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
        CreateDetails();
        body.Controls.AddRange([Grid, _empty, _details]);
        Grid.RowPicked += ShowDetails;
        page.Controls.Add(body, 0, 3);
        foreach (DataGridViewColumn column in Grid.Columns) column.SortMode = DataGridViewColumnSortMode.Programmatic;
        Grid.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.ColumnIndex >= 0) SortBy((LibrarySort)e.ColumnIndex);
        };
        _pager.Padding = new Padding(0, S(14), 0, 0);
        _range.Margin = new Padding(S(8), S(8), 0, 0);
        _pager.Controls.AddRange([Previous, Next, _range]);
        page.Controls.Add(_pager, 0, 4);
        Previous.Click += (_, _) => Query(Math.Max(0, _offset - PageSize));
        Next.Click += (_, _) => Query(_offset + PageSize);
        ResetView();
    }

    /// <summary>The shell disposes these with the page, so they are made again every time.</summary>
    public override IEnumerable<Control> CreateHeaderActions()
    {
        if (_location == null) yield break;
        if (_location.Mode == LibraryMode.NetworkShare && _editing != null)
        {
            Edit = new ModernButton("Edit library", ButtonVariant.Secondary, Icons.Edit);
            Edit.Click += async (_, _) => await ToggleEditingAsync();
            TakeOver = new ModernButton("Take over…", ButtonVariant.Subtle, Icons.Warning);
            TakeOver.Click += async (_, _) =>
            {
                if (_editing.For(_location) is null or { State: WriterState.Lost } && (_other != null || _unreadable) && AskReason(_other) is { } reason)
                    await SwitchAsync(() => _editing.TakeOver(_location, _other, reason));
            };
            yield return TakeOver;
            yield return Edit;
        }
        if (_add != null)
        {
            AddPackage = new ModernButton("Add existing package", ButtonVariant.Primary, Icons.Add);
            AddPackage.Click += (_, _) =>
            {
                if (_add() && !IsDisposed) OnActivated();
            };
            yield return AddPackage;
        }
        ShowEditing();
    }

    private async Task ToggleEditingAsync()
    {
        if (_editing == null || _location == null) return;
        var release = _editing.For(_location) is { State: WriterState.Active or WriterState.Disconnected };
        var ended = true;
        await SwitchAsync(() =>
        {
            if (release) ended = _editing.Stop();
            else _editing.Start(_location);
        });
        if (ended || IsDisposed) return;
        _problem = "The share did not respond. This PC closes the session the next time you edit the library.";
        ShowEditing();
    }

    private async Task SwitchAsync(Action change)
    {
        if (_switching) return;
        _switching = true;
        _problem = null;
        ShowEditing();
        try { await Task.Run(change); }
        catch (LibraryStorageException ex) { _problem = ex.Message; }
        finally { _switching = false; }
        if (!IsDisposed) OnActivated();
    }

    /// <summary>Who can save now. A library on this PC needs no session.</summary>
    private void ShowEditing()
    {
        if (IsDisposed) return;
        var shared = _location is { Mode: LibraryMode.NetworkShare } && _editing != null;
        Editor.Visible = shared;
        if (!shared) return;
        var state = _editing!.For(_location)?.State;
        var mine = state is WriterState.Active or WriterState.Disconnected;
        if (Edit is { IsDisposed: false })
        {
            Edit.Text = _switching ? "One moment…" : mine ? "Release" : "Edit library";
            Edit.Enabled = !_switching && (mine || _snapshot != null);
        }
        if (TakeOver is { IsDisposed: false }) TakeOver.Visible = !mine && !_switching && _snapshot != null && (_other != null || _unreadable);
        if (AddPackage is { IsDisposed: false }) AddPackage.Visible = state == WriterState.Active && !_switching;
        Editor.ForeColor = _problem != null || state is WriterState.Disconnected or WriterState.Lost ? Theme.Warning : Theme.TextSecondary;
        Editor.Text = _problem ?? state switch
        {
            WriterState.Active => $"You are editing this library since {_editing.For(_location)!.SinceUtc.ToLocalTime():g}. Others can read it. Choose Release when you are done.",
            WriterState.Disconnected => "The share does not respond. Nothing can be saved until the connection is back.",
            WriterState.Lost => "Your editing session was taken over. Nothing was saved after that. " + (_other?.Describe() ?? "Nobody is editing this library now.") +
                (_other?.TakeoverReason is { } reason ? $" Reason: {reason}" : ""),
            _ when _snapshot == null => "Read-only.",
            _ => _other?.Describe() ?? "Read-only. Nobody is editing this library."
        };
    }

    private void EditingChanged() => ShowEditing();

    private void CreateDetails()
    {
        _details.Width = S(296);
        _details.Padding = new Padding(S(16), 0, 0, 0);
        _detailsTitle.Height = S(24);
        DetailsScope.Height = S(54);
        var footer = _detailsFooter = new Panel { Dock = DockStyle.Bottom, Height = S(150) };
        _details.SizeChanged += (_, _) => ArrangeFooter();
        footer.Controls.AddRange([_supersedes, NewVersion, Promote, Groups, TenantStatus, OpenFolder, CreateBuild, OpenDocument, Remove, History]);
        _tip.SetToolTip(History, "Every rollout of this package: by whom, where and with which result.");
        Promote.Click += (_, _) =>
        {
            if (_snapshot != null && Grid.Index >= 0 && Grid.Index < _entries.Count && Versions.Index >= 0 && Versions.Index < _versions.Length &&
                _promote?.Invoke(_snapshot, _entries[Grid.Index], _versions[Versions.Index].VersionId) == true && !IsDisposed) OnActivated();
        };
        _tip.SetToolTip(Promote, "Gives this version to Test or Production in a zone. It supersedes older versions in Intune, and those lose their assignment for the same groups.");
        _tip.SetToolTip(OpenDocument, "Opens the Word document of this version. You can complete it: the version itself stays as it is.");
        _tip.SetToolTip(Remove, "This version, or the whole package. Nothing changes in Intune.");
        OpenDocument.Click += (_, _) => { if (_document is { } file) _openDocument?.Invoke(file); };
        Remove.Click += (_, _) =>
        {
            if (Selected is { } version && Grid.Index >= 0 && Grid.Index < _entries.Count && _remove?.Invoke(_snapshot!, _entries[Grid.Index], version) == true && !IsDisposed) OnActivated();
        };
        _tip.SetToolTip(OpenFolder, "Shows the files of this version. Only look or copy: a changed file makes the version unusable.");
        _tip.SetToolTip(CreateBuild, "This version was added without. Makes what is missing (.intunewin, detection script and documentation) from the files in the library.");
        OpenFolder.Click += (_, _) => { if (Selected is { } version) _openFolder?.Invoke(_snapshot!, version); };
        CreateBuild.Click += async (_, _) =>
        {
            if (Selected is { } version && _createBuild is { } create && await create(_snapshot!, version, _documentOnly) && !IsDisposed) await ShowContentsAsync();
        };
        Versions.RowPicked += async () => await ShowContentsAsync();
        void Show(Func<LibrarySnapshot, LibraryEntry, bool>? window)
        {
            if (_snapshot != null && Grid.Index >= 0 && Grid.Index < _entries.Count && window?.Invoke(_snapshot, _entries[Grid.Index]) == true && !IsDisposed) OnActivated();
        }
        Groups.Click += (_, _) => Show(_groups);
        TenantStatus.Click += (_, _) => Show(_tenantStatus);
        History.Click += (_, _) => Show(_history);
        // The last one added is docked first.
        _details.Controls.AddRange([Versions, footer, DetailsScope, _detailsTitle]);
        NewVersion.Click += (_, _) =>
        {
            if (_snapshot != null && Versions.Index >= 0 && Versions.Index < _versions.Length) _newVersion?.Invoke(_snapshot, _versions[Versions.Index].VersionId);
        };
    }

    private Guid? Selected => _snapshot != null && Versions.Index >= 0 && Versions.Index < _versions.Length ? _versions[Versions.Index].VersionId : null;

    /// <summary>What the selected version has for Intune. One small file, read in the background.</summary>
    private async Task ShowContentsAsync()
    {
        var request = ++_contents;
        DetailsScope.Text = _scopeText;
        ShowCreate(false);
        OpenDocument.Enabled = false;
        if (Selected is not { } version || _snapshot is not { } library) return;
        string text;
        var missing = false;
        try
        {
            var (builds, document) = await Task.Run(() => (LibraryPackages.Builds(library, version), LibraryPackages.Document(library, version)));
            if (IsDisposed || request != _contents) return;
            _document = document;
            OpenDocument.Enabled = document != null;
            _documentOnly = builds.Count > 0;
            missing = builds.Count == 0 || document == null;
            text = builds.Count == 0 ? "No .intunewin in this version yet" : $"With .intunewin{(document == null ? "" : ", documentation")} and detection script  ·  {Math.Max(0.1, builds.Sum(b => b.Size) / 1048576.0):0.0} MB" + (builds.Count > 1 ? $", {builds.Count} apps" : "");
        }
        catch (LibraryStorageException) { text = "The files of this version could not be read"; }
        if (IsDisposed || request != _contents) return;
        DetailsScope.Text = $"{_scopeText}\n{text}";
        ShowCreate(missing && _createBuild != null);
    }

    private void ShowCreate(bool visible)
    {
        CreateBuild.Text = _documentOnly ? "Create documentation" : "Create .intunewin";
        CreateBuild.Visible = _missing = visible;
        ArrangeFooter();
    }

    /// <summary>Rows of buttons. In a low window the list of versions needs the room of the line about older versions.</summary>
    private void ArrangeFooter()
    {
        if (_detailsFooter is null) return;
        var text = _promote != null && _details.Height >= S(370);
        var y = S(8);
        void Row(Control left, Control? right = null)
        {
            left.Location = new Point(0, y);
            if (right != null) right.Location = new Point(left.PreferredSize.Width + S(8), y);
            y += S(36);
        }
        Row(NewVersion, Promote);
        _supersedes.Visible = text;
        if (text)
        {
            _supersedes.SetBounds(0, y - S(1), S(280), S(16));
            y += S(18);
        }
        Row(Groups, OpenFolder);
        Row(TenantStatus, OpenDocument);
        Row(Remove, History);
        if (_missing) Row(CreateBuild);
        _detailsFooter.Height = y - S(2);
    }

    /// <summary>Versions and variants of the selected package. They come from the catalog, so not while offline.</summary>
    private void ShowDetails()
    {
        var entry = Grid.Index >= 0 && Grid.Index < _entries.Count ? _entries[Grid.Index] : null;
        _versions = entry == null || _snapshot == null ? [] :
            LibraryVersion.NewestFirst(_snapshot.Versions.Where(v => v.PackageId == entry.PackageId)).ToArray();
        _details.Visible = _versions.Length > 0;
        if (_versions.Length == 0 || entry == null || _snapshot == null) return;
        _detailsTitle.Text = entry.Name;
        string Name(Guid id) => _snapshot.Summaries.GetValueOrDefault(id)?.Name ?? "another package";
        var variants = _snapshot.Variants.Where(v => v.Value == entry.PackageId).Select(v => _snapshot.Summaries.GetValueOrDefault(v.Key)?.Organization)
            .OfType<string>().Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        _scopeText = entry.Organization is { Length: > 0 } organization
            ? $"Only for {organization}" + (_snapshot.Variants.TryGetValue(entry.PackageId, out var shared) ? $"\nVariant of the shared package {Name(shared)}" : "")
            : "Shared with all organizations" + (variants.Length > 0 ? $"\nVariants: {string.Join(", ", variants)}" : "");
        Versions.Reload(_versions.Select(v => new[] { v.Version, v.AddedUtc.ToLocalTime().ToString("d") }), 0);
        NewVersion.Visible = _newVersion != null;
        Groups.Visible = _groups != null;
        Promote.Visible = _promote != null;
        TenantStatus.Visible = _tenantStatus != null;
        OpenFolder.Visible = _openFolder != null;
        OpenDocument.Visible = _openDocument != null;
        Remove.Visible = _remove != null;
        History.Visible = _history != null;
        _ = ShowContentsAsync();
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
        _snapshot = null;
        _details.Visible = false;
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
            _other = null;
            _unreadable = false;
            // Another library was chosen in the settings: do not keep the previous one occupied.
            if (_editing != null && _editing.For(_location) == null) await Task.Run(_editing.Stop, token);
            if (snapshot != null && _editing != null && _location.Mode == LibraryMode.NetworkShare)
                try { _other = await Task.Run(() => _editing.Other(_location), token); }
                catch (LibraryStorageException ex)
                {
                    _unreadable = ex.Error == LibraryError.InvalidData;
                    _problem = _unreadable ? "It is not clear who is editing: writer.json cannot be read. Nothing can be saved until someone takes over." : ex.Message;
                }
            if (token.IsCancellationRequested) return;
            Organization.Items.AddRange(["Any organization", Shared, .. options.Organizations]);
            Publisher.Items.AddRange(["All publishers", .. options.Publishers]);
            var orgIndex = Array.IndexOf(options.Organizations, organization);
            Organization.SelectedIndex = unscoped ? 1 : orgIndex < 0 ? 0 : orgIndex + 2;
            Publisher.SelectedIndex = Array.IndexOf(options.Publishers, publisher) + 1;
            _snapshot = snapshot;
            ShowEditing();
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
            if (!IsDisposed)
            {
                RefreshLibrary.Enabled = true;
                ShowEditing();
            }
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
                _offline ? "The last synchronized library was empty." : AddPackage is { IsDisposed: false, Visible: true } ? "This library is empty. Choose Add existing package to start." : "This library is empty.";
            Grid.Rows.Clear();
            _entries = page.Entries;
            foreach (var entry in page.Entries)
                Grid.Rows.Add(entry.Name, entry.Version ?? "—", entry.Publisher ?? "—", entry.Organization ?? Core.Customers.Customer.AllName);
            foreach (DataGridViewColumn column in Grid.Columns)
                column.HeaderCell.SortGlyphDirection = column.Index != (int)sort ? SortOrder.None :
                    descending ? SortOrder.Descending : SortOrder.Ascending;
            Previous.Enabled = offset > 0;
            var end = offset + page.Entries.Count;
            Next.Enabled = end < page.Total;
            ShowDetails();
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
            if (_editing != null) _editing.Changed -= EditingChanged;
            _lifetime.Cancel();
            _lifetime.Dispose();
            _tip.Dispose();
        }
        base.Dispose(disposing);
    }
}
