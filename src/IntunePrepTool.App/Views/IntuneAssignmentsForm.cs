using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Change the assignments of a Win32 app that is already in Intune: choose the tenant and the app, edit the current
/// list, confirm. Nothing is written before the confirmation, or when the list changed in Intune in the meantime.
/// </summary>
internal sealed class IntuneAssignmentsForm : DialogForm
{
    private sealed record TenantItem(Tenant Tenant)
    {
        public override string ToString() => Tenant.Name;
    }

    private readonly AppServices _services;
    private readonly ModernComboBox _tenant = new() { Width = S(360), AccessibleName = "Tenant" };
    private readonly ModernButton _reload = new("Load apps", ButtonVariant.Secondary, Icons.Refresh);
    private readonly TextBox _search;
    private readonly ListBox _list = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false, Font = Theme.Body,
        BackColor = Theme.Surface, ForeColor = Theme.Text, ItemHeight = S(28), DrawMode = DrawMode.OwnerDrawFixed, AccessibleName = "Win32 apps"
    };
    private readonly Label _state = Ui.Caption(string.Empty, S(760));
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Fill };
    private readonly ModernButton _open = new("Open assignments…", ButtonVariant.Primary, Icons.People);
    private readonly ModernButton _close = new("Close");
    private IReadOnlyList<TenantApp> _apps = [];
    private IntuneDirectory? _directory;
    private IReadOnlyList<AssignmentFilter> _filters = [];
    private string? _filterProblem;
    private CancellationTokenSource? _cts;

    /// <summary>True when assignments were written to Intune.</summary>
    public bool Saved { get; private set; }

    public IntuneAssignmentsForm(AppServices services, string? defaultTenant)
    {
        _services = services;
        Text = "Change assignments  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(860), S(680));
        MinimumSize = new Size(S(720), S(520));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 7; i++) layout.RowStyles.Add(new RowStyle(i == 3 ? SizeType.Percent : SizeType.AutoSize, 100));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text("Change assignments in Intune", Theme.Title));
        intro.Controls.Add(Ui.Secondary("Choose an app that is already in Intune. You see its current assignments and can change them without uploading the app again.", S(800))
            .With(l => l.Margin = new Padding(0, S(4), 0, S(10))));
        layout.Controls.Add(intro, 0, 0);

        var tenantRow = Ui.Row();
        tenantRow.Controls.Add(_tenant);
        tenantRow.Controls.Add(_reload.With(b => b.Margin = new Padding(S(12), 0, 0, 0)));
        layout.Controls.Add(Ui.Field("Tenant", tenantRow, null, S(760)), 0, 1);

        var searchFrame = InputFrame.ForText(out _search, placeholder: "Search by name or publisher");
        searchFrame.Width = S(460);
        layout.Controls.Add(searchFrame.With(f => f.Margin = new Padding(0, S(4), 0, S(8))), 0, 2);

        var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(6)) };
        card.Controls.Add(_list);
        layout.Controls.Add(card, 0, 3);
        layout.Controls.Add(_state.With(l => l.Margin = new Padding(0, S(8), 0, S(4))), 0, 4);
        layout.Controls.Add(_message, 0, 5);

        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(8), 0, 0) };
        footer.Controls.Add(_close);
        footer.Controls.Add(_open.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        layout.Controls.Add(footer, 0, 6);

        foreach (var tenant in services.Tenants.GetAll()) _tenant.Items.Add(new TenantItem(tenant));
        var preferred = _tenant.Items.Cast<TenantItem>()
            .FirstOrDefault(t => string.Equals(t.Tenant.Name, defaultTenant, StringComparison.OrdinalIgnoreCase));
        if (preferred is not null) _tenant.SelectedItem = preferred;
        else if (_tenant.Items.Count > 0) _tenant.SelectedIndex = 0;

        _list.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var app = (TenantApp)_list.Items[e.Index];
            using var back = new SolidBrush((e.State & DrawItemState.Selected) != 0 ? Theme.AccentSubtle : Theme.Surface);
            e.Graphics.FillRectangle(back, e.Bounds);
            var area = Rectangle.Inflate(e.Bounds, -S(8), 0);
            var name = area with { Width = area.Width * 2 / 3 };
            const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.Left | TextFormatFlags.NoPrefix;
            TextRenderer.DrawText(e.Graphics, app.ToString(), Theme.Body, name, Theme.Text, flags);
            TextRenderer.DrawText(e.Graphics, app.Publisher ?? string.Empty, Theme.Body, Rectangle.FromLTRB(name.Right + S(8), area.Top, area.Right, area.Bottom), Theme.TextSecondary, flags);
        };
        _tenant.SelectedIndexChanged += async (_, _) => await LoadAppsAsync();
        _reload.Click += async (_, _) => await LoadAppsAsync();
        _search.TextChanged += (_, _) => Fill();
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.DoubleClick += async (_, _) => await OpenAsync();
        _open.Click += async (_, _) => await OpenAsync();
        _close.Click += (_, _) => { if (_cts is not null) _cts.Cancel(); else Close(); };
        FormClosing += (_, e) =>
        {
            if (_cts is null || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            _cts.Cancel();
        };
        AcceptButton = _open;
        Shown += async (_, _) =>
        {
            if (_tenant.Items.Count == 0) _message.Show(StatusKind.Warning, "No tenant yet", "Add a tenant on the Tenants page first.");
            await LoadAppsAsync();
        };
        UpdateButtons();
    }

    private Tenant? SelectedTenant => (_tenant.SelectedItem as TenantItem)?.Tenant;

    private void Fill()
    {
        var chosen = (_list.SelectedItem as TenantApp)?.Id;
        var filter = _search.Text.Trim();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var app in _apps.Where(a => a.ToString().Contains(filter, StringComparison.CurrentCultureIgnoreCase)
                                             || a.Publisher?.Contains(filter, StringComparison.CurrentCultureIgnoreCase) == true))
            _list.Items.Add(app);
        _list.EndUpdate();
        _list.SelectedItem = _list.Items.Cast<TenantApp>().FirstOrDefault(a => a.Id == chosen);
        if (_list.SelectedIndex < 0 && _list.Items.Count > 0) _list.SelectedIndex = 0;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var idle = _cts is null;
        _tenant.Enabled = _search.Enabled = _list.Enabled = idle;
        _reload.Enabled = idle && SelectedTenant is not null;
        _open.Enabled = idle && _directory is not null && _list.SelectedItem is TenantApp;
        _close.Text = idle ? "Close" : "Cancel";
    }

    private async Task LoadAppsAsync()
    {
        if (_cts is not null || SelectedTenant is not { } tenant) return;
        _message.Visible = false;
        _directory = null;
        _apps = [];
        Fill();
        await RunAsync("The apps could not be loaded", async ct =>
        {
            _state.Text = $"Loading the Win32 apps of {tenant.Name}…";
            var token = await new TenantConnection(_services.Http).AcquireTokenAsync(tenant, ct);
            var apps = await new IntuneUploader(_services.Http, token).ListWin32AppsAsync(ct);
            var directory = new IntuneDirectory(_services.Http, token);
            try
            {
                _filters = await directory.ListWindowsFiltersAsync(ct);
                _filterProblem = null;
            }
            catch (GraphException ex)
            {
                _filters = [];
                _filterProblem = ex.Status == System.Net.HttpStatusCode.Forbidden
                    ? "Device filters could not be read: the app registration needs DeviceManagementConfiguration.Read.All (Tenants → Update permissions)."
                    : "Device filters could not be read: " + ex.Message;
            }
            _directory = directory;
            _apps = apps;
            _state.Text = $"{apps.Count} Win32 app(s) in {tenant.Name}.";
            Fill();
        });
        if (_directory is null) _state.Text = "The apps are not loaded.";
    }

    private async Task OpenAsync()
    {
        if (_cts is not null || SelectedTenant is not { } tenant || _directory is not { } directory || _list.SelectedItem is not TenantApp app) return;
        _message.Visible = false;
        IReadOnlyList<AppAssignment>? loaded = null;
        await RunAsync("The assignments could not be read", async ct =>
        {
            _state.Text = $"Reading the assignments of {app}…";
            loaded = await directory.ReadAssignmentsAsync(app.Id, _filters, ct);
        });
        _state.Text = $"{_apps.Count} Win32 app(s) in {tenant.Name}.";
        if (loaded is null || IsDisposed) return;

        IReadOnlyList<AppAssignment> wanted;
        using (var editor = new AssignmentsForm(app.ToString(), tenant.Name, loaded, directory, _filters, _filterProblem, inIntune: true))
        {
            if (editor.ShowDialog(this) != DialogResult.OK) return;
            wanted = editor.Result;
        }
        var added = wanted.Where(a => a.Source is null).Select(a => "Add:  " + a.Description);
        var edited = wanted.Where(a => a.Edited).Select(a => "Change to:  " + a.Description);
        var removed = loaded.Where(a => !wanted.Any(w => ReferenceEquals(w.Source, a.Source))).Select(a => "Remove:  " + a.Description);
        var changes = added.Concat(edited).Concat(removed).ToList();
        if (changes.Count == 0)
        {
            _message.Show(StatusKind.Info, "Nothing changed", $"The assignments of {app} are the same as in Intune.");
            return;
        }
        var page = new TaskDialogPage
        {
            Caption = "Change assignments", Icon = TaskDialogIcon.Warning, Heading = $"Change the assignments of {app} in {tenant.Name}?",
            Text = string.Join(Environment.NewLine, changes) + (wanted.Count == 0 ? $"{Environment.NewLine}{Environment.NewLine}The app is then no longer assigned to anyone." : string.Empty)
        };
        var save = new TaskDialogButton("Save in Intune");
        page.Buttons.Add(save);
        page.Buttons.Add(TaskDialogButton.Cancel);
        page.DefaultButton = TaskDialogButton.Cancel;
        if (TaskDialog.ShowDialog(this, page) != save) return;

        await RunAsync("The assignments could not be saved", async ct =>
        {
            var result = await directory.SaveAssignmentsAsync(app.Id, loaded, wanted, new Progress<string>(line => _state.Text = line), ct);
            Saved |= result.Success;
            _message.Show(result.Success ? StatusKind.Success : StatusKind.Danger,
                result.Success ? $"Assignments of {app} saved" : "Not everything is confirmed",
                result.Success ? wanted.Count == 0 ? "The app has no assignments now." : $"{wanted.Count} assignment(s) set and confirmed in Intune."
                    : string.Join(Environment.NewLine, new[] { result.Error }.Concat(result.Lines.Where(l => !l.StartsWith("OK", StringComparison.Ordinal)))));
        });
        _state.Text = $"{_apps.Count} Win32 app(s) in {tenant.Name}.";
    }

    private async Task RunAsync(string failure, Func<CancellationToken, Task> work)
    {
        using var cts = _cts = new CancellationTokenSource();
        UpdateButtons();
        try { await work(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _message.Show(StatusKind.Info, "Cancelled", "Open the assignments again to see what Intune has now.");
        }
        catch (Exception ex) when (ex is GraphException or Microsoft.Identity.Client.MsalException or InvalidOperationException or InvalidDataException
                                       or HttpRequestException or OperationCanceledException or IOException or System.Security.Cryptography.CryptographicException)
        {
            _message.Show(StatusKind.Danger, failure, ex.Message);
        }
        finally
        {
            _cts = null;
            if (!IsDisposed) UpdateButtons();
        }
    }
}
