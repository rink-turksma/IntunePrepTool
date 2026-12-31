extern alias desktop;

using System.Diagnostics;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Tests;
using IntunePrepTool.Core.Upload;
using desktop::IntunePrepTool.App.Views;

internal static partial class Program
{
    /// <summary>A proposal and rollouts for a zone with a real temporary library and a simulated Intune.</summary>
    private static void CheckPromote()
    {
        var temp = Directory.CreateTempSubdirectory("ipt-promote-");
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            var root = temp.CreateSubdirectory("Library").FullName;
            var location = new LibraryLocation(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
            var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
            var file = Path.Combine(temp.FullName, "Editor.iptpkg");
            LibraryVersion Add(string version, string id, string? organization, Guid? package)
            {
                var project = new PackageProject { Name = "Editor & tools", Version = version };
                project.Apps.Add(new PackageApp { Key = target.Key });
                ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).SetCode(false, "Write-Output 'demo'");
                foreach (var tenant in new[] { "Noord", "Oost" }) project.FindApp(target)!.IntuneAppIds[tenant] = id;
                PackageProjectSerializer.Save(project, file);
                return LibraryPackages.Add(location, file, organization, target: package is null ? null : new(VersionOf: package));
            }
            var old = Add("3.1", "app-31", null, null);
            var package = old.PackageId;
            var newest = Add("3.2", "app-32", null, package);
            Add("3.2-r1", "app-z", "Zuid", null);
            Guid noord = Guid.NewGuid(), oost = Guid.NewGuid(), zuid = Guid.NewGuid(), west = Guid.NewGuid();
            var zone = LibraryZones.Add(location, "Update zone A").Zones[0].ZoneId;
            LibraryZones.Add(location, "Empty zone");
            foreach (var (id, name) in new[] { (noord, "Noord"), (oost, "Oost"), (zuid, "Zuid"), (west, "West") }) LibraryZones.SetTenant(location, new(id, name, name, zone));
            AppAssignment Group(string id) => new() { GroupId = id, GroupName = "SG " + id };
            foreach (var id in new[] { noord, oost, west })
            {
                LibraryTargets.Set(location, new(package, id, LibraryAudience.Test, null, [Group("t1")]));
                LibraryTargets.Set(location, new(package, id, LibraryAudience.Production, null, [Group("p1"), Group("p2")]));
            }
            // Noord has the old version everywhere. Oost has the new one for Test already.
            var fakes = new Dictionary<Guid, FakeIntune>
            {
                [noord] = new() { Published = new() { ["app-31"] = "3.1" } },
                [oost] = new() { Published = new() { ["app-31"] = "3.1", ["app-32"] = "3.2" } }
            };
            fakes[noord].Assignments["app-31"] = new JsonArray(IntuneDirectory.Body(Group("t1")), IntuneDirectory.Body(Group("p1")));
            fakes[oost].Assignments["app-32"] = new JsonArray(IntuneDirectory.Body(Group("t1")));
            async Task<TenantDirectory?> Connect(LibraryTenant tenant, CancellationToken ct)
            {
                await Task.Yield();
                return fakes.TryGetValue(tenant.TenantId, out var fake) ? new(new IntuneDirectory(new HttpClient(fake), "token"), [], null, tenant.Name) : null;
            }
            var library = LibraryStore.Open(root);
            // The user of this check: what was asked, and the answer.
            var asked = new List<string>();
            bool answer = false, editing = true;
            var builder = new FakeIntuneWinBuilder();
            var access = new RolloutAccess(location, () => null, () => editing,
                (snapshot, version) => new LibraryBuild(snapshot, version, new JsonCustomerRepository(Path.Combine(temp.FullName, "customers.json")), builder), (tenant, _) =>
                {
                    var http = new HttpClient(fakes[tenant.TenantId]);
                    return Task.FromResult(new RolloutTenant(new IntuneDirectory(http, "token"), new IntuneUploader(http, "token") { PollInterval = TimeSpan.Zero }, [], [], [tenant.Name]));
                });
            using var form = new PromoteForm(library, library.Summaries[package], newest.VersionId, Connect, access) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20),
                Confirm = (plan, tenant) => { asked.Add($"{plan.Audience} {tenant.Tenant.Name}"); return answer; } };
            form.Show();
            Application.DoEvents();
            void Check(bool success, string error)
            {
                if (!success) throw new InvalidOperationException(error + " " + string.Join(" | ", Descendants(form).Where(c => c.Visible && c.Text.Length > 0).Select(c => c.Text)) +
                    " || " + string.Join(" / ", form.Tenants.Rows.Cast<DataGridViewRow>().Select(r => string.Join(", ", r.Cells.Cast<DataGridViewCell>().Select(c => c.Value)))));
            }
            void Press(IButtonControl button)
            {
                button.PerformClick();
                var timer = Stopwatch.StartNew();
                Application.DoEvents();
                while (form.Busy && timer.Elapsed < TimeSpan.FromSeconds(20)) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                Check(!form.Busy, "This did not finish.");
            }
            void DoReview() => Press(form.Review);
            string Cell(int row, int column) => form.Tenants.Rows[row].Cells[column].Value!.ToString()!;
            void Pick(int row)
            {
                form.Tenants.CurrentCell = form.Tenants.Rows[row].Cells[0];
                Application.DoEvents();
            }
            void Render(string key)
            {
                Application.DoEvents();
                Check(form.Tenants.DisplayedRowCount(false) >= 2, $"The table is too low: {form.Tenants.Height} of {form.ClientSize.Height}.");
                foreach (var control in new Control[] { form.Version, form.Zone, form.Test, form.Production, form.Older, form.Review, form.RollOut, form.Tenants, form.Details })
                    Check(control.Height > 10 && form.ClientRectangle.Contains(form.RectangleToClient(control.RectangleToScreen(control.ClientRectangle))), "Clipped: " + control.AccessibleName + control.Text);
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                image.Save(Path.Combine(output, $"promote-{key}.png"));
            }

            Check(form.Version.Text == "3.2" && form.Zone.SelectedIndex < 0 && !form.Test.Checked && !form.Production.Checked && !form.Review.Enabled, "Something was chosen for the user.");
            form.Zone.SelectedIndex = 0;
            Check(!form.Review.Enabled, "Review without Test or Production.");
            form.Test.Checked = true;
            DoReview();
            Check(form.Tenants.Rows.Count == 4 && Cell(0, 2) == "Ready" && Cell(0, 3) == "1 new app, 1 older app superseded, 1 assignment added, 1 removed from another version", "Noord.");
            Check(form.Details.Text.Contains("New app in Intune: Editor & tools 3.2") && form.Details.Text.Contains("Supersede Editor & tools 3.1: Intune uninstalls it first") && form.Details.Text.Contains("Remove from Editor & tools 3.1") && form.Details.Text.Contains("(t1)"), "The steps of Noord.");
            Check(Cell(1, 2) == "Up to date" && Cell(2, 2) == "Blocked" && Cell(2, 3).Contains("not on this PC") && Cell(3, 2) == "Not for this one", "The other tenants.");
            Render("window");
            Pick(3);
            Check(form.Details.Text.Contains("own variant"), "Why Zuid is left out.");

            form.Production.Checked = true;
            Check(form.Plan is null && form.Tenants.Rows.Count == 0 && form.Details.Text.Length == 0, "The review stays after another choice.");
            DoReview();
            Check(Cell(1, 3) == "1 older app superseded, 2 assignments added" && Cell(0, 3).StartsWith("1 new app, 1 older app superseded, 2 assignments added"), "Production uses the app that Test has.");
            form.Size = form.MinimumSize;
            Render("small");
            form.Zone.SelectedIndex = 1;
            DoReview();
            Check(form.Tenants.Rows.Count == 0 && Descendants(form).Any(c => c.Visible && c.Text.Contains("has no tenants")), "An empty zone.");
            Check(!form.RollOut.Enabled, "Roll out without a tenant.");

            // Test in Noord. Only a yes, and only for the chosen tenant.
            form.Zone.SelectedIndex = 0;
            form.Test.Checked = true;
            DoReview();
            foreach (var row in new[] { 1, 2, 3 })
            {
                Pick(row);
                Check(!form.RollOut.Enabled, "Roll out for a tenant that is not ready.");
            }
            Pick(0);
            Check(form.RollOut.Enabled && Descendants(form).Any(c => c.Visible && c.Text == "Roll out changes only Noord."), "Roll out for Noord.");
            Press(form.RollOut);
            (answer, editing) = (true, false);
            Press(form.RollOut);
            Check(asked.SequenceEqual(["Test Noord", "Test Noord"]), "The question.");
            Check(fakes.Values.SelectMany(f => f.Requests).All(r => r.Method == HttpMethod.Get), "Something was written to Intune.");
            Check(LibraryStore.Open(root).Revision == library.Revision && !form.Changed, "Something was saved in the library.");

            editing = true;
            Press(form.RollOut);
            Check(Cell(0, 2) == "Up to date" && !form.RollOut.Enabled && form.Changed && Descendants(form).Any(c => c.Visible && c.Text == "Rolled out"), "The outcome of Noord.");
            Check(form.Details.Text.Contains("What happened") && form.Details.Text.Contains("New app in Noord") && form.Details.Text.Contains("Removed from Editor & tools 3.1"), "What was done.");
            Check(fakes[noord].Assignments["app-31"].Count == 1 && fakes[noord].Assignments["app-1"].Count == 1 && builder.Builds == 1, "Noord in Intune.");
            Check(fakes[oost].Requests.All(r => r.Method == HttpMethod.Get), "Another tenant changed.");
            form.Size = form.MinimumSize;
            Render("done");

            // Production: someone changed Intune after the review, then Intune refuses, then it works.
            form.Production.Checked = true;
            DoReview();
            Pick(0);
            Check(!form.Details.Text.Contains("What happened"), "The outcome of another choice.");
            fakes[noord].Assignments["app-31"].Add(IntuneDirectory.Body(Group("x9")));
            Press(form.RollOut);
            Check(Descendants(form).Any(c => c.Visible && c.Text == "Nothing was changed") && Cell(0, 2) == "Ready" && form.RollOut.Enabled, "Another situation than was shown.");
            fakes[noord].Answer = (method, url) => method == HttpMethod.Post && url.EndsWith("/app-31/assign", StringComparison.Ordinal) ? new(System.Net.HttpStatusCode.Forbidden) : null;
            Press(form.RollOut);
            Check(Descendants(form).Any(c => c.Visible && c.Text == "Not complete") && Cell(0, 3) == "1 removed from another version" && form.RollOut.Enabled, "Half a rollout.");
            Render("incomplete");
            fakes[noord].Answer = null;
            Press(form.RollOut);
            Check(Cell(0, 2) == "Up to date" && fakes[noord].Assignments["app-31"].Count == 1 && fakes[noord].Apps.Count == 1 && builder.Builds == 1, "Only what was left.");
            Check(LibraryRollout.Operations(location).Select(o => o.State).SequenceEqual([RolloutState.Done, RolloutState.Incomplete, RolloutState.Done]), "The recorded rollouts.");
            LibraryPackages.Remove(location, package, LibraryStore.Open(root).Versions.First(v => v.PackageId == package && v.Version == "3.2").VersionId);
            using (var history = new PackageHistoryForm(location, LibraryStore.Open(root), LibraryStore.Open(root).Summaries[package]) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20) })
            {
                history.Show();
                while (history.Busy) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                string Text(int row) => string.Join(" ", history.Rollouts.Rows[row].Cells.Cast<DataGridViewCell>().Skip(1).Take(5).Select(c => c.Value));
                Check(history.Rollouts.Rows.Count == 3 && Text(0) == "3.2 Noord Update zone A Production Done" && Text(1) == "3.2 Noord Update zone A Production Not complete" && Text(2).EndsWith("Test Done"), "History: " + Text(0) + " / " + Text(1));
                history.Rollouts.CurrentCell = history.Rollouts.Rows[1].Cells[0];
                Application.DoEvents();
                Check(history.Details.Text.Contains("What happened") && history.Details.Text.Contains("The proposal") && history.Details.Text.Contains(Environment.UserName), "What went wrong: " + history.Details.Text);
                Check(history.Rollouts.DisplayedRowCount(false) >= 3, "The history is too low.");
            }
            Console.WriteLine("Promote passed: no choice beforehand, new app, app of Test used again, up to date, blocked, own variant, empty zone and two sizes. " +
                "Rolled out in a simulated Intune: only after a yes, one tenant, changed after the review, refused halfway and completed. The history shows all three, also of a removed version.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            WindowsFormsSynchronizationContext.AutoInstall = true;
            temp.Delete(true);
        }
    }
}
