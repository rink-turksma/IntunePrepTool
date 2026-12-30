using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Library;

namespace IntunePrepTool.App.Views;

internal sealed class LibrarySettingsView : AppView
{
    private readonly AppSettings _settings;
    private readonly Action _save;
    private readonly Func<Guid, LibraryIndex> _index;
    private readonly Label _indexStatus = Ui.Secondary("");
    private readonly Func<string, Guid?, LibraryMode, LibrarySnapshot> _open;
    private readonly StackCard _editor = new();
    private readonly InfoBar _pending = new() { Visible = false };
    private readonly InfoBar _message = new() { Visible = false, Margin = new Padding(0, S(12), 0, 0) };
    private readonly Label _hint = Ui.Secondary("");
    private readonly Pill _status = new("Not connected");
    private readonly Label _savedFolder = Ui.Text("", Theme.BodyStrong);
    private readonly Label _identity = Ui.Secondary("");
    private readonly Label _details = Ui.Secondary("");
    private CancellationTokenSource? _reading;
    private bool _cancelled;
    private Guid? _replacement;

    internal readonly ModernRadioButton Local = new("Local");
    internal readonly ModernRadioButton Network = new("Network share");
    internal readonly TextBox Folder;
    internal readonly ModernButton OpenLibrary = new("Open library", ButtonVariant.Primary, Icons.FolderOpen);
    internal readonly ModernButton CreateLibrary = new("Create library", ButtonVariant.Secondary, Icons.Add);
    internal readonly ModernButton RefreshLibrary = new("Check connection", ButtonVariant.Secondary, Icons.Refresh);
    internal readonly ModernButton CancelRead = new("Cancel check");
    internal bool Busy { get; private set; }
    private LibraryMode Mode => Network.Checked ? LibraryMode.NetworkShare : LibraryMode.Local;

    public override string Title => "Library";
    public override string Subtitle => "Choose where this PC opens your package library.";
    public override string NavKey => "library-settings";

