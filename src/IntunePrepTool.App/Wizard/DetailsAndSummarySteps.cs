using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Wizard;

namespace IntunePrepTool.App.Wizard;

/// <summary>Step 3: name, version, publisher, customer and (with several apps) the app names.</summary>
internal sealed class DetailsStep : WizardStep
{
    private static readonly int InputWidth = S(330);

    private readonly TextBox _name;
    private readonly TextBox _version;
    private readonly TextBox _publisher;
    private readonly ModernComboBox _customer = new(editable: true);
    private readonly ToggleSwitch _dependency = new("Install each User app after the System app of the same bitness (Intune dependency)") { Margin = new Padding(0, S(6), 0, S(4)) };
    private readonly Card _appsCard;
    private readonly FlowLayoutPanel _appRows = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = Color.Transparent };
    private readonly Dictionary<AppTarget, TextBox> _appNames = [];
    private PackageWizardState? _state;

    public DetailsStep(IReadOnlyList<string> customers)
    {
        _customer.Items.AddRange([Core.Customers.Customer.AllName, .. customers]);

        var nameFrame = InputFrame.ForText(out _name, placeholder: "e.g. Contoso Reader");
        var versionFrame = InputFrame.ForText(out _version, "1.0.0");
        var publisherFrame = InputFrame.ForText(out _publisher, placeholder: "e.g. Contoso Ltd.");

        var left = Ui.Stack();
        left.Controls.Add(Ui.Field("Package name", nameFrame, "Folder name and app name in Intune.", InputWidth));
        left.Controls.Add(Ui.Field("Version", versionFrame, null, InputWidth));
        left.Controls.Add(Ui.Field("Publisher", publisherFrame, null, InputWidth));

        var right = Ui.Stack();
        right.Controls.Add(Ui.Field("Customer", _customer, "Packages are stored in this customer's package folder. All organizations: one package for all your tenants.", InputWidth));

        var columns = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, BackColor = Color.Transparent };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, InputWidth + S(48)));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        columns.Controls.Add(left, 0, 0);
        columns.Controls.Add(right, 1, 0);

        // Win32 app names (only with more than one app)
        _appsCard = new Card { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(S(20), S(16), S(20), S(12)), Margin = Padding.Empty };
        var apps = Ui.Stack();
        apps.Dock = DockStyle.Top;
        var title = Ui.Row(S(6));
        title.Controls.Add(Ui.Section("Win32 apps").With(l => l.Margin = new Padding(0, 0, S(12), 0)));
        title.Controls.Add(Ui.Text("Each app gets its own .intunewin. Leave a name empty for the default.", Theme.Body, Theme.TextSecondary)
            .With(l => l.Margin = new Padding(0, S(3), 0, 0)));
        apps.Controls.Add(title);
        apps.Controls.Add(_appRows);
        apps.Controls.Add(_dependency);
        _appsCard.Controls.Add(apps);
        _name.TextChanged += (_, _) => UpdatePlaceholders();

        var spacer = new Panel { Dock = DockStyle.Top, Height = S(12), BackColor = Color.Transparent };
        Controls.Add(_appsCard);
        Controls.Add(spacer);
        Controls.Add(columns);
    }

    public override string StepName => "Details";
    public override string StepHint => "Name, version and customer";
    public override string Title => "Package details";
    public override string Subtitle => "Used for the package folder, the app names in Intune and the Company Portal.";

    public override void LoadState(PackageWizardState state)
    {
        _state = state;
        _name.Text = state.Name;
        _version.Text = state.Version;
        _publisher.Text = state.Publisher;
        _customer.Text = state.CustomerName ?? Core.Customers.Customer.AllName;
        _dependency.Checked = state.UserAppDependsOnSystemApp;
        _dependency.Visible = state.Targets.Any(t => t.Context == InstallContext.User) && state.Targets.Any(t => t.Context == InstallContext.System);

        _appRows.SuspendLayout();
        foreach (var control in _appRows.Controls.Cast<Control>().ToList()) control.Dispose();
        _appRows.Controls.Clear();
        _appNames.Clear();
        var showArchitecture = true;
        foreach (var target in state.Targets)
        {
            var row = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Color.Transparent, Margin = new Padding(0, S(6), 0, 0) };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(200)));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var pill = new Pill { Margin = new Padding(0, S(6), S(12), 0) };
            pill.Set(target.DisplayName(showArchitecture), Theme.ContextColor(target.Context), Theme.ContextSubtle(target.Context), Icons.For(target.Context));
            var frame = InputFrame.ForText(out var box, state.GetAppName(target) ?? string.Empty);
            frame.Width = InputWidth + S(60);
            box.AccessibleName = $"Name of the {target.DisplayName(showArchitecture)}";
            _appNames[target] = box;
            row.Controls.Add(pill, 0, 0);
            row.Controls.Add(frame, 1, 0);
            _appRows.Controls.Add(row);
        }
        _appRows.ResumeLayout();
        _appsCard.Visible = state.AppCount > 1;
        UpdatePlaceholders();
    }

    private void UpdatePlaceholders()
    {
        if (_state is null) return;
        var name = _name.Text.Trim().Length > 0 ? _name.Text.Trim() : "Package name";
        foreach (var (target, box) in _appNames)
            box.PlaceholderText = PackageProject.DefaultAppName(name, target, _state.AppCount > 1);
    }

    public override void SaveState(PackageWizardState state)
    {
        state.Name = _name.Text;
        state.Version = _version.Text;
        state.Publisher = _publisher.Text;
        state.CustomerName = Core.Customers.Customer.Named(_customer.Text);
        state.UserAppDependsOnSystemApp = _dependency.Checked;
        foreach (var target in state.Targets)
            state.SetAppName(target, _appNames.TryGetValue(target, out var box) ? box.Text : null);
    }

    public override IReadOnlyList<string> Validate(PackageWizardState state) => state.ValidateDetails();

    public override void FocusFirst() => _name.Focus();
}

