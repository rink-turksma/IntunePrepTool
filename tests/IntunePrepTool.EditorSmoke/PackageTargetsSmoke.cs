extern alias desktop;

using System.Diagnostics;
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
    /// <summary>Groups per tenant with a real temporary library and a simulated Intune.</summary>
    private static void CheckPackageTargets()
    {
        var temp = Directory.CreateTempSubdirectory("ipt-package-targets-");
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            var root = temp.CreateSubdirectory("Library").FullName;
            var location = new LibraryLocation(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
            var project = new PackageProject { Name = "Editor & tools", Version = "3.2" };
            ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, InstallContext.System)).SetCode(false, "Write-Output 'demo'");
            var file = Path.Combine(temp.FullName, "Editor.iptpkg");
            PackageProjectSerializer.Save(project, file);
            var package = LibraryPackages.Add(location, file, null).PackageId;
            LibraryPackages.Add(location, file, "Zuid");
            Guid noord = Guid.NewGuid(), zuid = Guid.NewGuid(), west = Guid.NewGuid();
            var zone = LibraryZones.Add(location, "Update zone A").Zones[0].ZoneId;
            LibraryZones.SetTenant(location, new(noord, "Noord", "Noord", zone));
            LibraryZones.SetTenant(location, new(zuid, "Zuid", "Zuid", zone));
            LibraryZones.SetTenant(location, new(west, "West"));
            PackageAppInfo[] apps = [new("System-x64", "Editor (System)", []), new("User-x64", "Editor (User)", ["System-x64"])];
            var fake = new FakeIntune();
            using var editing = new LibraryEditing();
            var connections = 0;
            async Task<TenantDirectory?> Connect(LibraryTenant tenant, CancellationToken ct)
            {
                connections++;
                await Task.Yield();
                if (tenant.TenantId == west) return null;
                var directory = new IntuneDirectory(new HttpClient(fake), "token");
                return new(directory, await directory.ListWindowsFiltersAsync(ct), null);
            }
            LibrarySnapshot Saved() => LibraryStore.Open(root);
            using var form = new PackageTargetsForm(location, Saved(), Saved().Summaries[package], apps, editing, Connect)
                { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20) };
            form.Show();
            Application.DoEvents();
            var (test, production) = (form.Audiences[0], form.Audiences[1]);
            void Check(bool success, string error)
            {
                if (!success) throw new InvalidOperationException(error + " " + string.Join(" | ", Descendants(form).Where(c => c.Visible && c.Text.Length > 0).Select(c => c.Text)));
            }
            void Wait()
            {
                var timer = Stopwatch.StartNew();
                Application.DoEvents();
                while (form.Busy && timer.Elapsed < TimeSpan.FromSeconds(20)) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                Check(!form.Busy, "The window did not finish.");
            }
            bool Shows(string text) => Descendants(form).Any(c => c.Visible && c.Text.Contains(text));
            void Pick(string name)
            {
                form.Tenants.CurrentCell = form.Tenants.Rows.Cast<DataGridViewRow>().First(r => Equals(r.Cells[0].Value, name)).Cells[0];
                Application.DoEvents();
            }
            AppAssignment Group(string id, string name, bool exclude = false) => new() { Target = AssignmentTargetKind.DeviceGroup, GroupId = id, GroupName = name, Exclude = exclude };
            void Choose(PackageTargetsForm.Audience audience, params AppAssignment[]? items)
            {
                form.AskAssignments = (_, _, _) => items;
                audience.Edit.PerformClick();
                Wait();
            }
            void Render(string key)
            {
                Application.DoEvents();
                foreach (var control in new Control[] { form.Tenants, form.App, test.List, test.State, test.Edit, production.List, production.Edit, form.CheckGroups })
                    Check(control.Height > 10 && form.ClientRectangle.Contains(form.RectangleToClient(control.RectangleToScreen(control.ClientRectangle))), "Clipped: " + control.AccessibleName + control.Text);
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                image.Save(Path.Combine(output, $"targets-{key}.png"));
            }

            Check(Shows("Editor (User) gets the groups. Intune installs Editor (System) first"), "Which app gets the groups.");
            Check(form.Tenants.Rows.Count == 3 && Shows("Nothing chosen yet") && !form.CheckGroups.Enabled && connections == 0, "Start.");
            Pick("Zuid");
            Check(!test.Edit.Enabled && Shows("has its own variant"), "A tenant with its own variant can get the shared package.");
            Pick("West");
            Choose(test, Group("g1", "x"));
            Check(Shows("is not on this PC") && Saved().Targets.Count == 0, "A tenant without a connection.");

            Pick("Noord");
            Choose(test, null);
            Check(Saved().Targets.Count == 0, "Cancel saved something.");
            Choose(test, Group("g1", "Old name"));
            Check(Saved().Targets.Single().Items[0].GroupName == "SG-Win-Devices" && Shows("Found in the tenant") && test.List.Items.Count == 1, "The group was not saved with its current name.");
            Choose(production, Group("g1", "x"));
            Check(Shows("both Test and Production") && form.Tenants.Rows[0].Cells[3].Value!.ToString() == "Blocked", "The same group in both.");
            Choose(production, new AppAssignment { Target = AssignmentTargetKind.AllDevices }, Group("g1", "x", exclude: true));
            Check(!Shows("both Test and Production") && production.List.Items.Count == 2, "Excluding the test group.");
            form.App.SelectedIndex = 2;
            Check(Shows("Same as the package") && !production.Follow.Visible, "An app follows all apps.");
            Choose(production);
            Check(production.Follow.Visible && production.List.Items[0]!.ToString()!.StartsWith("No assignment"), "An app without assignments.");
            production.Follow.PerformClick(); Wait();
            Check(!production.Follow.Visible && production.List.Items.Count == 2, "The app does not follow again.");
            form.App.SelectedIndex = 1;
            Check(!test.Edit.Enabled && !test.Follow.Visible && test.List.Items.Count == 0 && test.State.Text.Contains("Intune installs it for Editor (User)"), "A dependency asks for groups.");
            Render("dependency");
            // Chosen before, when every app got the groups.
            LibraryTargets.Set(location, new(package, noord, LibraryAudience.Test, "System-x64", [Group("g2", "SG earlier")]));
            using (var before = new PackageTargetsForm(location, Saved(), Saved().Summaries[package], apps, editing, Connect) { ShowInTaskbar = false })
            {
                before.Show();
                before.App.SelectedIndex = 1;
                Application.DoEvents();
                Check(before.Audiences[0].Follow is { Visible: true, Text: "Remove its own groups" } && before.Audiences[0].List.Items.Count == 1, "Groups of a dependency from before.");
                before.Audiences[0].Follow.PerformClick();
                while (before.Busy) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                Check(Saved().Targets.All(t => t.AppKey is null) && !before.Audiences[0].Edit.Enabled, "They were not removed.");
            }
            form.App.SelectedIndex = 0;

            // The group disappears from the tenant after it was chosen.
            LibraryTargets.Set(location, new(package, noord, LibraryAudience.Test, null, [Group("gone-1", "SG old pilot")]));
            using (var again = new PackageTargetsForm(location, Saved(), Saved().Summaries[package], apps, editing, Connect) { ShowInTaskbar = false })
            {
                again.Show();
                again.CheckGroups.PerformClick();
                while (again.Busy) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                Check(again.Audiences[0].State.Text.Contains("no longer in the tenant: SG old pilot") && again.Audiences[1].State.Text.StartsWith("Found"), "The missing group: " + again.Audiences[0].State.Text);
            }
            Choose(test, Group("g1", "x"), Group("gone-1", "SG old pilot"));
            // The same tenant in a second zone: a line and groups of its own.
            var second = LibraryZones.Add(location, "Update zone B").Zones[1].ZoneId;
            LibraryZones.SetTenant(location, Saved().Tenants.Single(t => t.TenantId == noord).WithZones([zone, second]));
            using (var zones = new PackageTargetsForm(location, Saved(), Saved().Summaries[package], apps, editing, Connect) { ShowInTaskbar = false })
            {
                zones.Show();
                var titles = new List<string>();
                var rows = zones.Tenants.Rows.Cast<DataGridViewRow>().ToArray();
                Check(rows.Count(r => Equals(r.Cells[0].Value, "Noord")) == 2 && rows.Any(r => Equals(r.Cells[1].Value, "Update zone B") && Equals(r.Cells[2].Value, "—")), "A line for every zone.");
                zones.Tenants.CurrentCell = rows.First(r => Equals(r.Cells[1].Value, "Update zone B")).Cells[0];
                Application.DoEvents();
                void In(PackageTargetsForm.Audience audience, params AppAssignment[] items)
                {
                    zones.AskAssignments = (title, _, _) => { titles.Add(title); return items; };
                    audience.Edit.PerformClick();
                    while (zones.Busy) { Application.DoEvents(); Thread.Sleep(10); }
                    Application.DoEvents();
                }
                In(zones.Audiences[0], Group("g1", "x"));
                Check(titles[0].EndsWith("Noord  ·  Update zone B") && zones.Audiences[0].State.Text.Contains("also in Test of Update zone A"), "The same group in two zones: " + zones.Audiences[0].State.Text);
                In(zones.Audiences[0], Group("g2", "y"));
                Check(!zones.Audiences[0].State.Text.Contains("also in") && Saved().Targets.Count(t => t.TenantId == noord && t.Audience == LibraryAudience.Test) == 2, "Own groups for the second zone.");
            }
            Render("window");
            form.Size = form.MinimumSize;
            Render("small");
            Check(fake.Requests.All(r => r.Method == HttpMethod.Get), "Something was written to Intune.");
            Console.WriteLine("Targets and groups passed: Test and Production, two zones of one tenant, a dependency, own app, variant, missing group, a tenant of another PC and two sizes. Intune was only read.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            WindowsFormsSynchronizationContext.AutoInstall = true;
            temp.Delete(true);
        }
    }
}
