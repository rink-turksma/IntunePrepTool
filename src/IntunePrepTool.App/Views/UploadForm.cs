using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Upload to Intune: choose the tenant, the Win32 apps (from the last Create .intunewin) and per app the
/// existing tenant app it supersedes (loaded from the tenant). Apps are uploaded in install order;
/// dependencies follow the package, supersedence the choice made here.
/// </summary>
internal sealed class UploadForm : DialogForm
{
    private sealed record TenantItem(Tenant Tenant)
    {
        public override string ToString() => Tenant.Name;
    }

    private sealed class AppRow
    {
        public required Win32AppDefinition App { get; init; }
        public required ModernCheckBox Include { get; init; }
        public required Label Summary { get; init; }
        public required ModernButton Choose { get; init; }
        public required Label AssignSummary { get; init; }
        public required ModernButton Assign { get; init; }
        public required bool Built { get; init; }
        public required ModernComboBox Mode { get; init; }

        /// <summary>The app of the previous upload to this tenant, when it is still there.</summary>
        public TenantApp? Previous { get; set; }

        public bool Update => Previous is not null && Mode.SelectedIndex == 1;

        /// <summary>Not part of the request of an AI client, or not possible as it was asked.</summary>
        public bool Blocked { get; set; }

        /// <summary>A request starts without the assignments that are saved in the package, until the user opens them here.</summary>
        public bool IgnoreSaved { get; set; }
        public List<Supersedence> Supersedes { get; set; } = [];
    }

