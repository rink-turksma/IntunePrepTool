using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace IntunePrepTool.App.UI;

/// <summary>White rounded surface with a hairline border.</summary>
internal class Card : Panel
{
    public Card()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Theme.Surface;
        Padding = new Padding(S(20));
        Margin = new Padding(0, 0, 0, S(16));
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Theme.Border;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int BorderWidth { get; set; } = 1;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Radius { get; set; } = Theme.RadiusCard;

    /// <summary>Soft drop shadow below the card (2 px are reserved at the bottom).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Shadow { get; set; } = true;

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Painting.EffectiveBackColor(Parent));
        var bottom = Shadow ? S(2) : 0;
        if (Shadow)
        {
            Painting.FillRounded(g, Color.FromArgb(10, 20, 20, 60), new RectangleF(0, S(2), Width - 1, Height - S(2)), Radius + 1);
            Painting.FillRounded(g, Color.FromArgb(14, 20, 20, 60), new RectangleF(S(0.5f), 1, Width - S(2), Height - S(2)), Radius);
        }
        Painting.FillRounded(g, BackColor, new RectangleF(0, 0, Width - 1, Height - 1 - bottom), Radius);
        if (BorderWidth > 0)
            Painting.DrawRounded(g, BorderColor, new RectangleF(0, 0, Width, Height - bottom), Radius, BorderWidth);
    }
}

internal enum ButtonVariant
{
    Primary,
    Secondary,
    Subtle,
    Danger
}

/// <summary>Rounded, flat button with optional icon. Supports AcceptButton/CancelButton.</summary>
internal sealed class ModernButton : Control, IButtonControl
{
    private bool _hover;
    private bool _pressed;
    private bool _isDefault;

