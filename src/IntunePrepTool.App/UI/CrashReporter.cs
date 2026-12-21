using System.Text;

namespace IntunePrepTool.App.UI;

/// <summary>Writes unexpected errors (with stack trace) to a log file and shows them with details.</summary>
internal static class CrashReporter
{
    private static readonly object Gate = new();

    /// <summary>%LOCALAPPDATA%\IntunePrepTool\Logs\error.log</summary>
    public static string LogFile { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntunePrepTool", "Logs", "error.log");

    /// <summary>Copy next to the executable, handy during development.</summary>
    private static string LocalLogFile => Path.Combine(AppContext.BaseDirectory, "IntunePrepTool-error.log");

    /// <summary>Installed in Program Files: no extra log there, because uninstall would leave it behind.</summary>
    private static bool Installed { get; } = AppContext.BaseDirectory.StartsWith(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static void Log(Exception? exception, string source)
    {
        if (exception is null) return;
        var text = new StringBuilder()
            .AppendLine($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss}  {source}  (IntunePrepTool {Application.ProductVersion}, {Environment.OSVersion})")
            .AppendLine(exception.ToString())
            .AppendLine()
            .ToString();

        lock (Gate)
        {
            foreach (var path in Installed ? [LogFile] : new[] { LogFile, LocalLogFile })
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.AppendAllText(path, text);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // logging must never cause another error
                }
            }
        }
    }

    public static void Report(Exception? exception, string source)
    {
        Log(exception, source);
        if (exception is null) return;

        try
        {
            var page = new TaskDialogPage
            {
                Caption = "IntunePrepTool",
                Heading = "Something went wrong",
                Text = exception.GetBaseException().Message,
                Icon = TaskDialogIcon.Error,
                Buttons = { TaskDialogButton.OK },
                Expander = new TaskDialogExpander(exception.ToString())
                {
                    CollapsedButtonText = "Show details",
                    ExpandedButtonText = "Hide details"
                },
                Footnote = new TaskDialogFootnote($"Logged to {LogFile}")
            };
            TaskDialog.ShowDialog(page);
        }
        catch
        {
            MessageBox.Show(exception.ToString(), "IntunePrepTool - unexpected error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
