extern alias desktop;

using System.Diagnostics;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Tenants;
using desktop::IntunePrepTool.App.Shell;
using desktop::IntunePrepTool.App.UI;
using desktop::IntunePrepTool.App.Views;

internal static partial class Program
{
    private static void CheckTenantZones()
    {
        var temp = Directory.CreateTempSubdirectory("ipt-tenant-zones-");
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            var root = temp.CreateSubdirectory("Library").FullName;
            var location = new LibraryLocation(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
            Guid noord = Guid.NewGuid(), zuid = Guid.NewGuid(), elsewhere = Guid.NewGuid();
            Tenant[] tenants = [new() { Name = "Noord", TenantId = noord.ToString() }, new() { Name = "Zuid test", TenantId = zuid.ToString() }, new() { Name = "Unknown ID", TenantId = "contoso.example" }];
            Customer[] customers = [new() { Name = "Contoso", DefaultTenantName = "Noord" }, new() { Name = "Fabrikam" }];
            LibraryZones.SetTenant(location, new(elsewhere, "West", "Woodgrove"));
            var opened = false;
            var asked = 0;
            var answer = false;
            using var editing = new LibraryEditing();
            using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20), ClientSize = new Size(920, 590) };
            form.Show();
            TenantZonesView view = null!;
            void Check(bool success, string error)
            {
                if (!success) throw new InvalidOperationException(error + " " + string.Join(" | ", Descendants(view).Where(c => c.Visible && c.Text.Length > 0).Select(c => c.Text)));
            }
            void Wait()
            {
                var timer = Stopwatch.StartNew();
                Application.DoEvents();
                while (view.Busy && timer.Elapsed < TimeSpan.FromSeconds(20)) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                Check(!view.Busy, "The page did not finish.");
            }
            void Visit(LibraryLocation? library)
            {
                view?.Dispose();
                view = new TenantZonesView(library, editing, () => tenants, () => customers, () => opened = true) { ConfirmForget = (_, _) => { asked++; return answer; } };
                form.Controls.Add(view);
                view.OnActivated();
                Wait();
            }
            void AddZone(string name)
            {
                view.ZoneName.Text = name;
                view.Add.PerformClick();
                Wait();
            }
            string Order() => string.Join(", ", LibraryStore.Open(root).Zones.Select(z => z.Name));
            void PickTenant(string name)
            {
                view.Tenants.CurrentCell = view.Tenants.Rows.Cast<DataGridViewRow>().First(r => r.Cells[0].Value!.ToString()!.StartsWith(name)).Cells[0];
                Application.DoEvents();
            }
            LibraryTenant? Saved(Guid id) => LibraryStore.Open(root).Tenants.FirstOrDefault(t => t.TenantId == id);
            void Render(string key)
            {
                Application.DoEvents();
                foreach (var control in new Control[] { view.Zones, view.Tenants, view.Add, view.Rename, view.Up, view.Down, view.Delete, view.Organization, view.ZoneList, view.Forget })
                    Check(control.Width > 20 && view.ClientRectangle.Contains(view.RectangleToClient(control.RectangleToScreen(control.ClientRectangle))), "Clipped: " + control.AccessibleName + control.Text);
                Check(view.Tenants.DisplayedRowCount(false) >= 2 && view.ZoneChecks[0].Visible, $"The tenants are too low: {view.Tenants.Height}.");
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(view.Width, view.Height);
                view.DrawToBitmap(image, view.ClientRectangle);
                image.Save(Path.Combine(output, $"zones-{key}.png"));
            }

            Visit(null);
            Descendants(view).OfType<ModernButton>().First(c => c.Visible && c.Text == "Library settings").PerformClick();
            Check(opened && !view.Add.Enabled, "Missing link to the library settings.");

            Visit(location);
            Check(view.Tenants.Rows.Count == 3 && !view.Rename.Enabled && !view.Add.Enabled, "Tenants of this PC and of the library.");
            Check(Descendants(view).Any(c => c.Visible && c.Text.Contains("Unknown ID")), "A tenant without an ID is not explained.");
            foreach (var name in new[] { "Update zone A", "Update zone B", "Test tenant" }) AddZone(name);
            view.Up.PerformClick(); Wait();
            view.Up.PerformClick(); Wait();
            Check(Order() == "Test tenant, Update zone A, Update zone B" && !view.Up.Enabled && view.ZoneName.Text == "Test tenant", "Order of the zones: " + Order());
            view.ZoneName.Text = "Test";
            view.Rename.PerformClick(); Wait();
            Check(Order().StartsWith("Test, "), "Rename.");