    public ModernButton(string text, ButtonVariant variant = ButtonVariant.Secondary, string? glyph = null)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Variant = variant;
        Glyph = glyph;
        Font = variant == ButtonVariant.Primary ? Theme.BodyStrong : Theme.Body;
        Cursor = Cursors.Hand;
        TabStop = true;
        Margin = new Padding(0, 0, S(8), 0);
        Text = text;
        UpdateSize();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ButtonVariant Variant { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? Glyph { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public DialogResult DialogResult { get; set; }

    /// <summary>Draw the icon after the text (e.g. "Next ›").</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool GlyphAfterText { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ButtonHeight { get; set; } = S(34);

    public void NotifyDefault(bool value)
    {
        _isDefault = value;
        Invalidate();
    }

    public void PerformClick()
    {
        if (CanSelect || Enabled) OnClick(EventArgs.Empty);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var textWidth = string.IsNullOrEmpty(Text) ? 0 : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
        var iconWidth = Glyph is null ? 0 : S(16) + (textWidth > 0 ? S(8) : 0);
        var horizontal = textWidth == 0 ? S(9) : S(16);
        return new Size(Math.Max(ButtonHeight, textWidth + iconWidth + horizontal * 2), ButtonHeight);
    }

    private void UpdateSize()
    {
        var size = GetPreferredSize(Size.Empty);
        if (Size == size) return;
        Size = size;
        // Let auto-sized containers (e.g. the page header) grow with the new text.
        Parent?.PerformLayout();
        Parent?.Parent?.PerformLayout();
    }

    protected override AccessibleObject CreateAccessibilityInstance() =>
        new PressableAccessibleObject(this, PerformClick, () => string.IsNullOrEmpty(Text) ? AccessibleName : Text);

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        UpdateSize();
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        UpdateSize();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Focus(); Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.KeyCode is Keys.Space or Keys.Enter)
            PerformClick();
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Space or Keys.Enter || base.IsInputKey(keyData);

    protected override void OnClick(EventArgs e)
    {
        if (!Enabled) return;
        base.OnClick(e);
        if (DialogResult != DialogResult.None && FindForm() is { } form)
            form.DialogResult = DialogResult;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Painting.EffectiveBackColor(Parent));

        var (fill, border, fore) = Colors();
        var rect = new RectangleF(0, 0, Width - 1, Height - 1);
        if (fill.A > 0) Painting.FillRounded(g, fill, rect, Theme.RadiusControl);
        if (border.A > 0) Painting.DrawRounded(g, border, new RectangleF(0, 0, Width, Height), Theme.RadiusControl);

        if (Focused && ShowFocusCues)
            Painting.DrawRounded(g, Variant == ButtonVariant.Primary ? Theme.AccentPressed : Theme.Accent, new RectangleF(0, 0, Width, Height), Theme.RadiusControl, S(2f));

        var textWidth = string.IsNullOrEmpty(Text) ? 0 : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
        var iconWidth = Glyph is null ? 0 : S(16);
        var gap = iconWidth > 0 && textWidth > 0 ? S(8) : 0;
        var x = (Width - (iconWidth + gap + textWidth)) / 2;

        var iconX = GlyphAfterText ? x + textWidth + gap : x;
        var textX = GlyphAfterText ? x : x + iconWidth + gap;

        if (Glyph is not null)
            Icons.Draw(g, Glyph, 10f, fore, new Rectangle(iconX, 0, iconWidth, Height));

        if (textWidth > 0)
            TextRenderer.DrawText(g, Text, Font, new Rectangle(textX, 0, textWidth + S(2), Height), fore,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    private (Color Fill, Color Border, Color Fore) Colors()
    {
        if (!Enabled)
            return Variant == ButtonVariant.Primary
                ? (Theme.BorderStrong, Color.Empty, Color.White)
                : (Variant == ButtonVariant.Subtle ? Color.Empty : Theme.SurfaceSubtle, Variant == ButtonVariant.Subtle ? Color.Empty : Theme.Border, Theme.TextTertiary);

        return Variant switch
        {
            ButtonVariant.Primary => (_pressed ? Theme.AccentPressed : _hover ? Theme.AccentHover : Theme.Accent, Color.Empty, Theme.TextOnAccent),
            ButtonVariant.Danger => (_pressed ? Color.FromArgb(0x9F, 0x22, 0x16) : _hover ? Color.FromArgb(0xB0, 0x26, 0x19) : Theme.Danger, Color.Empty, Color.White),
            ButtonVariant.Subtle => (_pressed ? Theme.Border : _hover ? Theme.SurfaceHover : Color.Empty, Color.Empty, Theme.Text),
            _ => (_pressed ? Theme.SurfaceHover : _hover ? Theme.SurfaceSubtle : Theme.Surface, _isDefault ? Theme.Accent : Theme.BorderStrong, Theme.Text)
        };
    }
}

/// <summary>Small rounded label for statuses and tags.</summary>
internal sealed class Pill : Control
{
    private Color _fore = Theme.Neutral;
    private Color _back = Theme.NeutralSubtle;

    public Pill(string text = "", string? glyph = null)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Font = Theme.CaptionStrong;
        Margin = new Padding(0, S(2), S(6), S(2));
        Glyph = glyph;
        Text = text;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? Glyph { get; set; }

    public void SetColors(Color fore, Color back)
    {
        _fore = fore;
        _back = back;
        Invalidate();
    }

    public void Set(string text, Color fore, Color back, string? glyph = null)
    {
        Glyph = glyph;
        Text = text;
        SetColors(fore, back);
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        var width = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + S(20) + (Glyph is null ? 0 : S(16));
        Size = new Size(width, S(22));
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Painting.EffectiveBackColor(Parent));
        Painting.FillRounded(g, _back, new RectangleF(0, 0, Width - 1, Height - 1), S(11));
        var x = S(10);
        if (Glyph is not null)
        {
            Icons.Draw(g, Glyph, 7.5f, _fore, new Rectangle(x - 1, 0, S(14), Height));
            x += S(16);
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x, Height), _fore,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }
}

internal enum StatusKind
{
    Neutral,
    Success,
    Warning,
    Danger,
    Info,
    Update,
    Busy
}

/// <summary>Round status icon; the Busy state shows a spinner.</summary>
internal sealed class StatusIcon : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 40 };
    private StatusKind _kind;
    private float _angle;

    public StatusIcon(int size)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(size, size);
        Margin = new Padding(0, 0, S(12), 0);
        _timer.Tick += (_, _) => { _angle = (_angle + 12) % 360; Invalidate(); };
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public StatusKind Kind
    {
        get => _kind;
        set
        {
            _kind = value;
            _timer.Enabled = value == StatusKind.Busy && Visible;
            Invalidate();
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        _timer.Enabled = _kind == StatusKind.Busy && Visible;
    }

    /// <summary>A step that still has to come shows its number.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Number { get; init; }

    public static (string Glyph, Color Fore, Color Back) Style(StatusKind kind) => kind switch
    {
        StatusKind.Success => (Icons.Check, Theme.Success, Theme.SuccessSubtle),
        StatusKind.Warning => (Icons.Warning, Theme.Warning, Theme.WarningSubtle),
        StatusKind.Danger => (Icons.Cancel, Theme.Danger, Theme.DangerSubtle),
        StatusKind.Info => (Icons.Info, Theme.Accent, Theme.AccentSubtle),
        StatusKind.Update => (Icons.Up, Theme.Accent, Theme.AccentSubtle),
        _ => (Icons.Info, Theme.Neutral, Theme.NeutralSubtle)
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Painting.EffectiveBackColor(Parent));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);

        if (_kind == StatusKind.Busy)
        {
            using var track = new Pen(Theme.Border, S(3f));
            using var arc = new Pen(Theme.Accent, S(3f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            var r = Rectangle.Inflate(rect, -S(3), -S(3));
            g.DrawEllipse(track, r);
            g.DrawArc(arc, r, _angle, 100);
            return;
        }

        var (glyph, fore, back) = Style(_kind);
        if (_kind == StatusKind.Neutral && Number > 0)
        {
            using var fill = new SolidBrush(back);
            g.FillEllipse(fill, rect);
            TextRenderer.DrawText(g, Number.ToString(System.Globalization.CultureInfo.InvariantCulture), Theme.Caption, new Rectangle(0, 0, Width, Height), Theme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            return;
        }
        Icons.DrawInCircle(g, glyph, rect, back, fore, Width / Factor * 0.32f); // points, not pixels
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Checkbox with a Fluent-style rounded box.</summary>
internal class ModernCheckBox : CheckBox
{
    private bool _hover;

    public ModernCheckBox(string text = "")
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        Text = text;
        Font = Theme.Body;
        ForeColor = Theme.Text;
        BackColor = Color.Transparent;
        AutoSize = true;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, S(4), S(16), S(4));
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = string.IsNullOrEmpty(Text) ? Size.Empty : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix);
        return new Size(S(20) + (text.Width > 0 ? S(6) + text.Width : 0), Math.Max(S(22), text.Height + S(2)));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Painting.EffectiveBackColor(Parent));
        var box = new RectangleF(1, (Height - S(18)) / 2f, S(18), S(18));

        if (Checked)
        {
            Painting.FillRounded(g, Enabled ? (_hover ? Theme.AccentHover : Theme.Accent) : Theme.BorderStrong, box, S(4));
            Icons.Draw(g, Icons.Check, 8.5f, Color.White, Rectangle.Round(box));
        }
        else
        {
            Painting.FillRounded(g, Enabled ? Theme.Surface : Theme.SurfaceSubtle, box, S(4));
            Painting.DrawRounded(g, Enabled ? (_hover ? Theme.Accent : Theme.TextTertiary) : Theme.Border, box, S(4));
        }

        if (Focused && ShowFocusCues)
            Painting.DrawRounded(g, Theme.Accent, RectangleF.Inflate(box, S(2), S(2)), S(5), S(1.5f));

        if (!string.IsNullOrEmpty(Text))
            TextRenderer.DrawText(g, Text, Font, new Rectangle(S(26), 0, Width - S(26), Height), Enabled ? ForeColor : Theme.TextTertiary,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Radio button with a Fluent-style circle.</summary>
internal sealed class ModernRadioButton : RadioButton
{
    private bool _hover;

    public ModernRadioButton(string text = "")
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        Text = text;
        Font = Theme.Body;
        ForeColor = Theme.Text;
        BackColor = Color.Transparent;
        AutoSize = true;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, S(4), S(16), S(4));
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = string.IsNullOrEmpty(Text) ? Size.Empty : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix);
        return new Size(S(20) + (text.Width > 0 ? S(6) + text.Width : 0), Math.Max(S(22), text.Height + S(2)));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Painting.EffectiveBackColor(Parent));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var circle = new RectangleF(1, (Height - S(18)) / 2f, S(18), S(18));
        var accent = _hover ? Theme.AccentHover : Theme.Accent;

        using (var fill = new SolidBrush(Theme.Surface)) g.FillEllipse(fill, circle);
        using (var pen = new Pen(Checked ? accent : _hover ? Theme.Accent : Theme.TextTertiary, Checked ? S(5f) : 1f))
        {
            var r = Checked ? RectangleF.Inflate(circle, -S(2.5f), -S(2.5f)) : circle;
            g.DrawEllipse(pen, r);
        }

        if (Focused && ShowFocusCues)
            using (var focus = new Pen(Theme.Accent, S(1.5f))) g.DrawEllipse(focus, RectangleF.Inflate(circle, S(2), S(2)));

        if (!string.IsNullOrEmpty(Text))
            TextRenderer.DrawText(g, Text, Font, new Rectangle(S(26), 0, Width - S(26), Height), Enabled ? ForeColor : Theme.TextTertiary,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
    }
}

