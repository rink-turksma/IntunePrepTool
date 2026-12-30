extern alias desktop;

using System.Diagnostics;
using System.Text.Json;
using IntunePrepTool.Core.Library;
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
            void Visit(LibraryLocation? location)
            {
                view?.Dispose();
                view = new PackageLibraryView(location, () => opened = true, Read, Index);
                form.Controls.Add(view);
                view.OnActivated();
                Wait();
            }
            void Render(string key)
            {
                Application.DoEvents();
                foreach (var control in new Control[] { view.Organization, view.Publisher, view.ClearFilters,
                    view.Settings, view.RefreshLibrary, view.Grid, view.Next, view.Previous }.Where(c => c.Visible))
                    Check(view.ClientRectangle.Contains(view.RectangleToClient(control.RectangleToScreen(control.ClientRectangle))),
                        "Clipped control " + control.Text);
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(view.Width, view.Height);
                view.DrawToBitmap(image, view.ClientRectangle);
                image.Save(Path.Combine(output, $"library-{key}.png"));
            }
            foreach (var (location, count) in new[] { ((LibraryLocation?)null, 0), (local, 1), (share, 0) })
            {
                using var adding = new PackageLibraryView(location, () => { }, Read, Index, add: () => false);
                Check(adding.CreateHeaderActions().Count() == count, "Add existing package is only for a local library.");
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
                schemaVersion = 1, libraryId = id, revision = 0, packageIds = entries.Select(e => e.PackageId), summaries = entries
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            view.RefreshLibrary.PerformClick();
            Wait();
            var checks = reads;
            Check(view.Grid.ReadOnly && view.Grid.Rows.Count == 25 && Shows("1–25 of 28") && view.Next.Enabled, "First page.");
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
            Check(Shows("Offline") && Shows("Last sync") && view.Grid.Rows.Count == 25, "Missing offline data.");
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