    private readonly AppServices _services;
    private readonly PackageProject _project;
    private readonly ExternalInstaller? _external;
    private readonly ApprovalRequest? _request;
    private bool _prefilled, _finished;
    private readonly ModernComboBox _tenant = new() { Width = S(360) };
    private readonly ModernButton _reload = new("Load apps from tenant", ButtonVariant.Secondary, Icons.Refresh);
    private readonly Label _tenantState = Ui.Caption(string.Empty, S(640));
    private readonly List<AppRow> _rows = [];
    private IReadOnlyList<TenantApp> _tenantApps = [];
    private IntuneDirectory? _directory;
    private IReadOnlyList<AssignmentFilter> _filters = [];
    private string? _filterProblem;
    private readonly InfoBar _message = new() { Visible = false };
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = Theme.Mono,
        BackColor = Theme.SurfaceSubtle, ForeColor = Theme.Text, Dock = DockStyle.Fill, WordWrap = true, AccessibleName = "Upload log"
    };
    private readonly ModernButton _upload = new("Upload", ButtonVariant.Primary, Icons.Upload);
    private readonly ModernButton _close = new("Close");
    private CancellationTokenSource? _cts;
    private bool _running;
    private string? _token;
    private string? _tokenTenant;

    /// <summary>True when at least one app was uploaded (the package then has new app IDs to save).</summary>
    public bool Uploaded { get; private set; }

    /// <summary>Everything that this window put in Intune, with the outcome per step.</summary>
    public IReadOnlyCollection<UploadedApp> Results => _results.Values;
    private readonly Dictionary<AppTarget, UploadedApp> _results = [];

    /// <summary>True when assignments were changed (saved in the package even without an upload).</summary>
    public bool Changed { get; private set; }

    public UploadForm(AppServices services, PackageProject project, string? defaultTenant, ExternalInstaller? external = null, ApprovalRequest? request = null)
    {
        _request = request;
        _services = services;
        _project = project;
        _external = external;
        Text = "Upload to Intune  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(1220), S(820));
        MinimumSize = new Size(S(820), S(640));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text($"Upload {project.Name} to Intune", Theme.Title));
        intro.Controls.Add(Ui.Secondary(request != null ? $"An AI client asks for this upload of version {project.Version}. Check the tenant and the apps. Nothing is sent before you choose Upload." +
                                        (project.GetWin32Apps().Any(a => request.Apps.Contains(a.Key) && a.Components.Any(c => c is Core.Packaging.Components.PowerShellScriptComponent or Core.Packaging.Components.ScheduledTaskComponent))
                                            ? " It contains script code: read it in the package editor first." : "") +
                                        Environment.NewLine + project.FilePath :
                                        external != null ? $"Existing archive: {external.File}. Settings apply to this upload only." :
                                        "Each Win32 app is uploaded from its last Create .intunewin, in install order. Dependencies between the apps " +
                                        "are set automatically. An app that you uploaded before can be updated in place, or superseded by a new app.", S(920))
            .With(l => l.Margin = new Padding(0, S(4), 0, S(12))));
        layout.Controls.Add(intro, 0, 0);

        var tenantCard = new StackCard { Padding = new Padding(S(22), S(16), S(22), S(10)), Margin = new Padding(0, 0, 0, S(12)), Dock = DockStyle.Fill };
        var tenantRow = Ui.Row();
        tenantRow.Controls.Add(_tenant);
        tenantRow.Controls.Add(_reload.With(b => b.Margin = new Padding(S(12), 0, 0, 0)));
        tenantCard.Add(Ui.Field("Tenant", tenantRow, null, S(900)), stretch: false);
        tenantCard.Add(_tenantState, stretch: false);
        layout.Controls.Add(tenantCard, 0, 1);

        var appsCard = new StackCard { Padding = new Padding(S(22), S(16), S(22), S(12)), Margin = new Padding(0, 0, 0, S(12)), Dock = DockStyle.Fill };
        appsCard.Add(Ui.Section("Win32 apps"), stretch: false);
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, BackColor = Color.Transparent, Margin = new Padding(0, S(8), 0, 0) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(380)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(360)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(376))); // AutoSize keeps the width of the first text and cuts off longer ones
        grid.Controls.Add(Ui.Caption("App (install order)"), 0, 0);
        grid.Controls.Add(Ui.Caption("In Intune"), 1, 0);
        grid.Controls.Add(Ui.Caption("Assignments (saved per tenant)"), 2, 0);
        var row = 1;
        foreach (var app in project.GetWin32Apps())
        {
            var entry = project.FindApp(app.Target);
            var found = PathProbe.File(entry?.LastIntuneWin); // null: the share doesn't answer
            var built = found == true;
            var include = new ModernCheckBox($"{app.DisplayName}  ·  {app.Target.DisplayName(true)}")
            {
                Checked = built, Enabled = built, AutoSize = true, Margin = new Padding(0, S(4), S(12), 0)
            };
            var info = Ui.Caption(built
                ? $"Built {entry!.LastBuildUtc?.ToLocalTime():g}" +
                    (entry.LastBuildFingerprint == null && _external == null ? " · Legacy build, changes not checked" : "")
                    + (request != null && BuildTest.Find(entry.LastIntuneWin, entry.LastBuildFingerprint) is { Passed: true } test ? $" · Passed in Windows Sandbox {test.TestedUtc.ToLocalTime():g}" : "")
                : found == null ? "The location of the .intunewin does not respond. Check the network and open Upload again."
                : "No .intunewin yet – use Create .intunewin first", S(380)).With(l => l.Margin = new Padding(S(26), 0, 0, S(8)));
            var cell = Ui.Stack();
            cell.Controls.Add(include);
            cell.Controls.Add(info);
            var summary = Ui.Secondary("New app, supersedes nothing", S(340)).With(l => l.Margin = new Padding(0, S(6), 0, S(2)));
            var choose = new ModernButton("Superseded apps…", ButtonVariant.Secondary) { Enabled = false, AccessibleName = $"Choose superseded apps for {app.DisplayName}" };
            var supersedeCell = Ui.Stack();
            var mode = new ModernComboBox { Width = S(330), Visible = false, Margin = new Padding(0, S(4), 0, 0), AccessibleName = $"New app or update for {app.DisplayName}" };
            mode.Items.AddRange(["Upload as a new app", "Update the existing app"]);
            mode.SelectedIndex = 0;
            supersedeCell.Controls.Add(mode);
            supersedeCell.Controls.Add(summary);
            supersedeCell.Controls.Add(choose.With(b => b.Margin = new Padding(0, 0, 0, S(8))));
            var assignSummary = Ui.Secondary("None", S(364)).With(l => l.Margin = new Padding(0, S(6), 0, S(2)));
            var assign = new ModernButton("Assignments…", ButtonVariant.Secondary, Icons.People) { Enabled = false, AccessibleName = $"Assignments of {app.DisplayName}" };
            var assignCell = Ui.Stack();
            assignCell.Controls.Add(assignSummary);
            assignCell.Controls.Add(assign.With(b => b.Margin = new Padding(0, 0, 0, S(8))));
            var appRow = new AppRow { App = app, Include = include, Summary = summary, Choose = choose, AssignSummary = assignSummary, Assign = assign, Built = built, Mode = mode,
                IgnoreSaved = request != null, Blocked = request != null && !request.Apps.Contains(app.Key) };
            mode.SelectedIndexChanged += (_, _) => { ShowSummary(appRow); ShowAssignments(appRow); UpdateButtons(); };
            choose.Click += (_, _) => ChooseSupersedence(appRow);
            assign.Click += (_, _) => EditAssignments(appRow);
            include.CheckedChanged += (_, _) => UpdateButtons();
            grid.Controls.Add(cell, 0, row);
            grid.Controls.Add(supersedeCell, 1, row);
            grid.Controls.Add(assignCell, 2, row);
            _rows.Add(appRow);
            row++;
        }
        appsCard.Add(grid, stretch: false);
        layout.Controls.Add(appsCard, 0, 2);

        var progress = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(16), S(12), S(16), S(12)), Margin = new Padding(0, 0, 0, S(8)) };
        progress.Controls.Add(_log);
        progress.Controls.Add(_message.With(m => m.Dock = DockStyle.Top));
        progress.Controls.Add(Ui.Section("Log").With(l => { l.Dock = DockStyle.Top; l.Padding = new Padding(0, 0, 0, S(8)); }));
        layout.Controls.Add(progress, 0, 3);

        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(8), 0, 0) };
        footer.Controls.Add(_close);
        footer.Controls.Add(_upload.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        layout.Controls.Add(footer, 0, 4);

        foreach (var tenant in services.Tenants.GetAll()) _tenant.Items.Add(new TenantItem(tenant));
        var preferred = _tenant.Items.Cast<TenantItem>()
            .FirstOrDefault(t => string.Equals(t.Tenant.Name, defaultTenant, StringComparison.OrdinalIgnoreCase));
        if (preferred is not null) _tenant.SelectedItem = preferred;
        else if (_tenant.Items.Count > 0 && request is null) _tenant.SelectedIndex = 0;

        if (request is not null)
        {
            // Opened by a program in the background: show it as a window of its own, in front.
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = MinimizeBox = true;
            Shown += (_, _) => { TopMost = true; Activate(); TopMost = false; };
        }

        _tenant.SelectedIndexChanged += async (_, _) =>
        {
            _directory = null;
            _tenantApps = [];
            foreach (var row in _rows) { row.Supersedes.Clear(); SetPrevious(row, null); ShowSummary(row); ShowAssignments(row); }
            _message.Visible = false;
            SelectMissing();
            await LoadTenantAppsAsync();
        };
        _reload.Click += async (_, _) => await LoadTenantAppsAsync();
        _upload.Click += async (_, _) => await UploadAsync();
        _close.Click += (_, _) =>
        {
            if (_running) _cts?.Cancel();
            else Close();
        };
        FormClosing += (_, e) =>
        {
            if (_running && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; _cts?.Cancel(); }
        };
        Shown += async (_, _) =>
        {
            if (_tenant.Items.Count == 0)
            {
                _message.Show(StatusKind.Warning, "No tenant yet", "Add a tenant on the Tenants page first.");
                UpdateButtons();
                return;
            }
            if (_request is not null && SelectedTenant is null)
                _message.Show(StatusKind.Warning, "Unknown tenant", $"{_request.Tenant} is not on the Tenants page any more.");
            else if (!_rows.Any(r => r.Built))
                _message.Show(StatusKind.Warning, "Nothing to upload yet", "Use Build → Create .intunewin first.");
            SelectMissing();
            await LoadTenantAppsAsync();
        };
        UpdateButtons();
    }

    private Tenant? SelectedTenant => (_tenant.SelectedItem as TenantItem)?.Tenant;

    private void Log(string line)
    {
        if (IsDisposed) return;
        _log.AppendText($"{DateTime.Now:T}  {line}{Environment.NewLine}");
    }

    // After a partial upload the package can be closed and opened again: don't offer the finished apps a second time.
    private void SelectMissing()
    {
        if (_request is not null)
        {
            foreach (var row in _rows) row.Include.Checked = row.Built && !row.Blocked;
            return;
        }
        var built = _rows.Where(r => r.Built).ToList();
        var done = _external is null && SelectedTenant is { } tenant
            ? built.Where(r => _project.FindApp(r.App.Target)?.IsUploaded(tenant.Name) == true).ToList() : [];
        var partial = done.Count > 0 && done.Count < built.Count;
        foreach (var row in built) row.Include.Checked = !partial || !done.Contains(row);
        if (partial)
            _message.Show(StatusKind.Info, "Part of this package is already in this tenant",
                $"{string.Join(", ", done.Select(r => r.App.DisplayName))}: uploaded from the same build, so not selected. Upload sends only the rest.");
    }

    private void UpdateButtons()
    {
        _upload.Enabled = !_running && !_finished && (_request is null || _directory is not null) && SelectedTenant is not null && _rows.Any(r => r.Include.Checked);
        _reload.Enabled = !_running && SelectedTenant is not null;
        _tenant.Enabled = !_running && _request is null;
        foreach (var row in _rows)
        {
            row.Include.Enabled = !_running && row.Built && !row.Blocked;
            row.Choose.Enabled = !_running && row.Built && !row.Blocked && _tenantApps.Count > 0 && !row.Update;
            row.Mode.Enabled = !_running && row.Built && !row.Blocked;
            row.Assign.Enabled = !_running && !row.Blocked && _directory is not null && SelectedTenant is not null && !row.Update;
        }
    }

    private async Task<string> TokenAsync(Tenant tenant, CancellationToken ct)
    {
        if (_token is not null && _tokenTenant == tenant.Name) return _token;
        Log($"Signing in to {tenant.Name} with the certificate…");
        _token = await new TenantConnection(_services.Http).AcquireTokenAsync(tenant, ct);
        _tokenTenant = tenant.Name;
        return _token;
    }

    private async Task LoadTenantAppsAsync()
    {
        if (_running || SelectedTenant is not { } tenant) return;
        await RunAsync(async ct =>
        {
            _tenantState.Text = "Loading the Win32 apps of the tenant…";
            var apps = await new IntuneUploader(_services.Http, await TokenAsync(tenant, ct)).ListWin32AppsAsync(ct);
            _tenantState.Text = $"{apps.Count} Win32 app(s) in {tenant.Name}. Certificate: {TenantCertificates.State(tenant).ToString().ToLowerInvariant()}.";
            Log($"Loaded {apps.Count} Win32 app(s) from {tenant.Name}.");
            _tenantApps = apps;
            _directory = new IntuneDirectory(_services.Http, await TokenAsync(tenant, ct));
            try
            {
                _filters = await _directory.ListWindowsFiltersAsync(ct);
                _filterProblem = null;
                Log($"Loaded {_filters.Count} Windows device filter(s).");
            }
            catch (GraphException ex)
            {
                _filters = [];
                _filterProblem = ex.Status == System.Net.HttpStatusCode.Forbidden
                    ? "Device filters could not be read: the app registration needs DeviceManagementConfiguration.Read.All (Tenants → Update permissions)."
                    : "Device filters could not be read: " + ex.Message;
                Log(_filterProblem);
            }
            foreach (var row in _rows)
            {
                // Keep choices that still exist; suggest the version this package uploaded last time. Replace, unless that one probably
                // accepts newer versions as well: then Intune would still see it after the update, and uninstall it again.
                row.Supersedes = row.Supersedes.Where(s => apps.Any(a => a.Id == s.AppId)).ToList();
                var previousId = _project.FindApp(row.App.Target)?.IntuneAppIds.GetValueOrDefault(tenant.Name);
                var previous = apps.FirstOrDefault(a => a.Id == previousId);
                SetPrevious(row, _external is null ? previous : null);
                if (row.Supersedes.Count == 0 && previous is not null)
                    row.Supersedes.Add(new Supersedence(previous.Id, previous.ToString(), Replace: !row.App.DetectNewerVersion));
                if (_request is not null && !_prefilled && !row.Blocked && _request.Update)
                {
                    if (previous is not null) row.Mode.SelectedIndex = 1;
                    else
                    {
                        // Asked for an update: never turn that into a new app without the user.
                        row.Blocked = true;
                        row.Include.Checked = false;
                        _message.Show(StatusKind.Warning, "The app to update is not in this tenant",
                            $"{row.App.DisplayName} was uploaded earlier, but that app is gone. Close this window, or upload it as a new app in IntunePrepTool.");
                    }
                }
                ShowSummary(row);
                ShowAssignments(row);
            }
            _prefilled = true;
        }, "The apps could not be loaded");
        if (_tenantApps.Count == 0 && !_tenantState.Text.Contains("Win32 app(s)", StringComparison.Ordinal))
            _tenantState.Text = "The apps of the tenant are not loaded. Supersedence can be chosen after Load apps from tenant.";
    }

    private static void SetPrevious(AppRow row, TenantApp? previous)
    {
        if (previous is null || previous.Id != row.Previous?.Id) row.Mode.SelectedIndex = 0;
        row.Previous = previous;
        row.Mode.Visible = previous is not null;
    }

    private void ChooseSupersedence(AppRow row)
    {
        // The previous upload of this app may be superseded, so nothing is excluded here.
        using var picker = new SupersedencePickerForm(row.App.DisplayName, _tenantApps, row.Supersedes, ownAppId: null);
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        row.Supersedes = picker.Result.ToList();
        ShowSummary(row);
    }

    private List<AppAssignment> AssignmentsOf(AppRow row) =>
        row.IgnoreSaved ? [] : SavedAssignments(row);

    private List<AppAssignment> SavedAssignments(AppRow row) =>
        SelectedTenant is { } tenant && _project.FindApp(row.App.Target)?.Assignments.GetValueOrDefault(tenant.Name) is { } list ? list : [];

    private void ShowAssignments(AppRow row)
    {
        if (row.Update)
        {
            row.AssignSummary.Text = "Stay as they are in Intune";
            row.AssignSummary.ForeColor = Theme.Text;
            return;
        }
        var list = AssignmentsOf(row);
        row.AssignSummary.Text = list.Count == 0 ? "None (assign later in Intune)" +
            (row.IgnoreSaved && SavedAssignments(row).Count is > 0 and var saved ? $"{Environment.NewLine}{saved} saved in the package, not used. Open Assignments to use them." : "") : string.Join(Environment.NewLine, list.Select(a => a.Description));
        row.AssignSummary.ForeColor = list.Count == 0 ? Theme.TextTertiary : Theme.Text;
    }

    private void EditAssignments(AppRow row)
    {
        if (SelectedTenant is not { } tenant || _directory is null) return;
        var entry = _project.FindApp(row.App.Target);
        if (entry is null) return;
        using var form = new AssignmentsForm(row.App.DisplayName, tenant.Name, SavedAssignments(row), _directory, _filters, _filterProblem);
        if (form.ShowDialog(this) != DialogResult.OK) return;
        if (form.Result.Count == 0) entry.Assignments.Remove(tenant.Name);
        else entry.Assignments[tenant.Name] = form.Result.ToList();
        row.IgnoreSaved = false;
        _project.MarkDirty();
        Changed = true;
        ShowAssignments(row);
    }

    private static void ShowSummary(AppRow row)
    {
        if (row.Update)
        {
            row.Summary.Text = $"{row.Previous} gets the new content, version, commands and detection. Name, texts, logo and supersedence stay.";
            row.Summary.ForeColor = Theme.Text;
            return;
        }
        row.Summary.Text = row.Supersedes.Count == 0
            ? "New app, supersedes nothing"
            : "Supersedes " + string.Join(Environment.NewLine + "Supersedes ", row.Supersedes.Select(s => $"{s.DisplayName}  ({(s.Replace ? "replace" : "update")})"));
        if (row.App.DetectNewerVersion && row.Supersedes.Any(s => s.Replace))
            row.Summary.Text += Environment.NewLine + "Use update: this package also detects newer versions. With replace, Intune can uninstall the new version again.";
        row.Summary.ForeColor = row.Supersedes.Count == 0 ? Theme.TextTertiary : Theme.Text;
    }

    private async Task UploadAsync()
    {
        if (_running || SelectedTenant is not { } tenant) return;
        var chosen = _rows.Where(r => r.Include.Checked).ToList();
        var supersedes = chosen
            .Where(r => r.Supersedes.Count > 0 && !r.Update)
            .ToDictionary(r => r.App.Target, r => (IReadOnlyList<Supersedence>)r.Supersedes.ToList());
        var updates = chosen.Where(r => r.Update).ToDictionary(r => r.App.Target, r => r.Previous!.Id);
        if (updates.Count > 0)
        {
            var page = new TaskDialogPage
            {
                Caption = "Upload to Intune", Icon = TaskDialogIcon.Warning, Heading = "Update the existing app in Intune?",
                Text = string.Join(Environment.NewLine, chosen.Where(r => r.Update).Select(r => $"{r.Previous}  →  {r.App.DisplayName} {_project.Version}")) +
                       $"{Environment.NewLine}{Environment.NewLine}The new content goes to everyone in {tenant.Name} who has this app assigned. " +
                       "Where it is required, devices install it when the new detection script does not find the app."
            };
            var update = new TaskDialogButton("Update");
            page.Buttons.Add(update);
            page.Buttons.Add(TaskDialogButton.Cancel);
            page.DefaultButton = TaskDialogButton.Cancel;
            if (TaskDialog.ShowDialog(this, page) != update) return;
        }
        await RunAsync(async ct =>
        {
            Log("Checking selected build files and sources…");
            var targets = chosen.Select(r => r.App.Target).ToArray();
            var plan = await Task.Run(() => IntuneUploader.Plan(_project, targets, supersedes, tenant.Name, _external, ct, updates), ct);
            // A second client could have started a retest while this approval window was open.
            if (_request is not null)
            {
                foreach (var target in targets)
                {
                    var entry = _project.FindApp(target);
                    if (BuildTest.Find(entry?.LastIntuneWin, entry?.LastBuildFingerprint) is not { Passed: true })
                        throw new InvalidOperationException($"{target.Key} has no current passing Sandbox test. Run ipt_test and request the upload again.");
                }
            }
            var without = chosen.Where(r => r.IgnoreSaved).Select(r => r.App.Target).ToHashSet();
            plan = [.. plan.Select(u => without.Contains(u.App.Target) ? u with { Assignments = [] } : u)];
            var existing = _project.Apps
                .Where(a => a.IntuneAppIds.ContainsKey(tenant.Name) && AppTarget.TryParse(a.Key, out _))
                .ToDictionary(a => { AppTarget.TryParse(a.Key, out var t); return t; }, a => a.IntuneAppIds[tenant.Name]);
            var uploader = new IntuneUploader(_services.Http, await TokenAsync(tenant, ct));
            var done = new List<UploadedApp>();
            // Keep the ID as soon as an app is in Intune, also when a later app fails or you cancel.
            void Keep(UploadedApp result)
            {
                _results[result.Target] = result; // the last one also has the relationships and assignments
                if (done.Any(d => d.Target == result.Target)) return;
                done.Add(result);
                if (_project.FindApp(result.Target) is not { } entry) return;
                entry.IntuneAppIds[tenant.Name] = result.AppId;
                entry.LastUploadUtc = DateTime.UtcNow;
                entry.LastUploadTenant = tenant.Name;
                _project.MarkDirty();
                Uploaded = true;
            }
            try
            {
                var results = await uploader.UploadAsync(_project, plan, tenant.CustomPrivacyUrl, existing, new Progress<string>(Log), ct, new Progress<UploadedApp>(Keep));
                foreach (var result in results) Keep(result);
                _finished = _request is not null; // one approval, one upload
                ShowResult(tenant, results);
            }
            catch (PartialUploadException ex)
            {
                foreach (var result in ex.Uploaded) Keep(result);
                ClearUploaded(done);
                ShowResult(tenant, ex.Uploaded, ex);
            }
            catch (OperationCanceledException) when (done.Count > 0)
            {
                ClearUploaded(done);
                Log("Cancelled.");
                _message.Show(StatusKind.Warning, "Cancelled after a part of the upload",
                    $"In Intune: {string.Join(", ", done.Select(d => d.DisplayName))}. The app IDs are saved in the package. " +
                    "Check dependencies, supersedence and assignments of these apps in Intune: they may not have been set.");
            }
        }, "The upload failed");
    }

    // A second click on Upload should only send what is missing, not create the finished apps again.
    private void ClearUploaded(IReadOnlyCollection<UploadedApp> done)
    {
        foreach (var row in _rows.Where(r => done.Any(d => d.Target == r.App.Target))) row.Include.Checked = false;
    }

    /// <summary>Clear outcome: the upload, and per app whether dependencies and supersedence were set (and confirmed).</summary>
    private void ShowResult(Tenant tenant, IReadOnlyList<UploadedApp> results, PartialUploadException? failure = null)
    {
        var lines = new List<string>();
        var problems = 0;
        foreach (var result in results)
        {
            lines.Add($"{result.DisplayName}: {(result.Updated ? "existing app updated" : "uploaded")}.");
            if (result.Relationships is { } relationships)
            {
                if (!relationships.Success) problems++;
                lines.Add(relationships.Success
                    ? $"  Dependencies and supersedence set and confirmed ({relationships.Lines.Count})."
                    : $"  Dependencies/supersedence NOT complete: {relationships.Error}");
                lines.AddRange(relationships.Lines.Select(l => "  " + l.Trim()));
            }
            if (result.Assignments is { } assignments)
            {
                if (!assignments.Success) problems++;
                lines.Add(assignments.Success
                    ? $"  Assignments set and confirmed ({assignments.Lines.Count})."
                    : $"  Assignments NOT complete: {assignments.Error}");
                lines.AddRange(assignments.Lines.Select(l => "  " + l.Trim()));
            }
            else if (result.Updated)
            {
                lines.Add("  Assignments and supersedence not changed.");
            }
            else
            {
                lines.Add("  No assignments configured for this tenant.");
            }
        }
        if (failure is not null)
        {
            // Short, so the log with the details stays visible.
            foreach (var line in lines) Log(line);
            var missing = string.Join(", ", failure.Missing.Select(m => m.App.DisplayName));
            _message.Show(StatusKind.Danger, $"{results.Count} of {results.Count + failure.Missing.Count} apps uploaded",
                $"Not uploaded: {missing}. {failure.Message}{Environment.NewLine}" +
                (problems == 0 ? "" : "Not every dependency, supersedence or assignment of the uploaded app(s) was set: see the log. ") +
                "The uploaded app(s) are saved in the package and no longer selected. Choose Upload to send only the rest.");
            Log($"ERROR: not uploaded: {missing}.");
            return;
        }
        var text = string.Join(Environment.NewLine, lines);
        if (problems == 0)
        {
            _message.Show(StatusKind.Success, $"Upload to {tenant.Name} succeeded", text + Environment.NewLine + "The app IDs are saved in the package.");
            Log("SUCCESS: upload finished" + (results.Any(r => r.Relationships is not null || r.Assignments is not null) ? ", relationships/assignments confirmed." : "."));
        }
        else
        {
            _message.Show(StatusKind.Warning, "Uploaded, but not everything was set",
                text + Environment.NewLine + "The app(s) are in Intune. Set what is missing in Intune → app → Properties, or upload again.");
            Log($"WARNING: {problems} step(s) not complete (relationships or assignments).");
        }
        if (_request is not null) return;
        MessageBox.Show(this, text, problems == 0 ? "Upload succeeded" : "Upload done – not everything was set",
            MessageBoxButtons.OK, problems == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private async Task RunAsync(Func<CancellationToken, Task> work, string failure)
    {
        _running = true;
        _cts = new CancellationTokenSource();
        _close.Text = "Cancel";
        UpdateButtons();
        try
        {
            await work(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            Log("Cancelled.");
        }
        catch (Exception ex) when (ex is GraphException or Microsoft.Identity.Client.MsalException or InvalidOperationException
                                       or InvalidDataException or HttpRequestException or TimeoutException or IOException
                                       or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Log("ERROR: " + ex.Message);
            _message.Show(StatusKind.Danger, failure, ex.Message);
            if (ex is GraphException { Status: System.Net.HttpStatusCode.Unauthorized }) _token = null;
        }
        finally
        {
            _running = false;
            _cts.Dispose();
            _cts = null;
            if (!IsDisposed)
            {
                _close.Text = "Close";
                UpdateButtons();
            }
        }
    }
}