/// <summary>On/off switch for settings.</summary>
internal sealed class ToggleSwitch : CheckBox
{
    public ToggleSwitch(string text = "")
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        Text = text;
        Font = Theme.Body;
        ForeColor = Theme.Text;
        BackColor = Color.Transparent;
        AutoSize = true;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, S(4), S(16), S(4));
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = string.IsNullOrEmpty(Text) ? Size.Empty : TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix);
        return new Size(S(40) + (text.Width > 0 ? S(10) + text.Width : 0), Math.Max(S(24), text.Height + S(2)));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Painting.EffectiveBackColor(Parent));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new RectangleF(1, (Height - S(20)) / 2f, S(38), S(20));

        if (Checked)
        {
            Painting.FillRounded(g, Enabled ? Theme.Accent : Theme.BorderStrong, track, S(10));
            using var knob = new SolidBrush(Color.White);
            g.FillEllipse(knob, track.Right - S(17), track.Y + S(3), S(14), S(14));
        }
        else
        {
            Painting.FillRounded(g, Theme.Surface, track, S(10));
            Painting.DrawRounded(g, Enabled ? Theme.TextSecondary : Theme.Border, track, S(10));
            using var knob = new SolidBrush(Enabled ? Theme.TextSecondary : Theme.Border);
            g.FillEllipse(knob, track.X + S(4), track.Y + S(4), S(12), S(12));
        }

        if (Focused && ShowFocusCues)
            Painting.DrawRounded(g, Theme.Accent, RectangleF.Inflate(track, S(2), S(2)), S(12), S(1.5f));

        if (!string.IsNullOrEmpty(Text))
            TextRenderer.DrawText(g, Text, Font, new Rectangle(S(50), 0, Width - S(50), Height), Enabled ? ForeColor : Theme.TextTertiary,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Rounded frame around a borderless TextBox (Fluent input look, accent border on focus).</summary>
internal sealed class InputFrame : Panel
{
    private readonly Control _inner;

    public InputFrame(Control inner, int? height = null)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _inner = inner;
        BackColor = Theme.Surface;
        Padding = new Padding(S(10), S(8), S(8), S(6));
        Margin = new Padding(0, 0, 0, S(4));
        MinimumSize = new Size(S(120), 0);

        inner.Dock = DockStyle.Fill;
        inner.BackColor = Theme.Surface;
        inner.Font = Theme.Body;
        inner.ForeColor = Theme.Text;
        Controls.Add(inner);

        Height = height ?? inner.Height + Padding.Vertical + 2;
        inner.GotFocus += (_, _) => Invalidate();
        inner.LostFocus += (_, _) => Invalidate();
        inner.EnabledChanged += (_, _) => { BackColor = inner.Enabled ? Theme.Surface : Theme.SurfaceSubtle; inner.BackColor = BackColor; Invalidate(); };
        Click += (_, _) => inner.Focus();
        Cursor = Cursors.IBeam;
    }

    public static InputFrame ForText(out TextBox box, string? text = null, string? placeholder = null, bool multiline = false)
    {
        box = new TextBox
        {
            BorderStyle = BorderStyle.None,
            Text = text ?? string.Empty,
            PlaceholderText = placeholder ?? string.Empty,
            Multiline = multiline,
            AcceptsReturn = multiline,
            ScrollBars = ScrollBars.None,
            Font = Theme.Body
        };
        return new InputFrame(box, multiline ? S(84) : null);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Painting.EffectiveBackColor(Parent));
        var rect = new RectangleF(0, 0, Width - 1, Height - 1);
        Painting.FillRounded(g, BackColor, rect, Theme.RadiusControl);
        var focused = _inner.ContainsFocus;
        Painting.DrawRounded(g, focused ? Theme.Accent : Theme.BorderStrong, new RectangleF(0, 0, Width, Height), Theme.RadiusControl);
        if (focused)
        {
            using var accent = new Pen(Theme.Accent, S(2f));
            g.SmoothingMode = SmoothingMode.None;
            g.DrawLine(accent, Theme.RadiusControl, Height - 1, Width - Theme.RadiusControl, Height - 1);
        }
    }
}

