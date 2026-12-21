using System.Reflection;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.UI;

/// <summary>A complete color scheme. Switch in the Appearance screen (applied at start).</summary>
internal sealed record Palette(
    string Name,
    string DisplayName,
    string Description,
    Color Canvas,
    Color Surface,
    Color SurfaceSubtle,
    Color SurfaceHover,
    Color Border,
    Color BorderStrong,
    Color Text,
    Color TextSecondary,
    Color TextTertiary,
    Color Accent,
    Color AccentHover,
    Color AccentPressed,
    Color AccentSubtle,
    Color AccentSubtleBorder,
    Color NavBackground,
    Color NavHover,
    Color NavSelected,
    Color NavText,
    Color NavTextSelected,
    Color NavSection,
    Color NavAccent,
    Color NavDisabled,
    Color NavDivider,
    Color UserColor,
    Color UserSubtle,
    /// <summary>When set, the navigation pane is a vertical gradient from NavBackground to this color.</summary>
    Color NavGradientEnd = default)
{
    public bool HasNavGradient => NavGradientEnd != default;
}

/// <summary>
/// Design tokens: colors, fonts, spacing. Colors come from the active <see cref="Palette"/>.
/// </summary>
internal static class Theme
{
    private static Color Hex(int rgb) => Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
    private static Color White(int alpha) => Color.FromArgb(alpha, 255, 255, 255);

    /// <summary>Accent options for the Fluent design. The first follows the Windows accent color.</summary>
    public static IReadOnlyList<Palette> Palettes { get; } = BuildPalettes();

    public static Palette Default => Palettes.First(p => p.Name == IntunePrepTool.Core.Configuration.AppSettings.DefaultThemeName);

    public static Palette Current { get; private set; } = Default;

