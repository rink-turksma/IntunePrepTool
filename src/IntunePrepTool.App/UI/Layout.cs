namespace IntunePrepTool.App.UI;

/// <summary>
/// Vertical, scrollable page. Every child is stretched to the available width,
/// so cards line up and labels can wrap.
/// </summary>
internal sealed class ScrollStack : Panel
{
    private readonly FlowLayoutPanel _content = new()
    {
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        BackColor = Color.Transparent,
        Margin = Padding.Empty,
        Padding = new Padding(0, 0, 0, S(12)),
        Location = Point.Empty
    };

    private bool _relayout;

    public ScrollStack()
    {
        Dock = DockStyle.Fill;
        AutoScroll = true;
        BackColor = Color.Transparent;
        Controls.Add(_content);
    }

    /// <summary>Sizes the content first: the scroll bars follow from it, and otherwise lag one pass behind.</summary>
    protected override void OnLayout(LayoutEventArgs levent)
    {
        var width = ClientSize.Width;
        if (!_relayout && _content is not null)
        {
            _relayout = true;
            try { Relayout(); }
            finally { _relayout = false; }
        }
        base.OnLayout(levent);
        // AutoScroll can add a vertical bar during the base pass. Fit the cards to the
        // resulting viewport now, before a stale width creates a horizontal scrollbar.
        if (!_relayout && _content is not null && ClientSize.Width != width)
        {
            _relayout = true;
            try
            {
                Relayout();
                base.OnLayout(levent);
            }
            finally { _relayout = false; }
        }
    }

    public T Add<T>(T control) where T : Control
    {
        if (control.Margin == new Padding(3)) // WinForms default, never scaled
            control.Margin = new Padding(0, 0, 0, S(16));
        _content.Controls.Add(control);
        Relayout();
        return control;
    }

    public void Clear()
    {
        foreach (Control c in _content.Controls.Cast<Control>().ToList())
            c.Dispose();
        _content.Controls.Clear();
    }

    public void Insert(Control control, int index)
    {
        Add(control);
        _content.Controls.SetChildIndex(control, index);
    }

    private void Relayout()
    {
        var width = Math.Max(S(300), ClientSize.Width - 1);
        _content.SuspendLayout();
        foreach (Control child in _content.Controls)
        {
            var w = width - child.Margin.Horizontal;
            if (child is Label { AutoSize: true } label)
                label.MaximumSize = new Size(w, 0);
            else if (child.Width != w)
                child.Width = w;
        }
        _content.ResumeLayout();
    }
}

/// <summary>A card whose height follows its content. Rows added with <see cref="Add"/> are stretched to the card width.</summary>
internal class StackCard : Card
{
    private readonly HashSet<Control> _stretch = [];
    private bool _inLayout;

    public StackCard()
    {
        Body = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = false,
            BackColor = Color.Transparent,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        Controls.Add(Body);
        Height = S(80);
    }

    public FlowLayoutPanel Body { get; }

    public T Add<T>(T control, bool stretch = true) where T : Control
    {
        // First: adding runs a layout, which would narrow the fields in it to the card's first width for good.
        if (stretch) _stretch.Add(control);
        Body.Controls.Add(control);
        control.SizeChanged += (_, _) => { if (!_inLayout) PerformLayout(); };
        control.VisibleChanged += (_, _) => PerformLayout();
        PerformLayout();
        return control;
    }

    public void ClearRows()
    {
        foreach (Control c in Body.Controls.Cast<Control>().ToList())
            c.Dispose();
        Body.Controls.Clear();
        _stretch.Clear();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        // Card's constructor sets Padding, which runs layout before Body exists.
        if (_inLayout || Body is null) return;
        _inLayout = true;
        try
        {
            Body.Location = new Point(Padding.Left, Padding.Top);
            var width = Math.Max(S(100), Width - Padding.Horizontal);
            Body.SuspendLayout();
            foreach (var child in _stretch.Where(c => !c.IsDisposed))
            {
                var w = width - child.Margin.Horizontal;
                if (child is Label { AutoSize: true } label)
                    label.MaximumSize = new Size(w, 0);
                else if (child.Width != w)
                    child.Width = w;
            }
            foreach (Control child in Body.Controls)
                if (!_stretch.Contains(child))
                    WidthFitter.Fit(child, width - child.Margin.Horizontal);
            Body.ResumeLayout(true);

            // Size Body explicitly: AutoSize inside a layout pass lags one pass behind and clips the rows.
            var bodyHeight = Body.GetPreferredSize(new Size(width, 0)).Height;
            Body.Bounds = new Rectangle(Padding.Left, Padding.Top, width, bodyHeight);
            var height = bodyHeight + Padding.Vertical;
            if (Height != height) Height = height;
        }
        finally
        {
            _inLayout = false;
        }
    }
}
