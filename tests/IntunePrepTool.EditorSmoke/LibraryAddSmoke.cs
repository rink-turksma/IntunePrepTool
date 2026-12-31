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
            var builder = new IntunePrepTool.Core.Tests.FakeIntuneWinBuilder();
            var tool = new LibraryBuildTool(null, new IntunePrepTool.Core.Customers.JsonCustomerRepository(Path.Combine(temp.FullName, "customers.json")));
            string[] organizations = ["Woodgrove", "Fabrikam", "Contoso"];

            AddToLibraryForm Open()
            {
                var form = new AddToLibraryForm(location, LibraryStore.Open(root, location.LibraryId), project, organizations, tool: tool) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20) };
                form.Show();
                Application.DoEvents();
                return form;
            }
            void Check(bool success, string error) { if (!success) throw new InvalidOperationException(error); }
            void Render(Form form, string key)
            {
                Application.DoEvents();
                foreach (var control in new Control[] { form.Controls[0], ((AddToLibraryForm)form).Scope, ((AddToLibraryForm)form).Place, ((AddToLibraryForm)form).Add, ((AddToLibraryForm)form).Cancel })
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
                Check(form.Result is null && form.Message.Visible && LibraryStore.Open(root).Versions.Count == 0, "Added without a .intunewin.");
            }
            tool = tool with { Builder = builder };
            using (var form = Open())
            {
                AddAndWait(form);
                Check(form.Result is not null && builder.Builds == 1, "The package was not added.");
                Check(LibraryPackages.Builds(LibraryStore.Open(root), form.Result!.VersionId).Count == 1 &&
                    Directory.GetFiles(root, "detection.ps1", SearchOption.AllDirectories).Length == 1 &&
                    LibraryPackages.Document(LibraryStore.Open(root), form.Result.VersionId) is not null, "The .intunewin, detection script and document are not in the library.");
            }
            var entry = LibraryStore.Open(root, location.LibraryId).Summaries.Values.Single();
            Check(entry is { Name: "Editor & tools", Version: "3.2", Organization: "Fabrikam" }, "Wrong entry: " + entry);
            using (var form = Open())
            {
                Check(form.Place.Text.StartsWith("New version of Editor & tools"), "The existing entry is not suggested: " + form.Place.Text);
                AddAndWait(form);
                Check(form.Result is null && form.Message.Visible && form.Add.Enabled, "The same package was added twice.");
                Render(form, "add-twice");
            }
            project.Version = "3.3";
            PackageProjectSerializer.Save(project, file);
            using (var form = Open())
            {
                form.Scope.SelectedIndex = 0;
                Check(form.Place.Text == "New package", "A shared package is not a version of the one for Fabrikam.");
                AddAndWait(form);
                Check(form.Result is not null, "The shared package was not added.");
            }
            using (var form = Open())
            {
                form.Scope.SelectedIndex = 3;
                Check(form.Place.Text.StartsWith("Variant of the shared package Editor & tools"), "The variant is not suggested: " + form.Place.Text);
                Render(form, "add-variant");
                form.Scope.SelectedIndex = 2;
                AddAndWait(form);
                Check(form.Result is not null, "The new version was not added.");
            }
            var library = LibraryStore.Open(root, location.LibraryId);
            Check(library is { PackageIds.Count: 2, Versions.Count: 3, Variants.Count: 1 }, "Wrong entries, versions or variants.");
            project.CustomerName = null;
            using (var form = Open())
                Check(form.Scope.Text == "Shared with all organizations" && form.Add.Enabled, "A package without a customer is for everyone.");
            foreach (var known in library.Summaries.Values)
            {
                project.LibraryPackageId = known.PackageId;
                using var form = Open();
                Check(form.Scope.Text == (known.Organization is { } o ? "Only for " + o : "Shared with all organizations") && form.Place.Text.StartsWith("New version of"),
                    "A next version does not follow its entry.");
            }
            Console.WriteLine("Add to library passed with a temporary library, always with .intunewin, detection script and documentation.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            WindowsFormsSynchronizationContext.AutoInstall = true;
            temp.Delete(true);
        }
    }
}
