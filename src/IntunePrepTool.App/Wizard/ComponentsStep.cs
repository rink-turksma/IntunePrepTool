using IntunePrepTool.App.UI;
using IntunePrepTool.App.Views.Editors;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Wizard;

namespace IntunePrepTool.App.Wizard;

/// <summary>
/// Step 2: which parts the package contains. Rows are component types (from the catalog), columns
/// are the Win32 apps chosen in step 1. In a System + User package a part can be ticked in both.
/// </summary>
internal sealed class ComponentsStep : WizardStep
{
    private static readonly int ColumnWidth = S(112);

    private readonly Card _card = new() { Dock = DockStyle.Fill, Padding = new Padding(1), Margin = Padding.Empty };
    private readonly Panel _scroll = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Surface };
    private readonly ColumnHeader _header = new();
    private readonly Label _count = new() { Dock = DockStyle.Bottom, Height = S(30), ForeColor = Theme.TextSecondary, Font = Theme.Caption, TextAlign = ContentAlignment.BottomLeft, BackColor = Color.Transparent };
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 10000, InitialDelay = 300 };
    private readonly Dictionary<ComponentSelection, CheckBox> _boxes = [];
    private PackageWizardState? _state;
    private readonly FlowLayoutPanel _pages = Ui.Row();
    private readonly ModernButton _previous = new("Previous apps");
    private readonly ModernButton _next = new("Next apps");
    private readonly Label _range = Ui.Caption("", S(200));
    private int _offset;

    public ComponentsStep()
    {
        _card.Controls.Add(_scroll);
        _card.Controls.Add(_header);
        _scroll.Layout += (_, _) => _header.RightInset = _scroll.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
        Controls.Add(_card);
        _pages.Dock = DockStyle.Top;
        _pages.Controls.AddRange([_previous, _range, _next]);
        _previous.Click += (_, _) => ShowPage(_state!, _offset - 4);
        _next.Click += (_, _) => ShowPage(_state!, _offset + 4);
        Controls.Add(_pages);
        Controls.Add(_count);
    }

    public override string StepName => "Components";
    public override string StepHint => "Installers, package managers, scripts, Building Blocks";
    public override string Title => "What does the package contain?";
    public override string Subtitle => "Tick each part. You configure the details (files, parameters, values) afterwards in the package editor.";

    public override void LoadState(PackageWizardState state) => ShowPage(state, 0);

    private void ShowPage(PackageWizardState state, int offset)
    {
        _state = state;
        state.PruneSelections();
        _offset = offset;
        var targets = state.Targets.Skip(offset).Take(4).ToList();
        _pages.Visible = state.AppCount > 4;
        _range.Text = $"Apps {offset + 1}–{offset + targets.Count} of {state.AppCount}";
        _previous.Enabled = offset > 0;
        _next.Enabled = offset + targets.Count < state.AppCount;
        _header.SetColumns(targets, ColumnWidth);

        _scroll.SuspendLayout();
        foreach (Control c in _scroll.Controls.Cast<Control>().ToList()) c.Dispose();
        _scroll.Controls.Clear();
        _boxes.Clear();

        // Rows are docked to the top; add them in reverse so they appear in catalog order.
        var rows = new List<Control>();
        ComponentCategory? category = null;
        foreach (var descriptor in ComponentCatalog.All)
        {
            if (descriptor.Category != category)
            {
                category = descriptor.Category;
                rows.Add(new Label
                {
                    Text = category.Value.DisplayName().ToUpperInvariant(),
                    Font = Theme.CaptionStrong,
                    ForeColor = Theme.TextTertiary,
                    Dock = DockStyle.Top,
                    Height = S(36),
                    TextAlign = ContentAlignment.BottomLeft,
                    Padding = new Padding(S(20), 0, 0, S(6)),
                    BackColor = Theme.Surface
                });
            }
            rows.Add(CreateRow(descriptor, targets, state));
        }

        for (var i = rows.Count - 1; i >= 0; i--)
            _scroll.Controls.Add(rows[i]);

        _scroll.ResumeLayout();
        UpdateCount();
    }

    public override void SaveState(PackageWizardState state)
    {
        foreach (var (selection, box) in _boxes)
            state.SetSelected(selection.Kind, selection.Target, box.Checked && box.Enabled);
    }

    public override IReadOnlyList<string> Validate(PackageWizardState state) => state.ValidateComponents();

    private Control CreateRow(ComponentDescriptor descriptor, IReadOnlyList<AppTarget> targets, PackageWizardState state)
    {
        var row = new SelectionRow(descriptor, ColumnWidth, targets.Count) { Dock = DockStyle.Top };
        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var context = target.Context;
            var supported = state.CanSelect(descriptor.Kind, target);

            if (supported)
            {
                var box = new ModernCheckBox { Checked = state.IsSelected(descriptor.Kind, target), Margin = Padding.Empty, AccessibleName = $"{ComponentEditorFactory.SelectionLabel(descriptor)} in {target.DisplayName(true)}" };
                box.CheckedChanged += (_, _) =>
                {
                    state.SetSelected(descriptor.Kind, target, box.Checked);
                    UpdateCount();
                };
                _toolTip.SetToolTip(box, descriptor.HintFor(context) ?? string.Empty);
                _boxes[new ComponentSelection(descriptor.Kind, target)] = box;
                row.AddCell(box, i);
            }
            else
            {
                var na = new Label
                {
                    Text = "n/a",
                    AutoSize = true,
                    Font = Theme.Caption,
                    ForeColor = Theme.TextTertiary,
                    BackColor = Color.Transparent
                };
                _toolTip.SetToolTip(na, descriptor.UnsupportedHint ?? "Not available in this context.");
                row.AddCell(na, i);
            }
        }
        return row;
    }

    private void UpdateCount()
    {
        if (_state is null) return;
        var n = _state.Selections.Count;
        _count.Text = n == 0 ? "Nothing selected yet." : $"{n} part(s) selected.";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _toolTip.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Header with the app column titles.</summary>
    private sealed class ColumnHeader : Control
    {
        private IReadOnlyList<AppTarget> _targets = [];
        private int _columnWidth;
        private int _rightInset;

        /// <summary>Width of the rows' scrollbar, so the column titles line up with the checkboxes.</summary>
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public int RightInset
        {
            get => _rightInset;
            set { if (_rightInset != value) { _rightInset = value; Invalidate(); } }
        }

        public ColumnHeader()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Dock = DockStyle.Top;
            Height = S(44);
            BackColor = Theme.SurfaceSubtle;
        }

        public void SetColumns(IReadOnlyList<AppTarget> targets, int columnWidth)
        {
            _targets = targets;
            _columnWidth = columnWidth;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            TextRenderer.DrawText(g, "Component", Theme.CaptionStrong, new Point(S(20), S(15)), Theme.TextSecondary, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            var left = Width - _rightInset - S(24) - _targets.Count * _columnWidth;
            for (var i = 0; i < _targets.Count; i++)
            {
                var c = _targets[i].Context;
                var r = new Rectangle(left + i * _columnWidth, 0, _columnWidth, Height);
                var text = c.DisplayName() + _targets[i].Suffix;
                var w = TextRenderer.MeasureText(text, Theme.CaptionStrong).Width + S(18);
                var x = r.X + (r.Width - w) / 2;
                Icons.Draw(g, Icons.For(c), 8.5f, Theme.ContextColor(c), new Rectangle(x, 0, S(16), S(30)));
                TextRenderer.DrawText(g, text, Theme.CaptionStrong, new Point(x + S(18), S(8)), Theme.ContextColor(c), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, _targets[i].Architecture.DisplayName(), Theme.Caption, new Rectangle(r.X, S(25), r.Width, S(16)), Theme.TextSecondary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
            using var pen = new Pen(Theme.Border);
            g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
        }
    }

    /// <summary>One component type: icon, name and description. Checkboxes are child controls placed per column.</summary>
    private sealed class SelectionRow : Panel
    {
        private readonly ComponentDescriptor _descriptor;
        private readonly int _columnWidth;
        private readonly int _columns;
        private readonly List<(Control Control, int Column)> _cells = [];

        public SelectionRow(ComponentDescriptor descriptor, int columnWidth, int columns)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            _descriptor = descriptor;
            _columnWidth = columnWidth;
            _columns = columns;
            Height = S(66);
            BackColor = Theme.Surface;
            // Small initial width: a wide row would make the scrolling parent wider than the visible area.
            Width = S(100);
        }

        public int ColumnsLeft => Width - S(24) - _columns * _columnWidth;

        public void AddCell(Control control, int column)
        {
            _cells.Add((control, column));
            Controls.Add(control);
            PerformLayout();
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            if (_cells is null) return;
            foreach (var (control, column) in _cells)
            {
                var size = control.GetPreferredSize(Size.Empty);
                var x = ColumnsLeft + column * _columnWidth + (_columnWidth - size.Width) / 2;
                control.Bounds = new Rectangle(x, (Height - size.Height) / 2, size.Width, size.Height);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            Icons.DrawInCircle(g, Icons.For(_descriptor.Kind), new Rectangle(S(20), S(15), S(36), S(36)), Theme.AccentSubtle, Theme.Accent, 11f);
            var textWidth = Math.Max(S(200), ColumnsLeft - S(90));
            TextRenderer.DrawText(g, ComponentEditorFactory.SelectionLabel(_descriptor), Theme.BodyStrong,
                new Rectangle(S(70), S(13), textWidth, S(21)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            var description = _descriptor.Description + (_descriptor.UnsupportedHint is { } hint && _descriptor.Supported != ContextSupport.Both ? "  " + hint : string.Empty);
            TextRenderer.DrawText(g, description, Theme.Caption, new Rectangle(S(70), S(34), textWidth, S(30)), Theme.TextSecondary,
                TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            using var pen = new Pen(Theme.Border);
            g.DrawLine(pen, S(70), Height - 1, Width - S(20), Height - 1);
        }
    }
}