/// <summary>Flat combo box with owner-drawn items and a border that matches <see cref="InputFrame"/>.</summary>
internal sealed class ModernComboBox : ComboBox
{
    public ModernComboBox(bool editable = false)
    {
        FlatStyle = FlatStyle.Flat;
        DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        ItemHeight = S(24);
        Font = Theme.Body;
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        Margin = new Padding(0, 0, 0, S(4));
        IntegralHeight = false;
        MaxDropDownItems = 12;
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        var selected = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
        using (var back = new SolidBrush(selected ? Theme.AccentSubtle : Theme.Surface))
            e.Graphics.FillRectangle(back, e.Bounds);
        TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font,
            new Rectangle(e.Bounds.X + S(6), e.Bounds.Y, e.Bounds.Width - S(8), e.Bounds.Height), Enabled ? Theme.Text : Theme.TextTertiary,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    protected override void WndProc(ref Message m)
    {
        // Scrolling the page with the pointer over a closed list must not change the choice: scroll the page instead.
        if (m.Msg == 0x020A && !DroppedDown) // WM_MOUSEWHEEL
        {
            if (Parent is { IsHandleCreated: true } parent) m.Result = SendMessage(parent.Handle, m.Msg, m.WParam, m.LParam);
            return;
        }
        base.WndProc(ref m);
        const int WmPaint = 0x000F;
        if (m.Msg != WmPaint) return;

        using var g = Graphics.FromHwnd(Handle);
        using var border = new Pen(Focused || DroppedDown ? Theme.Accent : Theme.BorderStrong);
        using var inner = new Pen(BackColor);
        g.DrawRectangle(inner, 1, 1, Width - 3, Height - 3);
        g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}

/// <summary>Message bar (Info / Success / Warning / Error) with title, message and optional actions.</summary>
internal sealed class InfoBar : Panel
{
    private static readonly int IconSize = S(22);

    private readonly Label _title = new() { AutoSize = false, Font = Theme.BodyStrong, ForeColor = Theme.Text, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _message = new() { AutoSize = false, Font = Theme.Body, ForeColor = Theme.Text, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly FlowLayoutPanel _actions = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.Transparent, WrapContents = false, Margin = Padding.Empty };
    private readonly StatusIcon _icon = new(IconSize) { Margin = Padding.Empty };
    private Color _back = Theme.AccentSubtle;
    private Color _border = Theme.AccentSubtleBorder;

    public InfoBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Padding = new Padding(S(14), S(12), S(12), S(12));
        Margin = new Padding(0, 0, 0, S(16));
        BackColor = _back;
        Height = S(48);
        Controls.AddRange([_icon, _title, _message, _actions]);
    }

    public void Show(StatusKind kind, string title, string message)
    {
        (_back, _border) = kind switch
        {
            StatusKind.Success => (Theme.SuccessSubtle, Color.FromArgb(0x9F, 0xD8, 0x9F)),
            StatusKind.Warning => (Theme.WarningSubtle, Color.FromArgb(0xF0, 0xD5, 0x8A)),
            StatusKind.Danger => (Theme.DangerSubtle, Color.FromArgb(0xF1, 0xB0, 0xB7)),
            _ => (Theme.AccentSubtle, Theme.AccentSubtleBorder)
        };
        BackColor = _back;
        _icon.Kind = kind;
        _title.Text = title;
        _title.Visible = title.Length > 0;
        _message.Text = message;
        Visible = true;
        PerformLayout();
        Invalidate(true);
    }

    public void SetActions(params Control[] actions)
    {
        _actions.Controls.Clear();
        foreach (var a in actions)
        {
            a.Margin = new Padding(S(8), 0, 0, 0);
            _actions.Controls.Add(a);
        }
        PerformLayout();
    }

    /// <summary>Manual layout: width comes from the parent, height follows the wrapped text.</summary>
    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_message is null || _title is null || _actions is null || _icon is null)
            return; // the base constructor (Padding) runs layout before the fields exist

        var actionsSize = _actions.Controls.Count > 0 ? _actions.GetPreferredSize(Size.Empty) : Size.Empty;
        var textX = Padding.Left + IconSize + S(10);
        var textRight = Width - Padding.Right - (actionsSize.Width > 0 ? actionsSize.Width + S(12) : 0);
        var textWidth = Math.Max(S(120), textRight - textX);
        const TextFormatFlags flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;

        var y = Padding.Top + 1;
        if (_title.Visible)
        {
            var titleHeight = TextRenderer.MeasureText(_title.Text, _title.Font, new Size(textWidth, int.MaxValue), flags).Height;
            _title.Bounds = new Rectangle(textX, y, textWidth, titleHeight);
            y += titleHeight + S(2);
        }

        var messageHeight = string.IsNullOrEmpty(_message.Text) ? 0
            : TextRenderer.MeasureText(_message.Text, _message.Font, new Size(textWidth, int.MaxValue), flags).Height;
        _message.Bounds = new Rectangle(textX, y, textWidth, messageHeight);
        y += messageHeight;

        var contentHeight = Math.Max(y - Padding.Top, Math.Max(IconSize, actionsSize.Height));
        _icon.Location = new Point(Padding.Left, Padding.Top);
        if (actionsSize.Width > 0)
            _actions.Bounds = new Rectangle(Width - Padding.Right - actionsSize.Width, Padding.Top + (contentHeight - actionsSize.Height) / 2, actionsSize.Width, actionsSize.Height);

        var height = contentHeight + Padding.Vertical;
        if (Height != height) Height = height;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Painting.EffectiveBackColor(Parent));
        Painting.FillRounded(e.Graphics, _back, new RectangleF(0, 0, Width - 1, Height - 1), Theme.RadiusControl + 1);
        Painting.DrawRounded(e.Graphics, _border, new RectangleF(0, 0, Width, Height), Theme.RadiusControl + 1);
    }
}

