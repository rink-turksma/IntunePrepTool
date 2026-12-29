extern alias desktop;

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Prerequisites;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Tests;
using IntunePrepTool.Core.Upload;
using desktop::IntunePrepTool.App.Shell;
using desktop::IntunePrepTool.App.UI;
using desktop::IntunePrepTool.App.Views;

internal static partial class Program
{
    /// <summary>The upload window for a request of an AI client, with a fake Intune: no tenant and no sign-in.</summary>
    private static void CheckUploadRequest()
    {
        var temp = Directory.CreateTempSubdirectory("ipt upload request ");
        try
        {
            void Check(bool success, string message) { if (!success) throw new InvalidOperationException(message); }
            var file = Path.Combine(temp.FullName, "Demo 2.0.iptpkg");
            var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
            const string tenant = "Contoso";

            void SavePackage()
            {
                var project = new PackageProject { Name = "Demo", Version = "2.0", Publisher = "Contoso Ltd" };
                project.Apps.Add(new PackageApp { Key = target.Key });
                ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).InstallCode = "Write-Output 'demo'";
                project.FilePath = file;
                var app = project.Apps[0];
                var folder = Directory.CreateDirectory(Path.Combine(temp.FullName, "build", Guid.NewGuid().ToString("N"))).FullName;
                Directory.CreateDirectory(Path.Combine(folder, "source"));
                Directory.CreateDirectory(Path.Combine(folder, "output"));
                var detection = Path.Combine(folder, "source", "detection.ps1");
                File.WriteAllText(detection, "Write-Output 'Installed'");
                app.LastIntuneWin = Path.Combine(folder, "output", "install.intunewin");
                using (var zip = ZipFile.Open(app.LastIntuneWin, ZipArchiveMode.Create))
                {
                    using (var writer = new StreamWriter(zip.CreateEntry(IntuneWinFile.DetectionEntry).Open()))
                        writer.Write("""
                            <ApplicationInfo ToolVersion="1.8.6"><Name>install.ps1</Name><UnencryptedContentSize>100</UnencryptedContentSize>
                              <FileName>IntunePackage.intunewin</FileName><SetupFile>install.ps1</SetupFile>
                              <EncryptionInfo><EncryptionKey>ek</EncryptionKey><MacKey>mk</MacKey><InitializationVector>iv</InitializationVector><Mac>mac</Mac>
                              <ProfileIdentifier>ProfileVersion1</ProfileIdentifier><FileDigest>fd</FileDigest><FileDigestAlgorithm>SHA256</FileDigestAlgorithm></EncryptionInfo>
                            </ApplicationInfo>
                            """);
                    using var content = zip.CreateEntry("IntuneWinPackage/Contents/IntunePackage.intunewin").Open();
                    content.Write(new byte[100]);
                }
                app.LastBuildUtc = DateTime.UtcNow.AddMinutes(-1);
                app.LastBuildFingerprint = BuildFingerprint.Complete(BuildFingerprint.Inputs(project, project.GetWin32Apps()[0]), app.LastIntuneWin, detection);
                BuildTest.SaveAsync(app.LastIntuneWin, app.LastBuildFingerprint, true, DateTime.UtcNow, new JsonArray(), false).GetAwaiter().GetResult();
                app.IntuneAppIds[tenant] = "old-1"; // Zoom 5.0 in the fake tenant
                app.Assignments[tenant] = [new AppAssignment { Target = AssignmentTargetKind.AllDevices }];
                PackageProjectSerializer.Save(project, file);
            }
            ApprovalRequest Request(bool update) => new(file, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))), tenant, [target.Key], update);

            var tenants = new JsonTenantRepository(Path.Combine(temp.FullName, "tenants.json"));
            tenants.Save(new Tenant { Name = tenant, TenantId = "t", ClientId = "c" });
            tenants.Save(new Tenant { Name = "Another" });
            AppServices Services(FakeIntune fake) => new()
            {
                Settings = new AppSettings(), Customers = new JsonCustomerRepository(Path.Combine(temp.FullName, "customers.json")), Tenants = tenants,
                Session = new AppSession(), Http = new HttpClient(fake), Modules = new PowerShellModuleScanner(), Prerequisites = null!
            };
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            T Field<T>(UploadForm form, string name) => (T)typeof(UploadForm).GetField(name, hidden)!.GetValue(form)!;
            void Show(Form window, Action<UploadForm> use)
            {
                var form = (UploadForm)window;
                typeof(UploadForm).GetField("_token", hidden)!.SetValue(form, "token"); // instead of a certificate
                typeof(UploadForm).GetField("_tokenTenant", hidden)!.SetValue(form, tenant);
                form.Opacity = 0;
                form.Show();
                Wait(form);
                use(form);
                form.Close();
            }
            void Wait(UploadForm form)
            {
                var timer = Stopwatch.StartNew();
                do
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("The upload window did not finish: " + Field<TextBox>(form, "_log").Text);
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                while (Field<bool>(form, "_running") || timer.ElapsedMilliseconds < 300);
            }
            void Draw(Form form, string name)
            {
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                image.Save(Path.Combine(output, name + ".png"));
            }

            // As in the running app: DoEvents would take the context of the UI thread away, and an upload would continue on another thread.
            WindowsFormsSynchronizationContext.AutoInstall = false;
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

            // Only looking: nothing is sent.
            SavePackage();
            var fake = new FakeIntune();
            var before = File.ReadAllBytes(file);
            var outcome = RequestedUpload.Open(Services(fake), Request(update: false), window => Show(window, form =>
            {
                Check(!Field<ModernComboBox>(form, "_tenant").Enabled && Field<ModernComboBox>(form, "_tenant").Text == tenant, "The tenant of the request must be fixed.");
                Check(Field<ModernButton>(form, "_upload").Enabled, "The user must be able to upload.");
                Check(Descendants(form).OfType<Label>().Any(l => l.Text.Contains("1 saved in the package, not used")), "Saved assignments must not be used without the user.");
                Check(Descendants(form).OfType<Label>().Any(l => l.Text.Contains("Passed in Windows Sandbox")), "The test result is missing.");
                Draw(form, "upload-request-new");
            }));
            Check(outcome.State == ApprovalOutcome.NotUploaded && fake.Requests.All(r => r.Method == HttpMethod.Get), "Opening the window must not send anything.");
            Check(File.ReadAllBytes(file).SequenceEqual(before), "Opening the window must not change the package.");

            // A different client starts a new test after the approval window opened.
            fake = new FakeIntune();
            outcome = RequestedUpload.Open(Services(fake), Request(update: false), window => Show(window, form =>
            {
                using var pending = BuildTest.Begin(PackageProjectSerializer.Load(file).Apps[0].LastIntuneWin!);
                Field<ModernButton>(form, "_upload").PerformClick();
                Wait(form);
                Check(Descendants(form).OfType<Label>().Any(l => l.Text.Contains("ipt_test")), "Missing retest guidance.");
            }));
            Check(outcome.State == ApprovalOutcome.NotUploaded && fake.Requests.All(r => r.Method == HttpMethod.Get),
                "A previous pass cannot authorize an upload during a retest.");
            SavePackage();

            // The user chooses Upload: one new app without assignments, and no second upload.
            fake = new FakeIntune();
            outcome = RequestedUpload.Open(Services(fake), Request(update: false), window => Show(window, form =>
            {
                var upload = Field<ModernButton>(form, "_upload");
                upload.PerformClick();
                Wait(form);
                Check(!upload.Enabled, "One approval is one upload.");
                Draw(form, "upload-request-done");
            }));
            Check(outcome.State == ApprovalOutcome.Uploaded && outcome.Apps is [{ Id: "app-1", Updated: false, Assignments: null }], "Unexpected outcome: " + outcome);
            Check(fake.Apps.Count == 1 && fake.Assignments.Count == 0, "Expected one app without assignments.");
            var saved = PackageProjectSerializer.Load(file).Apps[0];
            Check(saved.IntuneAppIds[tenant] == "app-1" && saved.IsUploaded(tenant) && saved.Assignments[tenant].Count == 1, "The package must know the app and keep its saved assignments.");

            // An update is prepared as an update, or not at all.
            SavePackage();
            RequestedUpload.Open(Services(new FakeIntune()), Request(update: true), window => Show(window, form =>
            {
                Check(Descendants(form).OfType<ModernComboBox>().Any(c => c.Visible && c.SelectedIndex == 1 && c.Text == "Update the existing app"), "Update was not selected.");
                Draw(form, "upload-request-update");
            }));
            var gone = PackageProjectSerializer.Load(file);
            gone.Apps[0].IntuneAppIds[tenant] = "removed";
            PackageProjectSerializer.Save(gone, file);
            RequestedUpload.Open(Services(new FakeIntune()), Request(update: true), window => Show(window, form =>
                Check(!Field<ModernButton>(form, "_upload").Enabled, "An update of a missing app must not become a new app.")));

            // Another package file than the one that was planned, or a second window: no window at all.
            var request = Request(update: false);
            File.AppendAllText(file, " ");
            Check(RequestedUpload.Open(Services(new FakeIntune()), request, _ => throw new InvalidOperationException("No window expected.")).State == ApprovalOutcome.Changed, "A changed package must stop.");
            RequestedUpload.Open(Services(new FakeIntune()), Request(update: false), window => Show(window, _ =>
            {
                var second = Task.Run(() => RequestedUpload.Open(Services(new FakeIntune()), Request(update: false), _ => throw new InvalidOperationException("No window expected.")));
                Check(second.GetAwaiter().GetResult().State == ApprovalOutcome.AlreadyOpen, "Two windows for one package.");
            }));
            // Changed assignments: look, save once, nothing to do, a group that does not exist.
            FakeIntune Assigned() => new()
            {
                Assignments = { ["old-1"] = JsonNode.Parse("""[{"intent":"required","target":{"@odata.type":"#microsoft.graph.allDevicesAssignmentTarget"},"settings":null},{"intent":"available","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget","groupId":"g1"},"settings":null}]""")!.AsArray() }
            };
            AssignmentOutcome Propose(FakeIntune intune, Action<ProposedAssignmentsForm> use, params AssignmentChange[] changes) =>
                RequestedUpload.OpenAssignments(Services(intune), new AssignmentRequest(tenant, "old-1", "Zoom", changes), window =>
                {
                    window.SignIn = (_, _) => Task.FromResult("token");
                    window.Opacity = 0;
                    window.Show();
                    void Idle()
                    {
                        var timer = Stopwatch.StartNew();
                        do
                        {
                            if (timer.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("The assignments window did not finish.");
                            Application.DoEvents();
                            Thread.Sleep(10);
                        }
                        while (window.Busy || timer.ElapsedMilliseconds < 200);
                    }
                    Idle();
                    use(window);
                    Idle();
                    window.Close();
                });
            AssignmentChange user = new(false, AssignmentTargetKind.UserGroup, false, "SG-Win-Users", AssignmentIntent.Available), gone1 = new(true, AssignmentTargetKind.AllDevices, false, null, AssignmentIntent.Required);
            fake = Assigned();
            var proposal = Propose(fake, form =>
            {
                Check(form.Lines.Count == 2 && form.SaveButton.Enabled, "Expected two changes: " + string.Join(" | ", form.Lines));
                Draw(form, "assignments-request");
            }, user, gone1);
            Check(proposal.State == AssignmentOutcome.NotSaved && fake.Requests.All(r => r.Method == HttpMethod.Get), "Looking at the changes must not send anything.");
            fake = Assigned();
            proposal = Propose(fake, form =>
            {
                form.SaveButton.PerformClick();
                while (form.Busy) { Application.DoEvents(); Thread.Sleep(10); }
                Check(!form.SaveButton.Enabled, "One approval is one change.");
            }, user, gone1);
            Check(proposal is { State: AssignmentOutcome.Saved, Changes.Count: 2 } && fake.Assignments["old-1"].Count == 2 && fake.Requests.Count(r => r.Method == HttpMethod.Post) == 1, "Unexpected outcome: " + proposal);
            proposal = Propose(Assigned(), form => Check(!form.SaveButton.Enabled, "Nothing to save."), new AssignmentChange(false, AssignmentTargetKind.AllDevices, false, null, AssignmentIntent.Required));
            Check(proposal.State == AssignmentOutcome.Same, "Intune has it already.");
            Propose(Assigned(), form =>
            {
                Check(!form.SaveButton.Enabled, "A change that cannot be made as asked must not be saved.");
                Draw(form, "assignments-problem");
            }, user, new AssignmentChange(false, AssignmentTargetKind.DeviceGroup, false, "No such group", AssignmentIntent.Required));
            // Schedule, restart and download of one assignment: OK without a change keeps everything.
            var full = new AppAssignment
            {
                Target = AssignmentTargetKind.AllDevices, DeviceTime = true, AvailableFrom = new(2027, 1, 4, 8, 30, 0), Deadline = new(2027, 1, 11, 17, 0, 0), RestartGrace = 1440, RestartCountdown = 15, RestartSnooze = 240, Foreground = true
            };
            foreach (var (value, name) in new[] { (full, "assignment-settings"), (new AppAssignment { Intent = AssignmentIntent.Available }, "assignment-settings-available") })
            {
                using var settings = new AssignmentSettingsForm(value) { Opacity = 0 };
                settings.Show();
                Application.DoEvents();
                Draw(settings, name);
                Descendants(settings).OfType<ModernButton>().Single(b => b.Text == "OK").PerformClick();
                Check(settings.DialogResult == DialogResult.OK && settings.Result.Description == value.Description, $"The settings changed: {value.Description} became {settings.Result.Description}");
            }
            WindowsFormsSynchronizationContext.AutoInstall = true;
            SynchronizationContext.SetSynchronizationContext(null);
            Console.WriteLine("Assignments window passed: only looking, one change, nothing to do, unknown group.");
            Console.WriteLine("Upload request window passed: fixed tenant, no upload without the user, one upload, no assignments, update, missing app, changed package, one window.");
        }
        finally { temp.Delete(true); }
    }
}
