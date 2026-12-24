using System.Diagnostics;
using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Prerequisites: one place to see and install everything IntunePrepTool needs.
/// - Checks run automatically (in parallel) and always compare with the newest version online.
/// - "Install &amp; update" handles all required and recommended items with one administrator prompt.
/// - Live output while installing; per-item buttons for optional tools.
/// </summary>
internal sealed class PrerequisitesView : AppView
{
    private readonly IShell _shell;
    private readonly PrerequisiteService _service;
    private readonly Dictionary<string, PrerequisiteRow> _rows = [];
    private readonly ScrollStack _page = new();
    private readonly InfoBar _intro = new();
    private readonly InfoBar _result = new() { Visible = false };
    private readonly SummaryCard _summary = new();
    private readonly StackCard _activity = new() { Visible = false };
    private readonly TextBox _log = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None,
        Font = Theme.Mono,
        BackColor = Theme.SurfaceSubtle,
        ForeColor = Theme.Text,
        Height = S(220),
        WordWrap = true
    };
    private ModernButton? _checkButton;
    private ModernButton? _installButton;
    private CancellationTokenSource? _cts;
    private bool _installing;

    public PrerequisitesView(IShell shell)
    {
        _shell = shell;
        _service = shell.Services.Prerequisites;
        Controls.Add(_page);

        // First start welcome
        _intro.Show(StatusKind.Info, "Welcome to IntunePrepTool 2.0.",
            "Let's get this device ready. Click Install & update to install the required tools and PowerShell modules in one go — " +
            "IntunePrepTool always uses the newest versions from the PowerShell Gallery and GitHub.");
        _intro.SetActions(new ModernButton("Got it", ButtonVariant.Secondary).With(b => b.Click += (_, _) => DismissIntro()));
        _intro.Visible = !shell.Services.Settings.PrerequisitesIntroShown;
        _page.Add(_intro);

        _page.Add(_result);
        _page.Add(_summary);

        AddSection(PrerequisiteLevel.Required, "Required", "Needed to create .intunewin files and upload them to Intune.");
        AddSection(PrerequisiteLevel.Recommended, "Recommended", "Used by common features: adding tenants, Winget and testing scripts.");
        AddSection(PrerequisiteLevel.Optional, "Optional", "Only needed for specific tools, or to test in a clean Windows. Install them when you need them.");

        BuildActivityCard();
        _page.Add(_activity);
        _page.Add(BuildOptionsCard());

        _service.StatusChanged += OnServiceChanged;
        _service.BusyChanged += OnServiceChanged;
    }

    public override string Title => "Prerequisites";
    public override string Subtitle => "Tools and PowerShell modules IntunePrepTool needs. Always checked against the newest version.";
    public override string? NavKey => "prerequisites";

    public override IEnumerable<Control> CreateHeaderActions()
    {
        _checkButton = new ModernButton("Check again", ButtonVariant.Secondary, Icons.Refresh);
        _checkButton.Click += async (_, _) => await _service.CheckAllAsync();

        _installButton = new ModernButton("Install & update", ButtonVariant.Primary, Icons.Download);
        _installButton.Click += async (_, _) => await InstallAsync(_service.RecommendedActions);

        UpdateHeaderButtons();
        return [_checkButton, _installButton];
    }

    public override void OnActivated()
    {
        RefreshAll();
        if (_service.LastCheckedUtc is null && !_service.IsBusy)
            _ = _service.CheckAllAsync();
    }

    public override void OnDeactivated()
    {
        if (!_shell.Services.Settings.PrerequisitesIntroShown)
            DismissIntro();
    }

    private void AddSection(PrerequisiteLevel level, string title, string description)
    {
        var card = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(8)) };
        card.Add(Ui.Section(title), stretch: false);
        card.Add(Ui.Secondary(description, 0).With(l => l.Margin = new Padding(0, S(2), 0, S(10))));

        foreach (var item in _service.Items.Where(i => i.Info.Level == level))
        {
            var row = new PrerequisiteRow(item.Info);
            row.ActionClicked += async (_, _) => await InstallAsync([item.Info.Id]);
            _rows[item.Info.Id] = row;
            card.Add(row);
        }

        _rows.Values.Where(r => r.Parent == card.Body).LastOrDefault()?.HideDivider();
        _page.Add(card);
    }

    private void BuildActivityCard()
    {
        _activity.Padding = new Padding(S(24), S(20), S(24), S(20));
        var header = new TableLayoutPanel { ColumnCount = 2, Height = S(36), BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(8)) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(Ui.Section("Activity"), 0, 0);
        header.Controls.Add(new ModernButton("Copy log", ButtonVariant.Subtle, Icons.Copy).With(b =>
        {
            b.Margin = Padding.Empty;
            b.Click += (_, _) => { if (_log.TextLength > 0) Clipboard.SetText(_log.Text); };
        }), 1, 0);
        _activity.Add(header);

        var frame = new Card { BackColor = Theme.SurfaceSubtle, Padding = new Padding(S(12), S(10), S(6), S(10)), Height = S(240), Margin = Padding.Empty, Radius = Theme.RadiusControl };
        _log.Dock = DockStyle.Fill;
        frame.Controls.Add(_log);
        _activity.Add(frame);
    }

    private Control BuildOptionsCard()
    {
        var settings = _shell.Services.Settings;
        var card = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(16)) };
        card.Add(Ui.Section("Options"), stretch: false);

        card.Add(Ui.Text("Install PowerShell modules for", Theme.BodyStrong).With(l => l.Margin = new Padding(0, S(10), 0, S(2))), stretch: false);
        var allUsers = new ModernRadioButton("All users (recommended)") { Checked = settings.ModuleScope == ModuleInstallScope.AllUsers, Margin = new Padding(0, S(4), 0, 0) };
        var allUsersHint = Ui.Caption("Installed in Program Files. You approve the installation once as administrator.").With(l => l.Margin = new Padding(S(26), 0, 0, S(4)));
        var currentUser = new ModernRadioButton("Current user only") { Checked = settings.ModuleScope == ModuleInstallScope.CurrentUser, Margin = new Padding(0, S(4), 0, 0) };
        var currentUserHint = Ui.Caption("No administrator approval needed. Not advised when your Documents folder is synced by OneDrive.").With(l => l.Margin = new Padding(S(26), 0, 0, S(8)));

        void ScopeChanged(object? sender, EventArgs e)
        {
            if (sender is RadioButton { Checked: false }) return;
            settings.ModuleScope = currentUser.Checked ? ModuleInstallScope.CurrentUser : ModuleInstallScope.AllUsers;
            settings.Save();
        }
        allUsers.CheckedChanged += ScopeChanged;
        currentUser.CheckedChanged += ScopeChanged;

        var scopeGroup = Ui.Stack();
        scopeGroup.Controls.AddRange([allUsers, allUsersHint, currentUser, currentUserHint]);
        card.Add(scopeGroup, stretch: false);

        var startup = new ToggleSwitch("Check for newer versions when IntunePrepTool starts") { Checked = settings.CheckPrerequisitesAtStartup, Margin = new Padding(0, S(6), 0, S(10)) };
        startup.CheckedChanged += (_, _) => { settings.CheckPrerequisitesAtStartup = startup.Checked; settings.Save(); };
        card.Add(startup, stretch: false);

        var tools = Ui.Row();
        tools.Margin = new Padding(0, S(4), 0, S(4));
        tools.Controls.Add(Ui.Secondary($"Tools folder:  {AppPaths.ToolsFolder}", 0).With(l => l.Margin = new Padding(0, S(8), S(12), 0)));
        tools.Controls.Add(new ModernButton("Open", ButtonVariant.Subtle, Icons.FolderOpen).With(b => b.Click += (_, _) =>
        {
            Directory.CreateDirectory(AppPaths.ToolsFolder);
            Process.Start(new ProcessStartInfo(AppPaths.ToolsFolder) { UseShellExecute = true });
        }));
        card.Add(tools, stretch: false);

        card.Add(Ui.Caption(LocalEnvironment.IsElevated
            ? "IntunePrepTool is running as administrator."
            : "IntunePrepTool is running without administrator rights; Windows asks for approval when an installation needs it.", 0)
            .With(l => l.Margin = new Padding(0, S(4), 0, S(4))));
        return card;
    }

    private async Task InstallAsync(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0 || _service.IsBusy) return;

        var plan = _service.BuildPlan(ids);
        if (plan.IsEmpty)
            return;

        // Confirm with a native task dialog that lists exactly what will happen.
        var steps = string.Join("\n", plan.Steps.Select(s => "•  " + s.Title + (s.RequiresAdmin && !LocalEnvironment.IsElevated ? "  (admin)" : string.Empty)));
        var install = new TaskDialogButton("Install");
        var page = new TaskDialogPage
        {
            Caption = "Prerequisites",
            Heading = plan.Steps.Count == 1 ? plan.Steps[0].Title : $"Install and update {ids.Count} items?",
            Text = steps,
            Icon = TaskDialogIcon.Information,
            Buttons = { install, TaskDialogButton.Cancel },
            Footnote = plan.NeedsAdmin && !LocalEnvironment.IsElevated
                ? new TaskDialogFootnote("Windows asks for administrator approval once for all steps marked (admin).")
                : null
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) != install)
            return;

        _installing = true;
        _result.Visible = false;
        _activity.Visible = true;
        _log.Clear();
        foreach (var id in ids)
            if (_rows.TryGetValue(id, out var row)) row.SetInstalling(true);
        RefreshAll();
        _shell.SetStatus("Installing prerequisites...", busy: true);

        _cts = new CancellationTokenSource();
        var log = new Progress<string>(AppendLog);
        InstallResult result;
        try
        {
            result = await _service.InstallAsync(ids, log, _cts.Token);
        }
        finally
        {
            _installing = false;
            foreach (var row in _rows.Values) row.SetInstalling(false);
        }

        if (IsDisposed) return;

        if (result.Cancelled)
            _result.Show(StatusKind.Warning, "Installation cancelled.", "Administrator approval was declined or the installation was stopped. Nothing else was changed.");
        else if (result.Success && ids.Any(id => _service.GetStatus(id).State == PrerequisiteState.RestartRequired))
            _result.Show(StatusKind.Warning, "Restart Windows to finish.", "Save your work first. Windows Sandbox is ready to use after the restart.");
        else if (result.Success)
            _result.Show(StatusKind.Success, "Done.", "Everything you selected is installed and up to date.");
        else
            _result.Show(StatusKind.Danger, $"{result.Failures.Count} step(s) failed.", string.Join(", ", result.Failures) + ". See Activity below for details.");

        _shell.SetStatus(result.Success ? "Prerequisites installed." : "Prerequisites: installation finished with problems.");
        RefreshAll();
    }

    private void AppendLog(string line)
    {
        if (IsDisposed) return;
        _log.AppendText((_log.TextLength > 0 ? Environment.NewLine : string.Empty) + line);
    }

    private void DismissIntro()
    {
        _shell.Services.Settings.PrerequisitesIntroShown = true;
        _shell.Services.Settings.Save();
        _intro.Visible = false;
    }

    private void OnServiceChanged(object? sender, EventArgs e) => OnServiceChanged(sender, string.Empty);

    private void OnServiceChanged(object? sender, string id)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            if (IsDisposed) return;
            if (id.Length > 0 && _rows.TryGetValue(id, out var row))
                row.Update(_service.GetStatus(id));
            else
                RefreshAll();
            UpdateSummary();
            UpdateHeaderButtons();
        });
    }

    private void RefreshAll()
    {
        foreach (var (id, row) in _rows)
            row.Update(_service.GetStatus(id));
        UpdateSummary();
        UpdateHeaderButtons();
    }

    private void UpdateSummary()
    {
        var s = _service.Summary;
        var lastChecked = _service.LastCheckedUtc is { } t ? $"Last checked {t.ToLocalTime():HH:mm}." : string.Empty;

        if (_installing)
            _summary.Set(StatusKind.Busy, "Installing...", "Follow the progress under Activity. Windows may ask for administrator approval.");
        else if (s.IsChecking || (_service.IsBusy && _service.LastCheckedUtc is null))
            _summary.Set(StatusKind.Busy, "Checking prerequisites...", "Looking at this device and checking the newest versions online.");
        else if (_service.LastCheckedUtc is null)
            _summary.Set(StatusKind.Neutral, "Not checked yet", "Click Check again.");
        else if (s.MissingRequired > 0)
            _summary.Set(StatusKind.Danger, $"{s.MissingRequired} required item(s) missing",
                $"IntunePrepTool needs these to build and upload packages. Click Install & update to set everything up at once. {lastChecked}");
        else if (s.ActionCount > 0)
            _summary.Set(StatusKind.Warning, "Ready to package",
                $"{s.ActionCount} update(s) or recommended item(s) available. {lastChecked}");
        else
            _summary.Set(StatusKind.Success, "Everything is installed and up to date", $"{s.Ready} of {s.Total} items ready. {lastChecked}");
    }

    private void UpdateHeaderButtons()
    {
        var count = _service.RecommendedActions.Count;
        var busy = _service.IsBusy || _installing;
        if (_installButton is { IsDisposed: false })
        {
            _installButton.Text = count > 0 ? $"Install & update ({count})" : "Install & update";
            _installButton.Enabled = count > 0 && !busy;
        }
        if (_checkButton is { IsDisposed: false })
            _checkButton.Enabled = !busy;
        foreach (var row in _rows.Values)
            row.SetActionEnabled(!busy);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _service.StatusChanged -= OnServiceChanged;
            _service.BusyChanged -= OnServiceChanged;
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Big status at the top of the page.</summary>
    private sealed class SummaryCard : Card
    {
        private readonly StatusIcon _icon = new(S(44)) { Location = new Point(S(24), S(22)) };
        private readonly Label _headline = new() { AutoSize = true, Font = Theme.SectionTitle, ForeColor = Theme.Text, BackColor = Color.Transparent, UseMnemonic = false, Location = new Point(S(84), S(22)) };
        private readonly Label _detail = new() { AutoSize = true, Font = Theme.Body, ForeColor = Theme.TextSecondary, BackColor = Color.Transparent, UseMnemonic = false, Location = new Point(S(84), S(48)) };

        public SummaryCard()
        {
            Height = S(88);
            Controls.AddRange([_icon, _headline, _detail]);
            Resize += (_, _) => _detail.MaximumSize = new Size(Math.Max(S(200), Width - S(110)), 0);
        }

        public void Set(StatusKind kind, string headline, string detail)
        {
            _icon.Kind = kind;
            _headline.Text = headline;
            _detail.Text = detail;
            Height = Math.Max(S(88), _detail.Bottom + S(20));
        }
    }
}

