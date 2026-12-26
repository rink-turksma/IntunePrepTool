using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;

namespace IntunePrepTool.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Started by an AI client: no window, no settings and no error dialogs. The client reads stdout.
        if (args is [Core.Ai.McpTools.ServerOption, .. var server])
        {
            Mcp.McpHost.RunAsync(server).GetAwaiter().GetResult();
            return;
        }

        // Catch everything, also errors before the first window, and log them with the full stack trace.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => CrashReporter.Report(e.Exception, "UI thread");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashReporter.Report(e.ExceptionObject as Exception, "Unhandled");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashReporter.Log(e.Exception, "Background task");
            e.SetObserved();
        };

        try
        {
            ApplicationConfiguration.Initialize();
            if (args is [Views.SandboxCaptureForm.Argument])
            {
                Views.SandboxCaptureForm.Run();
                return;
            }

            var services = AppServices.CreateDefault();
            Theme.Apply(services.Settings.ThemeName);
            ToolStripManager.Renderer = Theme.CreateMenuRenderer();

            if (args is [Core.Upload.ApprovalRequest.Option, var request])
            {
                RequestedUpload.Run(services, request);
                return;
            }

            if (args is [Core.Upload.AssignmentRequest.Option, var changes])
            {
                RequestedUpload.RunAssignments(services, changes);
                return;
            }

            if (args is [Core.Sandbox.CaptureRequest.Option, var capture])
            {
                RequestedCapture.Run(services, capture);
                return;
            }

            Application.Run(new MainForm(services));
        }
        catch (Exception ex)
        {
            CrashReporter.Report(ex, "Startup");
        }
    }
}
