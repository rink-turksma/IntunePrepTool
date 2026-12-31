using IntunePrepTool.App.Commands;
using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.App.Views;

/// <summary>Start page: create/open a package, recent packages, customer and prerequisite status.</summary>
internal sealed class HomeView : AppView
{
    private const string NoCustomer = Core.Customers.Customer.AllName;

    private readonly IShell _shell;
    private readonly PackageController _packages;
    private readonly ListBox _recent = new()
    {
        Dock = DockStyle.Fill,
        BorderStyle = BorderStyle.None,
        BackColor = Theme.Surface,
        IntegralHeight = false,
        DrawMode = DrawMode.OwnerDrawFixed,
        ItemHeight = S(52),
        Font = Theme.Body
    };
    private readonly ModernComboBox _customer = new() { Width = S(300) };
    private readonly ModernButton _continue;
    private readonly StatusIcon _prereqIcon = new(S(36)) { Margin = new Padding(0, S(2), S(14), 0) };
    private readonly Label _prereqTitle = Ui.Text(string.Empty, Theme.BodyStrong);
    private readonly Label _prereqText = Ui.Secondary(string.Empty, S(300));
    private readonly InfoBar _update = new() { Visible = false };
    private bool _loading;

    public HomeView(IShell shell, PackageController packages)
    {
        _shell = shell;
        _packages = packages;
        _continue = new ModernButton("Continue editing", ButtonVariant.Secondary, Icons.Package);
        _continue.Click += (_, _) => shell.Commands.Execute(AppCommandId.PackageEditor);

        var page = new ScrollStack();
        Controls.Add(page);

        page.Add(_update);
        page.Add(CreateHero());
        page.Add(CreateMiddleRow());
        page.Add(CreateHowItWorks());

        shell.Services.UpdateFound += OnUpdateFound;
        shell.Services.Prerequisites.StatusChanged += OnPrerequisitesChanged;
        shell.Services.Prerequisites.BusyChanged += OnPrerequisitesChanged;
    }

    public override string Title => "Home";
    public override string Subtitle => "Compose Intune Win32 apps from installers, package managers, scripts and Building Blocks.";
    public override string? NavKey => "home";

    public override void OnActivated()
    {
        LoadCustomers();
        LoadRecent();
        UpdatePrerequisites();
        ShowUpdate();
        var project = _shell.Services.Session.Project;
        _continue.Visible = project is not null;
        if (project is not null) _continue.Text = $"Continue: {project.FullName}";
    }

    private Control CreateHero()
    {
        var hero = new HeroCard { Height = S(220) };

        var text = Ui.Stack();
        text.Location = new Point(S(36), S(32));
        text.Controls.Add(Ui.Overline("Get started").With(l => { l.ForeColor = Theme.Accent; l.Margin = new Padding(0, 0, 0, S(6)); }));
        text.Controls.Add(Ui.Text("Create an Intune package", Theme.Hero).With(l => l.Margin = new Padding(0, 0, 0, S(8))));
        text.Controls.Add(Ui.Secondary("Choose System, User or both, pick the parts, and IntunePrepTool builds the scripts and .intunewin files. " +
                                       "A System + User package becomes two Win32 apps.", S(560)));

        var buttons = Ui.Row();
        buttons.Margin = new Padding(0, S(18), 0, 0);
        buttons.Controls.Add(new ModernButton("New package", ButtonVariant.Primary, Icons.Add).With(b => b.Click += (_, _) => _shell.Commands.Execute(AppCommandId.NewPackageWizard)));
        buttons.Controls.Add(new ModernButton("Open package...", ButtonVariant.Secondary, Icons.OpenFile).With(b => b.Click += (_, _) => _shell.Commands.Execute(AppCommandId.OpenPackage)));
        buttons.Controls.Add(_continue);
        text.Controls.Add(buttons);

        hero.SizeChanged += (_, _) => WidthFitter.Fit(text, hero.Width - S(72));
        hero.Controls.Add(text);
        return hero;
    }