    internal LibrarySettingsView(AppSettings settings, Action? save = null,
        Func<string, Guid?, LibraryMode, LibrarySnapshot>? open = null, Func<Guid, LibraryIndex>? index = null)
    {
        _settings = settings;
        _save = save ?? settings.Save;
        _index = index ?? (id => new LibraryIndex(id));
        _open = open ?? ((path, id, mode) => LibraryStore.Open(path, id, mode));

        var page = new ScrollStack();
        Controls.Add(page);
        page.Add(_pending);
        _pending.SetActions(CancelRead);
        CancelRead.Click += (_, _) =>
        {
            _cancelled = true;
            _reading?.Cancel();
        };
        page.Add(_editor);
        _editor.Add(Ui.Section("Library location"));
        var modes = Ui.Row(S(4));
        modes.Controls.AddRange([Local, Network]);
        _editor.Add(modes);
        _editor.Add(_hint);
        var input = InputFrame.ForText(out Folder);
        Folder.AccessibleName = "Library folder";
        _editor.Add(input.With(f => f.Margin = new Padding(0, S(8), 0, S(10))));
        var buttons = Ui.Row();
        buttons.WrapContents = true;
        var browse = new ModernButton("Browse…", ButtonVariant.Secondary, Icons.Folder);
        buttons.Controls.AddRange([browse, OpenLibrary, CreateLibrary]);
        _editor.Add(buttons);
        _editor.Add(_message);

        var connection = page.Add(new StackCard());
        var heading = Ui.Row(S(6));
        heading.WrapContents = true;
        heading.Controls.AddRange([Ui.Section("Saved library").With(l => l.Margin = new Padding(0, 0, S(12), 0)), _status]);
        connection.Add(heading);
        connection.Add(_savedFolder);
        connection.Add(_identity);
        connection.Add(_details);
        connection.Add(_indexStatus);
        connection.Add(RefreshLibrary.With(b => b.Margin = new Padding(0, S(10), 0, 0)), false);

        Network.Checked = settings.Library?.Mode == LibraryMode.NetworkShare;
        Local.Checked = !Network.Checked;
        Folder.Text = settings.Library?.Folder ?? "";
        Network.CheckedChanged += (_, _) =>
        {
            Folder.Text = _settings.Library?.Mode == Mode ? _settings.Library.Folder : "";
            Changed();
        };
        Folder.TextChanged += (_, _) => Changed();
        browse.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog
            {
                Description = Network.Checked ? "Choose an existing shared library" : "Choose a local library or an empty folder",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = Local.Checked
            };
            if (picker.ShowDialog(FindForm()) == DialogResult.OK) Folder.Text = picker.SelectedPath;
        };
        OpenLibrary.Click += async (_, _) => await ConnectAsync();
        CreateLibrary.Click += async (_, _) => await ConnectAsync(create: true);
        RefreshLibrary.Click += async (_, _) => await ConnectAsync(reconnect: true);
        Changed();
        ShowSaved();
    }

    public override async void OnActivated()
    {
        if (_settings.Library != null) await ConnectAsync(reconnect: true);
    }

    private void Changed()
    {
        _replacement = null;
        OpenLibrary.Text = "Open library";
        _message.Visible = false;
        CreateLibrary.Visible = Local.Checked;
        OpenLibrary.Enabled = CreateLibrary.Enabled = !string.IsNullOrWhiteSpace(Folder.Text);
        Folder.PlaceholderText = Network.Checked ? @"\\server\share\Library" : @"C:\Packages\Library";
        _hint.Text = Network.Checked
            ? "Open an existing library using a UNC path or mapped network drive. Shared libraries are read-only."
            : "Open an existing library or choose an empty folder on this PC to create one.";
    }

    private void ShowSaved(LibrarySnapshot? snapshot = null, string? failure = null)
    {
        _indexStatus.Visible = false;
        var saved = _settings.Library;
        var kind = failure != null ? StatusKind.Warning : snapshot != null ? StatusKind.Success : StatusKind.Neutral;
        var (_, fore, back) = StatusIcon.Style(kind);
        _status.Set(failure != null ? "Not connected" : snapshot != null ? "Connected" :
            saved == null ? "Not configured" : "Checking…", fore, back);
        RefreshLibrary.Visible = _identity.Visible = _details.Visible = saved != null;
        _savedFolder.Text = saved?.Folder ?? "No library selected";
        if (saved == null) return;
        var storage = saved.Mode == LibraryMode.NetworkShare ? "Network share" : "Local";
        _identity.Text = $"{storage}    ·    Library ID   {saved.LibraryId:D}";
        var count = snapshot?.PackageIds.Count;
        _details.Text = failure ?? (snapshot == null ? "Checking connection…" :
            $"{(saved.Mode == LibraryMode.NetworkShare ? "Read-only access" : "Read access confirmed")}    ·    Revision {snapshot.Revision}    ·    {count} {(count == 1 ? "package" : "packages")}    ·    Format {snapshot.SchemaVersion}");
        _details.ForeColor = failure != null ? Theme.Warning : Theme.TextSecondary;
    }

    private async Task RefreshIndexAsync(LibrarySnapshot snapshot)
    {
        _pending.Visible = false;
        ShowSaved(snapshot);
        _indexStatus.Visible = true;
        _indexStatus.ForeColor = Theme.TextSecondary;
        _indexStatus.Text = "Updating the local index…";
        try
        {
            var update = await Task.Run(() => _index(snapshot.LibraryId).Synchronize(snapshot));
            if (!IsDisposed) _indexStatus.Text = $"Local index updated   {update.SyncedUtc.ToLocalTime():g}";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsDisposed) return;
            _indexStatus.ForeColor = Theme.Warning;
            _indexStatus.Text = "Library connected, but the local index could not be updated. Check local disk access and retry with Check connection.";
        }
    }

    private async Task ConnectAsync(bool create = false, bool reconnect = false)
    {
        var previous = _settings.Library;
        if (Busy || (reconnect && previous == null) || (create && Mode != LibraryMode.Local)) return;
        var mode = reconnect ? previous!.Mode : Mode;
        var path = reconnect ? previous!.Folder : Folder.Text.Trim();
        var expected = reconnect ? previous!.LibraryId : _replacement;
        var checkingSaved = reconnect || (!create && previous?.Mode == mode &&
            string.Equals(Path.TrimEndingDirectorySeparator(path), previous.Folder, StringComparison.OrdinalIgnoreCase));
        Busy = true;
        _cancelled = false;
        if (reconnect) Changed();
        _editor.Enabled = RefreshLibrary.Enabled = false;
        _message.Visible = false;
        if (checkingSaved) ShowSaved();
        try
        {
            LibrarySnapshot snapshot;
            if (create)
                snapshot = await Task.Run(() => LibraryStore.CreateLocal(path));
            else
            {
                using var read = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                _reading = read;
                var token = read.Token;
                if (mode == LibraryMode.NetworkShare)
                    _pending.Show(StatusKind.Info, "Checking network share…", "Waiting for the library to respond.");
                snapshot = await Task.Run(() => LibraryAccess.Check(checkingSaved ? previous : null, _index,
                    () => BlockingIo.Run(() => _open(path, expected, mode), token)), token)
                    .WaitAsync(token);
                token.ThrowIfCancellationRequested();
                _reading = null;
            }
            if (IsDisposed) return;
            if (reconnect)
            {
                await RefreshIndexAsync(snapshot);
                return;
            }
            if (previous != null && string.Equals(previous.Folder, snapshot.Folder, StringComparison.OrdinalIgnoreCase) &&
                previous.LibraryId != snapshot.LibraryId && _replacement != snapshot.LibraryId)
            {
                _replacement = snapshot.LibraryId;
                OpenLibrary.Text = "Use replacement";
                ShowSaved(failure: "The saved library ID no longer matches this folder.");
                _message.Show(StatusKind.Warning, "Different library found",
                    $"This folder now contains library {snapshot.LibraryId:D}. Choose Use replacement to switch to it.");
                return;
            }

            _settings.Library = new(snapshot.Folder, snapshot.LibraryId, mode);
            try { _save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _settings.Library = previous;
                if (checkingSaved) ShowSaved(snapshot.LibraryId == previous?.LibraryId ? snapshot : null,
                    snapshot.LibraryId == previous?.LibraryId ? null : "The saved library ID no longer matches this folder.");
                Changed();
                _message.Show(StatusKind.Danger, "Could not save your settings",
                    (create ? "The library was created. " : "") + "Your saved choice is unchanged. Check permissions and use Open library to retry.");
                return;
            }
            Folder.Text = snapshot.Folder;
            Changed();
            _message.Show(StatusKind.Success, create ? "Library created" : "Library opened", "This location is saved on this PC.");
            await RefreshIndexAsync(snapshot);
        }
        catch (Exception ex) when (ex is LibraryStorageException or OperationCanceledException)
        {
            if (IsDisposed) return;
            var text = _cancelled ? "Connection check cancelled." :
                ex is OperationCanceledException ? "The folder did not respond in time. Check the connection and try again." : ex.Message;
            if (checkingSaved) ShowSaved(failure: text);
            if (!reconnect)
            {
                Changed();
                _message.Show(_cancelled ? StatusKind.Info : StatusKind.Danger, _cancelled ? "" :
                    create ? "Could not create library" : "Could not open library", text);
            }
        }
        finally
        {
            _reading = null;
            Busy = false;
            if (!IsDisposed)
            {
                _pending.Visible = false;
                _editor.Enabled = RefreshLibrary.Enabled = true;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _reading?.Cancel();
        base.Dispose(disposing);
    }
}
