using System.Drawing.Drawing2D;
using System.Drawing.Text;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.UI;

/// <summary>
/// Icons from the Windows icon font: Segoe Fluent Icons (Windows 11) or Segoe MDL2 Assets (Windows 10).
/// Both fonts share these code points, so no image files are needed and icons stay sharp at any DPI.
/// </summary>
internal static class Icons
{
    public const string Home = "\uE80F";
    public const string Add = "\uE710";
    public const string Edit = "\uE70F";
    public const string Package = "\uE7B8";
    public const string Play = "\uE768";
    public const string Upload = "\uE898";
    public const string Download = "\uE896";
    public const string Wrench = "\uE90F";
    public const string Shield = "\uEA18";
    public const string People = "\uE716";
    public const string Contact = "\uE77B";
    public const string Cloud = "\uE753";
    public const string Help = "\uE897";
    public const string Info = "\uE946";
    public const string Settings = "\uE713";
    public const string Save = "\uE74E";
    public const string OpenFile = "\uE8E5";
    public const string Folder = "\uE8B7";
    public const string FolderOpen = "\uE838";
    public const string Refresh = "\uE72C";
    public const string Check = "\uE73E";
    public const string Warning = "\uE7BA";
    public const string Error = "\uE783";
    public const string Cancel = "\uE711";
    public const string Delete = "\uE74D";
    public const string Up = "\uE74A";
    public const string Down = "\uE74B";
    public const string ChevronRight = "\uE76C";
    public const string ChevronDown = "\uE70D";
    public const string Search = "\uE721";
    public const string Link = "\uE71B";
    public const string Clock = "\uE823";
    public const string CommandPrompt = "\uE756";
    public const string Page = "\uE7C3";
    public const string Library = "\uE8F1";
    public const string Shop = "\uE719";
    public const string Computer = "\uE770";
    public const string Globe = "\uE774";
    public const string Code = "\uE943";
    public const string Copy = "\uE8C8";
    public const string Document = "\uE8A5";
    public const string Palette = "\uE790";

    public static readonly string FontFamily = FirstInstalled("Segoe Fluent Icons", "Segoe MDL2 Assets");

    private static readonly Dictionary<float, Font> Fonts = [];

    public static Font Font(float size)
    {
        if (!Fonts.TryGetValue(size, out var font))
            Fonts[size] = font = new Font(FontFamily, size, GraphicsUnit.Point);
        return font;
    }

    public static string For(ComponentKind kind) => kind switch
    {
        ComponentKind.Msi => Package,
        ComponentKind.Msix => Shop,
        ComponentKind.Exe => Page,
        ComponentKind.Winget => Download,
        ComponentKind.Chocolatey => Library,
        ComponentKind.PowerShellScript => CommandPrompt,
        ComponentKind.Registry => Settings,
        ComponentKind.Shortcut => Link,
        ComponentKind.FileFolder => Folder,
        ComponentKind.ScheduledTask => Clock,
        _ => Package
    };

    public static string For(InstallContext context) => context == InstallContext.System ? Computer : Contact;

    public static void Draw(Graphics g, string glyph, float size, Color color, Rectangle bounds)
    {
        TextRenderer.DrawText(g, glyph, Font(size), bounds, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    /// <summary>Glyph inside a filled circle (used for tiles, step indicators and status).</summary>
    public static void DrawInCircle(Graphics g, string glyph, Rectangle circle, Color background, Color foreground, float size)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var brush = new SolidBrush(background))
            g.FillEllipse(brush, circle);
        Draw(g, glyph, size, foreground, circle);
    }

    /// <summary>Renders a glyph to a bitmap, for menus that need an Image.</summary>
    public static Bitmap ToBitmap(string glyph, Color color)
    {
        var pixels = S(16);
        var bmp = new Bitmap(pixels, pixels);
        using var g = Graphics.FromImage(bmp);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var brush = new SolidBrush(color);
        using var font = new Font(FontFamily, pixels * 0.62f, GraphicsUnit.Pixel);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(glyph, font, brush, new RectangleF(0, 0, pixels, pixels), format);
        return bmp;
    }

    private static string FirstInstalled(params string[] families)
    {
        foreach (var family in families)
        {
            using var font = Theme.SafeFont(10f, family);
            if (string.Equals(font.Name, family, StringComparison.OrdinalIgnoreCase))
                return family;
        }
        return families[^1];
    }
}
