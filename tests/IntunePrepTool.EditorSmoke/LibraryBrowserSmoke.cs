extern alias desktop;

using System.Diagnostics;
using System.Text.Json;
using IntunePrepTool.Core.Library;
using desktop::IntunePrepTool.App.Shell;
using desktop::IntunePrepTool.App.Views;

internal static partial class Program
{
    private static void CheckLibraryBrowser()
    {
        var temp = Directory.CreateTempSubdirectory("ipt-library-browser-");
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            var root = temp.CreateSubdirectory("Library").FullName;
            var id = LibraryStore.CreateLocal(root).LibraryId;
            LibraryIndex Index(Guid key) => new(key, Path.Combine(temp.FullName, "index"));
            var local = new LibraryLocation(root, id, LibraryMode.Local);
            var share = new LibraryLocation(@"\\example.invalid\team\Library", id, LibraryMode.NetworkShare);
            var failure = (LibraryError?)null;
            var reads = 0;
            var opened = false;
            Guid? chosen = null;
            LibraryEntry? grouped = null;
            Guid? promoted = null, shown = null, removed = null;
            string? read = null;
            var gone = false;
            // Only the small file that says what a version has.
            void Files(Guid version, bool built)
            {
                var package = LibraryStore.Open(root).Versions.Single(v => v.VersionId == version);
                var folder = Directory.CreateDirectory(LibraryStore.VersionFolder(root, version)).FullName;
                LibraryStore.WriteNew(folder, "version.json", new LibraryVersionInfo(1, id, package.PackageId, version, "Demo", package.Version, null, null, DateTime.UtcNow,
                    built ? [new("intunewin/System x64/install.intunewin", 13_000_000, "")] : [])
                    { Builds = built ? [new("System-x64", "intunewin/System x64/install.intunewin", "intunewin/System x64/detection.ps1", DateTime.UtcNow)] : null }, replace: true);
            }
            LibraryHolder? asked = null;
            string? reason = null;
            var uiThread = Environment.CurrentManagedThreadId;
            LibrarySnapshot Read(string path, Guid? expectedId, LibraryMode mode)
            {
                if (Environment.CurrentManagedThreadId == uiThread || expectedId != id ||
                    path != (mode == LibraryMode.Local ? root : share.Folder)) throw new InvalidOperationException("Bad library check");
                reads++;
                if (failure != null) throw new LibraryStorageException(failure.Value, "Simulated " + failure);
                return LibraryStore.Open(root, expectedId);
            }
            using var form = new Form { ShowInTaskbar = false, Opacity = 0, ClientSize = new Size(920, 590) };
            form.Show();
            PackageLibraryView view = null!;
            bool Shows(string text) => Descendants(view).Any(c => c.Visible && c.Text.Contains(text));
            void Check(bool success, string error)
            {
                if (!success) throw new InvalidOperationException(error + " " + string.Join(" | ",
                    Descendants(view).Where(c => c.Visible && c.Text.Length > 0).Select(c => c.Text)));
            }
            void Wait()
            {
                var timer = Stopwatch.StartNew();
                while (view.Busy && timer.Elapsed < TimeSpan.FromSeconds(20)) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                Check(!view.Busy, "Browser did not finish.");
            }
            LibraryEditing? editing = null;
            using var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44 };
            void Visit(LibraryLocation? location)
            {
                view?.Dispose();
                view = new PackageLibraryView(location, () => opened = true, Read, Index, add: editing == null ? null : () => false,
                    newVersion: (_, version) => chosen = version, editing: editing, groups: (_, entry) => { grouped = entry; return false; }, status: (_, _) => false,
                    promote: (_, _, version) => { promoted = version; return false; },
                    openFolder: (_, version) => shown = version, createBuild: async (_, version, documentOnly) =>
                    {
                        await Task.Yield();
                        if (documentOnly) File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(LibraryStore.VersionFolder(root, version), "documentation")).FullName, "Demo.docx"), "x");
                        else Files(version, true);
                        return true;
                    },
                    openDocument: file => read = file, remove: (_, _, version) => { removed = version; return gone; }, history: (_, _) => false) { AskReason = holder => { asked = holder; return reason; } };
                form.Controls.Add(view);
                actions.Controls.Clear();
                foreach (var action in view.CreateHeaderActions()) actions.Controls.Add(action);
                view.OnActivated();
                Wait();
            }
            void Render(string key)
            {
                Application.DoEvents();
                foreach (var control in new Control[] { view.Editor, view.Organization, view.Publisher, view.ClearFilters,
                    view.Settings, view.RefreshLibrary, view.Grid, view.Next, view.Previous, view.Versions, view.NewVersion, view.Groups, view.TenantStatus, view.Promote, view.OpenFolder, view.CreateBuild, view.OpenDocument, view.Remove, view.History }.Where(c => c.Visible))
                    Check(view.ClientRectangle.Contains(view.RectangleToClient(control.RectangleToScreen(control.ClientRectangle))),
                        "Clipped control " + control.Text);
                Check(!view.Versions.Visible || view.Versions.DisplayedRowCount(false) >= Math.Min(2, view.Versions.Rows.Count), $"The versions are too low: {view.Versions.Height}.");
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(view.Width, view.Height);
                view.DrawToBitmap(image, view.ClientRectangle);
                image.Save(Path.Combine(output, $"library-{key}.png"));
            }
            foreach (var (location, count) in new[] { ((LibraryLocation?)null, 0), (local, 1), (share, 1) })
            {
                using var adding = new PackageLibraryView(location, () => { }, Read, Index, add: () => false);
                Check(adding.CreateHeaderActions().Count() == count, "Header buttons.");
            }
            // One editor of a shared library. The simulated share is the local folder; two PCs are two local records.
            void CheckEditing()
            {
                var folder = new LibraryLocation(root, id, LibraryMode.Local);
                string Pc(string name) => Path.Combine(temp.FullName, name);
                using var session = editing = new LibraryEditing(_ => LibraryWriter.Acquire(folder, Pc("PC1")), _ => LibraryWriter.Current(folder),
                    (_, seen, reason) => LibraryWriter.TakeOver(folder, seen, reason, Pc("PC1")));
                void Until(Func<bool> done, string error)
                {
                    var timer = Stopwatch.StartNew();
                    while (!(done() && !view.Busy) && timer.Elapsed < TimeSpan.FromSeconds(15)) { Application.DoEvents(); Thread.Sleep(10); }
                    Check(done(), error);
                }
                form.ClientSize = new Size(920, 590);
                form.Controls.Add(actions);
                Visit(share);
                Until(() => Shows("Nobody is editing") && view.Edit!.Enabled && !view.AddPackage!.Visible, "A free library is not shown.");
                using (LibraryWriter.Acquire(folder, Pc("PC2")))
                {
                    view.RefreshLibrary.PerformClick();
                    Until(() => Shows("is editing this library since"), "The other editor is not shown.");
                    Render("browser-other-editor");
                    view.Edit!.PerformClick();
                    Until(() => view.Edit.Enabled && Shows("is editing this library since") && !view.AddPackage!.Visible && !session.CanSave(share), "Two editors at once.");
                }
                Check(!view.TakeOver!.Visible || asked == null, "Unexpected question.");
                view.Edit!.PerformClick();
                Until(() => Shows("You are editing") && !view.TakeOver.Visible && view.Edit.Text == "Release" && view.AddPackage!.Visible, "Editing did not start.");
                form.ClientSize = new Size(710, 550);
                Render("browser-editing");
                Directory.Move(root, root + " away");
                Task.Run(session.Beat);
                Until(() => Shows("does not respond") && !view.AddPackage!.Visible, "The lost connection is not shown.");
                Directory.Move(root + " away", root);
                Task.Run(session.Beat);
                Until(() => Shows("You are editing") && view.AddPackage!.Visible, "The connection did not recover.");
                view.Edit.PerformClick();
                Until(() => Shows("Nobody is editing") && LibraryWriter.Current(folder) == null, "Release did not end the session.");
                view.Edit.PerformClick();
                Until(() => Shows("You are editing"), "Editing did not start again.");
                // Someone else takes over. This window sees who and why, and can take over in turn.
                using (LibraryWriter.TakeOver(folder, LibraryWriter.Current(folder), "Forgot to release", Pc("PC2")))
                {
                    Task.Run(session.Beat);
                    Until(() => Shows("was taken over") && view.Edit.Text == "Edit library" && !view.AddPackage!.Visible, "The replaced session is not shown.");
                    view.RefreshLibrary.PerformClick();
                    Until(() => Shows("Reason: Forgot to release") && view.TakeOver.Visible, "The reason is not shown.");
                    Render("browser-taken-over");
                    view.TakeOver.PerformClick();
                    Check(asked is { Generation: 4 } && !session.CanSave(share), "Cancel took over.");
                    reason = "Agreed by phone";
                    view.TakeOver.PerformClick();
                    Until(() => Shows("You are editing") && session.For(share)!.Generation == 5, "The takeover failed.");
                }
                Task.Run(session.Stop);
                Until(() => LibraryWriter.Current(folder) == null, "Release after a takeover.");
                File.WriteAllText(Path.Combine(root, "writer.json"), "{ damaged");
                view.RefreshLibrary.PerformClick();
                Until(() => Shows("cannot be read") && view.TakeOver.Visible, "A damaged file is not explained.");
                view.TakeOver.PerformClick();
                Until(() => Shows("You are editing") && asked == null, "A damaged file cannot be replaced.");
                view.Edit.PerformClick();
                Until(() => Shows("Nobody is editing"), "Release after a damaged file.");
                foreach (var holder in new[] { null, new LibraryHolder("anna", "PC-12", DateTime.UtcNow.AddHours(-3), DateTime.UtcNow.AddHours(-1), 4, "adding Editor 3.2") })
                {
                    using var dialog = new TakeOverForm(holder) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20) };
                    dialog.Show();
                    Application.DoEvents();
                    Check(!dialog.Go.Enabled, "Take over without a reason.");
                    dialog.Reason.Text = "The PC has crashed";
                    Check(!dialog.Go.Enabled, "Take over without a confirmation.");
                    dialog.Confirm.Checked = true;
                    Check(dialog.Go.Enabled && dialog.ClientRectangle.Contains(dialog.RectangleToClient(dialog.Go.RectangleToScreen(dialog.Go.ClientRectangle))), "Take over is not available.");
                }
                editing = null;
                form.Controls.Remove(actions);
            }
            Visit(null);
            view.Settings.PerformClick();
            Check(opened && reads == 0 && Shows("Choose or create"), "Missing settings link.");
            Visit(local);
            Check(Shows("This library is empty") && !view.Grid.Visible, "Empty state missing.");
            var names = new[] { "7-Zip", "Acrobat Reader", "Azure CLI", "Company Portal", "Firefox", "Git", "Inkscape",
                "Microsoft Edge", "Notepad++", "PowerShell", "Python", "Teams", "Visual Studio Code", "VLC" };
            var entries = names.SelectMany((name, i) => new[] { "Contoso", "Fabrikam" }.Select(org =>
                new LibraryEntry(Guid.NewGuid(), name, $"{i + 1}.2.0", i % 2 == 0 ? "North" : "West", org))).ToArray();
            File.WriteAllText(Path.Combine(root, "catalog-0.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1, libraryId = id, revision = 0, packageIds = entries.Select(e => e.PackageId), summaries = entries,
                versions = entries.SelectMany((e, i) => new[] { "1.0", e.Version! }.Select((v, n) =>
                    new LibraryVersion(e.PackageId, Guid.NewGuid(), v, new DateTime(2026, 12, 1 + n, 9, 0, 0, DateTimeKind.Utc)))),
                variants = new[] { new LibraryVariant(entries[1].PackageId, entries[2].PackageId) }
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            view.RefreshLibrary.PerformClick();
            Wait();
            var checks = reads;
            Check(view.Grid.ReadOnly && view.Grid.Rows.Count == 25 && Shows("1–25 of 28") && view.Next.Enabled, "First page.");
            var newest = LibraryStore.Open(root).Versions.Where(v => v.PackageId == entries[0].PackageId).MaxBy(v => v.AddedUtc)!;
            void Pick(string organization) => view.Grid.CurrentCell = view.Grid.Rows.Cast<DataGridViewRow>()
                .First(r => Equals(r.Cells[0].Value, names[0]) && Equals(r.Cells[3].Value, organization)).Cells[0];
            Pick("Contoso");
            Check(view.Versions.Visible && view.Versions.Rows.Count == 2 && view.Versions[0, 0].Value?.ToString() == newest.Version &&
                Shows("Only for Contoso"), "Versions of the first package.");
            view.NewVersion.PerformClick();
            Check(chosen == newest.VersionId, "New version uses another version than the selected one.");
            view.Groups.PerformClick();
            Check(grouped?.PackageId == entries[0].PackageId, "Targets of another package.");
            view.Promote.PerformClick();
            Check(promoted == newest.VersionId, "Promote uses another version than the selected one.");
            view.OpenFolder.PerformClick();
            Check(shown == newest.VersionId, "The folder of another version.");
            void Until(Func<bool> done, string error)
            {
                var timer = Stopwatch.StartNew();
                while (!done() && timer.Elapsed < TimeSpan.FromSeconds(10)) { Application.DoEvents(); Thread.Sleep(10); }
                Check(done(), error);
            }
            Until(() => Shows("could not be read") && !view.CreateBuild.Visible, "Missing files are not shown.");
            Files(newest.VersionId, false);
            Pick("Fabrikam");
            Pick("Contoso");
            Until(() => Shows("No .intunewin") && view.CreateBuild.Visible, "A version without a .intunewin.");
            Render("browser-no-build");
            view.CreateBuild.PerformClick();
            Until(() => Shows("With .intunewin and detection script") && Shows("12") && view.CreateBuild is { Visible: true, Text: "Create documentation" } && !view.OpenDocument.Enabled, "The .intunewin is not shown.");
            view.CreateBuild.PerformClick();
            Until(() => Shows("With .intunewin, documentation and detection script") && !view.CreateBuild.Visible && view.OpenDocument.Enabled, "The document is not shown.");
            view.OpenDocument.PerformClick();
            Check(read?.EndsWith("Demo.docx") == true, "Another document.");
            view.Remove.PerformClick();
            Check(removed == newest.VersionId && view.Grid.Rows.Count == 25, "Remove uses another version than the selected one.");
            Pick("Fabrikam");
            Check(Shows("Variant of the shared package"), "The variant is not shown.");
            Render("browser");
            view.Next.PerformClick();
            Wait();
            Check(view.Grid.Rows.Count == 3 && view.Previous.Enabled && !view.Next.Enabled, "Last page.");
            view.Previous.PerformClick();
            Wait();
            view.SortBy(LibrarySort.Name);
            Wait();
            Check(view.Grid[0, 0].Value?.ToString() == "VLC", "Descending sort.");
            view.Organization.SelectedIndex = 2;
            view.Publisher.SelectedIndex = 2;
            view.Search.Text = "VLC";
            view.Search.Text = "PowerShell";
            Wait();
            Check(view.Grid.Rows.Count == 1 && view.Grid[0, 0].Value?.ToString() == "PowerShell" &&
                view.Grid[3, 0].Value?.ToString() == "Contoso", "Combined filters.");
            view.Search.Text = "no matches";
            Wait();
            Check(Shows("No matching packages") && !view.Grid.Visible, "Missing no results state.");
            view.ClearFilters.PerformClick();
            Wait();
            Check(reads == checks && view.Grid.Rows.Count == 25, "Query touched source or failed to reset.");
            view.Organization.SelectedIndex = 3;
            view.Publisher.SelectedIndex = 1;
            view.Search.Text = "Azure";
            Wait();
            view.RefreshLibrary.PerformClick();
            Wait();
            Check(view.Grid.Rows.Count == 1 && view.Grid[0, 0].Value?.ToString() == "Azure CLI" &&
                view.Organization.Text == "Fabrikam" && view.Publisher.Text == "North", "Refresh lost filters.");
            Render("browser-filtered");
            failure = LibraryError.Unavailable;
            Visit(local);
            Check(!view.Grid.Visible && Shows("Simulated Unavailable"), "Unexpected local fallback.");
            form.ClientSize = new Size(710, 510);
            Visit(share);
            Check(Shows("Offline") && Shows("Last sync") && view.Grid.Rows.Count == 25 && !view.Versions.Visible, "Missing offline data.");
            Render("browser-offline");
            foreach (var error in new[] { LibraryError.AccessDenied, LibraryError.DifferentLibrary })
            {
                view.Search.Text = "Git";
                failure = error;
                view.RefreshLibrary.PerformClick();
                Check(!view.Grid.Visible && view.Grid.Rows.Count == 0, "Previous data during connection check.");
                Wait();
                Thread.Sleep(210);
                Application.DoEvents();
                Check(Shows("Simulated " + error) && !view.Grid.Visible && view.Organization.Items.Count == 0,
                    "Rejected connection leaked results.");
                failure = LibraryError.Unavailable;
                Visit(share);
                Check(!view.Grid.Visible && Shows("No verified offline data"), "Rejected cache reopened offline.");
                failure = null;
                view.RefreshLibrary.PerformClick();
                Wait();
                Check(view.Grid.Rows.Count == 25 && Shows("Connected"), "Recovery failed.");
            }
            CheckEditing();
            Console.WriteLine("Library browser passed with 28 temporary packages, two widths and a simulated share.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            WindowsFormsSynchronizationContext.AutoInstall = true;
            temp.Delete(true);
        }
    }
}
