namespace IntunePrepTool.App.UI;

internal static class ControlExtensions
{
    /// <summary>Configure a control inline: <c>new ModernButton("Save").With(b => b.Click += ...)</c>.</summary>
    public static T With<T>(this T control, Action<T> configure) where T : Control
    {
        configure(control);
        return control;
    }
}
