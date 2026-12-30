extern alias desktop;

using System.Diagnostics;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using desktop::IntunePrepTool.App.Views;

internal static partial class Program
{
    /// <summary>The window that adds a package, with a real temporary library. Needs no SQLite, so it also runs in Wine.</summary>
    private static void CheckLibraryAdd()
    {
        var temp = Directory.CreateTempSubdirectory("ipt-library-add-");
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            var root = temp.CreateSubdirectory("Library").FullName;
            var location = new LibraryLocation(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
            var project = new PackageProject { Name = "Editor & tools", Version = "3.2", Publisher = "Contoso", CustomerName = "Fabrikam" };
            var script = (PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, InstallContext.System);
            script.SetCode(false, "Write-Output 'demo'");
            var file = Path.Combine(temp.FullName, "Editor.iptpkg");
            PackageProjectSerializer.Save(project, file);
            string[] organizations = ["Woodgrove", "Fabrikam", "Contoso"];

            AddToLibraryForm Open()
            {
                var form = new AddToLibraryForm(location, project, organizations) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20) };
                form.Show();
                Application.DoEvents();
                return form;
            }
            void Check(bool success, string error) { if (!success) throw new InvalidOperationException(error); }
            void Render(Form form, string key)
            {
                Application.DoEvents();
                foreach (var control in new Control[] { form.Controls[0], ((AddToLibraryForm)form).Scope, ((AddToLibraryForm)form).Add, ((AddToLibraryForm)form).Cancel })
                    Check(form.ClientRectangle.Contains(form.RectangleToClient(control.RectangleToScreen(control.ClientRectangle))), "Clipped: " + control.Text);
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                image.Save(Path.Combine(output, $"library-{key}.png"));
            }
            void AddAndWait(AddToLibraryForm form)
            {
                form.Add.PerformClick();
                var timer = Stopwatch.StartNew();
                while (form.Result is null && !form.Message.Visible && timer.Elapsed < TimeSpan.FromSeconds(20)) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
            }

            using (var form = Open())
            {
                Check(form.Scope.Text == "Only for Fabrikam" && form.Add.Enabled && !form.Message.Visible, "The organization of the package is not suggested.");
                Render(form, "add");
                form.Scope.SelectedIndex = 0;
                Check(form.Message.Visible, "No warning when a package of one organization is shared.");
                Render(form, "add-shared");
                form.Scope.SelectedIndex = 2;
                AddAndWait(form);
                Check(form.Result is not null, "The package was not added.");
            }
            var entry = LibraryStore.Open(root, location.LibraryId).Summaries.Values.Single();
            Check(entry is { Name: "Editor & tools", Version: "3.2", Organization: "Fabrikam" }, "Wrong entry: " + entry);
            using (var form = Open())
            {
                AddAndWait(form);
                Check(form.Result is null && form.Message.Visible && form.Add.Enabled, "The same package was added twice.");
                Render(form, "add-twice");
            }
            project.CustomerName = null;
            using (var form = Open())
                Check(form.Scope.SelectedIndex < 0 && !form.Add.Enabled, "Without an organization the user has to choose.");
            Console.WriteLine("Add to library passed with a temporary library.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            WindowsFormsSynchronizationContext.AutoInstall = true;
            temp.Delete(true);
        }
    }
}
