using System.ComponentModel;
using IntunePrepTool.App.UI;

namespace IntunePrepTool.App.Shell;

internal sealed class NavItem
{
    public required string Key { get; init; }
    public required string Text { get; init; }
    public required string Glyph { get; init; }
    public string? Section { get; init; }
    public bool Footer { get; init; }
    public required Action Click { get; init; }
    public Func<bool>? IsEnabled { get; init; }

    /// <summary>Optional badge: number and color (e.g. missing prerequisites).</summary>
    public Func<(int Count, Color Color)?>? Badge { get; init; }

    internal Rectangle Bounds { get; set; }
    internal bool Enabled => IsEnabled?.Invoke() ?? true;
}

/// <summary>Dark navigation pane on the left (replaces the 1.x menu bar).</summary>
internal sealed class NavigationPane : Control
{
    private static readonly int HeaderHeight = S(84);
    private static readonly int ItemHeight = S(40);
    private static readonly int SectionHeight = S(34);
    private bool _compact;

    private readonly List<NavItem> _items = [];
    private readonly ToolTip _toolTip = new();
    private NavItem? _hover;
    private string? _selectedKey;

    public NavigationPane(string versionText)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        VersionText = versionText;
        BackColor = Theme.NavBackground;
        Dock = DockStyle.Left;
        Width = S(240);
        Font = Theme.Body;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string VersionText { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? SelectedKey
    {
        get => _selectedKey;
        set { _selectedKey = value; Invalidate(); }
    }

    public void SetItems(IEnumerable<NavItem> items)
    {
        _items.Clear();
        _items.AddRange(items);
        LayoutItems();
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutItems();
    }

    private void LayoutItems()
    {
        var items = _items.Where(i => !i.Footer).ToList();
        var footer = _items.Where(i => i.Footer).ToList();
        var sections = items.Where(i => i.Section != null).Select(i => i.Section).Distinct().Count();
        var rows = Math.Max(1, items.Count);

        int sectionHeight = SectionHeight, footerHeight = ItemHeight, gap = S(2), header = HeaderHeight;
        int FooterTop() => Height - (_compact ? S(6) : S(12)) - footer.Count * (footerHeight + gap);
        int RowHeight() => (FooterTop() - header - sections * sectionHeight - (_compact ? S(4) : S(10))) / rows - gap;

        // Low windows: first the rows get lower, then the section headers, then the header, Help and the space between rows.
        _compact = false;
        if (RowHeight() < S(26)) sectionHeight = S(24);
        if (RowHeight() < S(22))
        {
            _compact = true;
            header = S(52);
            sectionHeight = S(22);
            footerHeight = S(22);
            gap = S(1);
        }

        var rowHeight = Math.Clamp(RowHeight(), S(18), ItemHeight);
        var y = header;
        string? section = null;
        foreach (var item in items)
        {
            if (item.Section != section)
            {
                section = item.Section;
                if (section is not null) y += sectionHeight;
            }
            item.Bounds = new Rectangle(S(8), y, Width - S(16), rowHeight);
            y += rowHeight + gap;
        }

        var fy = FooterTop();
        foreach (var item in footer)
        {
            item.Bounds = new Rectangle(S(8), fy, Width - S(16), footerHeight);
            fy += footerHeight + gap;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (Theme.Current.HasNavGradient && Width > 0 && Height > 0)
        {
            using var gradient = new System.Drawing.Drawing2D.LinearGradientBrush(ClientRectangle, Theme.NavBackground, Theme.Current.NavGradientEnd,
                System.Drawing.Drawing2D.LinearGradientMode.Vertical);
            g.FillRectangle(gradient, ClientRectangle);
        }
        else
        {
            g.Clear(BackColor);
        }

        // Brand
        var top = _compact ? S(10) : S(24);
        Painting.DrawBrand(g, new Rectangle(S(20), top, S(36), S(36)));
        TextRenderer.DrawText(g, "IntunePrepTool", Theme.SectionTitle, new Point(S(64), top), Theme.NavTextSelected, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, VersionText, Theme.Caption, new Point(S(65), top + S(22)), Theme.NavSection, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        // Sections and items
        string? section = null;
        foreach (var item in _items.Where(i => !i.Footer))
        {
            if (item.Section != section)
            {
                section = item.Section;
                if (section is not null)
                    TextRenderer.DrawText(g, section, Theme.CaptionStrong,
                        new Rectangle(S(24), item.Bounds.Y - S(22), Width - S(32), S(18)), Theme.NavSection, TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
            PaintItem(g, item);
        }

        var footer = _items.Where(i => i.Footer).ToList();
        if (footer.Count > 0)
        {
            using var pen = new Pen(Theme.NavDivider);
            var y = footer[0].Bounds.Y - (_compact ? S(2) : S(8));
            g.DrawLine(pen, S(16), y, Width - S(16), y);
        }
        foreach (var item in footer)
            PaintItem(g, item);
    }

    private void PaintItem(Graphics g, NavItem item)
    {
        var enabled = item.Enabled;
        var selected = item.Key == _selectedKey;
        var hover = ReferenceEquals(item, _hover) && enabled;
        var r = item.Bounds;

        if (selected || hover)
            Painting.FillRounded(g, selected ? Theme.NavSelected : Theme.NavHover, r, S(6));
        if (selected && Theme.NavSelected.A == 255 && Theme.NavSelected.GetBrightness() > 0.9f)
            Painting.DrawRounded(g, Theme.NavDivider, r, S(6)); // light palettes: subtle outline around the white selection
        if (selected)
            Painting.FillRounded(g, Theme.NavAccent, new RectangleF(r.X, r.Y + r.Height / 4f, S(3), r.Height / 2f), S(1.5f));

        var color = !enabled ? Theme.NavDisabled : selected ? Theme.NavTextSelected : Theme.NavText;
        Icons.Draw(g, item.Glyph, 11f, selected ? Theme.NavAccent : color, new Rectangle(r.X + S(10), r.Y, S(28), r.Height));
        TextRenderer.DrawText(g, item.Text, selected ? Theme.BodyStrong : Theme.Body, new Rectangle(r.X + S(46), r.Y, r.Width - (item.Badge is null ? S(52) : S(90)), r.Height), color,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        if (item.Badge?.Invoke() is { Count: > 0 } badge)
        {
            var text = badge.Count > 9 ? "9+" : badge.Count.ToString();
            var w = Math.Max(S(20), TextRenderer.MeasureText(text, Theme.CaptionStrong).Width + S(6));
            var br = new RectangleF(r.Right - w - S(10), r.Y + (r.Height - S(20)) / 2f, w, S(20));
            Painting.FillRounded(g, badge.Color, br, S(10));
            TextRenderer.DrawText(g, text, Theme.CaptionStrong, Rectangle.Round(br), Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = _items.FirstOrDefault(i => i.Bounds.Contains(e.Location));
        if (!ReferenceEquals(hit, _hover))
        {
            _hover = hit;
            Cursor = hit is not null && hit.Enabled ? Cursors.Hand : Cursors.Default;
            _toolTip.SetToolTip(this, hit is not null && !hit.Enabled ? "Open or create a package first" : null);
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var hit = _items.FirstOrDefault(i => i.Bounds.Contains(e.Location));
        if (hit is not null && hit.Enabled)
            hit.Click();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _toolTip.Dispose();
        base.Dispose(disposing);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new PaneAccessibleObject(this);

    /// <summary>Exposes every navigation item as a button (screen readers, UI Automation).</summary>
    private sealed class PaneAccessibleObject : ControlAccessibleObject
    {
        private readonly NavigationPane owner;

        public PaneAccessibleObject(NavigationPane owner) : base(owner) => this.owner = owner;

        public override AccessibleRole Role => AccessibleRole.List;
        public override string? Name => "Navigation";
        public override int GetChildCount() => owner._items.Count;
        public override AccessibleObject? GetChild(int index) =>
            index >= 0 && index < owner._items.Count ? new ItemAccessibleObject(owner, owner._items[index], this) : null;
    }

    private sealed class ItemAccessibleObject(NavigationPane owner, NavItem item, AccessibleObject parent) : AccessibleObject
    {
        public override string? Name => item.Text;
        public override AccessibleRole Role => AccessibleRole.PushButton;
        public override AccessibleObject? Parent => parent;
        public override Rectangle Bounds => owner.RectangleToScreen(item.Bounds);
        public override string? DefaultAction => "Press";

        public override AccessibleStates State =>
            !item.Enabled ? AccessibleStates.Unavailable
            : item.Key == owner.SelectedKey ? AccessibleStates.Selected | AccessibleStates.Focusable
            : AccessibleStates.Focusable;

        public override void DoDefaultAction()
        {
            if (item.Enabled && owner.IsHandleCreated)
                owner.BeginInvoke(item.Click);
        }
    }
}

/// <summary>Bottom status bar: status text on the left, package and customer on the right.</summary>
internal sealed class StatusBar : Panel
{
    private readonly Label _text = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Font = Theme.Caption, ForeColor = Theme.TextSecondary, AutoEllipsis = true, UseMnemonic = false };
    private readonly StatusIcon _busy = new(S(14)) { Visible = false, Margin = Padding.Empty, Dock = DockStyle.Left };
    private readonly FlowLayoutPanel _right = new() { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Color.Transparent, Padding = new Padding(0, S(4), 0, 0) };

    public StatusBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Dock = DockStyle.Bottom;
        Height = S(32);
        BackColor = Theme.Surface;
        Padding = new Padding(Theme.PagePaddingX, 1, S(16), 0); // 1: the line at the top

        Package = new Pill();
        Customer = new Pill();
        _right.Controls.Add(Package);
        _right.Controls.Add(Customer);

        var spacer = new Panel { Dock = DockStyle.Left, Width = S(8), BackColor = Color.Transparent };
        Controls.Add(_text);
        Controls.Add(spacer);
        Controls.Add(_busy);
        Controls.Add(_right);
        _busy.Kind = StatusKind.Busy;
    }

    public Pill Package { get; }
    public Pill Customer { get; }

    public void SetText(string text, bool busy = false)
    {
        _text.Text = text;
        _busy.Visible = busy;
        _busy.Kind = StatusKind.Busy;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        using var pen = new Pen(Theme.Border);
        e.Graphics.DrawLine(pen, 0, 0, Width, 0);
    }
}
