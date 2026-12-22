using System.ComponentModel;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Wizard;

namespace IntunePrepTool.App.Wizard;

/// <summary>
/// Step 1: Simple (one .intunewin, one of the four variants; default System 32-bit) or
/// Multi (several .intunewin files: pick variants and their install order).
/// </summary>
internal sealed class ContextStep : WizardStep
{
    private readonly OptionCard _simple;
    private readonly OptionCard _multi;
    private readonly Dictionary<AppTarget, ChoiceTile> _tiles = [];
    private readonly TableLayoutPanel _simplePanel;
    private readonly FlowLayoutPanel _multiPanel = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = Color.Transparent };
    private readonly Label _variantTitle = Ui.Section("Variant").With(l => l.Margin = new Padding(0, S(6), 0, S(2)));
    private readonly Label _variantHint = Ui.Caption(string.Empty, S(720)).With(l => l.Margin = new Padding(0, 0, 0, S(10)));
    private readonly Label _count = Ui.Text(string.Empty, Theme.BodyStrong, Theme.Accent, S(720));
    private readonly List<AppTarget> _order = [.. PackageProject.AllVariants];
    private readonly HashSet<AppTarget> _checked = [PackageProject.DefaultVariant];

    public ContextStep()
    {
        _simple = new OptionCard(Icons.Package, "Simple",
            "One Win32 app (.intunewin). Choose whether it installs as SYSTEM or as the signed-in user, and as 32-bit or 64-bit.",
            "1 Win32 app  ·  most packages", Theme.Accent, Theme.AccentSubtle);
        _multi = new OptionCard(Icons.Library, "Multi",
            "Several Win32 apps from one IntunePrepTool package. Mix System/User and 32/64-bit, set the install order and dependencies. Apps can be added, removed and reordered later.",
            "Multiple Win32 apps  ·  repeat any variant", Theme.Accent, Theme.AccentSubtle);

        _simplePanel = new TableLayoutPanel { ColumnCount = 2, RowCount = 2, Height = S(196), BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(10)) };
        _simplePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _simplePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _simplePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _simplePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        for (var i = 0; i < PackageProject.AllVariants.Count; i++)
        {
            var target = PackageProject.AllVariants[i];
            var tile = new ChoiceTile(Label(target), Caption(target)) { Margin = new Padding(0, 0, S(12), S(12)) };
            tile.Click += (_, _) => { SelectSimple(target); UpdateCount(); };
            _tiles[target] = tile;
            _simplePanel.Controls.Add(tile, i % 2, i / 2);
        }

        var stack = Ui.Stack();
        stack.Dock = DockStyle.Fill;
        stack.AutoSize = false;
        stack.AutoScroll = true;
        stack.Controls.AddRange([_simple, _multi, _variantTitle, _variantHint, _simplePanel, _multiPanel, _count]);
        stack.Resize += (_, _) =>
        {
            var width = Math.Max(S(400), stack.ClientSize.Width - S(8));
            foreach (var control in new Control[] { _simple, _multi, _simplePanel }) control.Width = width;
        };

        _simple.Click += (_, _) => { SelectMode(multi: false); UpdateCount(); };
        _multi.Click += (_, _) => { SelectMode(multi: true); UpdateCount(); };
        Controls.Add(stack);
    }

    public override string StepName => "Mode";
    public override string StepHint => "Simple or multi, System/User, 32/64-bit";
    public override string Title => "What kind of package is this?";
    public override string Subtitle => "You choose the parts (MSI, Registry, Shortcuts, ...) in the next step.";

    private static string Label(AppTarget target) => $"{target.Context.DisplayName()}  ·  {target.Architecture.DisplayName()}{target.Suffix}";

    private static string Caption(AppTarget target) => (target.Context == InstallContext.System
        ? "Installs machine-wide as SYSTEM. "
        : "Installs as the signed-in user (HKCU, profile). ") + (target.Architecture == PackageArchitecture.X86
        ? "32-bit: WOW6432Node, Program Files (x86); runs on all Windows."
        : "64-bit: HKLM\\SOFTWARE, Program Files; 64-bit Windows only.");

    private void SelectMode(bool multi)
    {
        _simple.Selected = !multi;
        _multi.Selected = multi;
        _simplePanel.Visible = !multi;
        _multiPanel.Visible = multi;
        _variantTitle.Text = multi ? "Win32 apps and install order" : "Variant";
        _variantHint.Text = multi
            ? "Select apps in install order. Use Add another to create a separate .intunewin of the same type."
            : "System 32-bit is the default. The scripts always run in this bitness, also when Intune starts them as a 32-bit process.";
        if (multi) RebuildMulti();
    }

    private void SelectSimple(AppTarget target)
    {
        foreach (var (variant, tile) in _tiles) tile.Selected = variant == target;
    }

    private AppTarget SelectedSimple =>
        _tiles.Where(t => t.Value.Selected).Select(t => t.Key).DefaultIfEmpty(PackageProject.DefaultVariant).First();

    private void RebuildMulti()
    {
        _multiPanel.SuspendLayout();
        foreach (var control in _multiPanel.Controls.Cast<Control>().ToList()) control.Dispose();
        _multiPanel.Controls.Clear();
        for (var i = 0; i < _order.Count; i++)
        {
            var target = _order[i];
            var row = new TableLayoutPanel { AutoSize = true, ColumnCount = 5, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(6)) };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(230)));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(300)));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var box = new ModernCheckBox(Label(target)) { Checked = _checked.Contains(target), Margin = new Padding(0, S(6), 0, 0), AccessibleName = Label(target) };
            box.CheckedChanged += (_, _) =>
            {
                if (box.Checked) _checked.Add(target); else _checked.Remove(target);
                UpdateCount();
            };
            var up = new ModernButton(string.Empty, ButtonVariant.Subtle, Icons.Up) { Enabled = i > 0, AccessibleName = $"Move {Label(target)} up" };
            var down = new ModernButton(string.Empty, ButtonVariant.Subtle, Icons.Down) { Enabled = i < _order.Count - 1, AccessibleName = $"Move {Label(target)} down" };
            var index = i;
            up.Click += (_, _) => MoveVariant(index, -1);
            down.Click += (_, _) => MoveVariant(index, +1);
            row.Controls.Add(box, 0, 0);
            row.Controls.Add(Ui.Caption(Caption(target), S(290)).With(l => l.Margin = new Padding(0, S(9), 0, 0)), 1, 0);
            row.Controls.Add(up, 2, 0);
            row.Controls.Add(down, 3, 0);
            var more = new ModernButton("Add another") { AccessibleName = $"Add another {Label(target)}" };
            more.Click += (_, _) =>
            {
                var extra = target.NextAvailable(_order);
                _order.Insert(index + 1, extra);
                _checked.Add(target);
                _checked.Add(extra);
                BeginInvoke(() => { RebuildMulti(); UpdateCount(); });
            };
            row.Controls.Add(more, 4, 0);
            _multiPanel.Controls.Add(row);
        }
        _multiPanel.ResumeLayout();
    }

    private void MoveVariant(int index, int direction)
    {
        var other = index + direction;
        if (other < 0 || other >= _order.Count) return;
        (_order[index], _order[other]) = (_order[other], _order[index]);
        BeginInvoke(() => { RebuildMulti(); UpdateCount(); }); // the clicked button is disposed by the rebuild
    }

    private void UpdateCount()
    {
        var apps = _multi.Selected ? _checked.Count : 1;
        _count.Text = !_multi.Selected
            ? $"Creates 1 Win32 app: {Label(SelectedSimple)}."
            : apps == 0 ? "Tick at least one Win32 app."
            : $"Creates {apps} Win32 app(s), installed in this order: " +
              string.Join(" → ", _order.Where(_checked.Contains).Select(Label)) + ".";
    }

    public override void LoadState(PackageWizardState state)
    {
        SelectSimple(state.SimpleTarget);
        if (state.MultiMode || state.MultiTargets.Count > 0)
        {
            _checked.Clear();
            foreach (var target in state.MultiTargets) _checked.Add(target);
            _order.Clear();
            _order.AddRange(state.MultiTargets);
            _order.AddRange(PackageProject.AllVariants.Where(v => !_order.Contains(v)));
        }
        SelectMode(state.MultiMode);
        UpdateCount();
    }

    public override void SaveState(PackageWizardState state)
    {
        state.MultiMode = _multi.Selected;
        state.SimpleTarget = SelectedSimple;
        state.SetMultiTargets(_order.Where(_checked.Contains));
        state.PruneSelections();
    }

    public override IReadOnlyList<string> Validate(PackageWizardState state) => state.ValidateApps();

    public override void FocusFirst() => (_multi.Selected ? _multi : _simple).Focus();
}