    private Control CreateMiddleRow()
    {
        var row = new TableLayoutPanel { Height = S(412), ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(16)) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));

        // Recent packages
        var recentCard = new Card { Dock = DockStyle.Fill, Margin = new Padding(0, 0, S(16), 0), Padding = new Padding(S(24), S(20), S(16), S(12)) };
        var recentTitle = Ui.Section("Recent packages");
        recentTitle.Dock = DockStyle.Top;
        recentTitle.Padding = new Padding(0, 0, 0, S(10));
        _recent.DrawItem += DrawRecentItem;
        _recent.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) OpenSelectedRecent(); };
        _recent.MouseMove += (_, e) => _recent.Cursor = _recent.Items.Count > 0 && _recent.Items[0] is RecentItem && _recent.IndexFromPoint(e.Location) >= 0 ? Cursors.Hand : Cursors.Default;
        _recent.Click += (_, _) => OpenSelectedRecent();
        recentCard.Controls.Add(_recent);
        recentCard.Controls.Add(recentTitle);

        // Right column: customer + prerequisites
        var right = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        var customerCard = new Card { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, S(8)), Padding = new Padding(S(24), S(20), S(24), S(16)) };
        var customer = Ui.Stack();
        customer.Dock = DockStyle.Fill;
        customer.AutoSize = false;
        customer.Controls.Add(Ui.Section("Customer"));
        customer.Controls.Add(Ui.Secondary("Packages, downloads and Building Blocks are stored in this customer's folder.", S(320)).With(l => l.Margin = new Padding(0, S(2), 0, S(10))));
        customer.Controls.Add(_customer);
        customer.Controls.Add(new ModernButton("Manage customers", ButtonVariant.Subtle, Icons.People).With(b =>
        {
            b.Margin = new Padding(-S(8), S(6), 0, 0);
            b.Click += (_, _) => _shell.Commands.Execute(AppCommandId.Customers);
        }));
        customer.SizeChanged += (_, _) => WidthFitter.Fit(customer, customer.Width);
        customerCard.Controls.Add(customer);
        _customer.SelectedIndexChanged += (_, _) =>
        {
            if (!_loading && _customer.SelectedItem is string name)
                _shell.Services.Session.CustomerName = name == NoCustomer ? null : name;
        };

        var prereqCard = new Card { Dock = DockStyle.Fill, Margin = new Padding(0, S(8), 0, 0), Padding = new Padding(S(24), S(20), S(24), S(16)) };
        var prereq = Ui.Stack();
        prereq.Dock = DockStyle.Fill;
        prereq.AutoSize = false;
        prereq.Controls.Add(Ui.Section("Prerequisites"));
        var status = Ui.Row();
        status.Margin = new Padding(0, S(8), 0, S(8));
        var statusText = Ui.Stack();
        statusText.Controls.Add(_prereqTitle);
        statusText.Controls.Add(_prereqText);
        status.Controls.Add(_prereqIcon);
        status.Controls.Add(statusText);
        prereq.Controls.Add(status);
        prereq.Controls.Add(new ModernButton("Open prerequisites", ButtonVariant.Subtle, Icons.Shield).With(b =>
        {
            b.Margin = new Padding(-S(8), 0, 0, 0);
            b.Click += (_, _) => _shell.Commands.Execute(AppCommandId.Prerequisites);
        }));
        prereq.SizeChanged += (_, _) => WidthFitter.Fit(prereq, prereq.Width);
        prereqCard.Controls.Add(prereq);

        right.Controls.Add(customerCard, 0, 0);
        right.Controls.Add(prereqCard, 0, 1);

        row.Controls.Add(recentCard, 0, 0);
        row.Controls.Add(right, 1, 0);
        return row;
    }

    private static Control CreateHowItWorks()
    {
        var card = new Card { Height = S(176), Padding = new Padding(S(24), S(20), S(24), S(20)) };
        var title = Ui.Section("How it works");
        title.Location = new Point(S(24), S(20));
        card.Controls.Add(title);

        (string Glyph, string Title, string Text)[] steps =
        [
            (Icons.Computer, "1. Context", "System, User, or both (two Win32 apps)."),
            (Icons.Package, "2. Components", "MSI, MSIX, EXE, Winget, Chocolatey, scripts and Building Blocks."),
            (Icons.Settings, "3. Configure", "Set files, parameters and values per component."),
            (Icons.Play, "4. Build & test", "Generate scripts, test, create .intunewin."),
            (Icons.Upload, "5. Upload", "Publish to Intune, with dependency for the User app."),
        ];

        card.Paint += (_, e) =>
        {
            var g = e.Graphics;
            var width = (card.Width - S(48)) / steps.Length;
            for (var i = 0; i < steps.Length; i++)
            {
                var x = S(24) + i * width;
                Icons.DrawInCircle(g, steps[i].Glyph, new Rectangle(x, S(62), S(36), S(36)), Theme.AccentSubtle, Theme.Accent, 11f);
                if (i < steps.Length - 1)
                {
                    using var pen = new Pen(Theme.Border, S(1.5f)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot };
                    g.DrawLine(pen, x + S(44), S(80), x + width - S(8), S(80));
                }
                TextRenderer.DrawText(g, steps[i].Title, Theme.BodyStrong, new Rectangle(x, S(106), width - S(16), S(20)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, steps[i].Text, Theme.Caption, new Rectangle(x, S(128), width - S(20), S(36)), Theme.TextSecondary, TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
        };
        card.Resize += (_, _) => card.Invalidate();
        return card;
    }

    private void LoadCustomers()
    {
        _loading = true;
        var names = _shell.Services.Customers.GetAll().Select(c => c.Name).ToList();
        var current = _shell.Services.Session.CustomerName;

        _customer.BeginUpdate();
        _customer.Items.Clear();
        _customer.Items.Add(NoCustomer);
        foreach (var name in names) _customer.Items.Add(name);
        if (current is not null && !names.Contains(current)) _customer.Items.Add(current);
        _customer.SelectedItem = current ?? NoCustomer;
        _customer.EndUpdate();
        _loading = false;
    }

    private void LoadRecent()
    {
        _recent.BeginUpdate();
        _recent.Items.Clear();
        var items = _shell.Services.Settings.RecentPackages.Select(path => new RecentItem(path)).ToList();
        foreach (var item in items) _recent.Items.Add(item);
        if (_recent.Items.Count == 0)
            _recent.Items.Add("No recent packages yet. Create one with New package.");
        _recent.EndUpdate();
        foreach (var item in items) _ = ShowModifiedAsync(item);
    }

    // One question per package and never while drawing: a share that is gone answers after a minute.
    private async Task ShowModifiedAsync(RecentItem item)
    {
        item.Modified = await Task.Factory.StartNew(() =>
        {
            try { return File.Exists(item.Path) ? File.GetLastWriteTime(item.Path).ToString("d MMM yyyy") : "Not found"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Not available"; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (!IsDisposed && !_recent.IsDisposed) _recent.Invalidate();
    }

    private void DrawRecentItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        var g = e.Graphics;
        var item = _recent.Items[e.Index];
        var selected = (e.State & DrawItemState.Selected) != 0 && item is RecentItem;

        using (var back = new SolidBrush(Theme.Surface))
            g.FillRectangle(back, e.Bounds);
        if (selected)
            Painting.FillRounded(g, Theme.AccentSubtle, new RectangleF(e.Bounds.X, e.Bounds.Y + S(2), e.Bounds.Width - S(8), e.Bounds.Height - S(4)), S(6));

        if (item is RecentItem recent)
        {
            Icons.DrawInCircle(g, Icons.Package, new Rectangle(e.Bounds.X + S(8), e.Bounds.Y + S(10), S(32), S(32)), Theme.AccentSubtle, Theme.Accent, 10f);
            TextRenderer.DrawText(g, recent.Name, Theme.BodyStrong, new Rectangle(e.Bounds.X + S(52), e.Bounds.Y + S(8), e.Bounds.Width - S(200), S(20)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, recent.Folder, Theme.Caption, new Rectangle(e.Bounds.X + S(52), e.Bounds.Y + S(28), e.Bounds.Width - S(200), S(18)), Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.PathEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, recent.Modified, Theme.Caption, new Rectangle(e.Bounds.Right - S(150), e.Bounds.Y, S(136), e.Bounds.Height), Theme.TextTertiary,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
        else
        {
            TextRenderer.DrawText(g, item.ToString(), Theme.Body, e.Bounds, Theme.TextTertiary, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }
    }

    private void OpenSelectedRecent()
    {
        if (_recent.SelectedItem is RecentItem item)
            _packages.OpenFile(item.Path);
    }

    private void OnPrerequisitesChanged(object? sender, EventArgs e) => OnPrerequisitesChanged(sender, string.Empty);

    private void OnPrerequisitesChanged(object? sender, string id)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => { if (!IsDisposed) UpdatePrerequisites(); });
    }

    private void OnUpdateFound(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() => { if (!IsDisposed) ShowUpdate(); });
    }

    private void ShowUpdate()
    {
        var settings = _shell.Services.Settings;
        if (_shell.Services.Update is not { } update || settings.DismissedUpdate == update.Version.ToString())
        {
            _update.Visible = false;
            return;
        }
        if (_update.Visible) return;

        var open = new ModernButton("Release notes and download", ButtonVariant.Secondary);
        open.Click += (_, _) => _shell.Commands.Execute(AppCommandId.HelpReleaseNotes);
        var close = new ModernButton("Not now", ButtonVariant.Subtle);
        close.Click += (_, _) =>
        {
            settings.DismissedUpdate = update.Version.ToString();
            try { settings.Save(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _update.Visible = false;
        };
        _update.SetActions(open, close);
        _update.Show(StatusKind.Info, $"IntunePrepTool {update.Version} is available.", $"You have version {MainForm.AppVersion}. Close IntunePrepTool before you install it.");
        _update.Visible = true;
    }

    private void UpdatePrerequisites()
    {
        var service = _shell.Services.Prerequisites;
        var summary = service.Summary;

        if (service.LastCheckedUtc is null)
        {
            _prereqIcon.Kind = StatusKind.Busy;
            _prereqTitle.Text = "Checking...";
            _prereqText.Text = "Looking for tools and PowerShell modules.";
        }
        else if (summary.MissingRequired > 0)
        {
            _prereqIcon.Kind = StatusKind.Danger;
            _prereqTitle.Text = $"{summary.MissingRequired} required item(s) missing";
            _prereqText.Text = "Install them before building packages.";
        }
        else if (summary.ActionCount > 0)
        {
            _prereqIcon.Kind = StatusKind.Update;
            _prereqTitle.Text = "Ready";
            _prereqText.Text = $"{summary.ActionCount} update(s) or recommended item(s) available.";
        }
        else
        {
            _prereqIcon.Kind = StatusKind.Success;
            _prereqTitle.Text = "All set";
            _prereqText.Text = "Everything is installed and up to date.";
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shell.Services.UpdateFound -= OnUpdateFound;
            _shell.Services.Prerequisites.StatusChanged -= OnPrerequisitesChanged;
            _shell.Services.Prerequisites.BusyChanged -= OnPrerequisitesChanged;
        }
        base.Dispose(disposing);
    }

    private sealed class RecentItem(string path)
    {
        public string Path { get; } = path;
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
        public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;
        public string Modified { get; set; } = "…";
        public override string ToString() => Name;
    }

    /// <summary>Hero card with a soft accent shape on the right.</summary>
    private sealed class HeroCard : Card
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var clip = Painting.RoundedRect(new RectangleF(0, 0, Width - 1, Height - 1), Radius);
            g.SetClip(clip);

            using (var soft = new SolidBrush(Theme.AccentSubtle))
                g.FillEllipse(soft, Width - S(300), -S(120), S(420), S(420));
            using (var softer = new SolidBrush(Color.FromArgb(0xF4, 0xF8, 0xFE)))
                g.FillEllipse(softer, Width - S(420), S(90), S(260), S(260));

            // Two "apps" illustrating System + User
            if (Width > S(900))
            {
                DrawApp(g, Width - S(250), S(54), Theme.SystemColor, Theme.SystemSubtle, Icons.Computer, "System app");
                DrawApp(g, Width - S(250), S(122), Theme.UserColor, Theme.UserSubtle, Icons.Contact, "User app");
            }
            g.ResetClip();
            clip.Dispose();
        }

        private static void DrawApp(Graphics g, int x, int y, Color fore, Color back, string glyph, string text)
        {
            var r = new RectangleF(x, y, S(190), S(52));
            Painting.FillRounded(g, Color.White, r, S(8));
            Painting.DrawRounded(g, Theme.Border, r, S(8));
            Icons.DrawInCircle(g, glyph, new Rectangle(x + S(12), y + S(10), S(32), S(32)), back, fore, 10f);
            TextRenderer.DrawText(g, text, Theme.BodyStrong, new Point(x + S(54), y + S(9)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, ".intunewin", Theme.Caption, new Point(x + S(54), y + S(29)), Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }
}
