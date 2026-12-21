using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Add tenant: the administrator signs in once in the browser; IntunePrepTool creates the certificate,
/// the app registration with admin consent, saves the tenant and tests the connection.
/// </summary>
internal sealed class AddTenantForm : DialogForm
{
    private readonly AppServices _services;
    private readonly TextBox _name;
    private readonly TextBox _tenant;
    private readonly TextBox _appName;
    private readonly TextBox _privacy;
    private readonly ModernCheckBox _exportable = new("Allow export of the private key (to use this tenant on another PC)");
    private readonly InfoBar _message = new() { Visible = false };
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = Theme.Mono,
        BackColor = Theme.SurfaceSubtle, ForeColor = Theme.Text, Dock = DockStyle.Fill, WordWrap = true, AccessibleName = "Progress"
    };
    private readonly ModernButton _create = new("Sign in and create", ButtonVariant.Primary, Icons.Play);
    private readonly ModernButton _close = new("Cancel");
    private CancellationTokenSource? _cts;
    private bool _running;

    public Tenant? Result { get; private set; }
    public bool ConnectionOk { get; private set; }

    public AddTenantForm(AppServices services)
    {
        _services = services;
        Text = "Add tenant  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(820), S(760));
        MinimumSize = new Size(S(700), S(640));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text("Add tenant", Theme.Title));
        intro.Controls.Add(Ui.Text("Sign in once with an administrator account (Global Administrator or Privileged Role Administrator, " +
                                   "needed for admin consent). IntunePrepTool then creates a certificate in your personal certificate store and an " +
                                   "app registration that can only sign in with that certificate. No secret is created or stored.",
            Theme.Body, Theme.TextSecondary, S(760)).With(l => l.Margin = new Padding(0, S(4), 0, S(4))));
        intro.Controls.Add(Ui.Caption("Permissions with admin consent: " + string.Join(", ", TenantProvisioner.ApplicationPermissions) + ".", S(760))
            .With(l => l.Margin = new Padding(0, 0, 0, S(12))));
        layout.Controls.Add(intro, 0, 0);

        var form = new StackCard { Padding = new Padding(S(22), S(18), S(22), S(10)), Margin = new Padding(0, 0, 0, S(12)), Dock = DockStyle.Fill };
        var nameFrame = InputFrame.ForText(out _name, placeholder: "e.g. Contoso");
        var tenantFrame = InputFrame.ForText(out _tenant, placeholder: "e.g. contoso.onmicrosoft.com (optional)");
        var appFrame = InputFrame.ForText(out _appName, "IntunePrepTool");
        var privacyFrame = InputFrame.ForText(out _privacy, placeholder: "https:// (optional)");
        var columns = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Color.Transparent };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(380)));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        columns.Controls.Add(Ui.Field("Name", nameFrame, "How the tenant is shown in IntunePrepTool.", S(340)), 0, 0);
        columns.Controls.Add(Ui.Field("Tenant", tenantFrame, "Domain or tenant ID. Empty = the tenant of the account you sign in with.", S(340)), 1, 0);
        columns.Controls.Add(Ui.Field("App registration name", appFrame, "Name in Entra ID → App registrations.", S(340)), 0, 1);
        columns.Controls.Add(Ui.Field("Privacy URL", privacyFrame, "Used for apps uploaded to this tenant.", S(340)), 1, 1);
        form.Add(columns, stretch: false);
        form.Add(_exportable, stretch: false).Margin = new Padding(0, S(4), 0, S(4));
        form.Add(Ui.Caption("Without export the certificate can only be used by your Windows account on this PC (most secure). " +
                            "With export you can move it to another PC as a password-protected .pfx.", S(740)));
        layout.Controls.Add(form, 0, 1);

        var progress = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(16), S(12), S(16), S(12)), Margin = new Padding(0, 0, 0, S(8)) };
        progress.Controls.Add(_log);
        progress.Controls.Add(_message.With(m => m.Dock = DockStyle.Top));
        progress.Controls.Add(Ui.Section("Progress").With(l => { l.Dock = DockStyle.Top; l.Padding = new Padding(0, 0, 0, S(8)); }));
        layout.Controls.Add(progress, 0, 2);

        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(8), 0, 0) };
        footer.Controls.Add(_close);
        footer.Controls.Add(_create.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        layout.Controls.Add(footer, 0, 3);

        AcceptButton = _create;
        _create.Click += async (_, _) => await CreateAsync();
        _close.Click += (_, _) =>
        {
            if (_running) _cts?.Cancel();
            else Close();
        };
        FormClosing += (_, e) =>
        {
            if (_running && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                _cts?.Cancel();
            }
        };
        Shown += (_, _) => _name.Focus();
    }

    private void Log(string line)
    {
        if (IsDisposed) return;
        _log.AppendText($"{DateTime.Now:T}  {line}{Environment.NewLine}");
    }

    private async Task CreateAsync()
    {
        if (_running) return;
        if (Result is not null) { DialogResult = DialogResult.OK; return; }

        var request = new TenantRequest(_name.Text.Trim(), _appName.Text.Trim(), _tenant.Text.Trim(), _privacy.Text.Trim(), _exportable.Checked);
        var check = new Tenant { Name = request.Name, CustomPrivacyUrl = request.CustomPrivacyUrl };
        var errors = check.Validate(_services.Tenants.GetAll(), null).ToList();
        if (request.AppRegistrationName.Length == 0) errors.Add("Enter a name for the app registration.");
        if (errors.Count > 0)
        {
            _message.Show(StatusKind.Danger, "Check the details", string.Join(Environment.NewLine, errors));
            return;
        }

        _running = true;
        _cts = new CancellationTokenSource();
        _create.Enabled = false;
        _close.Text = "Cancel";
        _message.Visible = false;
        SetInputsEnabled(false);
        try
        {
            var tenant = await new TenantProvisioner(_services.Http).CreateAsync(request, new MsalAdminSignIn(), new Progress<string>(Log), _cts.Token);
            _services.Tenants.Save(tenant);
            Result = tenant;
            Log($"Saved tenant {tenant.Name} (client ID {tenant.ClientId}).");

            // Admin consent can take up to a minute before app-only tokens carry the permissions.
            Log("Testing the connection with the certificate…");
            var test = await new TenantConnection(_services.Http).TestAsync(tenant, new Progress<string>(Log), _cts.Token, attempts: 7);
            Log(test.Message);
            ConnectionOk = test.Success;
            if (test.Success)
            {
                tenant.LastTestedUtc = DateTime.UtcNow;
                _services.Tenants.Save(tenant, tenant.Name);
            }
            _message.Show(test.Success ? StatusKind.Success : StatusKind.Warning, test.Success ? "Tenant added" : "Tenant added, connection not confirmed yet",
                test.Success ? "Click Done to close." : "The app registration exists. Use Test connection on the Tenants page in a minute.");
            _create.Text = "Done";
            _create.Enabled = true;
            _close.Visible = false;
        }
        catch (OperationCanceledException)
        {
            Log("Cancelled. Nothing was kept.");
            Reset();
        }
        catch (Exception ex) when (ex is GraphException or Microsoft.Identity.Client.MsalException or InvalidOperationException
                                       or InvalidDataException or HttpRequestException or System.Security.Cryptography.CryptographicException
                                       or IOException or UnauthorizedAccessException)
        {
            Log(ex.Message);
            _message.Show(StatusKind.Danger, "The tenant could not be added", Explain(ex));
            Reset();
        }
        finally
        {
            _running = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void Reset()
    {
        if (Result is not null) return; // saved already: keep the result
        _create.Enabled = true;
        _close.Text = "Cancel";
        SetInputsEnabled(true);
    }

    private void SetInputsEnabled(bool enabled)
    {
        foreach (var box in new[] { _name, _tenant, _appName, _privacy }) box.ReadOnly = !enabled;
        _exportable.Enabled = enabled;
    }

    private static string Explain(Exception ex) => ex switch
    {
        GraphException { Code: "Authorization_RequestDenied" } =>
            "Your account is not allowed to create app registrations or grant admin consent. Sign in as Global Administrator or Privileged Role Administrator.",
        Microsoft.Identity.Client.MsalClientException { ErrorCode: "authentication_canceled" } => "The sign-in was cancelled.",
        _ => ex.Message
    };
}
