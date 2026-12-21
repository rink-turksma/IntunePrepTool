using System.Drawing.Drawing2D;

namespace IntunePrepTool.App.UI;

internal static class Painting
{
    public static void DrawBrand(Graphics g, Rectangle bounds)
    {
        var state = g.Save();
        g.TranslateTransform(bounds.Left, bounds.Top);
        g.ScaleTransform(bounds.Width / 32f, bounds.Height / 32f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var tile = RoundedRect(new RectangleF(4, 5, 24, 22), 2.5f);
        using var tilt = new Matrix(1, 0, -.19f, 1, 3, 0);
        tile.Transform(tilt);
        using var gold = new LinearGradientBrush(new Point(8, 5), new Point(24, 27),
            Color.FromArgb(229, 182, 78), Color.FromArgb(180, 125, 29));
        g.FillPath(gold, tile);
        using var stroke = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(stroke, new PointF[] { new(13, 10), new(18, 15.5f), new(10, 21) });
        g.DrawLine(stroke, 16, 21, 21, 21);
        g.Restore(state);
    }

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0)
            return path; // nothing to draw (e.g. a control that has no size yet)
        if (radius <= 0)
        {
            path.AddRectangle(r);
            return path;
        }

        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRounded(Graphics g, Color color, RectangleF r, float radius)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = RoundedRect(r, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    public static void DrawRounded(Graphics g, Color color, RectangleF r, float radius, float width = 1f)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var inset = width / 2f;
        using var path = RoundedRect(new RectangleF(r.X + inset, r.Y + inset, r.Width - width, r.Height - width), radius);
        using var pen = new Pen(color, width);
        g.DrawPath(pen, path);
    }

    /// <summary>The first non-transparent background color up the parent chain.</summary>
    public static Color EffectiveBackColor(Control? control)
    {
        while (control is not null)
        {
            if (control.BackColor.A == 255)
                return control.BackColor;
            control = control.Parent;
        }
        return Theme.Canvas;
    }
}