/// <summary>Large selectable option with icon, title, description and a footer line.</summary>
internal sealed class OptionCard : Card
{
    private readonly string _glyph;
    private readonly string _title;
    private readonly string _description;
    private readonly string _footer;
    private readonly Color _accent;
    private readonly Color _subtle;
    private bool _selected;
    private bool _hover;

    public OptionCard(string glyph, string title, string description, string footer, Color accent, Color subtle)
    {
        _glyph = glyph;
        _title = title;
        _description = description;
        _footer = footer;
        _accent = accent;
        _subtle = subtle;
        Height = S(128);
        Margin = new Padding(0, 0, 0, S(14));
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            BorderColor = value ? _accent : _hover ? Theme.BorderStrong : Theme.Border;
            BorderWidth = S(value ? 2 : 1);
            Invalidate();
        }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Selected = _selected; base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Selected = _selected; base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.KeyCode == Keys.Space) OnClick(EventArgs.Empty);
    }

    protected override AccessibleObject CreateAccessibilityInstance() =>
        new PressableAccessibleObject(this, () => OnClick(EventArgs.Empty), () => _title, AccessibleRole.RadioButton);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;

        Icons.DrawInCircle(g, _glyph, new Rectangle(S(24), S(24), S(48), S(48)), _subtle, _accent, 15f);
        TextRenderer.DrawText(g, _title, Theme.SectionTitle, new Point(S(92), S(22)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, _description, Theme.Body, new Rectangle(S(92), S(48), Width - S(160), S(44)), Theme.TextSecondary,
            TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, _footer, Theme.CaptionStrong, new Point(S(92), Height - S(30)), _accent, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        // Radio indicator
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var radio = new RectangleF(Width - S(44), S(26), S(20), S(20));
        using (var fill = new SolidBrush(Theme.Surface)) g.FillEllipse(fill, radio);
        using (var ring = new Pen(_selected ? _accent : Theme.TextTertiary, _selected ? S(6f) : S(1.2f)))
            g.DrawEllipse(ring, _selected ? RectangleF.Inflate(radio, -S(3), -S(3)) : radio);

        if (Focused && ShowFocusCues)
            Painting.DrawRounded(g, Theme.Accent, RectangleF.Inflate(new RectangleF(0, 0, Width, Height), -S(3), -S(3)), Radius, S(1.5f));
    }
}

