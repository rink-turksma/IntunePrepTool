using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views;

/// <summary>Add one saved package to the library: for whom, and as a new package, a new version or a variant.</summary>
internal sealed class AddToLibraryForm : DialogForm
{
    private const string Shared = "Shared with all organizations";
    private readonly LibraryLocation _library;
    private readonly LibrarySnapshot _snapshot;
    private readonly PackageProject _project;
    private LibraryTarget?[] _targets = [];
    private readonly string[] _organizations;
    private readonly Label _state = Ui.Secondary(string.Empty, S(320));
    private readonly LibraryWriter? _writer;
    private readonly LibraryBuildTool? _tool;
    private CancellationTokenSource? _cts;

    internal readonly ModernComboBox Scope = new() { AccessibleName = "Available for" };
    internal readonly ModernComboBox Place = new() { AccessibleName = "Add as" };
    internal readonly InfoBar Message = new() { Visible = false, Dock = DockStyle.Top };
    internal readonly ModernButton Add = new("Add to library", ButtonVariant.Primary, Icons.Add);
    internal readonly ModernButton Cancel = new("Cancel");

    public LibraryVersion? Result { get; private set; }

    public AddToLibraryForm(LibraryLocation library, LibrarySnapshot snapshot, PackageProject project, IEnumerable<string> organizations, LibraryWriter? writer = null, LibraryBuildTool? tool = null)
    {
        _tool = tool;
        _writer = writer;
        _library = library;
        _snapshot = snapshot;
        _project = project;
        _organizations = organizations.Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        Text = "Add to library  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(620), S(560));
        MinimumSize = new Size(S(560), S(560));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text("Add to library", Theme.Title));
        intro.Controls.Add(Ui.Text("Copies the package to the library with its source files, .intunewin, detection script and documentation. If there is no current .intunewin, it is created now. Your own package does not change.",
            Theme.Body, Theme.TextSecondary, S(560)).With(l => l.Margin = new Padding(0, S(4), 0, S(12))));
        layout.Controls.Add(intro, 0, 0);

        var card = new StackCard { Padding = new Padding(S(22), S(18), S(22), S(10)), Margin = new Padding(0, 0, 0, S(12)), Dock = DockStyle.Fill };
        card.Add(Ui.Text(project.FullName, Theme.BodyStrong, Theme.Text, S(500)).With(l => l.UseMnemonic = false), stretch: false);
        card.Add(Ui.Secondary($"{project.LayoutDescription}  ·  {project.Components.Count} component(s)\n{library.Folder}", S(500))
            .With(l => { l.UseMnemonic = false; l.Margin = new Padding(0, S(2), 0, S(12)); }), stretch: false);
        Scope.Items.AddRange([Shared, .. _organizations.Select(o => "Only for " + o)]);
        Scope.Width = S(440);
        card.Add(Ui.Field("Available for", Scope, "The list comes from Settings → Organizations / Customers. This does not restrict who can open the library.", S(500)), stretch: false);
        Place.Width = S(440);
        card.Add(Ui.Field("Add as", Place, "A version in the library never changes. A changed package gets its own version number.", S(500)), stretch: false);
        layout.Controls.Add(card, 0, 1);
        layout.Controls.Add(new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty }.With(p => p.Controls.Add(Message)), 0, 2);

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, S(8), 0, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(_state.With(l => l.Anchor = AnchorStyles.Left), 0, 0);
        footer.Controls.Add(Add.With(b => b.Margin = new Padding(0, 0, S(8), 0)), 1, 0);
        footer.Controls.Add(Cancel, 2, 0);
        layout.Controls.Add(footer, 0, 3);

        AcceptButton = Add;
        Scope.SelectedIndexChanged += (_, _) => ScopeChanged();
        Add.Click += async (_, _) => await AddAsync();
        Cancel.Click += (_, _) =>
        {
            if (_cts is null) Close();
            else _cts.Cancel();
        };
        FormClosing += (_, e) =>
        {
            if (_cts is null || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            _cts.Cancel();
        };
        // A package of one organization never becomes shared by accident. Without an organization a next version follows
        // the entry it came from, and any other package is for everyone.
        var origin = project.LibraryPackageId is { } id ? snapshot.Summaries.GetValueOrDefault(id) : null;
        var owner = project.CustomerName?.Trim() is { Length: > 0 } customer ? customer : origin?.Organization;
        Scope.SelectedIndex = owner is null ? 0 :
            Array.FindIndex(_organizations, o => o.Equals(owner, StringComparison.OrdinalIgnoreCase)) is >= 0 and var own ? own + 1 : -1;
        ScopeChanged();
    }

    private void FillPlaces()
    {
        Place.Items.Clear();
        _targets = [];
        Place.Enabled = Scope.SelectedIndex >= 0;
        if (Scope.SelectedIndex < 0) return;
        var organization = Organization;
        var entries = _snapshot.Summaries.Values.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var choices = new List<(LibraryTarget? Target, string Text)> { (null, "New package") };
        choices.AddRange(entries.Where(e => string.Equals(e.Organization ?? "", organization ?? "", StringComparison.OrdinalIgnoreCase))
            .Select(e => ((LibraryTarget?)new LibraryTarget(VersionOf: e.PackageId), $"New version of {e.Name}  ·  now {e.Version ?? "unknown"}")));
        if (organization != null)
            choices.AddRange(entries.Where(e => e.Organization == null)
                .Select(e => ((LibraryTarget?)new LibraryTarget(VariantOf: e.PackageId), $"Variant of the shared package {e.Name}  ·  now {e.Version ?? "unknown"}")));
        _targets = choices.Select(c => c.Target).ToArray();
        Place.Items.AddRange(choices.Select(c => (object)c.Text).ToArray());
        Place.SelectedIndex = Math.Max(0, Array.IndexOf(_targets, LibraryPackages.Suggest(_snapshot, _project, organization)));
    }

    private string? Organization => Scope.SelectedIndex > 0 ? _organizations[Scope.SelectedIndex - 1] : null;

    private void ScopeChanged()
    {
        FillPlaces();
        Add.Enabled = Scope.SelectedIndex >= 0;
        Message.Visible = false;
        if (Scope.SelectedIndex >= 0 && _project.CustomerName?.Trim() is { Length: > 0 } name && !name.Equals(Organization, StringComparison.OrdinalIgnoreCase))
            Message.Show(StatusKind.Warning, $"This package was made for {name}",
                "On devices, the registry key with its version keeps that name.");
    }

    private async Task AddAsync()
    {
        if (_cts is not null || _project.FilePath is not { } file || Scope.SelectedIndex < 0) return;
        var organization = Organization;
        var target = _targets[Place.SelectedIndex];
        var stop = _cts = new CancellationTokenSource();
        Message.Visible = Scope.Enabled = Place.Enabled = Add.Enabled = false;
        try
        {
            var progress = new Progress<string>(text => { if (_cts is not null) _state.Text = text; });
            Result = await Task.Run(() => LibraryPackages.Add(_library, file, organization, stop.Token, progress, target, _writer, tool: _tool));
            _cts = null;
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException) { Message.Show(StatusKind.Info, "Cancelled", "Nothing was added."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            Message.Show(StatusKind.Danger, "The package was not added", ex.Message);
        }
        finally
        {
            _cts = null;
            stop.Dispose();
            if (!IsDisposed)
            {
                Scope.Enabled = Place.Enabled = Add.Enabled = true;
                _state.Text = string.Empty;
            }
        }
    }
}
