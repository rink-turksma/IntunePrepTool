using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views;

/// <summary>Add one saved package to the local library: shared, or only for one organization.</summary>
internal sealed class AddToLibraryForm : DialogForm
{
    private const string Shared = "Shared with all organizations";
    private readonly LibraryLocation _library;
    private readonly PackageProject _project;
    private readonly string[] _organizations;
    private readonly Label _state = Ui.Secondary(string.Empty, S(320));
    private CancellationTokenSource? _cts;

    internal readonly ModernComboBox Scope = new() { AccessibleName = "Available for" };
    internal readonly InfoBar Message = new() { Visible = false, Dock = DockStyle.Top };
    internal readonly ModernButton Add = new("Add to library", ButtonVariant.Primary, Icons.Add);
    internal readonly ModernButton Cancel = new("Cancel");

    public LibraryVersion? Result { get; private set; }

    public AddToLibraryForm(LibraryLocation library, PackageProject project, IEnumerable<string> organizations)
    {
        _library = library;
        _project = project;
        _organizations = organizations.Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        Text = "Add to library  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(620), S(470));
        MinimumSize = new Size(S(560), S(470));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text("Add to library", Theme.Title));
        intro.Controls.Add(Ui.Text("Copies the package and all its source files to the library. Your own package stays where it is and does not change.",
            Theme.Body, Theme.TextSecondary, S(560)).With(l => l.Margin = new Padding(0, S(4), 0, S(12))));
        layout.Controls.Add(intro, 0, 0);

        var card = new StackCard { Padding = new Padding(S(22), S(18), S(22), S(10)), Margin = new Padding(0, 0, 0, S(12)), Dock = DockStyle.Fill };
        card.Add(Ui.Text(project.FullName, Theme.BodyStrong, Theme.Text, S(500)).With(l => l.UseMnemonic = false), stretch: false);
        card.Add(Ui.Secondary($"{project.LayoutDescription}  ·  {project.Components.Count} component(s)\n{library.Folder}", S(500))
            .With(l => { l.UseMnemonic = false; l.Margin = new Padding(0, S(2), 0, S(12)); }), stretch: false);
        Scope.Items.AddRange([Shared, .. _organizations.Select(o => "Only for " + o)]);
        Scope.Width = S(440);
        card.Add(Ui.Field("Available for", Scope, "The list comes from Settings → Organizations. This does not restrict who can open the library.", S(500)), stretch: false);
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
        // A package of one organization never becomes shared by accident. Without an organization the user decides.
        Scope.SelectedIndex = Array.FindIndex(_organizations, o => o.Equals(project.CustomerName?.Trim(), StringComparison.OrdinalIgnoreCase)) is >= 0 and var own ? own + 1 : -1;
        ScopeChanged();
    }

    private string? Organization => Scope.SelectedIndex > 0 ? _organizations[Scope.SelectedIndex - 1] : null;

    private void ScopeChanged()
    {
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
        var stop = _cts = new CancellationTokenSource();
        Message.Visible = Scope.Enabled = Add.Enabled = false;
        try
        {
            var progress = new Progress<string>(text => { if (_cts is not null) _state.Text = text; });
            Result = await Task.Run(() => LibraryPackages.Add(_library, file, organization, stop.Token, progress));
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
                Scope.Enabled = Add.Enabled = true;
                _state.Text = string.Empty;
            }
        }
    }
}
