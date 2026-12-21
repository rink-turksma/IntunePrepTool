namespace IntunePrepTool.App.UI;

/// <summary>
/// Display scaling. All sizes in the code are pixels at 100% (96 dpi); <see cref="S(int)"/> converts them to the
/// scaling of the main display. Fonts are in points, so Windows already scales those.
/// The app is SystemAware: the scaling is fixed while it runs, and Windows resizes the window itself on a
/// display with another scaling. New code: wrap every pixel size in S(...), except hairlines of 1 pixel.
/// </summary>
internal static class Dpi
{
    public static float Factor { get; } = ReadFactor();

    public static int S(int pixels) => (int)Math.Round(pixels * Factor, MidpointRounding.AwayFromZero);

    public static float S(float pixels) => pixels * Factor;

    private static float ReadFactor()
    {
        using var screen = Graphics.FromHwnd(IntPtr.Zero);
        return Math.Max(1f, screen.DpiX / 96f);
    }
}

/// <summary>
/// Base of every dialog. Keeps the window inside the screen: with 150% scaling a laptop has room for only
/// about 1280 x 720 of the pixels used in the code.
/// </summary>
internal class DialogForm : Form
{
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromControl(Owner ?? (Control)this).WorkingArea;
        if (Width <= area.Width && Height <= area.Height && area.Contains(Bounds)) return;
        MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
        var size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        Bounds = new Rectangle(
            Math.Clamp(Left, area.Left, area.Right - size.Width),
            Math.Clamp(Top, area.Top, area.Bottom - size.Height), size.Width, size.Height);
    }
}
