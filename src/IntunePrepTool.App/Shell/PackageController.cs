using IntunePrepTool.App.Commands;
using IntunePrepTool.App.UI;
using IntunePrepTool.App.Wizard;
using IntunePrepTool.App.Views;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Sandbox;
using IntunePrepTool.Core.Documentation;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Upload;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.App.Shell;

/// <summary>Open / save / close logic for package projects, including "save changes?" prompts.</summary>
internal sealed class PackageController(IShell shell)
{
    private const string FileFilter = "IntunePrepTool package (*.iptpkg)|*.iptpkg|All files (*.*)|*.*";

    private AppSession Session => shell.Services.Session;

    public event EventHandler? ProjectOpened;
    public event Action<ExeComponent>? UninstallUpdated;

    private async Task<GeneratedApp?> GenerateAppAsync(PackageProject project, bool? uninstall = null, ExeComponent? single = null)
    {
        var apps = project.GetWin32Apps();
        var app = apps.First();
        if (single != null)
        {
            app = apps.Single(a => a.Target == single.Target && a.Components.Contains(single))
                with { Components = new PackageComponent[] { single } };
        }
        else if (apps.Count > 1)
        {
            // Each Win32 app has an independent set of scripts.
            var buttons = apps.ToDictionary(a => new TaskDialogButton($"{a.DisplayName}  ({a.Target.DisplayName(project.ShowArchitecture)})"), a => a);
            var page = new TaskDialogPage
            {
                Caption = "IntunePrepTool", Heading = "Choose the app",
                Text = "Each Win32 app has its own scripts and source folder.",
            };
            foreach (var button in buttons.Keys) page.Buttons.Add(button);
            page.Buttons.Add(TaskDialogButton.Cancel);
            var answer = TaskDialog.ShowDialog(shell.Window, page);
            if (!buttons.TryGetValue(answer, out var chosen)) return null;
            app = chosen;
        }
        var error = project.Validate().FirstOrDefault(i => i.ComponentId is null && i.Severity == ValidationSeverity.Error);
        if (error != null) throw new InvalidOperationException(error.Message);
        foreach (var component in app.Components)
        {
            var problem = ScriptGenerator.Issues(component, uninstall == false).FirstOrDefault(i => i.Severity == ValidationSeverity.Error);
            if (problem != null) throw new InvalidOperationException($"{component.Title}: {problem.Message}");
        }
        static bool HasAction(PackageComponent component, bool remove) => component switch
        {
            PowerShellScriptComponent ps => ps.HasAction(remove),
            FileFolderComponent files => files.Items.Any(i => i.OnUninstall == remove || remove && i.RemoveOnUninstall),
            RegistryComponent registry => registry.Entries.Any(i => i.OnUninstall == remove),
            _ => true
        };
        // An app that installs something also registers its version, and the uninstall always removes that.
        if (uninstall is bool remove && !app.Components.Any(c => HasAction(c, remove) || remove && HasAction(c, false)))
            throw new InvalidOperationException(remove ? "No uninstall actions configured." : "No install actions configured.");
        if (project.FilePath is null && !SaveAs()) return null;
        var root = BuildRoot(project) + (uninstall.HasValue ? "-test" : "");
        var generator = PackageBuild.Generator(project, shell.Services.Customers);
        var installOnly = uninstall == false && app.Components.Any(c => c is ExeComponent);
        GeneratedApp? result = null;
        using var form = new ProgressForm("Generate scripts", $"Preparing {app.DisplayName}", async (progress, ct) =>
        {
            progress.Report("Copying package sources…");
            result = await Task.Run(() => generator.Generate(project, app, root, installOnly, ct, progress), ct);
            return "Scripts generated.";
        });
        await shell.RunBuildAsync(form);
        if (!form.Succeeded) shell.SetStatus(form.ResultText ?? "Script generation stopped.");
        return result;
    }

