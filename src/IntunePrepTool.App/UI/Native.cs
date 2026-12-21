using System.Runtime.InteropServices;

namespace IntunePrepTool.App.UI;

/// <summary>Windows 11 title bar styling (ignored on Windows 10).</summary>
internal static class Native
{
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const int DwmwaBorderColor = 34;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void StyleTitleBar(Form form, Color caption, Color text, Color? border = null)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        try
        {
            var c = ToColorRef(caption);
            var t = ToColorRef(text);
            DwmSetWindowAttribute(form.Handle, DwmwaCaptionColor, ref c, sizeof(int));
            DwmSetWindowAttribute(form.Handle, DwmwaTextColor, ref t, sizeof(int));
            if (border is { } b)
            {
                var bc = ToColorRef(b);
                DwmSetWindowAttribute(form.Handle, DwmwaBorderColor, ref bc, sizeof(int));
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);
}