/// <summary>Step 4: overview of the Win32 app(s) that will be created.</summary>
internal sealed class SummaryStep : WizardStep
{
    private readonly ScrollStack _page = new();

    public SummaryStep() => Controls.Add(_page);

    public override string StepName => "Summary";
    public override string StepHint => "Check and create";
    public override string Title => "Ready to create the package";
    public override string Subtitle => "After creating, configure each part in the package editor, then build and upload.";

    public override void LoadState(PackageWizardState state)
    {
        _page.SuspendLayout();
        _page.Clear();

        // General facts
        var facts = new StackCard { Padding = new Padding(S(20), S(16), S(20), S(12)) };
        facts.Add(FactRow("Package", $"{state.Name.Trim()}  {state.Version.Trim()}"), stretch: false);
        if (!string.IsNullOrWhiteSpace(state.Publisher)) facts.Add(FactRow("Publisher", state.Publisher.Trim()), stretch: false);
        facts.Add(FactRow("Customer", state.CustomerName ?? Core.Customers.Customer.AllName), stretch: false);
        facts.Add(FactRow("Mode", state.MultiMode ? "Multi" : $"Simple  ·  {state.SimpleTarget.Context.DisplayName()}, {state.SimpleTarget.Architecture.DisplayName()}"), stretch: false);
        facts.Add(FactRow("Output", $"{state.AppCount} Win32 app(s), each with its own .intunewin"), stretch: false);
        _page.Add(facts);

        // One card per Win32 app, in the default install order
        var showArchitecture = true;
        foreach (var target in state.Targets)
        {
            var context = target.Context;
            var name = state.EffectiveAppName(target);
            var card = new StackCard { Padding = new Padding(S(20), S(16), S(20), S(12)) };

            var title = Ui.Row(S(8));
            title.Controls.Add(new Pill().With(p => { p.Set(target.DisplayName(showArchitecture), Theme.ContextColor(context), Theme.ContextSubtle(context), Icons.For(context)); p.Margin = new Padding(0, S(2), S(10), 0); }));
            title.Controls.Add(Ui.Text(name, Theme.BodyStrong));
            card.Add(title, stretch: false);

            var info = $"Install behavior: {context.IntuneInstallBehavior()}  ·  {target.Architecture.DisplayName()} (requires {target.Architecture.IntuneRequirement()})";
            var system = new AppTarget(InstallContext.System, target.Architecture);
            if (context == InstallContext.User && state.Targets.TakeWhile(t => t != target).Contains(system))
                info += state.UserAppDependsOnSystemApp
                    ? $"  ·  After {state.EffectiveAppName(system)}"
                    : "  ·  No dependency";
            card.Add(Ui.Caption(info, 0).With(l => l.Margin = new Padding(0, 0, 0, S(8))));

            var step = 1;
            foreach (var d in ComponentCatalog.All.OrderBy(d => d.InstallOrder).Where(d => state.IsSelected(d.Kind, target)))
            {
                var row = Ui.Row(S(4));
                var n = step++;
                var glyph = new Panel { Size = new Size(S(28), S(24)), BackColor = Color.Transparent, Margin = new Padding(0, 0, S(6), 0) };
                glyph.Paint += (_, e) => Icons.Draw(e.Graphics, Icons.For(d.Kind), 10.5f, Theme.ContextColor(context), new Rectangle(0, 0, S(28), S(24)));
                row.Controls.Add(Ui.Text($"{n}.", Theme.Body, Theme.TextTertiary).With(l => l.Margin = new Padding(0, S(3), S(6), 0)));
                row.Controls.Add(glyph);
                row.Controls.Add(Ui.Text(d.DisplayName, Theme.BodyStrong).With(l => l.Margin = new Padding(0, S(3), S(10), 0)));
                row.Controls.Add(Ui.Caption(d.HintFor(context) ?? string.Empty, S(520)).With(l => l.Margin = new Padding(0, S(5), 0, 0)));
                card.Add(row, stretch: false);
            }
            _page.Add(card);
        }

        _page.ResumeLayout();
    }

    public override void SaveState(PackageWizardState state) { }

    private static Control FactRow(string label, string value)
    {
        var row = Ui.Row(S(4));
        row.Controls.Add(Ui.Text(label, Theme.Body, Theme.TextSecondary).With(l => { l.AutoSize = false; l.Width = S(110); l.Height = S(22); }));
        row.Controls.Add(Ui.Text(value, Theme.BodyStrong, Theme.Text, S(560)));
        return row;
    }
}
