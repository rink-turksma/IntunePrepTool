using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Tenants: a list on the left, the selected tenant on the right. Each tenant has an app registration
/// that authenticates with a certificate in Cert:\CurrentUser\My (no secrets), created with Add tenant.
/// </summary>
internal sealed class TenantsView : AppView
{
    private readonly IShell _shell;
    private readonly ITenantRepository _repository;
    private readonly TenantList _list = new();
    private readonly ScrollStack _details = new();
    private readonly InfoBar _message = new() { Visible = false };
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
        Font = Theme.Mono, BackColor = Theme.SurfaceSubtle, ForeColor = Theme.Text, Height = S(150), WordWrap = true
    };
    private Tenant? _tenant;
    private bool _busy;
    private CancellationTokenSource? _cts;

    public TenantsView(IShell shell)
    {
        _shell = shell;
        _repository = shell.Services.Tenants;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(300)));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var listCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(6), S(8), S(6), S(8)), Margin = new Padding(0, 0, S(16), S(12)) };
        listCard.Controls.Add(_list);
        layout.Controls.Add(listCard, 0, 0);
        layout.Controls.Add(_details, 1, 0);
        Ui.FlexFirstColumn(layout, S(220), S(300));
        Controls.Add(layout);

        _list.SelectedIndexChanged += (_, _) => { if (_list.SelectedItem is Tenant t && !_busy) ShowTenant(t.Name); };
        Reload(null);
    }

    public override string Title => "Tenants";
    public override string Subtitle => "Entra ID tenants to upload to. Each tenant has an app registration that signs in with a certificate, not a secret.";
    public override string? NavKey => "tenants";

    public override IEnumerable<Control> CreateHeaderActions()
    {
        var add = new ModernButton("Add tenant", ButtonVariant.Primary, Icons.Add);
        add.Click += (_, _) => AddTenant();
        var existing = new ModernButton("Add existing…", ButtonVariant.Secondary, Icons.Download);
        existing.Click += (_, _) => AddExistingTenant();
        yield return existing;
        yield return add;
    }

    public override void OnDeactivated() => _cts?.Cancel();

    private void Reload(string? select)
    {
        var tenants = _repository.GetAll();
        _list.SetTenants(tenants);
        var tenant = tenants.FirstOrDefault(t => string.Equals(t.Name, select, StringComparison.OrdinalIgnoreCase)) ?? tenants.FirstOrDefault();
        if (tenant is null)
        {
            _tenant = null;
            ShowEmpty();
            return;
        }
        _list.SelectedItem = tenant;
        ShowTenant(tenant.Name);
    }

    private void ShowEmpty()
    {
        _details.SuspendLayout();
        DetachShared();
        _details.Clear();
        var card = new StackCard { Padding = new Padding(S(28), S(24), S(28), S(20)) };
        card.Add(Ui.Section("No tenants yet")).Margin = new Padding(0, 0, 0, S(8));
        card.Add(Ui.Secondary("Add a tenant to upload packages to its Intune. You sign in once as an administrator; IntunePrepTool then creates:"));
        foreach (var line in new[]
                 {
                     "a certificate in your personal certificate store (Cert:\\CurrentUser\\My) on this PC,",
                     "an app registration in Entra ID that can only sign in with that certificate,",
                     "the Intune permissions DeviceManagementApps.ReadWrite.All and Group.Read.All with admin consent."
                 })
            card.Add(Ui.Text("•  " + line, Theme.Body, Theme.Text, S(640))).Margin = new Padding(S(8), S(4), 0, 0);
        card.Add(new ModernButton("Add tenant", ButtonVariant.Primary, Icons.Add).With(b =>
        {
            b.Margin = new Padding(0, S(18), 0, 0);
            b.Click += (_, _) => AddTenant();
        }), stretch: false);
        card.Add(Ui.Secondary("Did you add the tenant on another PC already? Export its .pfx there and use Add existing here.")).Margin = new Padding(0, S(18), 0, S(6));
        card.Add(new ModernButton("Add existing…", ButtonVariant.Secondary, Icons.Download).With(b => b.Click += (_, _) => AddExistingTenant()), stretch: false);
        _details.Add(card);
        _details.ResumeLayout();
    }

    /// <summary>The message bar and the log are reused across rebuilds, so take them out before clearing.</summary>
    private void DetachShared()
    {
        _message.Parent?.Controls.Remove(_message);
        _log.Parent?.Controls.Remove(_log);
    }

    private void ShowTenant(string name)
    {
        var tenant = _repository.Find(name);
        if (tenant is null) { Reload(null); return; }
        _tenant = tenant;

        _details.SuspendLayout();
        DetachShared();
        _details.Clear();
        _details.Add(_message);

        // ---- General
        var general = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(12)) };
        general.Add(Ui.Section(tenant.Name)).Margin = new Padding(0, 0, 0, S(12));
        var nameFrame = InputFrame.ForText(out var nameBox, tenant.Name);
        var privacyFrame = InputFrame.ForText(out var privacyBox, tenant.CustomPrivacyUrl ?? string.Empty, "https://");
        general.Add(Ui.Field("Name", nameFrame, "Shown in IntunePrepTool and when choosing a tenant for a customer or upload.", S(420)), stretch: false);
        general.Add(Ui.Field("Privacy URL (optional)", privacyFrame, "Used as the privacy URL of apps uploaded to this tenant.", S(420)), stretch: false);
        var save = new ModernButton("Save changes", ButtonVariant.Secondary, Icons.Save);
        save.Click += (_, _) => SaveGeneral(tenant, nameBox.Text, privacyBox.Text);
        general.Add(save, stretch: false).Margin = new Padding(0, S(4), 0, S(8));
        _details.Add(general);

        // ---- App registration
        var app = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(12)) };
        app.Add(Ui.Section("App registration")).Margin = new Padding(0, 0, 0, S(10));
        app.Add(Facts(
            ("Organization", tenant.OrganizationName ?? "—"),
            ("Default domain", tenant.TenantDomain ?? "—"),
            ("Tenant ID", tenant.TenantId),
            ("App registration", tenant.AppRegistrationName),
            ("Client ID", tenant.ClientId),
            ("Permissions", tenant.Permissions.Count == 0 ? "—" : string.Join(", ", tenant.Permissions)),
            ("Last test", tenant.LastTestedUtc is { } tested ? tested.ToLocalTime().ToString("g") : "Not tested yet")), stretch: false);
        var missing = TenantProvisioner.MissingPermissions(tenant);
        if (missing.Count > 0)
            app.Add(new InfoBar().With(b => b.Show(StatusKind.Warning, "Permissions missing",
                $"This IntunePrepTool version also needs {string.Join(", ", missing)} (for assignments and device filters). " +
                "Click Update permissions and sign in as an administrator."))).Margin = new Padding(0, S(4), 0, S(8));
        var permissions = new ModernButton("Update permissions…", missing.Count > 0 ? ButtonVariant.Primary : ButtonVariant.Secondary, Icons.Shield);
        permissions.Click += async (_, _) => await UpdatePermissionsAsync(tenant);
        app.Add(permissions, stretch: false).Margin = new Padding(0, S(4), 0, S(8));
        _details.Add(app);

        // ---- Certificate
        var state = TenantCertificates.State(tenant);
        var certificate = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(12)) };
        var title = Ui.Row(S(8));
        title.Controls.Add(Ui.Section("Certificate").With(l => l.Margin = new Padding(0, 0, S(10), 0)));
        title.Controls.Add(StatePill(state).With(p => p.Margin = new Padding(0, S(3), 0, 0)));
        certificate.Add(title, stretch: false).Margin = new Padding(0, 0, 0, S(10));
        certificate.Add(Facts(
            ("Store", "Cert:\\CurrentUser\\My (this Windows account on this PC)"),
            ("Thumbprint", tenant.CertificateThumbprint),
            ("Expires", tenant.CertificateExpiresUtc is { } expires ? expires.ToLocalTime().ToString("D") : "—")), stretch: false);
        if (state == CertificateState.Missing)
            certificate.Add(Ui.Caption("The certificate is not on this PC. Import the .pfx exported on another PC, or renew the certificate.", S(620)));
        var certificateActions = Ui.Row(S(6));
        var renew = new ModernButton("Renew certificate…", ButtonVariant.Secondary, Icons.Refresh);
        var export = new ModernButton("Export .pfx…", ButtonVariant.Subtle, Icons.Upload) { Enabled = state != CertificateState.Missing };
        var import = new ModernButton("Import .pfx…", ButtonVariant.Subtle, Icons.Download);
        renew.Click += async (_, _) => await RenewAsync(tenant);
        export.Click += (_, _) => ExportCertificate(tenant);
        import.Click += (_, _) => ImportCertificate(tenant);
        certificateActions.Controls.AddRange([renew, export, import]);
        certificate.Add(certificateActions, stretch: false).Margin = new Padding(0, S(8), 0, S(8));
        _details.Add(certificate);

        // ---- Actions and log
        var actions = Ui.Row(S(16));
        var test = new ModernButton("Test connection", ButtonVariant.Primary, Icons.Play);
        var remove = new ModernButton("Remove tenant", ButtonVariant.Subtle, Icons.Delete) { Margin = new Padding(S(8), 0, 0, 0) };
        test.Click += async (_, _) => await TestAsync(tenant);
        remove.Click += (_, _) => RemoveTenant(tenant);
        actions.Controls.AddRange([test, remove]);
        _details.Add(actions);

        var logCard = new StackCard { Padding = new Padding(S(16), S(12), S(16), S(12)), Visible = _log.TextLength > 0 };
        logCard.Add(Ui.Section("Activity")).Margin = new Padding(0, 0, 0, S(6));
        logCard.Add(_log);
        _details.Add(logCard);
        _details.ResumeLayout();
    }

    private static Pill StatePill(CertificateState state)
    {
        var pill = new Pill();
        var (text, fore, back) = state switch
        {
            CertificateState.Valid => ("Valid", Theme.Success, Theme.SuccessSubtle),
            CertificateState.ExpiresSoon => ("Expires soon", Theme.Warning, Theme.WarningSubtle),
            CertificateState.Expired => ("Expired", Theme.Danger, Theme.DangerSubtle),
            _ => ("Not on this PC", Theme.Danger, Theme.DangerSubtle)
        };
        pill.Set(text, fore, back);
        return pill;
    }

    private static Control Facts(params (string Label, string Value)[] facts)
    {
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(6)) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(150)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var (label, value) in facts)
        {
            grid.Controls.Add(Ui.Text(label, Theme.Body, Theme.TextSecondary).With(l => l.Margin = new Padding(0, S(3), 0, S(3))));
            grid.Controls.Add(new TextBox
            {
                Text = value, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Theme.Surface, ForeColor = Theme.Text,
                Font = Theme.Body, Width = S(520), Margin = new Padding(0, S(4), 0, S(3)), TabStop = false, AccessibleName = label
            });
        }
        return grid;
    }

    private void Log(string line)
    {
        if (IsDisposed) return;
        _log.AppendText($"{DateTime.Now:T}  {line}{Environment.NewLine}");
        if (_log.Parent?.Parent is StackCard card) card.Visible = true;
    }

    // ---- Commands ----------------------------------------------------------------------

    private void AddTenant()
    {
        if (_busy) return;
        using var dialog = new AddTenantForm(_shell.Services);
        if (dialog.ShowDialog(_shell.Window) == DialogResult.OK && dialog.Result is { } tenant)
        {
            Reload(tenant.Name);
            _message.Show(dialog.ConnectionOk ? StatusKind.Success : StatusKind.Warning, $"{tenant.Name} added",
                dialog.ConnectionOk ? "The app registration works. You can upload to this tenant."
                    : "The app registration was created, but the connection test did not succeed yet. Try Test connection again in a minute.");
        }
    }

    private void AddExistingTenant()
    {
        if (_busy) return;
        using var dialog = new ExistingTenantForm(_shell.Services);
        if (dialog.ShowDialog(_shell.Window) != DialogResult.OK || dialog.Result is not { } result) return;
        Reload(result.Tenant.Name);
        if (result.Warning is null) _message.Show(StatusKind.Success, $"{result.Tenant.Name} added", "The app registration works. You can upload to this tenant.");
        else _message.Show(StatusKind.Warning, $"{result.Tenant.Name} added, but it cannot use Intune yet", result.Warning + " Use Update permissions, then Test connection.");
    }

    private void SaveGeneral(Tenant tenant, string name, string privacyUrl)
    {
        var original = tenant.Name;
        var changed = new Tenant
        {
            Name = name.Trim(), TenantId = tenant.TenantId, TenantDomain = tenant.TenantDomain, OrganizationName = tenant.OrganizationName,
            ClientId = tenant.ClientId, AppRegistrationName = tenant.AppRegistrationName, ApplicationObjectId = tenant.ApplicationObjectId,
            CertificateThumbprint = tenant.CertificateThumbprint, CertificateExpiresUtc = tenant.CertificateExpiresUtc,
            CustomPrivacyUrl = privacyUrl, Permissions = tenant.Permissions, CreatedUtc = tenant.CreatedUtc, LastTestedUtc = tenant.LastTestedUtc
        };
        var errors = changed.Validate(_repository.GetAll(), original);
        if (errors.Count > 0)
        {
            _message.Show(StatusKind.Danger, "Check the tenant", string.Join(Environment.NewLine, errors));
            return;
        }
        Persist(changed, original);
        RenameInCustomers(original, changed.Name);
        Reload(changed.Name);
        _message.Show(StatusKind.Success, "Saved", $"{changed.Name} was saved.");
    }

    /// <summary>Customers refer to their default tenant by name.</summary>
    private void RenameInCustomers(string oldName, string newName)
    {
        if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;
        foreach (var customer in _shell.Services.Customers.GetAll().Append(_shell.Services.Customers.Default).Where(c => string.Equals(c.DefaultTenantName, oldName, StringComparison.OrdinalIgnoreCase)))
        {
            customer.DefaultTenantName = newName;
            _shell.Services.Customers.Save(customer, customer.Name);
        }
    }

    private bool Persist(Tenant tenant, string? originalName = null)
    {
        try
        {
            _repository.Save(tenant, originalName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _message.Show(StatusKind.Danger, "The tenant could not be saved", ex.Message);
            return false;
        }
    }

    private async Task TestAsync(Tenant tenant)
    {
        if (!Begin()) return;
        try
        {
            Log($"Testing {tenant.Name}…");
            var result = await new TenantConnection(_shell.Services.Http).TestAsync(tenant, new Progress<string>(Log), _cts!.Token);
            Log(result.Message);
            if (result.Roles.Count > 0) Log("Permissions in the token: " + string.Join(", ", result.Roles));
            var notInToken = TenantProvisioner.ApplicationPermissions.Where(p => result.Success && !result.Roles.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
            if (notInToken.Count > 0)
                Log($"Not in the token: {string.Join(", ", notInToken)}. Use Update permissions (or wait a few minutes after an update).");
            if (result.Success)
            {
                tenant.LastTestedUtc = DateTime.UtcNow;
                Persist(tenant, tenant.Name);
            }
            _message.Show(result.Success ? StatusKind.Success : StatusKind.Danger,
                result.Success ? "Connection works" : "Connection failed", result.Message);
        }
        catch (OperationCanceledException) { Log("Cancelled."); }
        finally { End(tenant.Name); }
    }

    private async Task UpdatePermissionsAsync(Tenant tenant)
    {
        var update = new TaskDialogButton("Sign in and update");
        var page = new TaskDialogPage
        {
            Caption = "Update permissions",
            Heading = $"Update the permissions of {tenant.Name}?",
            Text = "You sign in as an administrator (Global Administrator or Privileged Role Administrator). IntunePrepTool adds the missing " +
                   "application permissions to the app registration and grants admin consent:\n\n" +
                   string.Join("\n", TenantProvisioner.ApplicationPermissions.Select(p => "• " + p)),
            Icon = TaskDialogIcon.Information,
            Buttons = { update, TaskDialogButton.Cancel }
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) != update || !Begin()) return;
        try
        {
            var added = await new TenantProvisioner(_shell.Services.Http).UpdatePermissionsAsync(
                tenant, new MsalAdminSignIn(), new Progress<string>(Log), _cts!.Token);
            Persist(tenant, tenant.Name);
            _message.Show(StatusKind.Success, "Permissions up to date",
                (added.Count == 0 ? "All permissions were already granted." : $"Granted: {string.Join(", ", added)}.") +
                " New permissions can take a few minutes before they are in the token; use Test connection to check.");
        }
        catch (OperationCanceledException) { Log("Cancelled."); }
        catch (Exception ex) when (ex is GraphException or Microsoft.Identity.Client.MsalException or InvalidOperationException
                                       or InvalidDataException or HttpRequestException)
        {
            Log(ex.Message);
            _message.Show(StatusKind.Danger, "The permissions could not be updated", ex.Message);
        }
        finally { End(tenant.Name); }
    }

    private async Task RenewAsync(Tenant tenant)
    {
        var allowExport = new TaskDialogVerificationCheckBox("Allow export of the private key (to use this tenant on another PC)");
        var renew = new TaskDialogButton("Sign in and renew");
        var page = new TaskDialogPage
        {
            Caption = "Renew certificate",
            Heading = $"Renew the certificate of {tenant.Name}?",
            Text = "You sign in as an administrator. IntunePrepTool creates a new certificate and adds it to the app registration. " +
                   "The current certificate stays valid until it expires, so uploads keep working.",
            Icon = TaskDialogIcon.Information,
            Verification = allowExport,
            Buttons = { renew, TaskDialogButton.Cancel }
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) != renew || !Begin()) return;
        try
        {
            var previous = await new TenantProvisioner(_shell.Services.Http).RenewCertificateAsync(
                tenant, allowExport.Checked, new MsalAdminSignIn(), new Progress<string>(Log), _cts!.Token);
            Persist(tenant, tenant.Name);
            Log($"New thumbprint {tenant.CertificateThumbprint}. The previous certificate {previous} is still in your store until you delete it.");
            _message.Show(StatusKind.Success, "Certificate renewed", $"Valid until {tenant.CertificateExpiresUtc?.ToLocalTime():D}.");
        }
        catch (OperationCanceledException) { Log("Cancelled."); }
        catch (Exception ex) when (ex is GraphException or Microsoft.Identity.Client.MsalException or InvalidOperationException
                                       or InvalidDataException or HttpRequestException or System.Security.Cryptography.CryptographicException)
        {
            Log(ex.Message);
            _message.Show(StatusKind.Danger, "The certificate could not be renewed", ex.Message);
        }
        finally { End(tenant.Name); }
    }

    private void ExportCertificate(Tenant tenant)
    {
        using var save = new SaveFileDialog
        {
            Title = "Export certificate", Filter = "Certificate with private key (*.pfx)|*.pfx",
            FileName = $"IntunePrepTool {tenant.Name}.pfx"
        };
        if (save.ShowDialog(_shell.Window) != DialogResult.OK) return;
        var password = PasswordPrompt.Ask(_shell.Window, "Export certificate", "Protect the .pfx with a password. You need it when importing on the other PC.", confirm: true);
        if (password is null) return;
        try
        {
            TenantCertificates.ExportPfx(tenant.CertificateThumbprint, save.FileName, password);
            TenantDetails.Write(tenant, save.FileName);
            _message.Show(StatusKind.Success, "Certificate exported", $"{save.FileName}. Keep this file safe: anyone with the file and password can upload to this tenant. " +
                $"On the other PC choose Tenants → Add existing. Take {Path.GetFileName(TenantDetails.PathFor(save.FileName))} along: it fills in the IDs and holds no secrets.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _message.Show(StatusKind.Danger, "Export failed", ex.Message);
        }
    }

    private void ImportCertificate(Tenant tenant)
    {
        using var open = new OpenFileDialog { Title = "Import certificate", Filter = "Certificate with private key (*.pfx)|*.pfx" };
        if (open.ShowDialog(_shell.Window) != DialogResult.OK) return;
        var password = PasswordPrompt.Ask(_shell.Window, "Import certificate", "Enter the password of the .pfx file.", confirm: false);
        if (password is null) return;
        try
        {
            var thumbprint = TenantCertificates.ImportPfx(open.FileName, password);
            using var certificate = TenantCertificates.Find(thumbprint);
            tenant.CertificateThumbprint = thumbprint;
            tenant.CertificateExpiresUtc = certificate?.NotAfter.ToUniversalTime();
            Persist(tenant, tenant.Name);
            ShowTenant(tenant.Name);
            _message.Show(StatusKind.Success, "Certificate imported", "Use Test connection to check that it belongs to this app registration.");
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _message.Show(StatusKind.Danger, "Import failed", ex.Message);
        }
    }

    private void RemoveTenant(Tenant tenant)
    {
        var deleteCertificate = new TaskDialogVerificationCheckBox("Also delete the certificate from my certificate store") { Checked = true };
        var remove = new TaskDialogButton("Remove");
        var page = new TaskDialogPage
        {
            Caption = "Remove tenant",
            Heading = $"Remove {tenant.Name}?",
            Text = $"The tenant is removed from IntunePrepTool. The app registration \"{tenant.AppRegistrationName}\" (client ID {tenant.ClientId}) " +
                   "stays in Entra ID; delete it there if it is no longer needed.",
            Icon = TaskDialogIcon.Warning,
            Verification = deleteCertificate,
            Buttons = { remove, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) != remove) return;
        try
        {
            _repository.Delete(tenant.Name);
            if (deleteCertificate.Checked) TenantCertificates.Delete(tenant.CertificateThumbprint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            _message.Show(StatusKind.Danger, "The tenant could not be removed", ex.Message);
            return;
        }
        Reload(null);
        _message.Show(StatusKind.Info, $"{tenant.Name} removed", $"Delete the app registration \"{tenant.AppRegistrationName}\" in Entra ID if it is no longer needed.");
    }

    private bool Begin()
    {
        if (_busy) return false;
        _busy = true;
        _cts = new CancellationTokenSource();
        _shell.SetStatus("Working on the tenant…", busy: true);
        return true;
    }

    private void End(string name)
    {
        _busy = false;
        _cts?.Dispose();
        _cts = null;
        _shell.SetStatus("Ready");
        if (!IsDisposed)
        {
            var log = _log.Text;
            ShowTenant(name);
            _log.Text = log;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _log.Dispose();
            _message.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Owner-drawn tenant list: initials, name, domain and certificate state.</summary>
    private sealed class TenantList : ListBox
    {
        private readonly Dictionary<string, CertificateState> _states = new(StringComparer.OrdinalIgnoreCase);

        public TenantList()
        {
            Dock = DockStyle.Fill;
            BorderStyle = BorderStyle.None;
            DrawMode = DrawMode.OwnerDrawFixed;
            ItemHeight = S(60);
            IntegralHeight = false;
            BackColor = Theme.Surface;
            Font = Theme.Body;
            SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
        }

        public void SetTenants(IReadOnlyList<Tenant> tenants)
        {
            _states.Clear();
            foreach (var tenant in tenants) _states[tenant.Name] = TenantCertificates.State(tenant);
            BeginUpdate();
            Items.Clear();
            foreach (var tenant in tenants) Items.Add(tenant);
            EndUpdate();
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            var g = e.Graphics;
            using (var back = new SolidBrush(BackColor)) g.FillRectangle(back, e.Bounds);
            if (e.Index < 0 || Items[e.Index] is not Tenant tenant) return;
            var selected = (e.State & DrawItemState.Selected) != 0;
            var r = new Rectangle(e.Bounds.X + S(4), e.Bounds.Y + S(2), e.Bounds.Width - S(8), e.Bounds.Height - S(4));
            if (selected)
            {
                Painting.FillRounded(g, Theme.AccentSubtle, r, S(6));
                Painting.FillRounded(g, Theme.Accent, new RectangleF(r.X, r.Y + S(16), S(3), r.Height - S(32)), S(1.5f));
            }

            Icons.DrawInCircle(g, Icons.Cloud, new Rectangle(r.X + S(12), r.Y + (r.Height - S(34)) / 2, S(34), S(34)),
                selected ? Theme.Accent : Theme.AccentSubtle, selected ? Theme.TextOnAccent : Theme.Accent, 11f);

            var state = _states.GetValueOrDefault(tenant.Name, CertificateState.Missing);
            var dot = state switch
            {
                CertificateState.Valid => Theme.Success,
                CertificateState.ExpiresSoon => Theme.Warning,
                _ => Theme.Danger
            };
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(dot)) g.FillEllipse(brush, r.Right - S(20), r.Y + S(16), S(8), S(8));

            var x = r.X + S(58);
            TextRenderer.DrawText(g, tenant.Name, Theme.BodyStrong, new Rectangle(x, r.Y + S(11), r.Right - x - S(28), S(20)), Theme.Text,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, tenant.TenantDomain ?? tenant.TenantId, Theme.Caption, new Rectangle(x, r.Y + S(32), r.Right - x - S(10), S(18)),
                Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}

/// <summary>Small password dialog for exporting and importing .pfx files.</summary>
internal static class PasswordPrompt
{
    public static string? Ask(IWin32Window owner, string title, string text, bool confirm)
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(S(420), confirm ? S(230) : S(170)), Font = Theme.Body,
            BackColor = Theme.Canvas, Icon = Theme.AppIcon, Padding = new Padding(S(18))
        };
        var stack = Ui.Stack();
        stack.Dock = DockStyle.Fill;
        stack.Controls.Add(Ui.Text(text, Theme.Body, Theme.TextSecondary, S(380)).With(l => l.Margin = new Padding(0, 0, 0, S(10))));
        var first = new TextBox { UseSystemPasswordChar = true, Width = S(380), AccessibleName = "Password" };
        var second = new TextBox { UseSystemPasswordChar = true, Width = S(380), AccessibleName = "Confirm password", Visible = confirm };
        stack.Controls.Add(first);
        if (confirm) stack.Controls.Add(second.With(t => t.Margin = new Padding(S(3), S(8), S(3), S(3))));
        var error = Ui.Text(string.Empty, Theme.Caption, Theme.Danger, S(380));
        stack.Controls.Add(error);
        var buttons = Ui.Row(S(6));
        var ok = new ModernButton("OK", ButtonVariant.Primary);
        var cancel = new ModernButton("Cancel");
        buttons.Controls.AddRange([ok, cancel]);
        stack.Controls.Add(buttons.With(b => b.Margin = new Padding(0, S(10), 0, 0)));
        form.Controls.Add(stack);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        cancel.Click += (_, _) => form.DialogResult = DialogResult.Cancel;
        ok.Click += (_, _) =>
        {
            if (first.TextLength < (confirm ? 8 : 1)) { error.Text = confirm ? "Use at least 8 characters." : "Enter the password."; return; }
            if (confirm && first.Text != second.Text) { error.Text = "The passwords do not match."; return; }
            form.DialogResult = DialogResult.OK;
        };
        return form.ShowDialog(owner) == DialogResult.OK ? first.Text : null;
    }
}
