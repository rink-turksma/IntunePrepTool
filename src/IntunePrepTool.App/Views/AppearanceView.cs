using System.ComponentModel;
using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;

namespace IntunePrepTool.App.Views;

/// <summary>Choose the color scheme. The choice is saved and applied after a restart.</summary>
internal sealed class AppearanceView : AppView
{
    private readonly IShell _shell;
    private readonly List<PaletteCard> _cards = [];

    public AppearanceView(IShell shell)
    {
        _shell = shell;
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.Transparent, Padding = new Padding(0, S(4), 0, 0) };
        var savedName = shell.Services.Settings.ThemeName;
        var saved = Theme.Palettes.FirstOrDefault(p => string.Equals(p.Name, savedName, StringComparison.OrdinalIgnoreCase)) ?? Theme.Current;

        foreach (var palette in Theme.Palettes)
        {
            var card = new PaletteCard(palette)
            {
                Saved = ReferenceEquals(palette, saved),
                Active = ReferenceEquals(palette, Theme.Current)
            };
            card.Click += (_, _) => Choose(palette);
            flow.Controls.Add(card);
            _cards.Add(card);
        }

        Controls.Add(flow);
    }

    public override string Title => "Appearance";
    public override string Subtitle => "Fluent design with your choice of accent color. IntunePrepTool restarts to apply it.";
    public override string? NavKey => "appearance";

    private void Choose(Palette palette)
    {
        var settings = _shell.Services.Settings;
        settings.ThemeName = palette.Name;
        settings.Save();
        foreach (var card in _cards)
            card.Saved = ReferenceEquals(card.Palette, palette);

        if (ReferenceEquals(palette, Theme.Current))
            return;

        var restart = new TaskDialogButton("Restart now");
        var page = new TaskDialogPage
        {
            Caption = "Appearance",
            Heading = $"Switch to {palette.DisplayName}?",
            Text = "IntunePrepTool restarts to apply the new colors. You are asked to save an open package first.",
            Icon = TaskDialogIcon.Information,
            Buttons = { restart, new TaskDialogButton("Later") }
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) == restart)
            Application.Restart();
    }

    /// <summary>Card with a miniature preview of the palette.</summary>
    private sealed class PaletteCard : Card
    {
        private bool _saved;
        private bool _hover;

        public PaletteCard(Palette palette)
        {
            Palette = palette;
            Size = new Size(S(248), S(252));
            Margin = new Padding(0, 0, S(14), S(14));
            Cursor = Cursors.Hand;
        }

        public Palette Palette { get; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool Active { get; set; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool Saved
        {
            get => _saved;
            set { _saved = value; UpdateBorder(); }
        }

        private void UpdateBorder()
        {
            BorderColor = _saved ? Theme.Accent : _hover ? Theme.BorderStrong : Theme.Border;
            BorderWidth = S(_saved ? 2 : 1);
            Invalidate();
        }

        protected override AccessibleObject CreateAccessibilityInstance() =>
            new PressableAccessibleObject(this, () => OnClick(EventArgs.Empty), () => Palette.DisplayName);

        protected override void OnMouseEnter(EventArgs e) { _hover = true; UpdateBorder(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; UpdateBorder(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            var p = Palette;

            // Miniature window
            var window = new RectangleF(S(16), S(16), Width - S(32), S(160));
            Painting.FillRounded(g, p.Canvas, window, S(6));
            Painting.DrawRounded(g, p.Border, window, S(6));

            // Navigation pane
            var nav = new RectangleF(window.X + 1, window.Y + 1, S(64), window.Height - S(2));
            using (var clip = Painting.RoundedRect(window, S(6)))
            {
                g.SetClip(clip);
                if (p.HasNavGradient)
                {
                    using var gradient = new System.Drawing.Drawing2D.LinearGradientBrush(Rectangle.Round(nav), p.NavBackground, p.NavGradientEnd,
                        System.Drawing.Drawing2D.LinearGradientMode.Vertical);
                    g.FillRectangle(gradient, nav);
                }
                else
                {
                    using var navBrush = new SolidBrush(p.NavBackground);
                    g.FillRectangle(navBrush, nav);
                }
                g.ResetClip();
            }
            for (var i = 0; i < 5; i++)
            {
                var item = new RectangleF(nav.X + S(8), nav.Y + S(14) + i * S(22), nav.Width - S(16), S(16));
                if (i == 1)
                {
                    Painting.FillRounded(g, p.NavSelected, item, S(4));
                    Painting.FillRounded(g, p.NavAccent, new RectangleF(item.X, item.Y + S(4), S(2), S(8)), 1);
                }
                using var bar = new SolidBrush(i == 1 ? p.NavTextSelected : p.NavText);
                g.FillRectangle(bar, item.X + S(8), item.Y + S(6), i == 1 ? S(34) : S(28) + i * S(3), S(4));
            }

            // Content: title, card, button, context pills
            var x = nav.Right + S(14);
            using (var titleBrush = new SolidBrush(p.Text)) g.FillRectangle(titleBrush, x, window.Y + S(16), S(90), S(7));
            using (var subBrush = new SolidBrush(p.TextTertiary)) g.FillRectangle(subBrush, x, window.Y + S(28), Math.Min(S(130), window.Right - x - S(14)), S(4));

            var card = new RectangleF(x, window.Y + S(44), window.Right - x - S(14), S(98));
            Painting.FillRounded(g, p.Surface, card, S(5));
            Painting.DrawRounded(g, p.Border, card, S(5));
            using (var line = new SolidBrush(p.TextSecondary))
            {
                g.FillRectangle(line, card.X + S(12), card.Y + S(14), Math.Min(S(100), card.Width - S(24)), S(4));
                g.FillRectangle(line, card.X + S(12), card.Y + S(24), S(70), S(4));
            }
            Painting.FillRounded(g, p.AccentSubtle, new RectangleF(card.X + S(12), card.Y + S(40), S(52), S(14)), S(7));
            Painting.FillRounded(g, p.UserSubtle, new RectangleF(card.X + S(70), card.Y + S(40), S(44), S(14)), S(7));
            using (var a = new SolidBrush(p.Accent)) g.FillRectangle(a, card.X + S(20), card.Y + S(45), S(36), S(4));
            using (var u = new SolidBrush(p.UserColor)) g.FillRectangle(u, card.X + S(78), card.Y + S(45), S(28), S(4));
            Painting.FillRounded(g, p.Accent, new RectangleF(card.X + S(12), card.Bottom - S(28), S(56), S(18)), S(4));
            Painting.FillRounded(g, p.Surface, new RectangleF(card.X + S(74), card.Bottom - S(28), S(40), S(18)), S(4));
            Painting.DrawRounded(g, p.BorderStrong, new RectangleF(card.X + S(74), card.Bottom - S(28), S(40), S(18)), S(4));

            // Name and description
            TextRenderer.DrawText(g, p.DisplayName, Theme.SectionTitle, new Point(S(18), S(186)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            if (_saved)
            {
                var label = Active ? "Current" : "Restart to apply";
                var w = TextRenderer.MeasureText(label, Theme.CaptionStrong, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + S(20);
                var pill = new RectangleF(Width - S(18) - w, S(186), w, S(22));
                Painting.FillRounded(g, Theme.AccentSubtle, pill, S(11));
                TextRenderer.DrawText(g, label, Theme.CaptionStrong, Rectangle.Round(pill), Theme.Accent,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
            TextRenderer.DrawText(g, p.Description, Theme.Caption, new Rectangle(S(18), S(212), Width - S(36), S(36)), Theme.TextSecondary,
                TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }
    }
}
