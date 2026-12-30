extern alias desktop;

using System.Diagnostics;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Library;
using desktop::IntunePrepTool.App.UI;
using desktop::IntunePrepTool.App.Views;

internal static partial class Program
{
    private static void CheckLibrarySettings()
    {
        var temp = Directory.CreateTempSubdirectory("ipt-library-");
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            var root = temp.CreateSubdirectory("Packages & apps").FullName;
            var profile = Path.Combine(temp.FullName, "settings.json");
            LibraryIndex Index(Guid id) => new(id, Path.Combine(temp.FullName, "index"));
            var settings = new AppSettings { LastCustomer = "Example" };
            var denySave = false;
            const string share = @"\\example.invalid\team\Library";
            var shareId = Guid.NewGuid();
            var online = true;
            var denied = false;
            using var slow = new ManualResetEventSlim(true);
            using var entered = new ManualResetEventSlim();
            using var completed = new ManualResetEventSlim(false);
            Guid? lastExpectedId = null;
            var uiThread = Environment.CurrentManagedThreadId;
            LibrarySnapshot Read(string path, Guid? expectedId, LibraryMode mode)
            {
                if (Environment.CurrentManagedThreadId == uiThread) throw new InvalidOperationException("Blocking UI read.");
                lastExpectedId = expectedId;
                if (path != share) return LibraryStore.Open(path, expectedId, mode);
                if (mode != LibraryMode.NetworkShare) throw new InvalidOperationException("Wrong storage mode.");
                if (!slow.IsSet)
                {
                    entered.Set();
                    if (!slow.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test read stayed blocked.");
                    completed.Set();
                }
                if (denied) throw new LibraryStorageException(LibraryError.AccessDenied, "Test share denied.");
                if (!online) throw new LibraryStorageException(LibraryError.Unavailable, "Test share is offline.");
                return new LibrarySnapshot(share, shareId, 1, 12, [Guid.NewGuid(), Guid.NewGuid()]);
            }
            void Save()
            {
                if (denySave) throw new UnauthorizedAccessException();
                JsonFileStore.Save(profile, settings);
            }
            using var form = new Form { ShowInTaskbar = false, Opacity = 0, ClientSize = new Size(920, 590) };
            form.Show();
            LibrarySettingsView view = null!;
            void Check(bool success, string error)
            {
                if (!success) throw new InvalidOperationException(error + " " + string.Join(" | ",
                    Descendants(view).OfType<Label>().Where(c => c.Visible).Select(c => c.Text)));
            }
            void Wait()
            {
                var timer = Stopwatch.StartNew();
                while (view.Busy && timer.Elapsed < TimeSpan.FromSeconds(25)) { Application.DoEvents(); Thread.Sleep(10); }
                Application.DoEvents();
                Check(!view.Busy, "Library check did not finish.");
            }
            void Visit()
            {
                view?.Dispose();
                view = new LibrarySettingsView(settings, Save, Read, Index);
                form.Controls.Add(view);
                view.OnActivated();
                Wait();
            }
            void Click(ModernButton button)
            {
                Check(button.Visible && button.Enabled, button.Text + " unavailable.");
                button.PerformClick();
                Wait();
            }
            bool Shows(string text) => Descendants(view).Any(c => c.Visible && c.Text.Contains(text));
            void Layout(int width, int height, string key)
            {
                form.ClientSize = new Size(width, height);
                Application.DoEvents();
                var stack = Descendants(view).OfType<ScrollStack>().Single();
                Check(!stack.HorizontalScroll.Visible, "Unexpected horizontal scrolling.");
                foreach (var card in Descendants(view).OfType<StackCard>())
                    foreach (var control in Descendants(card).Where(c => c.Visible && c is ModernButton or ModernRadioButton or TextBox or Pill))
                        Check(card.ClientRectangle.Contains(card.RectangleToClient(control.RectangleToScreen(control.ClientRectangle))),
                            control.Text + " clipped at " + width);
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(width, height);
                view.DrawToBitmap(image, new Rectangle(0, 0, width, height));
                image.Save(Path.Combine(output, $"library-{key}.png"));
            }

            Visit();
            Check(view.Local.Checked && !view.OpenLibrary.Enabled && !File.Exists(profile), "Opening settings wrote to disk.");
            view.Folder.Text = root;
            Click(view.OpenLibrary);
            Check(Shows("No library.json") && !Directory.EnumerateFiles(root).Any(), "Open created an empty library.");
            Click(view.CreateLibrary);
            var original = settings.Library!;
            Check(original.LibraryId == LibraryStore.Open(root).LibraryId && Shows("Revision 0"), "Local create failed.");
            Check(Shows("Local index updated") && Index(original.LibraryId).Search().Total == 0, "Local index missing.");
            File.WriteAllText(Index(original.LibraryId).DatabasePath, "corrupt");
            Click(view.RefreshLibrary);
            Check(Index(original.LibraryId).Search().Revision == 0, "Local index not repaired.");
            Layout(920, 590, "local");
            settings = JsonFileStore.Load<AppSettings>(profile);
            Visit();
            Check(original == settings.Library && lastExpectedId == original.LibraryId &&
                settings.LastCustomer == "Example" && Shows("Connected"), "Saved identity was not checked.");
            var other = temp.CreateSubdirectory("Other").FullName;
            LibraryStore.CreateLocal(other);
            view.Folder.Text = other;
            denySave = true;
            Click(view.OpenLibrary);
            Check(Shows("Could not save") && settings.Library == original, "Save failure lost the previous library.");
            denySave = false;
            Directory.Move(root, Path.Combine(temp.FullName, "Previous"));
            Directory.CreateDirectory(root);
            var replacement = LibraryStore.CreateLocal(root);
            Click(view.RefreshLibrary);
            Check(Shows("different library") && settings.Library == original, "Reconnect accepted a different library.");
            view.Folder.Text = root;
            Click(view.OpenLibrary);
            Check(view.OpenLibrary.Text == "Use replacement" && settings.Library == original, "Missing replacement warning.");
            Click(view.OpenLibrary);
            Check(settings.Library?.LibraryId == replacement.LibraryId, "Explicit replacement failed.");
            view.Network.Checked = true;
            Check(!view.CreateLibrary.Visible, "Shared creation must be disabled.");
            view.Folder.Text = root;
            Click(view.OpenLibrary);
            Check(settings.Library?.LibraryId == replacement.LibraryId && Shows("Select Local"), "Local path opened as shared.");
            view.Folder.Text = share;
            Click(view.OpenLibrary);
            settings = JsonFileStore.Load<AppSettings>(profile);
            Visit();
            Check(settings.Library == new LibraryLocation(share, shareId, LibraryMode.NetworkShare) &&
                view.Network.Checked && !view.CreateLibrary.Visible && lastExpectedId == shareId &&
                Shows("Read-only access") && Shows("Revision 12"), "Missing saved share or read-only status.");
            Layout(710, 510, "share");
            Check(Index(shareId).Search().Total == 2 && Shows("Local index updated"), "Missing index for the share.");
            online = false;
            Click(view.OpenLibrary);
            Check(Shows("Test share is offline") && !Shows("Revision 12") && settings.Library?.LibraryId == shareId,
                "Offline connection lost its settings or showed stale data.");
            Click(view.RefreshLibrary);
            Layout(710, 510, "offline");
            Check(!Shows("Local index updated") && Index(shareId).Search().Total == 2, "Offline changed cached data.");
            online = true;
            Click(view.RefreshLibrary);
            Check(Shows("Revision 12"), "Connection did not recover.");
            denied = true;
            Click(view.RefreshLibrary);
            Check(Shows("Test share denied."), "Missing access warning.");
            try { Index(shareId).Search(); throw new InvalidOperationException("Settings left offline data available."); }
            catch (UnauthorizedAccessException) { }
            denied = false;
            Click(view.RefreshLibrary);
            Check(Index(shareId).Search().Total == 2, "Verified access did not restore the index.");
            slow.Reset();
            var originalId = settings.Library!.LibraryId;
            view.RefreshLibrary.PerformClick();
            Check(view.Busy && entered.Wait(TimeSpan.FromSeconds(3)) && lastExpectedId == originalId,
                "Simulated slow connection did not start.");
            Layout(710, 510, "checking");
            Click(view.CancelRead);
            Check(Shows("Connection check cancelled.") && settings.Library.LibraryId == originalId,
                "Cancel lost the library or reported success.");
            slow.Set();
            Check(completed.Wait(TimeSpan.FromSeconds(3)), "The cancelled test read did not return.");
            Application.DoEvents();
            Check(!Shows("Revision 12"), "Cancelled check overwrote connection status.");
            view.Local.Checked = true;
            Check(view.CreateLibrary.Visible, "Switching back to Local did not restore creation.");
            Console.WriteLine("Library settings passed: local create, open, ID check, explicit replacement, settings rollback, simulated share, offline, cancellation and two widths.");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            WindowsFormsSynchronizationContext.AutoInstall = true;
            temp.Delete(true);
        }
    }
}