    /// <summary>Selects the palette by name (unknown names fall back to Teal, the default). Call before any UI is created.</summary>
    public static void Apply(string? name) =>
        Current = Palettes.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) ?? Default;

    private static IReadOnlyList<Palette> BuildPalettes() =>
    [
        Fluent("Fluent.Teal", "Teal", "The default. Fresh teal with a cool tint.", Hex(0x00788A)),
        Fluent("Fluent", "Windows accent", "Follows the accent color you picked in Windows settings.", WindowsAccent.Read() ?? Hex(0x0067C0)),
        Fluent("Fluent.Blue", "Blue", "Classic Windows 11 blue.", Hex(0x0067C0)),
        Fluent("Fluent.Violet", "Violet", "Calm violet, modern and distinctive.", Hex(0x6B47D6)),
        Fluent("Fluent.Green", "Green", "Deep green, quiet and natural.", Hex(0x0F7B45)),
        Fluent("Fluent.Coral", "Coral", "Warm coral orange.", Hex(0xC64A1E)),
        Fluent("Fluent.Magenta", "Magenta", "Bold magenta.", Hex(0xB0127A)),
    ];

    /// <summary>
    /// Windows 11 Fluent look: a mica-like canvas lightly tinted with the accent, the navigation pane
    /// blends into the canvas, white cards, the selected page is a white pill with an accent indicator.
    /// </summary>
    private static Palette Fluent(string name, string display, string description, Color accent)
    {
        accent = Readable(accent);
        var canvas = Mix(Hex(0xF4F5F7), accent, 0.07);
        var user = PickUserColor(accent);
        return new Palette(name, display, description,
            Canvas: canvas, Surface: Color.White, SurfaceSubtle: Mix(Color.White, canvas, 0.45), SurfaceHover: Mix(Color.White, accent, 0.045),
            Border: Mix(canvas, Color.Black, 0.075), BorderStrong: Mix(canvas, Color.Black, 0.18),
            Text: Hex(0x1A1A1E), TextSecondary: Hex(0x5D5F69), TextTertiary: Hex(0x8B8E98),
            Accent: accent, AccentHover: Mix(accent, Color.Black, 0.12), AccentPressed: Mix(accent, Color.Black, 0.24),
            AccentSubtle: Mix(Color.White, accent, 0.09), AccentSubtleBorder: Mix(Color.White, accent, 0.32),
            NavBackground: canvas, NavHover: Mix(canvas, Color.Black, 0.045), NavSelected: Color.White,
            NavText: Hex(0x26272D), NavTextSelected: Hex(0x1A1A1E), NavSection: Hex(0x6E717B), NavAccent: accent,
            NavDisabled: Hex(0xA3A6AF), NavDivider: Mix(canvas, Color.Black, 0.08),
            UserColor: user, UserSubtle: Mix(Color.White, user, 0.10));
    }

    internal static Color Mix(Color a, Color b, double amount) => Color.FromArgb(
        (int)Math.Round(a.R + (b.R - a.R) * amount),
        (int)Math.Round(a.G + (b.G - a.G) * amount),
        (int)Math.Round(a.B + (b.B - a.B) * amount));

    private static double Luminance(Color c)
    {
        static double Channel(int v) { var x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    /// <summary>Darkens a (system) accent until white text on it reaches 4.5:1 contrast.</summary>
    internal static Color Readable(Color accent)
    {
        for (var i = 0; i < 20 && 1.05 / (Luminance(accent) + 0.05) < 4.5; i++)
            accent = Mix(accent, Color.Black, 0.08);
        return accent;
    }

    /// <summary>The User-app color: the candidate whose hue is furthest from the accent.</summary>
    private static Color PickUserColor(Color accent)
    {
        Color[] candidates = [Hex(0xB4009E), Hex(0x00788A), Hex(0xC64A1E)];
        static double Distance(float a, float b) { var d = Math.Abs(a - b) % 360; return d > 180 ? 360 - d : d; }
        return candidates.OrderByDescending(c => Distance(c.GetHue(), accent.GetHue())).First();
    }

    // Canvas and surfaces
    public static Color Canvas => Current.Canvas;
    public static Color Surface => Current.Surface;
    public static Color SurfaceSubtle => Current.SurfaceSubtle;
    public static Color SurfaceHover => Current.SurfaceHover;
    public static Color Border => Current.Border;
    public static Color BorderStrong => Current.BorderStrong;

    // Text
    public static Color Text => Current.Text;
    public static Color TextSecondary => Current.TextSecondary;
    public static Color TextTertiary => Current.TextTertiary;
    public static Color TextOnAccent => Color.White;

    // Accent
    public static Color Accent => Current.Accent;
    public static Color AccentHover => Current.AccentHover;
    public static Color AccentPressed => Current.AccentPressed;
    public static Color AccentSubtle => Current.AccentSubtle;
    public static Color AccentSubtleBorder => Current.AccentSubtleBorder;

    // Status (same in every palette)
    public static readonly Color Success = Hex(0x107C10);
    public static readonly Color SuccessSubtle = Hex(0xDFF6DD);
    public static readonly Color Warning = Hex(0x9D5D00);
    public static readonly Color WarningSubtle = Hex(0xFFF4CE);
    public static readonly Color Danger = Hex(0xC42B1C);
    public static readonly Color DangerSubtle = Hex(0xFDE7E9);
    public static Color Neutral => Current.TextSecondary;
    public static Color NeutralSubtle => Current.SurfaceHover;

    // Contexts: System follows the accent, User has its own color
    public static Color SystemColor => Current.Accent;
    public static Color SystemSubtle => Current.AccentSubtle;
    public static Color UserColor => Current.UserColor;
    public static Color UserSubtle => Current.UserSubtle;

    // Navigation pane
    public static Color NavBackground => Current.NavBackground;
    public static Color NavHover => Current.NavHover;
    public static Color NavSelected => Current.NavSelected;
    public static Color NavText => Current.NavText;
    public static Color NavTextSelected => Current.NavTextSelected;
    public static Color NavSection => Current.NavSection;
    public static Color NavAccent => Current.NavAccent;
    public static Color NavDisabled => Current.NavDisabled;
    public static Color NavDivider => Current.NavDivider;

    // Radii and spacing
    public static readonly int RadiusCard = S(8);
    public static readonly int RadiusControl = S(5);
    public static readonly int PagePaddingX = S(32);

    // Fonts. GDI+ (WinForms) cannot reliably use variable fonts such as Segoe UI Variable,
    // so the classic Segoe UI family is used; creation never throws.
    public static readonly Font Body = SafeFont(9.75F, "Segoe UI");
    public static readonly Font BodyStrong = SafeFont(9.75F, "Segoe UI Semibold", "Segoe UI");
    public static readonly Font Caption = SafeFont(8.5F, "Segoe UI");
    public static readonly Font CaptionStrong = SafeFont(8.25F, "Segoe UI Semibold", "Segoe UI");
    public static readonly Font Subtitle = SafeFont(10.5F, "Segoe UI");
    public static readonly Font SectionTitle = SafeFont(12F, "Segoe UI Semibold", "Segoe UI");
    public static readonly Font Title = SafeFont(19F, "Segoe UI Semibold", "Segoe UI");
    public static readonly Font Hero = SafeFont(22F, "Segoe UI Semibold", "Segoe UI");
    public static readonly Font Mono = SafeFont(9F, "Cascadia Mono", "Consolas", "Courier New");

    public static Color ContextColor(InstallContext context) => context == InstallContext.System ? SystemColor : UserColor;
    public static Color ContextSubtle(InstallContext context) => context == InstallContext.System ? SystemSubtle : UserSubtle;

    public static Icon? AppIcon { get; } = LoadIcon();

    private static Icon? LoadIcon()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("IntunePrepTool.ico");
            return stream is null ? null : new Icon(stream);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return null;
        }
    }

    /// <summary>First family that really loads (GDI+ silently substitutes missing fonts); never throws.</summary>
    internal static Font SafeFont(float size, params string[] families)
    {
        foreach (var family in families)
        {
            try
            {
                var font = new Font(family, size, FontStyle.Regular, GraphicsUnit.Point);
                if (string.Equals(font.Name, family, StringComparison.OrdinalIgnoreCase))
                    return font;
                font.Dispose();
            }
            catch (ArgumentException)
            {
                // family missing or without a regular style
            }
        }
        return new Font(FontFamily.GenericSansSerif, size, FontStyle.Regular, GraphicsUnit.Point);
    }

    public static ToolStripRenderer CreateMenuRenderer() =>
        new ToolStripProfessionalRenderer(new ModernColorTable()) { RoundedEdges = false };
}