/// <summary>Factories for consistently styled labels and layout panels.</summary>
internal static class Ui
{
    public static Label Text(string text, Font? font = null, Color? color = null, int maxWidth = 0) => new()
    {
        Text = text,
        AutoSize = true,
        Font = font ?? Theme.Body,
        ForeColor = color ?? Theme.Text,
        BackColor = Color.Transparent,
        Margin = new Padding(0, 0, 0, S(4)),
        MaximumSize = new Size(maxWidth, 0),
        UseMnemonic = false
    };

    public static Label Secondary(string text, int? maxWidth = null) => Text(text, Theme.Body, Theme.TextSecondary, maxWidth ?? S(720));

    public static Label Caption(string text, int? maxWidth = null) => Text(text, Theme.Caption, Theme.TextTertiary, maxWidth ?? S(720));

    public static Label Section(string text) => Text(text, Theme.SectionTitle, Theme.Text);

    public static Label Overline(string text) => new()
    {
        Text = text.ToUpperInvariant(),
        AutoSize = true,
        Font = Theme.CaptionStrong,
        ForeColor = Theme.TextTertiary,
        BackColor = Color.Transparent,
        Margin = new Padding(0, S(8), 0, S(6)),
        UseMnemonic = false
    };

    public static FlowLayoutPanel Stack(int bottom = 0) => new()
    {
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        BackColor = Color.Transparent,
        Margin = new Padding(0, 0, 0, bottom),
        Padding = Padding.Empty
    };