/// <summary>Compact selectable tile (title, two-line caption, radio), used for the bitness choice.</summary>
internal sealed class ChoiceTile : Card
{
    private readonly string _title;
    private readonly string _caption;
    private bool _selected;
    private bool _hover;

    public ChoiceTile(string title, string caption)
    {
        _title = title;
        _caption = caption;
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 0, S(12), 0);
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            BorderColor = value ? Theme.Accent : _hover ? Theme.BorderStrong : Theme.Border;
            BorderWidth = S(value ? 2 : 1);
            Invalidate();
        }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Selected = _selected; base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Selected = _selected; base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.KeyCode == Keys.Space) OnClick(EventArgs.Empty);
    }

    protected override AccessibleObject CreateAccessibilityInstance() =>
        new PressableAccessibleObject(this, () => OnClick(EventArgs.Empty), () => _title, AccessibleRole.RadioButton);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        TextRenderer.DrawText(g, _title, Theme.SectionTitle, new Point(S(18), S(16)), _selected ? Theme.Accent : Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, _caption, Theme.Caption, new Rectangle(S(18), S(44), Width - S(36), Height - S(52)), Theme.TextSecondary,
            TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var radio = new RectangleF(Width - S(38), S(16), S(18), S(18));
        using (var fill = new SolidBrush(Theme.Surface)) g.FillEllipse(fill, radio);
        using (var ring = new Pen(_selected ? Theme.Accent : Theme.TextTertiary, _selected ? S(5f) : S(1.2f)))
            g.DrawEllipse(ring, _selected ? RectangleF.Inflate(radio, -S(2.5f), -S(2.5f)) : radio);

        if (Focused && ShowFocusCues)
            Painting.DrawRounded(g, Theme.Accent, RectangleF.Inflate(new RectangleF(0, 0, Width, Height), -S(3), -S(3)), Radius, S(1.5f));
    }
}
