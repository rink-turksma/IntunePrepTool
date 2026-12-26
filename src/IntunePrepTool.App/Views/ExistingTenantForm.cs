using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.App.Views;

/// <summary>Add existing: use an app registration that was made on another PC, with its exported certificate.</summary>
internal sealed class ExistingTenantForm : DialogForm
{
    private readonly AppServices _services;
    private readonly ExistingTenantImport _import;
    private readonly TextBox _pfx;
    private readonly TextBox _password;
    private readonly TextBox _name;
    private readonly TextBox _tenantId;
    private readonly TextBox _clientId;
    private readonly TextBox _privacy;
    private readonly ModernButton _browse = new("Browse…");
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Top };
    private readonly Label _state = Ui.Secondary(string.Empty, S(420));
    private readonly ModernButton _add = new("Add tenant", ButtonVariant.Primary, Icons.Add);
    private readonly ModernButton _close = new("Cancel");
    private CancellationTokenSource? _cts;

    public ExistingTenantResult? Result { get; private set; }

    public ExistingTenantForm(AppServices services, ExistingTenantImport? import = null)
    {
        _services = services;
        _import = import ?? new ExistingTenantImport(services.Http);
        Text = "Add existing app registration  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(820), S(620));
        MinimumSize = new Size(S(700), S(560));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text("Add existing app registration", Theme.Title));
        intro.Controls.Add(Ui.Text("For a tenant you already added on another PC. Export the certificate there with Tenants → Export .pfx. " +
                                   "Nothing is created or changed in Entra ID, and you do not need an administrator account.",
            Theme.Body, Theme.TextSecondary, S(760)).With(l => l.Margin = new Padding(0, S(4), 0, S(12))));
        layout.Controls.Add(intro, 0, 0);

        var form = new StackCard { Padding = new Padding(S(22), S(18), S(22), S(10)), Margin = new Padding(0, 0, 0, S(12)), Dock = DockStyle.Fill };
        var pfxFrame = InputFrame.ForText(out _pfx, placeholder: "Certificate with private key (.pfx)");
        var passwordFrame = InputFrame.ForText(out _password);
        var nameFrame = InputFrame.ForText(out _name, placeholder: "e.g. Contoso");
        var tenantFrame = InputFrame.ForText(out _tenantId, placeholder: "00000000-0000-0000-0000-000000000000");
        var clientFrame = InputFrame.ForText(out _clientId, placeholder: "00000000-0000-0000-0000-000000000000");
        var privacyFrame = InputFrame.ForText(out _privacy, placeholder: "https:// (optional)");
        _password.UseSystemPasswordChar = true;

        var columns = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Color.Transparent };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(380)));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var file = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(4)), Padding = Padding.Empty };
        file.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(246)));
        file.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pfxFrame.Dock = DockStyle.Fill;
        pfxFrame.Margin = Padding.Empty;
        file.Controls.Add(pfxFrame, 0, 0);
        file.Controls.Add(_browse.With(b => b.Margin = new Padding(S(8), 0, 0, 0)), 1, 0);
        columns.Controls.Add(Ui.Field("Certificate", file, "A .tenant.json next to it fills in the other fields.", S(340)), 0, 0);
        columns.Controls.Add(Ui.Field("Password", passwordFrame, "The password you chose when exporting. It is not saved.", S(340)), 1, 0);
        columns.Controls.Add(Ui.Field("Tenant ID", tenantFrame, "Or a domain, such as contoso.onmicrosoft.com.", S(340)), 0, 1);
        columns.Controls.Add(Ui.Field("Client ID", clientFrame, "Application ID in Entra ID → App registrations.", S(340)), 1, 1);
        columns.Controls.Add(Ui.Field("Name", nameFrame, "How the tenant is shown in IntunePrepTool.", S(340)), 0, 2);
        columns.Controls.Add(Ui.Field("Privacy URL", privacyFrame, "Used for apps uploaded to this tenant.", S(340)), 1, 2);
        form.Add(columns, stretch: false);
        layout.Controls.Add(form, 0, 1);
        layout.Controls.Add(new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty }.With(p => p.Controls.Add(_message)), 0, 2);

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, S(8), 0, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(_state.With(l => l.Anchor = AnchorStyles.Left), 0, 0);
        footer.Controls.Add(_add.With(b => b.Margin = new Padding(0, 0, S(8), 0)), 1, 0);
        footer.Controls.Add(_close, 2, 0);
        layout.Controls.Add(footer, 0, 3);

        AcceptButton = _add;
        _browse.Click += (_, _) => Browse();
        _pfx.TextChanged += (_, _) => FillFrom(_pfx.Text.Trim());
        _add.Click += async (_, _) => await AddAsync();
        _close.Click += (_, _) =>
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
        Shown += (_, _) => _pfx.Focus();
    }

    private void Browse()
    {
        using var open = new OpenFileDialog { Title = "Certificate of the app registration", Filter = "Certificate with private key (*.pfx)|*.pfx" };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        _pfx.Text = open.FileName;
        _password.Focus();
    }

    /// <summary>Only fills what is still empty.</summary>
    private void FillFrom(string pfx)
    {
        if (!pfx.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || TenantDetails.Read(pfx) is not { } details) return;
        foreach (var (box, value) in new[] { (_name, details.Name), (_tenantId, details.TenantId), (_clientId, details.ClientId), (_privacy, details.CustomPrivacyUrl) })
            if (box.TextLength == 0 && !string.IsNullOrWhiteSpace(value)) box.Text = value.Trim();
    }

    private async Task AddAsync()
    {
        if (_cts is not null) return;
        var request = new ExistingTenantRequest(_name.Text.Trim(), _tenantId.Text.Trim(), _clientId.Text.Trim(), _pfx.Text.Trim(), _password.Text, _privacy.Text.Trim());
        var errors = request.Validate(_services.Tenants.GetAll());
        if (errors.Count > 0)
        {
            _message.Show(StatusKind.Danger, "Check the details", string.Join(Environment.NewLine, errors));
            return;
        }
        _cts = new CancellationTokenSource();
        _message.Visible = false;
        SetBusy(true);
        try
        {
            var result = await _import.AddAsync(request, new Progress<string>(text => { if (_cts is not null) _state.Text = text; }), _cts.Token);
            _services.Tenants.Save(result.Tenant);
            Result = result;
            _cts.Dispose();
            _cts = null;
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException) { _message.Show(StatusKind.Info, "Cancelled", "Nothing was kept."); }
        catch (Exception ex) when (ex is GraphException or InvalidOperationException or InvalidDataException or HttpRequestException
                                       or System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException)
        {
            _message.Show(StatusKind.Danger, "The tenant could not be added", ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            if (!IsDisposed) SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        foreach (var box in new[] { _pfx, _password, _name, _tenantId, _clientId, _privacy }) box.ReadOnly = busy;
        _browse.Enabled = _add.Enabled = !busy;
        if (!busy) _state.Text = string.Empty;
    }
}
