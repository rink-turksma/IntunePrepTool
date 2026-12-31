using System.Reflection;

internal static partial class Program
{
    private static readonly string[] MenuTitles = ["Home", "Package Library", "New package", "Update existing package", "Package editor", "Build & test", "Upload",
        "Download", "Tools", "Prerequisites", "Organizations / Customers", "Tenants", "Tenant zones", "Library", "Templates", "AI: skills & MCP", "Appearance", "Help"];

    private static Control CreateNavigation(Assembly app)
    {
        var pane = (Control)Activator.CreateInstance(app.GetType("IntunePrepTool.App.Shell.NavigationPane", true)!, "Version 2.0")!;
        var navType = app.GetType("IntunePrepTool.App.Shell.NavItem", true)!;
        var items = Array.CreateInstance(navType, MenuTitles.Length);
        for (int i = 0; i < MenuTitles.Length; i++)
        {
            var item = Activator.CreateInstance(navType)!;
            navType.GetProperty("Key")!.SetValue(item, MenuTitles[i]);
            navType.GetProperty("Text")!.SetValue(item, MenuTitles[i]);
            navType.GetProperty("Glyph")!.SetValue(item, i == 3 ? "\uE72C" : "\uE8B7");
            navType.GetProperty("Section")!.SetValue(item, i switch { < 5 or 17 => null, < 7 => "Package", < 9 => "Sources", _ => "Settings" });
            navType.GetProperty("Footer")!.SetValue(item, i == MenuTitles.Length - 1);
            items.SetValue(item, i);
        }
        pane.GetType().GetMethod("SetItems")!.Invoke(pane, [items]);
        return pane;
    }

    /// <summary>
    /// Every menu item stays readable and clear of the next one. Inner heights at 100%: a large window, the smallest normal
    /// window, 1366x768 at 125% (maximized and smallest) and 1366x768 at 150%.
    /// </summary>
    private static void CheckNavigation(Assembly app)
    {
        using var pane = CreateNavigation(app);
        var scale = pane.Width / 240f;
        using var form = new Form { ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20) };
        form.Controls.Add(pane);
        form.Show();
        foreach (var height in new[] { 850, 641, 551, 513, 476 })
        {
            form.ClientSize = new Size((int)(240 * scale), (int)(height * scale));
            Application.DoEvents();
            var area = pane.RectangleToScreen(pane.ClientRectangle);
            var bottom = area.Top;
            for (int i = 0; i < MenuTitles.Length; i++)
            {
                var item = pane.AccessibilityObject.GetChild(i)!;
                if (item.Bounds.Top < bottom || item.Bounds.Bottom > area.Bottom || item.Bounds.Height < (int)(18 * scale))
                    throw new InvalidOperationException($"Menu item {item.Name} does not fit at height {height}: {item.Bounds}, previous ends at {bottom}, menu {area}.");
                bottom = item.Bounds.Bottom;
            }
            if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) continue;
            Directory.CreateDirectory(output);
            using var image = new Bitmap(pane.Width, pane.Height);
            pane.DrawToBitmap(image, pane.ClientRectangle);
            image.Save(Path.Combine(output, $"menu-{height}.png"));
        }
        Console.WriteLine($"All {MenuTitles.Length} menu items fit at five window heights.");
    }
}
