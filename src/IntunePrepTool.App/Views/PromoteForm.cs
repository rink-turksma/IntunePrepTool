using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.App.Views;

/// <summary>What a rollout needs from the application.</summary>
/// <param name="Edit">Makes sure that this window may change the library. False: the user does not want to, or someone else is editing.</param>
/// <param name="Build">The files of one version, made when they are needed.</param>
/// <param name="Connect">Signs in to a tenant to change it.</param>
internal sealed record RolloutAccess(LibraryLocation Location, Func<LibraryWriter?> Writer, Func<bool> Edit, Func<LibrarySnapshot, Guid, LibraryBuild> Build,
    Func<LibraryTenant, CancellationToken, Task<RolloutTenant>> Connect);

/// <summary>
/// Version → zone → Test or Production → review → roll out. A review only reads. A rollout changes one tenant, after the user confirmed
/// that tenant, and shows afterwards what Intune has.
/// </summary>
internal sealed class PromoteForm : DialogForm
{
    private LibrarySnapshot _library;
    private readonly RolloutAccess? _access;
    private readonly Dictionary<Guid, RolloutResult> _results = [];
    private readonly TableLayoutPanel _layout;
    private LibraryBuild? _build;
    private readonly LibraryEntry _entry;
    private readonly LibraryVersion[] _versions;
    private readonly Func<LibraryTenant, CancellationToken, Task<TenantDirectory?>> _connect;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Top };
    private readonly Label _state = Ui.Secondary("", S(620));
    private PromotionTenant[] _tenants = [];
    private bool _loading;

    internal readonly ModernComboBox Version = new() { AccessibleName = "Version" };
    internal readonly ModernComboBox Zone = new() { AccessibleName = "Zone" };
    internal readonly ModernRadioButton Test = new() { Text = "Test", AutoSize = true };
    internal readonly ModernRadioButton Production = new() { Text = "Production", AutoSize = true };
    internal readonly ModernComboBox Older = new() { AccessibleName = "Older version" };
    internal readonly ModernButton Review = new("Review", ButtonVariant.Primary, Icons.Search);
    internal readonly ActionTable Tenants = new("Tenants", ("Tenant", 170), ("Organization", 150), ("Status", 130), ("What would happen", 330)) { Dock = DockStyle.Fill, Margin = Padding.Empty };
    internal readonly TextBox Details = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = Theme.Body,
        BackColor = Theme.Surface, ForeColor = Theme.Text, AccessibleName = "Details of the tenant"
    };
    internal readonly ModernButton RollOut = new("Roll out…", ButtonVariant.Primary) { Visible = false };
    internal bool Busy { get; private set; }

    /// <summary>Asks the user. Nothing in Intune changes without a yes.</summary>
    internal Func<PromotionPlan, PromotionTenant, bool> Confirm;

    /// <summary>Something was saved in the library.</summary>
    public bool Changed { get; private set; }
    internal PromotionPlan? Plan { get; private set; }

    /// <param name="versionId">The version that was selected in the library.</param>
    public PromoteForm(LibrarySnapshot library, LibraryEntry entry, Guid? versionId, Func<LibraryTenant, CancellationToken, Task<TenantDirectory?>> connect, RolloutAccess? access = null)
    {
        (_library, _entry, _connect, _access) = (library, entry, connect, access);
        Confirm = Ask;
        _versions = [.. LibraryVersion.NewestFirst(library.Versions.Where(v => v.PackageId == entry.PackageId))];
        Text = "Promote  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(940), S(660));
        MinimumSize = new Size(S(900), S(660));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = _layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var (type, size) in new[] { (SizeType.AutoSize, 0f), (SizeType.AutoSize, 0f), (SizeType.AutoSize, 0f), (SizeType.Percent, 58f), (SizeType.Percent, 42f), (SizeType.AutoSize, 0f) })
            layout.RowStyles.Add(new(type, size));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text($"Promote {entry.Name}", Theme.Title, Theme.Text, S(880)).With(l => l.UseMnemonic = false));
        intro.Controls.Add(Ui.Secondary("The chosen version supersedes older versions in Intune. The groups of this zone move to it: older versions lose their assignment for these groups. " +
            "Other groups and zones keep what they have. Nothing changes until you roll it out, one tenant at a time.", S(880)).With(l => l.Margin = new Padding(0, S(4), 0, S(12))));
        layout.Controls.Add(intro, 0, 0);

        var choices = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(16), S(12), S(16), S(10)), Margin = new Padding(0, 0, 0, S(12)), Height = S(86) };
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 2, BackColor = Color.Transparent };
        foreach (var style in new ColumnStyle[] { new(SizeType.Percent, 50), new(SizeType.Percent, 50), new(SizeType.AutoSize), new(SizeType.Absolute, S(206)), new(SizeType.AutoSize) }) fields.ColumnStyles.Add(style);
        fields.RowStyles.Add(new(SizeType.AutoSize));
        fields.RowStyles.Add(new(SizeType.AutoSize));
        foreach (var (title, column) in new[] { ("1   Version", 0), ("2   Zone", 1), ("3   For", 2), ("4   Older version", 3) })
            fields.Controls.Add(new Label { Text = title, AutoSize = true, Font = Theme.BodyStrong, ForeColor = Theme.Text, Margin = new Padding(0, 0, 0, S(4)) }, column, 0);
        Version.Dock = Zone.Dock = DockStyle.Top;
        Version.Margin = Zone.Margin = new Padding(0, 0, S(16), 0);
        fields.Controls.Add(Version, 0, 1);
        fields.Controls.Add(Zone, 1, 1);
        var audience = Ui.Row();
        audience.Margin = new Padding(0, S(4), S(16), 0);
        Test.Margin = new Padding(0, 0, S(12), 0);
        Production.Margin = Padding.Empty;
        audience.Controls.AddRange([Test, Production]);
        fields.Controls.Add(audience, 2, 1);
        Older.Dock = DockStyle.Top;
        Older.Margin = new Padding(0, 0, S(16), 0);
        Older.Items.AddRange(["Uninstall it first", "Install over it"]);
        Older.SelectedIndex = 0;
        fields.Controls.Add(Older, 3, 1);
        fields.Controls.Add(Review, 4, 1);
        choices.Controls.Add(fields);
        layout.Controls.Add(choices, 0, 1);
        layout.Controls.Add(_message, 0, 2);

        var table = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(8)), Margin = new Padding(0, 0, 0, S(12)) };
        table.Controls.Add(Tenants);
        layout.Controls.Add(table, 0, 3);
        var details = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(16), S(12), S(8), S(10)), Margin = Padding.Empty };
        details.Controls.Add(Details);
        layout.Controls.Add(details, 0, 4);

        var close = new ModernButton("Close") { DialogResult = DialogResult.Cancel };
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, S(12), 0, 0) };
        footer.ColumnStyles.Add(new(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.Controls.Add(_state.With(l => l.Anchor = AnchorStyles.Left), 0, 0);
        RollOut.Visible = access != null;
        RollOut.Margin = new Padding(0, 0, S(8), 0);
        footer.Controls.Add(RollOut, 1, 0);
        footer.Controls.Add(close, 2, 0);
        layout.Controls.Add(footer, 0, 5);
        CancelButton = close;

        Version.Items.AddRange([.. _versions.Select(v => (object)v.Version)]);
        Version.SelectedIndex = Math.Max(_versions.Length > 0 ? 0 : -1, Array.FindIndex(_versions, v => v.VersionId == versionId));
        Zone.Items.AddRange([.. library.Zones.Select(z => (object)$"{z.Name}  ·  {library.Tenants.Count(t => t.Zones.Contains(z.ZoneId))} tenant(s)")]);
        // No zone and no audience beforehand: both are a decision of the user.
        Version.SelectedIndexChanged += (_, _) => Forget();
        Zone.SelectedIndexChanged += (_, _) => Forget();
        Older.SelectedIndexChanged += (_, _) => Forget();
        Test.CheckedChanged += (_, _) => Forget();
        Production.CheckedChanged += (_, _) => Forget();
        Review.Click += async (_, _) => await ReviewAsync();
        RollOut.Click += async (_, _) => await RollOutAsync();
        Tenants.RowPicked += () =>
        {
            if (_loading) return;
            ShowDetails();
            ShowState();
        };
        if (library.Zones.Count == 0) _message.Show(StatusKind.Info, "There are no zones yet", "Make a zone in Settings → Tenant zones and choose it for your tenants.");
        Forget();
    }

    /// <summary>A review only belongs to the choices it was made with.</summary>
    private void Forget()
    {
        Plan = null;
        _tenants = [];
        _results.Clear();
        _loading = true;
        Tenants.Rows.Clear();
        _loading = false;
        Details.Text = "";
        if (_library.Zones.Count > 0) _message.Visible = false;
        ShowState();
    }

    private void ShowState()
    {
        var chosen = Version.SelectedIndex >= 0 && Zone.SelectedIndex >= 0 && (Test.Checked || Production.Checked);
        Version.Enabled = Zone.Enabled = Older.Enabled = Test.Enabled = Production.Enabled = !Busy;
        Review.Enabled = chosen && !Busy;
        RollOut.Enabled = !Busy && Picked is { State: PromotionState.Ready };
        if (!Busy) _state.Text = Plan != null ? Picked is { State: PromotionState.Ready } ready ? $"Roll out changes only {ready.Tenant.Name}." : "" : chosen ? "Review reads the tenants in this zone." : "Choose a version, a zone, and Test or Production.";
    }

    private PromotionTenant? Picked => Plan != null && Tenants.Index >= 0 && Tenants.Index < _tenants.Length ? _tenants[Tenants.Index] : null;

    private bool Ask(PromotionPlan plan, PromotionTenant tenant)
    {
        const int shown = 8;
        var steps = tenant.Steps.Where(s => s.Kind != PromotionStepKind.Keep).Select(s => "•  " + s.Text).ToArray();
        var go = new TaskDialogButton("Roll out");
        var page = new TaskDialogPage
        {
            Caption = "Promote", Icon = TaskDialogIcon.Warning, Heading = $"Roll out {plan.Package.Name} {plan.Version.Version} to {plan.Audience} in {tenant.Tenant.Name}?",
            Text = string.Join(Environment.NewLine, steps.Take(shown)) + (steps.Length > shown ? $"{Environment.NewLine}•  and {steps.Length - shown} more, see the details" : "") +
                   $"{Environment.NewLine}{Environment.NewLine}This changes Intune. The devices and users in these groups get it at their next check-in.",
            Buttons = { go, TaskDialogButton.Cancel }, DefaultButton = TaskDialogButton.Cancel
        };
        return TaskDialog.ShowDialog(this, page) == go;
    }

    private async Task RollOutAsync()
    {
        if (Busy || _access is not { } access || Plan is not { } plan || Picked is not { State: PromotionState.Ready } tenant) return;
        if (!Confirm(plan, tenant) || !access.Edit()) return;
        Busy = true;
        ShowState();
        _message.Visible = false;
        RolloutResult? result = null;
        using var progress = new ProgressForm("Promote", $"{plan.Package.Name} {plan.Version.Version}  →  {plan.Audience} in {tenant.Tenant.Name}", async (log, ct) =>
        {
            try
            {
                if (_build?.VersionId != plan.Version.VersionId)
                {
                    _build?.Dispose();
                    _build = access.Build(_library, plan.Version.VersionId);
                }
                var build = _build!;
                result = await Task.Run(() => LibraryRollout.RunAsync(access.Location, access.Writer(), plan, tenant.Tenant.TenantId, build, token => access.Connect(tenant.Tenant, token), log, ct));
                return result.Message;
            }
            // Whatever is thrown happened before the first change.
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { throw new InvalidOperationException("Nothing was changed. " + ex.Message, ex); }
        });
        _layout.Visible = false;
        Controls.Add(progress);
        progress.BringToFront();
        try
        {
            await progress.RunAsync();
            if (result != null)
            {
                Changed |= result.Results.Count > 0;
                // The next review starts from what was just saved.
                try { _library = await Task.Run(() => LibraryStore.Open(access.Location.Folder, access.Location.LibraryId, access.Location.Mode)); }
                catch (LibraryStorageException) { }
            }
        }
        finally
        {
            Controls.Remove(progress);
            _layout.Visible = true;
            Busy = false;
        }
        if (result is null) _message.Show(StatusKind.Info, $"{tenant.Tenant.Name} was not changed", progress.ResultText ?? "");
        else
        {
            _results[tenant.Tenant.TenantId] = result;
            var after = result.After ?? tenant with { State = PromotionState.Blocked, Steps = [], Blockers = ["This tenant could not be read again. Choose Review before you continue."], Notes = [] };
            var row = Tenants.Index;
            _tenants[row] = after;
            Plan = plan with { Tenants = [.. _tenants] };
            _loading = true;
            Tenants.Reload(Rows(), row);
            _loading = false;
            _message.Show(result.State switch { RolloutState.Done => StatusKind.Success, RolloutState.NothingChanged => StatusKind.Warning, _ => StatusKind.Danger },
                result.State switch { RolloutState.Done => "Rolled out", RolloutState.NothingChanged => "Nothing was changed", _ => "Not complete" }, result.Message);
            ShowDetails();
        }
        ShowState();
        _message.Parent?.PerformLayout();
    }

    private IEnumerable<string[]> Rows() => _tenants.Select(t => new[] { t.Tenant.Name, t.Tenant.Organization ?? "—", Status(t.State), Summary(t) });

    /// <summary>Closing now would leave the user without the outcome. Cancel stops at the next safe moment.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (Busy && !_layout.Visible && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        base.OnFormClosing(e);
    }

    private async Task ReviewAsync()
    {
        if (Busy) return;
        Forget();
        Busy = true;
        var version = _versions[Version.SelectedIndex];
        var zone = _library.Zones[Zone.SelectedIndex];
        var audience = Test.Checked ? LibraryAudience.Test : LibraryAudience.Production;
        ShowState();
        try
        {
            var apps = await Task.Run(() => LibraryPackages.AppList(_library, version.VersionId));
            var readings = new List<PromotionReading>();
            foreach (var tenant in LibraryTargets.Tenants(_library, _entry.PackageId).Where(t => t.OwnVariant is null && t.ZoneId == zone.ZoneId).Select(t => t.Tenant))
            {
                _state.Text = $"Reading {tenant.Name}…";
                readings.Add(await ReadAsync(tenant));
                if (_lifetime.IsCancellationRequested) return;
            }
            Plan = LibraryPromotion.Plan(_library, version.VersionId, zone.ZoneId, audience, apps, readings, Older.SelectedIndex == 0);
            _tenants = [.. Plan.Tenants];
            _loading = true;
            Tenants.Reload(Rows(), _tenants.Length > 0 ? 0 : -1);
            _loading = false;
            if (_tenants.Length == 0) _message.Show(StatusKind.Info, $"{zone.Name} has no tenants", "Choose this zone for a tenant in Settings → Tenant zones.");
            ShowDetails();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { if (!IsDisposed) _message.Show(StatusKind.Danger, "The version could not be read", ex.Message); }
        finally
        {
            Busy = _loading = false;
            if (!IsDisposed) ShowState();
        }
        _message.Parent?.PerformLayout();
    }

    /// <summary>A tenant that cannot be read becomes a blocked line. The others still get their proposal.</summary>
    private async Task<PromotionReading> ReadAsync(LibraryTenant tenant)
    {
        try
        {
            if (await _connect(tenant, _lifetime.Token) is not { } directory)
                return PromotionReading.Failed(tenant.TenantId, "This tenant is not on this PC. Add it in Settings → Tenants.");
            if (directory.FilterProblem is { } problem) return PromotionReading.Failed(tenant.TenantId, problem);
            string[] names = directory.LocalName is { } name ? [tenant.Name, name] : [tenant.Name];
            return await Task.Run(() => LibraryPromotion.ReadAsync(_library, _entry.PackageId, tenant.TenantId, names, directory.Directory, directory.Filters,
                directory.MissingPermissions ?? [], _lifetime.Token));
        }
        catch (Exception ex) when (ex is GraphException or HttpRequestException or InvalidOperationException or OperationCanceledException or IOException or InvalidDataException
                                       or Microsoft.Identity.Client.MsalException or System.Security.Cryptography.CryptographicException)
        {
            return PromotionReading.Failed(tenant.TenantId, ex.Message);
        }
    }

    private static string Status(PromotionState state) => state switch
    {
        PromotionState.NotApplicable => "Not for this one", PromotionState.UpToDate => "Up to date", PromotionState.Ready => "Ready", _ => "Blocked"
    };

    private static string Summary(PromotionTenant tenant)
    {
        if (tenant.State == PromotionState.Blocked) return tenant.Blockers[0];
        if (tenant.State == PromotionState.NotApplicable) return tenant.Notes[0];
        if (tenant.State == PromotionState.UpToDate) return "Nothing to do";
        string? Count(PromotionStepKind kind, string one, string more) => tenant.Steps.Count(s => s.Kind == kind) switch { 0 => null, 1 => "1 " + one, var n => $"{n} {more}" };
        return string.Join(", ", new[]
        {
            Count(PromotionStepKind.Publish, "new app", "new apps"), Count(PromotionStepKind.Supersede, "older app superseded", "older apps superseded"), Count(PromotionStepKind.Add, "assignment added", "assignments added"),
            Count(PromotionStepKind.Change, "changed", "changed"), Count(PromotionStepKind.Remove, "removed from another version", "removed from another version")
        }.OfType<string>());
    }

    private void ShowDetails()
    {
        if (Tenants.Index < 0 || Tenants.Index >= _tenants.Length || Plan is null)
        {
            Details.Text = "";
            return;
        }
        var tenant = _tenants[Tenants.Index];
        var lines = new List<string>();
        void Part(string title, IEnumerable<string> items)
        {
            var all = items.ToArray();
            if (all.Length == 0) return;
            if (lines.Count > 0) lines.Add("");
            lines.Add(title);
            lines.AddRange(all.Select(i => "  •  " + i));
        }
        if (_results.TryGetValue(tenant.Tenant.TenantId, out var result)) Part("What happened", result.Results);
        Part("Blocked", tenant.Blockers);
        Part(tenant.State == PromotionState.Blocked ? "Steps, once this is solved" : $"Steps for {Plan.Audience} in {tenant.Tenant.Name}", tenant.Steps.Select(s => s.Text + Id(s)));
        Part("Good to know", tenant.State is PromotionState.Ready or PromotionState.Blocked && tenant.Steps.Count > 0
            ? [.. tenant.Notes, "Whether someone is in more than one group cannot be seen here."] : tenant.Notes);
        Details.Lines = [.. lines];
    }

    /// <summary>Names are not unique, so the ID is there too.</summary>
    private static string Id(PromotionStep step) => (step.Assignment ?? step.Before)?.GroupId is { } id ? $"   ({id})" : "";

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_lifetime.IsCancellationRequested) _lifetime.Cancel();
        if (disposing) _build?.Dispose();
        base.Dispose(disposing);
    }
}