/// <summary>Reads the Windows accent color (the shade Windows itself uses for accent buttons in light mode).</summary>
internal static class WindowsAccent
{
    public static Color? Read()
    {
        try
        {
            using var accentKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (accentKey?.GetValue("AccentPalette") is byte[] { Length: >= 32 } palette)
                return Color.FromArgb(palette[16], palette[17], palette[18]); // "Dark 1" shade

            using var dwmKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (dwmKey?.GetValue("AccentColor") is int abgr)
                return Color.FromArgb(abgr & 0xFF, (abgr >> 8) & 0xFF, (abgr >> 16) & 0xFF);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }
        return null;
    }
}

internal sealed class ModernColorTable : ProfessionalColorTable
{
    public ModernColorTable() => UseSystemColors = false;

    public override Color ToolStripDropDownBackground => Theme.Surface;
    public override Color ImageMarginGradientBegin => Theme.Surface;
    public override Color ImageMarginGradientMiddle => Theme.Surface;
    public override Color ImageMarginGradientEnd => Theme.Surface;
    public override Color MenuBorder => Theme.BorderStrong;
    public override Color MenuItemBorder => Theme.AccentSubtle;
    public override Color MenuItemSelected => Theme.AccentSubtle;
    public override Color MenuItemSelectedGradientBegin => Theme.AccentSubtle;
    public override Color MenuItemSelectedGradientEnd => Theme.AccentSubtle;
    public override Color MenuItemPressedGradientBegin => Theme.AccentSubtle;
    public override Color MenuItemPressedGradientEnd => Theme.AccentSubtle;
    public override Color SeparatorDark => Theme.Border;
    public override Color SeparatorLight => Theme.Surface;
}