    /// <summary>
    /// Create .intunewin: generates a fresh snapshot for the chosen app(s) and runs IntuneWinAppUtil.exe for each.
    /// The resulting file per app is stored in the package (PackageApp.LastIntuneWin) for the upload.
    /// </summary>
    public async void CreateIntuneWin()
    {
        var project = Session.Project;
        if (project is null) return;
        if (!HasBuildTool("Create .intunewin") || FindBuildTool() is not { } tool) return;

        try
        {
            var apps = ChooseApps(project, "Create .intunewin", allowAll: true);
            if (apps is null) return;
            foreach (var app in apps) Validate(project, app, installTest: false);
            if (project.FilePath is null && !SaveAs()) return;

            var root = BuildRoot(project);
            var generator = CreateGenerator(project);
            var builder = new IntuneWinBuilder(tool);
            var results = new List<BuiltApp>();
            using var form = new ProgressForm("Create .intunewin",
                apps.Count == 1 ? $"Creating the .intunewin for {apps[0].DisplayName}" : $"Creating {apps.Count} .intunewin files",
                async (progress, ct) =>
                {
                    foreach (var app in apps)
                    {
                        ct.ThrowIfCancellationRequested();
                        progress.Report($"── {app.DisplayName} ({app.Target.DisplayName(true)})");
                        results.Add(await PackageBuild.BuildAsync(project, app, root, generator, builder, progress, ct));
                    }
                    return apps.Count == 1 ? $"Created {Path.GetFileName(results[0].File)} for {apps[0].DisplayName}." : $"Created {results.Count} .intunewin files.";
                });
            await shell.RunBuildAsync(form);

            if (results.Count > 0)
            {
                PackageBuild.Record(project, results);
                Save();
            }
            shell.SetStatus($"{form.ResultText} {root}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MessageBox.Show(shell.Window, ex.Message, "Create .intunewin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void OpenBuildFolders(bool output)
    {
        if (Session.Project is not { } project) return;
        try
        {
            var folders = WaitForm.Run(shell.Window, "Looking for the latest build", _ => BuildFolders.Latest(project, output));
            if (folders.Count == 0)
            {
                shell.SetStatus(output ? "Create an .intunewin file first." : "Generate scripts first.");
                return;
            }
            foreach (var folder in folders)
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
                shell.SetStatus($"Opened {folder}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException or OperationCanceledException)
        {
            shell.SetStatus($"Could not open folder. {ex.Message}");
        }
    }

    /// <summary>Creates a Word document next to the package file. Nothing is built or uploaded.</summary>
    public void CreateDocumentation()
    {
        if (Session.Project is not { } project) return;
        if (project.FilePath is null && !SaveAs()) return;
        try
        {
            var path = shell.Services.Settings.DocumentTemplate;
            byte[] template;
            try
            {
                template = path is null ? WordTemplate.Default() : WaitForm.Run(shell.Window, $"Reading {Path.GetFileName(path)}", _ => WordTemplate.Read(path));
            }
            catch (Exception ex) when (path is not null && ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                var standard = new TaskDialogButton("Use standard template");
                var answer = TaskDialog.ShowDialog(shell.Window, new TaskDialogPage
                {
                    Caption = "Documentation", Heading = "Your template could not be read", Text = $"{path}\n\n{ex.Message}",
                    Icon = TaskDialogIcon.Warning, Buttons = { standard, TaskDialogButton.Cancel }
                });
                if (answer != standard) return;
                template = WordTemplate.Default();
            }
            var (file, problems) = WaitForm.Run(shell.Window, "Saving the document", token => PackageDocumentation.Create(project, template, Environment.UserName, token));
            shell.SetStatus($"Created {file}");

            var open = new TaskDialogButton("Open document");
            var show = new TaskDialogButton("Open folder");
            var choice = TaskDialog.ShowDialog(shell.Window, new TaskDialogPage
            {
                Caption = "Documentation", Heading = "Documentation created",
                Text = Path.GetFileName(file) + (problems.Count == 0 ? "" : "\n\nCheck the template (Settings → Templates):\n" + string.Join("\n", problems.Take(8))),
                Icon = problems.Count == 0 ? TaskDialogIcon.Information : TaskDialogIcon.Warning, Buttons = { open, show, TaskDialogButton.Close }, AllowCancel = true
            });
            if (choice != open && choice != show) return;
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(choice == open ? file : Path.GetDirectoryName(file)!) { UseShellExecute = true });
        }
        catch (OperationCanceledException) { shell.SetStatus("Cancelled."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(shell.Window, ex.Message, "Documentation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Opens the newest build folder (&lt;package&gt;.build\&lt;time&gt;), or the package folder when nothing was built.</summary>
    public void OpenPackageFolder()
    {
        var project = Session.Project;
        if (project?.FilePath is null)
        {
            MessageBox.Show(shell.Window, "Save the package first.", "Open package folder", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var folder = Path.GetDirectoryName(project.FilePath)!;
        var builds = Path.Combine(folder, Path.GetFileNameWithoutExtension(project.FilePath) + ".build");
        try
        {
            folder = WaitForm.Run(shell.Window, "Looking for the latest build", _ => Directory.Exists(builds)
                ? Directory.GetDirectories(builds).OrderDescending(StringComparer.Ordinal).FirstOrDefault() ?? folder : folder);
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            shell.SetStatus($"Could not open folder. {ex.Message}");
        }
    }

    /// <summary>Upload to Intune: tenant (default = the customer's default tenant), apps and supersedence in <see cref="UploadForm"/>.</summary>
    public void UploadExisting()
    {
        using var picker = new OpenFileDialog { Filter = "Win32 app (*.intunewin)|*.intunewin", Title = "Choose existing Win32 app" };
        if (picker.ShowDialog(shell.Window) != DialogResult.OK) return;
        try
        {
            var archive = WaitForm.Run(shell.Window, "Reading the archive", _ => Core.Upload.IntuneWinFile.Read(picker.FileName));
            using var details = new ExistingInstallerForm(archive);
            if (details.ShowDialog(shell.Window) != DialogResult.OK) return;
            var customer = shell.Services.Customers.For(Session.CustomerName);
            using var form = new UploadForm(shell.Services, details.Project, customer?.DefaultTenantName, details.Installer);
            form.ShowDialog(shell.Window);
            if (form.Uploaded) shell.SetStatus($"Uploaded {details.Project.Name} from an existing archive.");
        }
        catch (OperationCanceledException) { shell.SetStatus("Cancelled."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            System.Xml.XmlException or FormatException or OverflowException or InvalidOperationException)
        {
            MessageBox.Show(shell.Window, ex.Message, "Existing Win32 app", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Assignments of any Win32 app in a tenant; works without a package.</summary>
    public void ChangeAssignments()
    {
        var customer = shell.Services.Customers.For(Session.CustomerName);
        using var form = new IntuneAssignmentsForm(shell.Services, customer?.DefaultTenantName);
        form.ShowDialog(shell.Window);
        if (form.Saved) shell.SetStatus("Assignments changed in Intune.");
    }

    public void UploadToIntune()
    {
        var project = Session.Project;
        if (project is null) return;
        if (project.FilePath is null && !SaveAs()) return;
        var customer = shell.Services.Customers.For(project.CustomerName);
        using var form = new UploadForm(shell.Services, project, customer?.DefaultTenantName);
        form.ShowDialog(shell.Window);
        if (!form.Uploaded && !form.Changed) return;
        Save();
        if (!form.Uploaded)
        {
            shell.SetStatus("Assignments saved in the package.");
            return;
        }
        shell.SetStatus($"Uploaded {project.Name} to Intune; app IDs saved in the package.");
    }

    /// <summary>One app, or (when allowed) all apps of a multi package. Null = cancelled.</summary>
    internal IReadOnlyList<Win32AppDefinition>? ChooseApps(PackageProject project, string caption, bool allowAll)
    {
        var apps = project.GetWin32Apps();
        if (apps.Count == 1) return apps;
        var all = new TaskDialogButton($"All {apps.Count} apps");
        var buttons = apps.ToDictionary(a => new TaskDialogButton($"{a.DisplayName}  ({a.Target.DisplayName(true)})"), a => a);
        var page = new TaskDialogPage { Caption = caption, Heading = "Choose the app", Text = "Each Win32 app has its own scripts, source folder and .intunewin." };
        if (allowAll) page.Buttons.Add(all);
        foreach (var button in buttons.Keys) page.Buttons.Add(button);
        page.Buttons.Add(TaskDialogButton.Cancel);
        var answer = TaskDialog.ShowDialog(shell.Window, page);
        if (allowAll && answer == all) return apps;
        return buttons.TryGetValue(answer, out var chosen) ? [chosen] : null;
    }

    private static void Validate(PackageProject project, Win32AppDefinition app, bool installTest) => PackageBuild.Validate(project, app, installTest);

    private static string BuildRoot(PackageProject project) => PackageBuild.NewFolder(project);

    private ScriptGenerator CreateGenerator(PackageProject project) => PackageBuild.Generator(project, shell.Services.Customers);

    private bool _readingUninstall;

    public async void FindUninstallStrings(ExeComponent? single = null)
    {
        if (_readingUninstall) return;
        _readingUninstall = true;
        try
        {
            shell.SetStatus("Reading installed apps…");
            var snapshot = new UninstallSnapshot();
            var entries = await Task.Run(() => UninstallSnapshot.Suggestions([], snapshot.ReadInstalled()));
            if (shell.Window is Control { IsDisposed: true }) return;
            shell.SetStatus($"Found {entries.Length} uninstall entries. Read warnings: {snapshot.Warnings.Count}.");
            var project = Session.Project;
            if (single != null && project?.Components.Contains(single) != true) return;
            ExeComponent[] actions = single != null ? [single] : project?.Components.OfType<ExeComponent>().ToArray() ?? [];
            using var dialog = new UninstallReviewForm(actions, entries, snapshot.Warnings.Count == 0, search: true);
            if (dialog.ShowDialog(shell.Window) == DialogResult.OK && project != null &&
                dialog.Target is { } exe && dialog.Suggestion is { } suggestion)
            {
                ApplyUninstall(project, exe, suggestion);
                shell.SetStatus($"Updated uninstall settings for {exe.Title}. Save the package to keep the changes.");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(shell.Window, ex.Message, "Find uninstall strings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _readingUninstall = false; }
    }

    private void ApplyUninstall(PackageProject project, ExeComponent exe, UninstallSuggestion suggestion)
    {
        suggestion.ApplyTo(exe);
        project.MarkDirty();
        UninstallUpdated?.Invoke(exe);
    }

    public async void TestPackage(bool uninstall, ExeComponent? single = null)
    {
        var project = Session.Project;
        if (project is null) return;
        try
        {
            var result = await GenerateAppAsync(project, uninstall, single);
            if (result is null) return;
            using var dialog = new PackageTestForm(result, uninstall, single != null, shell.Services.Settings);
            ExeComponent? updated = null;
            dialog.UninstallFound += (exe, suggestion) =>
            {
                suggestion.ApplyTo(exe);
                project.MarkDirty();
                updated = exe;
            };
            dialog.ShowDialog(shell.Window);
            if (dialog.OpenPrerequisites)
            {
                shell.Commands.Execute(Commands.AppCommandId.Prerequisites);
                return;
            }
            if (updated != null)
            {
                UninstallUpdated?.Invoke(updated);
                shell.SetStatus($"Updated uninstall settings for {updated.Title}. Review the command and save the package.");
            }
            else shell.SetStatus(dialog.ResultText ?? "Test closed without running.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(shell.Window, ex.Message, uninstall ? "Test uninstall" : "Test install",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// Installs the package in Windows Sandbox, lets the user set up the app there and adds the chosen registry values
    /// and files: those of the computer to the System app, those of the user to the User app.
    /// </summary>
    public async void CaptureInSandbox(Action<PackageComponent> show)
    {
        const string caption = "Capture in Windows Sandbox";
        var project = Session.Project;
        if (project is null) return;
        try
        {
            if (!Core.Prerequisites.WindowsSandboxPrerequisite.IsAvailable)
            {
                var open = new TaskDialogButton("Open Prerequisites");
                if (TaskDialog.ShowDialog(shell.Window, new TaskDialogPage
                {
                    Caption = caption, Heading = "Windows Sandbox is not installed",
                    Text = "It is free and part of Windows Pro, Enterprise and Education. The Prerequisites page checks this PC and installs it.",
                    Icon = TaskDialogIcon.Information, Buttons = { open, TaskDialogButton.Cancel }
                }) == open) shell.Commands.Execute(Commands.AppCommandId.Prerequisites);
                return;
            }
            var apps = ChooseApps(project, caption, allowAll: true);
            if (apps is null) return;
            foreach (var app in apps) Validate(project, app, installTest: true);
            if (project.FilePath is null && !SaveAs()) return;

            var root = BuildRoot(project) + "-capture";
            var generator = CreateGenerator(project);
            var generated = new List<GeneratedApp>();
            using (var form = new ProgressForm(caption, $"Preparing {string.Join(" and ", apps.Select(a => a.DisplayName).Distinct())}", async (progress, ct) =>
            {
                foreach (var app in apps)
                    generated.Add(await Task.Run(() => generator.Generate(project, app, root, app.Components.Any(c => c is ExeComponent), ct, progress), ct));
                return "Scripts generated.";
            }))
            {
                await shell.RunBuildAsync(form);
                if (!form.Succeeded) { shell.SetStatus(form.ResultText ?? "Capture stopped."); return; }
            }

            var targets = apps.Select(a => a.Target).ToList();
            var view = CapturedChanges.View(project, targets);
            using var capture = new CaptureInSandboxForm(generated, shell.Services.Settings, view);
            if (capture.ShowDialog(shell.Window) != DialogResult.OK || capture.Result is not { } result || capture.Session is not { } sandbox)
            {
                shell.SetStatus("Capture ended. Nothing was added.");
                return;
            }

            // The results are on this PC. Close the Sandbox now: a question below must not wait behind its window.
            sandbox.Close();
            (shell.Window as Form)?.Activate();
            if (capture.Separate)
            {
                var folder = Path.GetDirectoryName(Path.GetFullPath(project.FilePath!))!;
                var (settings, saved) = SettingsPackage.Create(project, result, sandbox.ResultFolder, targets, Path.GetDirectoryName(folder) ?? folder,
                    copy => WaitForm.Run(shell.Window, "Saving the settings package…", copy));
                var count = saved.Sum(p => p.Registry + p.Files);
                shell.SetStatus($"Saved {count:N0} changes in {settings.FilePath}");
                var open = new TaskDialogButton("Open settings package");
                if (TaskDialog.ShowDialog(shell.Window, new TaskDialogPage
                {
                    Caption = caption, Heading = $"{settings.FullName} is saved",
                    Text = $"It holds only the {count:N0} changes you chose. {project.Name} itself is not in it and this package did not change.\n\nAssign both in Intune.",
                    Icon = TaskDialogIcon.Information, Buttons = { open, TaskDialogButton.Close }, AllowCancel = true
                }) != open || !ConfirmDiscardChanges()) return;
                Session.SetProject(settings);
                ProjectOpened?.Invoke(this, EventArgs.Empty);
                return;
            }
            var parts = CapturedChanges.Apply(project, result, sandbox.ResultFolder, targets, (context, count) =>
            {
                var user = context == InstallContext.User;
                var add = new TaskDialogButton($"Add a {context} app");
                return TaskDialog.ShowDialog(shell.Window, new TaskDialogPage
                {
                    Caption = caption, Heading = user ? $"{count:N0} changes are settings of the user" : $"{count:N0} changes are settings of the computer",
                    Text = user ? "A System app can't write to the profile of a user. IntunePrepTool can add a User app to this package that installs after the System app and applies these settings."
                        : "A User app can't write settings of the computer. IntunePrepTool can add a System app to this package for them.",
                    Icon = TaskDialogIcon.Information, Buttons = { add, new TaskDialogButton("Skip these changes") }, DefaultButton = add
                }) == add;
            }, copy => WaitForm.Run(shell.Window, "Adding the captured files to the package…", copy));
            if (parts.Count == 0) { shell.SetStatus("Capture ended. Nothing was added."); return; }
            show(parts[^1].Component);
            var added = parts.Sum(p => p.Registry + p.Files);
            shell.SetStatus($"Added {added:N0} captured changes. Review them and save the package.");
        }
        catch (OperationCanceledException) { shell.SetStatus("Capture ended."); }
        catch (Exception ex)
        {
            MessageBox.Show(shell.Window, ex.Message, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public async void GenerateScripts()
    {
        var project = Session.Project;
        if (project is null) return;
        try
        {
            var result = await GenerateAppAsync(project);
            if (result is null) return;
            shell.SetStatus($"Scripts for {result.App.DisplayName} generated in {result.SourceFolder}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(shell.Window, ex.Message, "Generate scripts", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void NewWithWizard()
    {
        if (!ConfirmDiscardChanges())
            return;

        using var wizard = new PackageWizardForm(shell.Services);
        if (wizard.ShowDialog(shell.Window) != DialogResult.OK || wizard.Result is null)
            return;

        Session.SetProject(wizard.Result);
        shell.SetStatus($"New package '{wizard.Result.FullName}' created. Configure each component in the package editor.");
        ProjectOpened?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Uses a finished download: adds the installer to an app of the open package or starts a new package with it.
    /// Returns the new component, or null when nothing was added.
    /// </summary>
    public PackageComponent? UseDownload(string folder)
    {
        try
        {
            var download = DownloadedPackage.Read(folder);
            if (download.Installers.Count == 0)
                throw new InvalidDataException(download.Skipped.Count > 0
                    ? string.Join("\n", download.Skipped)
                    : "The download contains no MSI, EXE or MSIX installer.");
            var installer = download.Installers.Count == 1 ? download.Installers[0]
                : Choose("Choose the installer", "The download contains several installers.",
                    download.Installers.Select(i => (i, i.FileName, (string?)null)));
            if (installer is null) return null;

            var project = Session.Project;
            AppTarget? target = null;
            if (project is not null)
            {
                var options = project.Targets.Where(t => project.CanAdd(installer.Kind, t))
                    .Select(t => ((AppTarget?)t, $"Add to {project.AppName(t)}", (string?)t.DisplayName(true)))
                    .Append((default(AppTarget), "New package", "Start a separate package with this installer"));
                var chosen = Choose(installer.FileName, "Where do you want to use this installer?", options.Select(o => (Tuple.Create(o.Item1), o.Item2, o.Item3)));
                if (chosen is null) return null;
                target = chosen.Item1;
            }
            if (target is null)
            {
                var suggested = DownloadedPackage.SuggestedVariant(installer);
                var variant = Choose("Choose the app type", $"New package for {installer.Manifest?.Name ?? installer.FileName}. You can change this later.",
                    PackageProject.AllVariants.Where(v => ComponentCatalog.Get(installer.Kind).Supports(v.Context))
                        .OrderByDescending(v => v == suggested)
                        .Select(v => (Tuple.Create(v), v.DisplayName(true), v == suggested ? "Suggested for this installer" : null)));
                if (variant is null || !ConfirmDiscardChanges()) return null;
                target = variant.Item1;
                project = DownloadedPackage.CreateProject(installer, variant.Item1, Session.CustomerName);
            }

            var component = download.AddTo(project!, installer, target.Value, ReadMsi);
            if (!ReferenceEquals(project, Session.Project)) Session.SetProject(project);
            var hint = component switch
            {
                ExeComponent { InstallArguments.Length: 0 } => " Enter the silent install parameters.",
                ExeComponent => " Check the install parameters and test the EXE to find the uninstall command.",
                _ => ""
            };
            var extra = component is MsixComponent ? 0 : download.Dependencies.Count;
            shell.SetStatus($"Added {installer.FileName}.{hint}" +
                (extra > 0 ? $" The download also has {extra} file(s) in Dependencies; add those separately if the app needs them." : ""));
            return component;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            MessageBox.Show(shell.Window, ex.Message, "Use download", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
    }

    private static (string, string) ReadMsi(string path)
    {
        try
        {
            var data = MsiMetadata.Read(path);
            return (data.Code, data.Version);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidDataException($"Cannot read {Path.GetFileName(path)}. {ex.Message}", ex);
        }
    }

    private T? Choose<T>(string heading, string text, IEnumerable<(T Value, string Text, string? Description)> options) where T : class
    {
        var page = new TaskDialogPage { Caption = "IntunePrepTool", Heading = heading, Text = text, AllowCancel = true };
        var buttons = new Dictionary<TaskDialogButton, T>();
        foreach (var option in options)
        {
            var button = new TaskDialogCommandLinkButton(option.Text, option.Description);
            buttons.Add(button, option.Value);
            page.Buttons.Add(button);
        }
        page.Buttons.Add(TaskDialogButton.Cancel);
        return buttons.GetValueOrDefault(TaskDialog.ShowDialog(shell.Window, page));
    }

    /// <summary>Copies a component to an app of the open package, with the source files that app needs.</summary>
    public async Task<PackageComponent?> CopyComponentAsync(PackageComponent original, AppTarget target)
    {
        var project = Session.Project;
        if (project is null || !project.Components.Contains(original)) return null;
        try
        {
            var copy = ComponentCopy.Create(original, target);
            var sources = ComponentCopy.RequiredSources(original, target);
            if (sources.Count > 0)
            {
                if (project.SourceFolderFor(original.Target) is not { } from)
                    throw new InvalidOperationException("The source folder of the original app is missing.");
                if (project.FilePath is null && !SaveAs()) return null;
                var to = project.SourceFolderFor(target) ?? PackageSources.DefaultFolder(project, target);
                string[]? imported = null;
                using var form = new ProgressForm("Copy component", $"Copying files to {project.AppName(target)}", async (progress, ct) =>
                {
                    imported = await Task.Run(() => PackageSources.ImportFiles(to, sources.Select(s => Path.Combine(from, s)).ToList(), ct, progress), ct);
                    return "Files copied.";
                });
                await shell.RunBuildAsync(form);
                if (!form.Succeeded || imported is null)
                {
                    shell.SetStatus(form.ResultText ?? "Copy stopped.");
                    return null;
                }
                ComponentCopy.MapSources(copy, sources, imported);
                project.SetSourceFolder(target, to);
            }
            project.InsertCopy(original, copy);
            shell.SetStatus(original.Target == target
                ? $"Copied {original.Title}. Change the copy as needed."
                : $"Copied {original.Title} to {project.AppName(target)}. Review the paths and settings for that app.");
            return copy;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(shell.Window, ex.Message, "Copy component", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
    }

    public void UpdateExisting()
    {
        if (!ConfirmDiscardChanges()) return;
        using var picker = new OpenFileDialog
        {
            Title = "Select the package to update",
            Filter = "IntunePrepTool package (*.iptpkg)|*.iptpkg",
            InitialDirectory = Session.Project?.FilePath is { } path ? Path.GetDirectoryName(path) : DefaultFolder()
        };
        if (picker.ShowDialog(shell.Window) != DialogResult.OK) return;
        try
        {
            using var dialog = new UpdatePackageForm(
                WaitForm.Run(shell.Window, "Opening the package", _ => PackageProjectSerializer.Load(picker.FileName)));
            if (dialog.ShowDialog(shell.Window) != DialogResult.OK || dialog.Result is not { } project) return;
            OpenCreated(project, $"Created {project.FullName}. Review the copied source files before building.");
        }
        catch (OperationCanceledException) { shell.SetStatus("Cancelled."); }
        catch (Exception ex)
        {
            MessageBox.Show(shell.Window, ex.Message, "Update existing package", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// Adds a saved package to the library: the open one, or (null) a file the user chooses. Returns true when it was added.
    /// </summary>
    public bool AddToLibrary(PackageProject? project)
    {
        const string caption = "Add to library";
        if (shell.Services.Settings.Library is not { } library)
        {
            var settings = new TaskDialogButton("Library settings");
            var page = new TaskDialogPage
            {
                Caption = caption, Heading = "Choose or create a library first", Text = "Use a folder on this PC or a network share.",
                Icon = TaskDialogIcon.Information, Buttons = { settings, TaskDialogButton.Cancel }
            };
            if (TaskDialog.ShowDialog(shell.Window, page) == settings) shell.Commands.Execute(AppCommandId.LibrarySettings);
            return false;
        }
        if (!EnsureEditing(library, caption)) return false;
        try
        {
            if (project is not null)
            {
                // The library gets what is on disk, so that has to be what the user sees.
                if (project.IsDirty || project.FilePath is null)
                {
                    var save = new TaskDialogButton("Save and continue");
                    var page = new TaskDialogPage
                    {
                        Caption = caption, Heading = $"Save {project.FullName} first?", Text = "The library gets the saved package.",
                        Buttons = { save, TaskDialogButton.Cancel }, DefaultButton = save
                    };
                    if (TaskDialog.ShowDialog(shell.Window, page) != save || !Save() || project.IsDirty || project.FilePath is null) return false;
                }
            }
            else
            {
                using var picker = new OpenFileDialog
                {
                    Title = "Select the package to add",
                    Filter = "IntunePrepTool package (*.iptpkg)|*.iptpkg",
                    InitialDirectory = Session.Project?.FilePath is { } path ? Path.GetDirectoryName(path) : DefaultFolder()
                };
                if (picker.ShowDialog(shell.Window) != DialogResult.OK) return false;
                // The open package can have changes that are not in the file yet.
                if (Session.Project is { IsDirty: true, FilePath: { } open } && string.Equals(Path.GetFullPath(open), Path.GetFullPath(picker.FileName), StringComparison.OrdinalIgnoreCase))
                    return AddToLibrary(Session.Project);
                project = WaitForm.Run(shell.Window, "Opening the package", _ => PackageProjectSerializer.Load(picker.FileName));
            }
            var package = project;
            var problems = WaitForm.Run(shell.Window, "Checking the package", _ => LibraryPackages.Problems(package));
            if (problems.Count > 0)
            {
                MessageBox.Show(shell.Window, $"{package.FullName} is not complete yet.\n\n" + string.Join('\n', problems.Take(8)) +
                    (problems.Count > 8 ? $"\n… and {problems.Count - 8} more" : ""), caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            if (FindBuildTool() is null && !WaitForm.Run(shell.Window, "Checking the last build", token => LibraryPackages.HasCurrentBuilds(package, token)) && !HasBuildTool(caption)) return false;
            var snapshot = WaitForm.Run(shell.Window, "Opening the library", _ => LibraryStore.Open(library.Folder, library.LibraryId, library.Mode));
            var tool = BuildTool;
            using var dialog = new AddToLibraryForm(library, snapshot, package, shell.Services.Customers.GetAll().Select(c => c.Name),
                shell.Services.Library.For(library), tool);
            if (dialog.ShowDialog(shell.Window) != DialogResult.OK) return false;
            shell.SetStatus(string.Join(" ", [$"Added {package.FullName} to the library, with its .intunewin, detection script and documentation.", .. tool.Notes]));
            return true;
        }
        catch (OperationCanceledException) { shell.SetStatus("Cancelled."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            MessageBox.Show(shell.Window, ex.Message, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return false;
    }

    /// <summary>A shared library has one editor at a time. A library on this PC needs no session.</summary>
    private bool EnsureEditing(LibraryLocation library, string caption)
    {
        var editing = shell.Services.Library;
        if (library.Mode == LibraryMode.Local || editing.CanSave(library)) return true;
        // From a window of its own, such as Promote, or from the main window.
        IWin32Window owner = Form.ActiveForm ?? (IWin32Window)shell.Window;
        var edit = new TaskDialogButton("Edit library");
        var page = new TaskDialogPage
        {
            Caption = caption, Heading = "Edit the shared library?",
            Text = "One person can edit a shared library at a time. Others can still read it. Choose Release in the Package Library when you are done.",
            Buttons = { edit, TaskDialogButton.Cancel }, DefaultButton = edit
        };
        if (TaskDialog.ShowDialog(owner, page) != edit) return false;
        try
        {
            WaitForm.Run(owner, "Opening the library for editing", _ => editing.Start(library));
            return true;
        }
        catch (OperationCanceledException) { shell.SetStatus("Cancelled."); }
        catch (LibraryStorageException ex)
        {
            MessageBox.Show(owner, ex.Message, caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        return false;
    }

    /// <summary>Groups for Test and Production of a package in the library. Returns true when something was saved.</summary>
    public bool ChooseGroups(LibrarySnapshot library, LibraryEntry entry) => WithApps(library, entry, "Targets & groups", (location, apps) =>
    {
        using var form = new PackageTargetsForm(location, library, entry, apps, shell.Services.Library, ConnectAsync);
        form.ShowDialog(shell.Window);
        return form.Changed;
    });

    /// <summary>Which version is assigned in each tenant. Returns true when a reading was saved.</summary>
    public bool ShowVersions(LibrarySnapshot library, LibraryEntry entry) => WithApps(library, entry, "Versions in tenants", (location, apps) =>
    {
        using var form = new PackageStatusForm(location, library, entry, apps, shell.Services.Library, ConnectAsync);
        form.ShowDialog(shell.Window);
        return form.Changed;
    });

    /// <summary>The recorded rollouts of a package. Never changes anything.</summary>
    public bool ShowHistory(LibrarySnapshot library, LibraryEntry entry)
    {
        if (shell.Services.Settings.Library is not { } location || location.LibraryId != library.LibraryId) return false;
        using var form = new PackageHistoryForm(location, library, entry);
        form.ShowDialog(shell.Window);
        return false;
    }

    /// <summary>Gives a version to Test or Production in a zone: a proposal, and a rollout per tenant that the user confirms. Returns true when
    /// something was saved in the library.</summary>
    public bool Promote(LibrarySnapshot library, LibraryEntry entry, Guid versionId)
    {
        if (shell.Services.Settings.Library is not { } location || location.LibraryId != library.LibraryId) return false;
        var access = new RolloutAccess(location, () => shell.Services.Library.For(location), () => EnsureEditing(location, "Promote"),
            (snapshot, version) => new LibraryBuild(snapshot, version, shell.Services.Customers, FindBuildTool() is { } tool ? new IntuneWinBuilder(tool) : null), ConnectToChangeAsync);
        using var form = new PromoteForm(library, entry, versionId, ConnectAsync, access);
        form.ShowDialog(shell.Window);
        return form.Changed;
    }

    /// <summary>Shows the files of a version in Explorer.</summary>
    public void OpenVersionFolder(LibrarySnapshot library, Guid versionId)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LibraryStore.VersionFolder(library.Folder, versionId)) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { shell.SetStatus($"Could not open folder. {ex.Message}"); }
    }

    /// <summary>Opens the documentation of a version in Word, or whatever this PC uses for it.</summary>
    public void OpenVersionDocument(string file)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { shell.SetStatus($"Could not open the documentation. {ex.Message}"); }
    }

    /// <summary>Removes a version or the whole package from the library, after the user chose which. Returns true when something was removed.</summary>
    public bool RemoveFromLibrary(LibrarySnapshot library, LibraryEntry entry, Guid versionId)
    {
        const string caption = "Remove from library";
        if (shell.Services.Settings.Library is not { } location || location.LibraryId != library.LibraryId) return false;
        var versions = library.Versions.Where(v => v.PackageId == entry.PackageId).ToArray();
        if (versions.FirstOrDefault(v => v.VersionId == versionId) is not { } version || !EnsureEditing(location, caption)) return false;
        string Where(string? number) => LibraryPackages.AssignedIn(library, entry.PackageId, number) is { Count: > 0 } tenants
            ? $" Still assigned in {string.Join(", ", tenants.Take(4))}{(tenants.Count > 4 ? $" and {tenants.Count - 4} more" : "")}, according to the last reading." : "";
        var one = new TaskDialogCommandLinkButton($"Remove version {version.Version}", "The other versions and the chosen groups stay." + Where(version.Version));
        var all = new TaskDialogCommandLinkButton(versions.Length == 1 ? $"Remove {entry.Name} {version.Version}" : $"Remove {entry.Name} with all {versions.Length} versions",
            "Also removes the groups that were chosen for it." + Where(null));
        var page = new TaskDialogPage
        {
            Caption = caption, Heading = "What do you want to remove?",
            Text = "Only from the library, for everyone who uses it. Apps and assignments in Intune do not change, and your own package files stay. This cannot be undone." +
                (library.Variants.Values.Contains(entry.PackageId) ? " Variants for one organization stay in the library as packages of their own." : ""),
            Icon = TaskDialogIcon.Warning, AllowCancel = true, DefaultButton = TaskDialogButton.Cancel
        };
        if (versions.Length > 1) page.Buttons.Add(one);
        page.Buttons.Add(all);
        page.Buttons.Add(TaskDialogButton.Cancel);
        var answer = TaskDialog.ShowDialog(shell.Window, page);
        if (answer != one && answer != all) return false;
        try
        {
            var writer = shell.Services.Library.For(location);
            WaitForm.Run(shell.Window, "Removing from the library", _ => LibraryPackages.Remove(location, entry.PackageId, answer == one ? versionId : null, writer));
            shell.SetStatus($"Removed {entry.Name}{(answer == one || versions.Length == 1 ? " " + version.Version : "")} from the library. Nothing changed in Intune.");
            return true;
        }
        catch (OperationCanceledException) { shell.SetStatus("Cancelled."); return true; } // it can have been removed already
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            MessageBox.Show(shell.Window, ex.Message, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return false;
    }

    /// <summary>For a version that was added without: its .intunewin files, detection scripts and documentation. Returns true when they are there now.</summary>
    public async Task<bool> CreateLibraryBuild(LibrarySnapshot library, Guid versionId, bool documentOnly)
    {
        var caption = documentOnly ? "Create documentation" : "Create .intunewin";
        if (shell.Services.Settings.Library is not { } location || location.LibraryId != library.LibraryId || !documentOnly && !HasBuildTool(caption) || !EnsureEditing(location, caption)) return false;
        var (tool, writer) = (BuildTool, shell.Services.Library.For(location));
        using var form = new ProgressForm(caption, documentOnly ? "Creating the documentation for the library" : "Creating the .intunewin and documentation for the library", async (progress, ct) =>
        {
            await Task.Run(() => LibraryPackages.Complete(location, versionId, tool, writer, ct, progress), ct);
            return string.Join(" ", [documentOnly ? "The documentation is in the library." : "The .intunewin, detection script and documentation are in the library.", .. tool.Notes]);
        });
        await shell.RunBuildAsync(form);
        shell.SetStatus(form.ResultText ?? "");
        return form.Succeeded;
    }

    private LibraryBuildTool BuildTool => new(FindBuildTool() is { } tool ? new IntuneWinBuilder(tool) : null, shell.Services.Customers) { Template = shell.Services.Settings.DocumentTemplate };

    private bool HasBuildTool(string caption)
    {
        if (FindBuildTool() is not null) return true;
        var open = new TaskDialogButton("Open Prerequisites");
        var answer = TaskDialog.ShowDialog(shell.Window, new TaskDialogPage
        {
            Caption = caption, Heading = "The Win32 Content Prep Tool is not installed",
            Text = "IntunePrepTool needs IntuneWinAppUtil.exe. Install it on the Prerequisites page (no administrator rights needed).",
            Icon = TaskDialogIcon.Warning, Buttons = { open, TaskDialogButton.Cancel }
        });
        if (answer == open) shell.Commands.Execute(AppCommandId.Prerequisites);
        return false;
    }

    private static string? FindBuildTool() => IntuneWinBuilder.FindTool(Core.Configuration.AppPaths.ToolsFolder,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IntunePrepTool"));

    private async Task<RolloutTenant> ConnectToChangeAsync(LibraryTenant tenant, CancellationToken ct)
    {
        var local = LocalTenant(tenant) ?? throw new InvalidOperationException("This tenant is not on this PC. Add it in Settings → Tenants.");
        var http = shell.Services.Http;
        var token = await Task.Run(() => new TenantConnection(http).AcquireTokenAsync(local, ct), ct);
        var directory = new IntuneDirectory(http, token);
        return new(directory, new IntuneUploader(http, token), await directory.ListWindowsFiltersAsync(ct), TenantProvisioner.MissingPermissions(local),
            [tenant.Name, local.Name], local.CustomPrivacyUrl);
    }

    private Tenant? LocalTenant(LibraryTenant tenant) => shell.Services.Tenants.GetAll().FirstOrDefault(t => Guid.TryParse(t.TenantId, out var id) && id == tenant.TenantId);

    private bool WithApps(LibrarySnapshot library, LibraryEntry entry, string caption, Func<LibraryLocation, IReadOnlyList<PackageAppInfo>, bool> show)
    {
        if (shell.Services.Settings.Library is not { } location || location.LibraryId != library.LibraryId) return false;
        try
        {
            var newest = LibraryVersion.NewestFirst(library.Versions.Where(v => v.PackageId == entry.PackageId)).FirstOrDefault();
            if (newest is null) return false;
            var apps = WaitForm.Run(shell.Window, "Reading the apps of the package", _ => LibraryPackages.AppList(library, newest.VersionId));
            return show(location, apps);
        }
        catch (OperationCanceledException) { shell.SetStatus("Cancelled."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            MessageBox.Show(shell.Window, ex.Message, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return false;
    }

    /// <summary>Signs in with the certificate of the tenant on this PC. Null = this PC does not have the tenant.</summary>
    private async Task<TenantDirectory?> ConnectAsync(LibraryTenant tenant, CancellationToken ct)
    {
        if (LocalTenant(tenant) is not { } local) return null;
        var http = shell.Services.Http;
        var directory = new IntuneDirectory(http, await Task.Run(() => new TenantConnection(http).AcquireTokenAsync(local, ct), ct));
        try { return new(directory, await directory.ListWindowsFiltersAsync(ct), null, local.Name, TenantProvisioner.MissingPermissions(local)); }
        catch (GraphException ex) { return new(directory, [], "Device filters could not be read: " + ex.Message, local.Name, TenantProvisioner.MissingPermissions(local)); }
    }

    private void OpenCreated(PackageProject project, string status)
    {
        Session.SetProject(project);
        if (!string.IsNullOrWhiteSpace(project.CustomerName)) Session.CustomerName = project.CustomerName;
        AddRecent(project.FilePath!);
        ProjectOpened?.Invoke(this, EventArgs.Empty);
        shell.SetStatus(status);
    }

    /// <summary>Copies a version from the library to a normal package folder and opens it. The library itself does not change.</summary>
    public void NewVersionFromLibrary(LibrarySnapshot library, Guid versionId)
    {
        if (!ConfirmDiscardChanges()) return;
        try
        {
            var original = WaitForm.Run(shell.Window, "Checking the files in the library", token => LibraryPackages.Read(library, versionId, verify: true, token));
            var folder = shell.Services.Customers.For(original.CustomerName)?.PackageFolder is { Length: > 0 } own ? own : DefaultFolder();
            using var dialog = new UpdatePackageForm(original, folder, library.Folder);
            if (dialog.ShowDialog(shell.Window) != DialogResult.OK || dialog.Result is not { } project) return;
            OpenCreated(project, $"Created {project.FullName} from the library. Choose Add to library when it is ready.");
        }
        catch (OperationCanceledException) { shell.SetStatus("Cancelled."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            MessageBox.Show(shell.Window, ex.Message, "New version from the library", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void Open()
    {
        if (!ConfirmDiscardChanges())
            return;

        using var dialog = new OpenFileDialog
        {
            Title = "Open package",
            Filter = FileFilter,
            InitialDirectory = DefaultFolder()
        };

        if (dialog.ShowDialog(shell.Window) == DialogResult.OK)
            OpenFile(dialog.FileName, confirm: false);
    }

    public void OpenFile(string path, bool confirm = true)
    {
        if (confirm && !ConfirmDiscardChanges())
            return;

        try
        {
            var project = WaitForm.Run(shell.Window, $"Opening {Path.GetFileName(path)}", _ => PackageProjectSerializer.Load(path));
            Session.SetProject(project);
            AddRecent(path);
            if (!string.IsNullOrWhiteSpace(project.CustomerName))
                Session.CustomerName = project.CustomerName;

            shell.SetStatus($"Opened {path}");
            ProjectOpened?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) { shell.SetStatus($"Opening {path} was cancelled."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            MessageBox.Show(shell.Window, $"The package could not be opened.\n\n{ex.Message}", "Open package",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);

            // A mapped drive that is not connected gives the same error: keep the package in the list then.
            if (ex is FileNotFoundException or DirectoryNotFoundException && PathProbe.Folder(Path.GetPathRoot(Path.GetFullPath(path))) == true)
            {
                shell.Services.Settings.RecentPackages.Remove(path);
                shell.Services.Settings.Save();
            }
        }
    }

    public bool Save()
    {
        var project = Session.Project;
        if (project is null)
            return false;

        return string.IsNullOrEmpty(project.FilePath) ? SaveAs() : SaveTo(project, project.FilePath);
    }

    public bool SaveAs()
    {
        var project = Session.Project;
        if (project is null)
            return false;

        using var dialog = new SaveFileDialog
        {
            Title = "Save package",
            Filter = FileFilter,
            DefaultExt = PackageProject.FileExtension,
            AddExtension = true,
            FileName = SafeFileName($"{project.Name} {project.Version}") + PackageProject.FileExtension,
            InitialDirectory = string.IsNullOrEmpty(project.FilePath) ? DefaultFolder() : Path.GetDirectoryName(project.FilePath)
        };

        return dialog.ShowDialog(shell.Window) == DialogResult.OK && SaveTo(project, dialog.FileName);
    }

    public void Close()
    {
        if (ConfirmDiscardChanges())
            Session.SetProject(null);
    }

    /// <summary>Returns false when the user cancels. Saves first when the user chooses Yes.</summary>
    public bool ConfirmDiscardChanges()
    {
        var project = Session.Project;
        if (project is null || !project.IsDirty)
            return true;

        var save = new TaskDialogButton("Save");
        var discard = new TaskDialogButton("Don't save");
        var page = new TaskDialogPage
        {
            Caption = "IntunePrepTool",
            Heading = $"Save changes to {project.FullName}?",
            Text = "Your changes will be lost if you don't save them.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { save, discard, TaskDialogButton.Cancel },
            DefaultButton = save
        };

        var answer = TaskDialog.ShowDialog(shell.Window, page);
        if (answer == save) return Save();
        return answer == discard;
    }

    private bool SaveTo(PackageProject project, string path)
    {
        try
        {
            project.ModifiedUtc = DateTime.UtcNow;
            var content = PackageProjectSerializer.Serialize(project);
            WaitForm.Run(shell.Window, $"Saving {Path.GetFileName(path)}", token => PackageProjectSerializer.Write(content, path, token));
            project.MarkSaved(path);
            AddRecent(path);
            shell.SetStatus($"Saved {path}");
            return true;
        }
        catch (OperationCanceledException)
        {
            shell.SetStatus($"Saving {path} was cancelled. Your changes are still open in IntunePrepTool.");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(shell.Window, $"The package could not be saved.\n\n{ex.Message}", "Save package",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    private void AddRecent(string path)
    {
        shell.Services.Settings.AddRecent(path);
        shell.Services.Settings.Save();
    }

    /// <summary>The active customer's package folder (created when missing), otherwise Documents.</summary>
    private string DefaultFolder()
    {
        var customer = shell.Services.Customers.For(Session.CustomerName);
        if (customer is not null && customer.PackageFolder.Length > 0)
        {
            try
            {
                WaitForm.Run(shell.Window, $"Opening the package folder of {customer.Name}", _ => customer.EnsureFolders());
                return customer.PackageFolder;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // share offline or no access: fall back to Documents
            }
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    private static string SafeFileName(string name) =>
        string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
}
