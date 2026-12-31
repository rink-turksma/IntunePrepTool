extern alias desktop;

using System.Diagnostics;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Tests;
using IntunePrepTool.Core.Upload;
using desktop::IntunePrepTool.App.Shell;
using desktop::IntunePrepTool.App.Views;

internal static partial class Program
{
    /// <summary>Versions per tenant with a real temporary library and a simulated Intune.</summary>
    private static void CheckPackageStatus()
    {
        var temp = Directory.CreateTempSubdirectory("ipt-package-status-");
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            var root = temp.CreateSubdirectory("Library").FullName;
            var location = new LibraryLocation(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
            var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
            var file = Path.Combine(temp.FullName, "Editor.iptpkg");
            Guid package = default;
            foreach (var (version, id) in new[] { ("3.1", "app-31"), ("3.2", "app-32") })
            {
                var project = new PackageProject { Name = "Editor & tools", Version = version };
                project.Apps.Add(new PackageApp { Key = target.Key });
                ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).SetCode(false, "Write-Output 'demo'");
                project.FindApp(target)!.IntuneAppIds["My name for Noord"] = id;
                PackageProjectSerializer.Save(project, file);
                package = LibraryPackages.Add(location, file, null, target: package == default ? null : new(VersionOf: package)).PackageId;
            }
            Guid noord = Guid.NewGuid(), zuid = Guid.NewGuid(), west = Guid.NewGuid();
            var zone = LibraryZones.Add(location, "Update zone A").Zones[0].ZoneId;
            LibraryZones.SetTenant(location, new(noord, "Noord", null, zone));
            LibraryZones.SetTenant(location, new(zuid, "Zuid", null, zone));
            LibraryZones.SetTenant(location, new(west, "West"));
            AppAssignment Group(string id) => new() { GroupId = id, GroupName = "SG " + id };
            LibraryTargets.Set(location, new(package, noord, LibraryAudience.Test, null, [Group("t1")]));
            LibraryTargets.Set(location, new(package, noord, LibraryAudience.Production, null, [Group("p1"), Group("p2")]));
            var fake = new FakeIntune { Published = new() { ["app-31"] = "3.1", ["app-32"] = "3.2" } };
            fake.Assignments["app-32"] = new JsonArray(IntuneDirectory.Body(Group("t1")), IntuneDirectory.Body(Group("p1")));
            fake.Assignments["app-31"] = new JsonArray(IntuneDirectory.Body(Group("p2")));
            async Task<TenantDirectory?> Connect(LibraryTenant tenant, CancellationToken ct)
            {
                await Task.Yield();
                if (tenant.TenantId == zuid) throw new InvalidOperationException("The certificate of this tenant is not on this PC.");
                return tenant.TenantId == west ? null : new(new IntuneDirectory(new HttpClient(fake), "token"), [], null, "My name for Noord");
            }
            using var editing = new LibraryEditing();
            using var form = new PackageStatusForm(location, LibraryStore.Open(root), LibraryStore.Open(root).Summaries[package], [new(target.Key, "Editor & tools", [])], editing, Connect)
                { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20) };
            form.Show();
            Application.DoEvents();
            void Check(bool success, string error)
            {
                if (!success) throw new InvalidOperationException(error + " " + string.Join(" | ", Descendants(form).Where(c => c.Visible && c.Text.Length > 0).Select(c => c.Text)) +
                    " || " + string.Join(" / ", form.Lines.Rows.Cast<DataGridViewRow>().Select(r => string.Join(", ", r.Cells.Cast<DataGridViewCell>().Select(c => c.Value)))));
            }
            void Wait()
            {
                var timer = Stopwatch.StartNew();
                Application.DoEvents();
                while (form.Busy && timer.Elapsed < TimeSpan.FromSeconds(20)) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                Check(!form.Busy, "Reading did not finish.");
            }
            string Cell(int row, int column) => form.Lines.Rows[row].Cells[column].Value!.ToString()!;
            bool Shows(string text) => Descendants(form).Any(c => c.Visible && c.Text.Contains(text));
            void Render(string key)
            {
                Application.DoEvents();
                Check(form.Lines.DisplayedRowCount(false) >= 2, "The table is too low.");
                foreach (var control in new Control[] { form.Lines, form.Details, form.Read, form.ReadAll })
                    Check(control.Height > 20 && form.ClientRectangle.Contains(form.RectangleToClient(control.RectangleToScreen(control.ClientRectangle))), "Clipped: " + control.Text);
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                image.Save(Path.Combine(output, $"status-{key}.png"));
            }

            Check(form.Lines.Rows.Count == 3 && Cell(0, 5) == "Unknown" && Cell(0, 8) == "Never", "Before reading.");
            form.ReadAll.PerformClick();
            Wait();
            Check(Cell(0, 3) == "3.2" && Cell(0, 4) == "3.2, 3.1" && Cell(0, 5) == "3.2" && Cell(0, 6) == "Mixed: 3.2, 3.1" && Cell(0, 7) == "Unknown" && Cell(0, 8) != "Never", "Versions of Noord.");
            Check(Cell(1, 4) == "Unknown" && Shows("Zuid: The certificate") && Shows("West: not on this PC") && form.Details.Text.Contains("SG p2: 3.1"), "Problems of the other tenants.");
            Check(LibraryStore.Open(root).Apps.Count == 2 && form.Changed, "The readings were not saved.");
            Render("window");
            form.Size = form.MinimumSize;
            Render("small");
            Check(fake.Requests.All(r => r.Method == HttpMethod.Get), "Something was written to Intune.");
            Console.WriteLine("Versions in tenants passed: assigned, mixed, unknown, two tenants with a problem and two sizes. Intune was only read.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            WindowsFormsSynchronizationContext.AutoInstall = true;
            temp.Delete(true);
        }
    }
}