    public static FlowLayoutPanel Row(int bottom = 0) => new()
    {
        FlowDirection = FlowDirection.LeftToRight,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        BackColor = Color.Transparent,
        Margin = new Padding(0, 0, 0, bottom),
        Padding = Padding.Empty
    };

    /// <summary>Gives the first column (a list) at most <paramref name="max"/> pixels, and less in a narrow window.</summary>
    public static void FlexFirstColumn(TableLayoutPanel table, int min, int max) =>
        table.SizeChanged += (_, _) => table.ColumnStyles[0].Width = Math.Clamp((int)(table.Width * 0.38f), min, max);

    /// <summary>Label above an input, with an optional hint below.</summary>
    public static Control Field(string label, Control input, string? hint = null, int? width = null)
    {
        var fieldWidth = width ?? S(420);
        var stack = Stack(S(14));
        stack.Controls.Add(Text(label, Theme.BodyStrong, Theme.Text));
        input.Width = fieldWidth;
        stack.Controls.Add(input);
        if (hint is not null)
            stack.Controls.Add(Caption(hint, fieldWidth));
        return stack;
    }

    /// <summary>A panel that keeps a child stack as wide as itself (for wrapping labels in docked layouts).</summary>
    public static Panel Spacer(int height) => new() { Height = height, Width = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
}