            // The first zone of a tenant also saves the suggested organization.
            PickTenant("Noord");
            Check(view.Organization.Text == "Contoso" && Saved(noord) == null, "The suggestion was saved without a choice.");
            view.ZoneChecks[1].Checked = true; Wait();
            Check(Saved(noord) is { Name: "Noord", Organization: "Contoso", ZoneId: not null } && view.Zones[1, 1].Value!.ToString() == "1", "Zone of a tenant.");
            PickTenant("Zuid");
            view.Organization.SelectedIndex = 2; Wait();
            view.ZoneChecks[0].Checked = true; Wait();
            Check(Saved(zuid) is { Organization: "Fabrikam", ZoneId: not null }, "Organization and zone.");
            // A second zone, and out of it again. Groups that were chosen there are only removed after a yes.
            PickTenant("Noord");
            Check(!view.ZoneChecks[0].Checked && view.ZoneChecks[1].Checked, "The zones of another tenant.");
            view.ZoneChecks[2].Checked = true; Wait();
            Check(Saved(noord)!.Zones.Count == 2 && view.Tenants.Rows.Cast<DataGridViewRow>().Any(r => r.Cells[2].Value!.ToString() == "Update zone A, Update zone B") && view.Zones[1, 2].Value!.ToString() == "1", "A tenant in two zones.");
            var project = new IntunePrepTool.Core.Packaging.PackageProject { Name = "Editor", Version = "1.0" };
            ((IntunePrepTool.Core.Packaging.Components.PowerShellScriptComponent)project.AddComponent(IntunePrepTool.Core.Packaging.ComponentKind.PowerShellScript, IntunePrepTool.Core.Packaging.InstallContext.System)).SetCode(false, "Write-Output 'demo'");
            var file = Path.Combine(temp.FullName, "Editor.iptpkg");
            IntunePrepTool.Core.Persistence.PackageProjectSerializer.Save(project, file);
            var package = LibraryPackages.Add(location, file, null).PackageId;
            var third = LibraryStore.Open(root).Zones[2].ZoneId;
            LibraryTargets.Set(location, new(package, noord, LibraryAudience.Test, null, [new() { GroupId = "g1", GroupName = "SG" }], ZoneId: third));
            Visit(location);
            PickTenant("Noord");
            view.ZoneChecks[2].Checked = false; Wait();
            Check(asked == 1 && view.ZoneChecks[2].Checked && LibraryStore.Open(root).Targets.Count == 1, "The groups went without a yes.");
            answer = true;
            view.ZoneChecks[2].Checked = false; Wait();
            Check(asked == 2 && Saved(noord)!.Zones.Count == 1 && LibraryStore.Open(root).Targets.Count == 0, "Out of a zone.");
            PickTenant("West");
            Check(view.Organization.Text == "Woodgrove" && view.Tenants.CurrentRow!.Cells[0].Value!.ToString()!.Contains("not on this PC"), "A tenant of another PC.");
            Render("wide");
            form.ClientSize = new Size(710, 510);
            Render("narrow");
            view.Forget.PerformClick(); Wait();
            Check(Saved(elsewhere) == null && view.Tenants.Rows.Count == 2, "Remove from the library.");

            view.Zones.CurrentCell = view.Zones[0, 0];
            view.Delete.PerformClick(); Wait();
            Check(Order().StartsWith("Test, ") && Descendants(view).Any(c => c.Visible && c.Text.Contains("still has 1 tenant")), "A zone with a tenant was deleted.");
            view.Zones.CurrentCell = view.Zones[0, 2];
            view.Delete.PerformClick(); Wait();
            Check(Order() == "Test, Update zone A", "Delete an empty zone.");
            // Another window changed the library: the page shows what is saved now.
            LibraryZones.Add(location, "Update zone C");
            AddZone("Update zone C");
            Check(Descendants(view).Any(c => c.Visible && c.Text.Contains("already a zone")), "A duplicate is not explained.");
            Visit(location);
            Check(view.Zones.Rows.Count == 3, "Reload.");
            Console.WriteLine("Tenant zones passed: order, rename, organization, a tenant in two zones, a tenant of another PC, refusals and two widths.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            WindowsFormsSynchronizationContext.AutoInstall = true;
            temp.Delete(true);
        }
    }
}