/// <summary>One prerequisite: status icon, name, purpose, versions, state and action.</summary>
internal sealed class PrerequisiteRow : Panel
{
    private readonly PrerequisiteInfo _info;
    private readonly StatusIcon _icon = new(S(30));
    private readonly ModernButton _action = new("Install", ButtonVariant.Secondary) { Visible = false, Margin = Padding.Empty };
    private readonly ToolTip _toolTip = new();
    private PrerequisiteStatus _status = PrerequisiteStatus.NotChecked;
    private bool _installing;
    private bool _divider = true;

    public PrerequisiteRow(PrerequisiteInfo info)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _info = info;
        Height = S(84);
        BackColor = Theme.Surface;
        Margin = Padding.Empty;
        Controls.Add(_icon);
        Controls.Add(_action);
        _action.Click += (_, _) => ActionClicked?.Invoke(this, EventArgs.Empty);
        _toolTip.SetToolTip(this, info.Description);
    }

    public event EventHandler? ActionClicked;

    public void SetActionEnabled(bool enabled) => _action.Enabled = enabled && !_installing;

    public void HideDivider()
    {
        _divider = false;
        Invalidate();
    }

    public void SetInstalling(bool installing)
    {
        _installing = installing;
        if (installing) _icon.Kind = StatusKind.Busy;
        else Update(_status);
        _action.Enabled = !installing;
        Invalidate();
    }

    public void Update(PrerequisiteStatus status)
    {
        _status = status;
        if (!_installing)
            _icon.Kind = IconKind();

        var (text, variant, visible) = status.State switch
        {
            PrerequisiteState.Missing => ("Install", _info.Level == PrerequisiteLevel.Optional ? ButtonVariant.Secondary : ButtonVariant.Primary, true),
            PrerequisiteState.UpdateAvailable => ("Update", ButtonVariant.Secondary, true),
            _ => (string.Empty, ButtonVariant.Secondary, false)
        };
        _action.Text = text;
        _action.Variant = variant;
        _action.Font = variant == ButtonVariant.Primary ? Theme.BodyStrong : Theme.Body;
        _action.Visible = visible;
        PerformLayout();
        Invalidate();
    }

    private StatusKind IconKind() => _status.State switch
    {
        PrerequisiteState.Checking => StatusKind.Busy,
        PrerequisiteState.UpToDate or PrerequisiteState.Installed => StatusKind.Success,
        PrerequisiteState.UpdateAvailable => StatusKind.Update,
        PrerequisiteState.RestartRequired => StatusKind.Warning,
        PrerequisiteState.Missing => _info.Level switch
        {
            PrerequisiteLevel.Required => StatusKind.Danger,
            PrerequisiteLevel.Recommended => StatusKind.Warning,
            _ => StatusKind.Neutral
        },
        PrerequisiteState.Error => StatusKind.Danger,
        _ => StatusKind.Neutral
    };

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        _icon.Location = new Point(0, S(18));
        _action.Location = new Point(Width - _action.Width, (Height - _action.Height) / 2);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);

        var textX = S(46);
        var right = Width - S(112);              // action column
        var stateX = right - S(150);             // state pill column
        var versionX = stateX - S(170);          // version column
        // Narrow window: the versions move to the line below the name.
        var showVersions = versionX > textX + S(280);
        var textWidth = Math.Max(S(160), (showVersions ? versionX : stateX) - textX - S(16));

        // Name + category
        var nameSize = TextRenderer.MeasureText(_info.Name, Theme.BodyStrong, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, _info.Name, Theme.BodyStrong, new Point(textX, S(16)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        var category = _info.Category switch
        {
            PrerequisiteCategory.PowerShellModule => "PowerShell module",
            PrerequisiteCategory.WindowsComponent => "Windows feature",
            _ => "Tool"
        };
        TextRenderer.DrawText(g, category, Theme.Caption, new Point(textX + nameSize.Width + S(8), S(18)), Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        // Purpose and details
        TextRenderer.DrawText(g, $"Used for: {_info.UsedFor}", Theme.Caption, new Rectangle(textX, S(38), textWidth, S(18)), Theme.TextSecondary,
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        var detail = _status.Detail ?? _info.Description;
        if (!showVersions && _status.LatestVersion is { } latest)
            detail = _status.InstalledVersion is { } installed ? $"Installed {installed.Text}  ·  latest {latest.Text}" : $"Latest version {latest.Text}";
        TextRenderer.DrawText(g, detail, Theme.Caption, new Rectangle(textX, S(56), textWidth, S(18)), Theme.TextTertiary,
            TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        // Versions
        if (showVersions)
        {
            DrawVersion(g, "Installed", _status.InstalledVersion?.Text ?? (_status.State == PrerequisiteState.Missing ? "—" : _status.IsInstalled ? "Yes" : ""), versionX, S(22));
            DrawVersion(g, "Latest", _status.LatestVersion?.Text ?? (_status.State is PrerequisiteState.Checking or PrerequisiteState.NotChecked ? "" : "—"), versionX, S(44));
        }

        // State pill
        var (label, fore, back) = StateStyle();
        if (label.Length > 0)
        {
            var w = TextRenderer.MeasureText(label, Theme.CaptionStrong, Size.Empty, TextFormatFlags.NoPadding).Width + S(22);
            var pill = new RectangleF(stateX, (Height - S(24)) / 2f, w, S(24));
            Painting.FillRounded(g, back, pill, S(12));
            TextRenderer.DrawText(g, label, Theme.CaptionStrong, Rectangle.Round(pill), fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        if (_divider)
        {
            using var pen = new Pen(Theme.Border);
            g.DrawLine(pen, textX, Height - 1, Width, Height - 1);
        }
    }

    private static void DrawVersion(Graphics g, string label, string value, int x, int y)
    {
        TextRenderer.DrawText(g, label, Theme.Caption, new Point(x, y), Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, value, Theme.Body, new Rectangle(x + S(64), y - 1, S(100), S(20)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private (string Label, Color Fore, Color Back) StateStyle()
    {
        if (_installing) return ("Installing...", Theme.Accent, Theme.AccentSubtle);
        return _status.State switch
        {
            PrerequisiteState.Checking => ("Checking...", Theme.TextSecondary, Theme.NeutralSubtle),
            PrerequisiteState.UpToDate => ("Up to date", Theme.Success, Theme.SuccessSubtle),
            PrerequisiteState.Installed => ("Installed", Theme.Success, Theme.SuccessSubtle),
            PrerequisiteState.UpdateAvailable => ("Update available", Theme.Accent, Theme.AccentSubtle),
            PrerequisiteState.RestartRequired => ("Restart needed", Theme.Warning, Theme.WarningSubtle),
            PrerequisiteState.NotSupported => ("Not available", Theme.TextSecondary, Theme.NeutralSubtle),
            PrerequisiteState.Missing => _info.Level == PrerequisiteLevel.Required
                ? ("Missing", Theme.Danger, Theme.DangerSubtle)
                : ("Not installed", Theme.TextSecondary, Theme.NeutralSubtle),
            PrerequisiteState.Error => ("Check failed", Theme.Danger, Theme.DangerSubtle),
            _ => (string.Empty, Theme.TextSecondary, Theme.NeutralSubtle)
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _toolTip.Dispose();
        base.Dispose(disposing);
    }
}
