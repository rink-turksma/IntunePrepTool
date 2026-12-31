using System.Diagnostics;
using System.Reflection;
using IntunePrepTool.App.Commands;
using IntunePrepTool.App.UI;
using IntunePrepTool.App.Views;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.App.Shell;

/// <summary>
/// Main window: navigation pane on the left, page header + content on the right, status bar at the bottom.
/// Every navigation item and button runs a command from the <see cref="CommandRegistry"/>.
/// </summary>
internal sealed class MainForm : Form, IShell
{
    private const string Website = "https://intunepreptool.com";
    private const string GitHubUrl = "https://github.com/rink-turksma/IntunePrepTool";

    private readonly NavigationPane _nav;
    // Buffer the complete page including native child windows while navigation replaces the view.
    private sealed class PagePanel : Panel
    {
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x02000000; // WS_EX_COMPOSITED
                return parameters;
            }
        }
    }

    private readonly Panel _content = new PagePanel { Dock = DockStyle.Fill, BackColor = Theme.Canvas };
    private readonly Panel _host = new() { Dock = DockStyle.Fill, BackColor = Theme.Canvas, Padding = new Padding(Theme.PagePaddingX, S(4), Theme.PagePaddingX, S(20)) };
    private readonly Label _title = new() { AutoSize = false, AutoEllipsis = true, Font = Theme.Title, ForeColor = Theme.Text, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly Label _subtitle = new() { AutoSize = false, AutoEllipsis = true, Font = Theme.Body, ForeColor = Theme.TextSecondary, BackColor = Color.Transparent, UseMnemonic = false };
    private readonly FlowLayoutPanel _headerActions = new() { AutoSize = false, Height = S(40), WrapContents = false, BackColor = Color.Transparent };
    private readonly Panel _header = new() { Dock = DockStyle.Top, Height = S(96), BackColor = Theme.Canvas };
    private readonly StatusBar _status = new();

    private readonly PackageController _packages;
    private readonly DraftKeeper _drafts;
    private AppView? _currentView;
    private PackageEditorView? _editorView;

    public MainForm(AppServices services)
    {
        Services = services;
        Commands = CommandDefinitions.CreateRegistry();
        _packages = new PackageController(this);
        _nav = new NavigationPane($"Version {AppVersion}");
        _drafts = new DraftKeeper(services.Session, new Core.Persistence.DraftStore(Core.Configuration.AppPaths.DraftFolder), text => SetStatus(text));

        InitializeLayout();
        RegisterCommands();
        _nav.SetItems(CreateNavigation());

        Commands.NotImplemented += command => ShowView(new ComingSoonView(this, command));
        services.Session.ProjectChanged += (_, _) => OnSessionChanged();
        services.Session.CustomerChanged += (_, _) => OnSessionChanged();
        services.Prerequisites.StatusChanged += (_, _) => OnPrerequisitesChanged();
        services.Prerequisites.BusyChanged += (_, _) => OnPrerequisitesChanged();
        _packages.ProjectOpened += (_, _) => ShowPackageEditor();
        _packages.UninstallUpdated += exe =>
        {
            if (!ReferenceEquals(_currentView, _editorView) || _editorView == null) ShowPackageEditor();
            _editorView?.RefreshExe(exe);
        };

        OnSessionChanged();
        ShowView(new HomeView(this, _packages));
        SetStatus("Ready");
    }

    public AppServices Services { get; }
    public CommandRegistry Commands { get; }
    public IWin32Window Window => this;

    public static string AppVersion =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? Application.ProductVersion;

    private void InitializeLayout()
    {
        Text = "IntunePrepTool";
        Icon = Theme.AppIcon;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        StartPosition = FormStartPosition.CenterScreen;
        // Fit smaller laptop screens (e.g. 1366x768) as well as large monitors.
        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, S(1600), S(900));
        Size = new Size(Math.Min(S(1400), workArea.Width - S(40)), Math.Min(S(880), workArea.Height - S(40)));
        MinimumSize = new Size(Math.Min(S(1080), workArea.Width - S(40)), Math.Min(S(680), workArea.Height - S(40)));
        // Too little room for the normal size, such as a laptop at 150%: use all of it.
        if (workArea.Width < S(1400) || workArea.Height < S(800)) WindowState = FormWindowState.Maximized;
        KeyPreview = true;

        // Page header: title left, actions right, and the subtitle below them over the whole width.
        // Placed by hand: a table let the subtitle wrap to a second line that did not fit.
        _header.Controls.AddRange([_title, _subtitle, _headerActions]);
        _header.Layout += (_, _) => LayoutHeader();

        _content.Controls.Add(_host);
        _content.Controls.Add(_header);
        _content.Controls.Add(_status);

        Controls.Add(_content);
        Controls.Add(_nav);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.StyleTitleBar(this, Theme.Canvas, Theme.Text, Theme.Border);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        if (Services.Settings.CheckPrerequisitesAtStartup || !Services.Settings.PrerequisitesIntroShown)
            _ = Services.Prerequisites.CheckAllAsync();
        if (Services.Settings.CheckPrerequisitesAtStartup)
            _ = Services.CheckForUpdateAsync(AppVersion);
        // AI clients start a copy in a fixed place: a newer version replaces it here.
        _ = Task.Run(() =>
        {
            try { new Core.Ai.AiServerCopy(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.ProcessPath ?? "").RefreshWhenUsed(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CrashReporter.Log(ex, "Copy for AI clients"); }
        });

        // First start: open the prerequisites screen so the user can set up the tools in one go.
        if (!Services.Settings.PrerequisitesIntroShown)
            ShowPrerequisites();

        BeginInvoke(() =>
        {
            if (Services.Session.HasProject || _drafts.OfferRecovery(this) is not { } project) return;
            if (!string.IsNullOrWhiteSpace(project.CustomerName)) Services.Session.CustomerName = project.CustomerName;
            ShowPackageEditor();
        });
    }

    private IEnumerable<NavItem> CreateNavigation()
    {
        bool HasProject() => Services.Session.HasProject;

        yield return new NavItem { Key = "home", Text = "Home", Glyph = Icons.Home, Click = () => Commands.Execute(AppCommandId.Home) };
        yield return new NavItem { Key = "package-library", Text = "Package Library", Glyph = Icons.Library, Click = () => Commands.Execute(AppCommandId.PackageLibrary) };
        yield return new NavItem { Key = "new", Text = "New package", Glyph = Icons.Add, Click = () => Commands.Execute(AppCommandId.NewPackageWizard) };
        yield return new NavItem { Key = "update", Text = "Update existing package", Glyph = Icons.Refresh, Click = () => Commands.Execute(AppCommandId.UpdateExistingPackage) };
        yield return new NavItem { Key = "editor", Text = "Package editor", Glyph = Icons.Package, Click = () => Commands.Execute(AppCommandId.PackageEditor), IsEnabled = HasProject };

        yield return new NavItem { Key = "build", Text = "Build & test", Glyph = Icons.Play, Section = "Package", Click = () => ShowHub(HubView.Build) };
        yield return new NavItem { Key = "upload", Text = "Upload", Glyph = Icons.Upload, Section = "Package", Click = () => ShowHub(HubView.Upload) };

        yield return new NavItem { Key = "download", Text = "Download", Glyph = Icons.Download, Section = "Sources", Click = () => ShowHub(HubView.Download) };
        yield return new NavItem { Key = "tools", Text = "Tools", Glyph = Icons.Wrench, Section = "Sources", Click = () => ShowHub(HubView.Tools) };

        yield return new NavItem
        {
            Key = "prerequisites", Text = "Prerequisites", Glyph = Icons.Shield, Section = "Settings",
            Click = () => Commands.Execute(AppCommandId.Prerequisites),
            Badge = () =>
            {
                var summary = Services.Prerequisites.Summary;
                var count = Services.Prerequisites.RecommendedActions.Count;
                return count == 0 ? null : (count, summary.MissingRequired > 0 ? Theme.Danger : Color.FromArgb(0xC2, 0x7A, 0x00));
            }
        };
        yield return new NavItem { Key = "customers", Text = "Organizations / Customers", Glyph = Icons.People, Section = "Settings", Click = () => Commands.Execute(AppCommandId.Customers) };
        yield return new NavItem { Key = "tenants", Text = "Tenants", Glyph = Icons.Cloud, Section = "Settings", Click = () => Commands.Execute(AppCommandId.Tenants) };
        yield return new NavItem { Key = "tenant-zones", Text = "Tenant zones", Glyph = Icons.Globe, Section = "Settings", Click = () => Commands.Execute(AppCommandId.TenantZones) };
        yield return new NavItem { Key = "library-settings", Text = "Library", Glyph = Icons.Library, Section = "Settings", Click = () => Commands.Execute(AppCommandId.LibrarySettings) };
        yield return new NavItem { Key = "templates", Text = "Templates", Glyph = Icons.Document, Section = "Settings", Click = () => Commands.Execute(AppCommandId.Templates) };
        yield return new NavItem { Key = "ai-skills", Text = "AI: skills & MCP", Glyph = Icons.Link, Section = "Settings", Click = () => Commands.Execute(AppCommandId.AiSkills) };
        yield return new NavItem { Key = "appearance", Text = "Appearance", Glyph = Icons.Palette, Section = "Settings", Click = () => Commands.Execute(AppCommandId.Appearance) };

        yield return new NavItem { Key = "help", Text = "Help", Glyph = Icons.Help, Footer = true, Click = () => ShowHub(HubView.Help) };
    }

    private void RegisterCommands()
    {
        var session = Services.Session;
        bool HasProject() => session.HasProject;

        // Start
        Commands.Handle(AppCommandId.Home, () => ShowView(new HomeView(this, _packages)));
        Commands.Handle(AppCommandId.PackageLibrary, () => ShowView(new PackageLibraryView(Services.Settings.Library,
            () => Commands.Execute(AppCommandId.LibrarySettings), add: () => _packages.AddToLibrary(null), newVersion: _packages.NewVersionFromLibrary, editing: Services.Library, groups: _packages.ChooseGroups, status: _packages.ShowVersions, promote: _packages.Promote,
            openFolder: _packages.OpenVersionFolder, createBuild: _packages.CreateLibraryBuild, openDocument: _packages.OpenVersionDocument, remove: _packages.RemoveFromLibrary, history: _packages.ShowHistory)
            {
                AskReason = holder => TakeOverForm.Ask(this, holder)
            }));
        Commands.Handle(AppCommandId.Reload, Reload);
        Commands.Handle(AppCommandId.Exit, Close);

        // Package
        Commands.Handle(AppCommandId.NewPackageWizard, _packages.NewWithWizard);
        Commands.Handle(AppCommandId.UpdateExistingPackage, _packages.UpdateExisting);
        Commands.Handle(AppCommandId.OpenPackage, _packages.Open);
        Commands.Handle(AppCommandId.SavePackage, () => _packages.Save(), HasProject);
        Commands.Handle(AppCommandId.SavePackageAs, () => _packages.SaveAs(), HasProject);
        Commands.Handle(AppCommandId.ClosePackage, CloseProject, HasProject);
        Commands.Handle(AppCommandId.PackageEditor, ShowPackageEditor, HasProject);
        Commands.Handle(AppCommandId.AddToLibrary, () => _packages.AddToLibrary(session.Project), HasProject);
        Commands.Handle(AppCommandId.AddExistingToLibrary, () =>
        {
            if (_packages.AddToLibrary(null)) Commands.Execute(AppCommandId.PackageLibrary);
        });

        // Build commands need an open package.
        Commands.Handle(AppCommandId.GenerateScripts, _packages.GenerateScripts, HasProject);
        Commands.Handle(AppCommandId.TestInstall, () => _packages.TestPackage(false), HasProject);
        Commands.Handle(AppCommandId.TestUninstall, () => _packages.TestPackage(true), HasProject);
        Commands.Handle(AppCommandId.CreateIntunewin, _packages.CreateIntuneWin, HasProject);
        Commands.Handle(AppCommandId.UploadToIntune, _packages.UploadToIntune, HasProject);
        Commands.Handle(AppCommandId.UploadExistingIntunewin, _packages.UploadExisting);
        Commands.Handle(AppCommandId.ChangeAssignments, _packages.ChangeAssignments);
        Commands.Handle(AppCommandId.OpenPackageFolder, _packages.OpenPackageFolder, HasProject);
        Commands.Handle(AppCommandId.OpenGeneratedSource, () => _packages.OpenBuildFolders(false), HasProject);
        Commands.Handle(AppCommandId.OpenBuildOutput, () => _packages.OpenBuildFolders(true), HasProject);
        Commands.Handle(AppCommandId.CreateDocumentation, _packages.CreateDocumentation, HasProject);

        // Settings
        Commands.Handle(AppCommandId.Prerequisites, ShowPrerequisites);
        Commands.Handle(AppCommandId.TenantZones, () => ShowView(new TenantZonesView(Services.Settings.Library, Services.Library,
            Services.Tenants.GetAll, Services.Customers.GetAll, () => Commands.Execute(AppCommandId.LibrarySettings))));
        Commands.Handle(AppCommandId.LibrarySettings, () => ShowView(new LibrarySettingsView(Services.Settings)));
        Commands.Handle(AppCommandId.Templates, () => ShowView(new TemplatesView(this)));
        Commands.Handle(AppCommandId.AiSkills, () => ShowView(new AiSkillsView()));
        Commands.Handle(AppCommandId.Appearance, () => ShowView(new AppearanceView(this)));
        Commands.Handle(AppCommandId.Customers, () => ShowView(new CustomersView(this)));
        Commands.Handle(AppCommandId.Tenants, () => ShowView(new TenantsView(this)));
        Commands.Handle(AppCommandId.OpenMsiWithOrca, () => OrcaLauncher.Open(this));
        Commands.Handle(AppCommandId.FindUninstallStrings, () => _packages.FindUninstallStrings());
        Commands.Handle(AppCommandId.CaptureRegistry, () =>
        {
            var project = session.Project;
            using var capture = new RegistryCaptureForm(project) { RequestSave = _packages.Save, OfferSandbox = true };
            var answer = capture.ShowDialog(this);
            if (capture.UseSandbox) { Commands.Execute(AppCommandId.CaptureInSandbox); return; }
            if (answer != DialogResult.OK || project == null) return;
            PackageComponent? selected = null;
            if (capture.FileEntries.Count > 0)
            {
                var files = (Core.Packaging.Components.FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, capture.FileTarget);
                files.Items.AddRange(capture.FileEntries);
                selected = files;
            }
            if (capture.Entries.Count > 0)
            {
                var registry = (Core.Packaging.Components.RegistryComponent)project.AddComponent(ComponentKind.Registry, capture.ResultTarget);
                registry.Entries.AddRange(capture.Entries);
                selected = registry;
            }
            if (selected == null) return;
            project.MarkDirty();
            ShowPackageEditor();
            _editorView?.Select(selected);
            SetStatus($"Added {capture.Entries.Count} registry and {capture.FileEntries.Count} file/folder actions. Review and save the package.");
        });
        Commands.Handle(AppCommandId.CaptureInSandbox, () => _packages.CaptureInSandbox(component =>
        {
            ShowPackageEditor();
            _editorView?.Select(component);
        }), HasProject);
        Commands.Handle(AppCommandId.SearchWinget, () => SearchCatalog(Core.Packaging.CatalogSource.Winget));
        Commands.Handle(AppCommandId.SearchChocolatey, () => SearchCatalog(Core.Packaging.CatalogSource.Chocolatey));
        Commands.Handle(AppCommandId.DownloadFromWinget, () => DownloadFrom(CatalogSource.Winget));
        Commands.Handle(AppCommandId.DownloadFromMsStore, () => DownloadFrom(CatalogSource.Store));
        Commands.Handle(AppCommandId.WingetRemediation, () =>
        {
            using var form = new WingetRemediationForm();
            form.ShowDialog(this);
        });

        // Help
        Commands.Handle(AppCommandId.HelpBasicSetup, () => OpenUrl($"{Website}/how-to/basic-setup/"));
        Commands.Handle(AppCommandId.HelpBuildingBlocks, () => OpenUrl($"{Website}/how-to/building-blocks/"));
        Commands.Handle(AppCommandId.HelpGitHub, () => OpenUrl(GitHubUrl));
        Commands.Handle(AppCommandId.HelpReleaseNotes, () => OpenUrl(Services.Update?.Url ?? Core.Updates.UpdateCheck.ReleasesPage));
        Commands.Handle(AppCommandId.About, ShowAbout);
    }

    private void DownloadFrom(CatalogSource source)
    {
        var name = Services.Session.Project?.CustomerName ?? Services.Session.CustomerName;
        var root = Services.Customers.For(name)?.DownloadFolder;
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        using var picker = new PackageSearchForm(source, false, "", root);
        picker.SetUseDownloadText(Services.Session.HasProject ? "Add to package…" : "New package…");
        if (picker.ShowDialog(this) != DialogResult.OK || picker.DownloadFolder is not { } folder) return;
        if (_packages.UseDownload(folder) is not { } component) return;
        ShowPackageEditor();
        _editorView?.Select(component);
    }

    private void SearchCatalog(Core.Packaging.CatalogSource source)
    {
        using var search = new PackageSearchForm(source, false);
        search.ShowDialog(this);
    }

    public void ShowView(AppView view)
    {
        if (ReferenceEquals(view, _currentView))
            return;

        _currentView?.OnDeactivated();
        _host.SuspendLayout();
        try { ReplaceView(view); }
        finally { _host.ResumeLayout(); } // also after an error, or every next page would keep its start size
        view.OnActivated();
        RefreshHeader();
    }

    private void ReplaceView(AppView view)
    {
        if (_currentView is not null)
        {
            _host.Controls.Remove(_currentView);
            if (!ReferenceEquals(_currentView, _editorView))
            {
                _currentView.Dispose();
            }
            else if (!Services.Session.HasProject)
            {
                _editorView?.Dispose();
                _editorView = null;
            }
        }

        _currentView = view;
        _host.Controls.Add(view);
    }

    public void RefreshHeader()
    {
        if (_currentView is null) return;

        _title.Text = _currentView.Title;
        _subtitle.Text = _currentView.Subtitle;
        _subtitle.Visible = _subtitle.Text.Length > 0;

        _headerActions.SuspendLayout();
        foreach (var c in _headerActions.Controls.Cast<Control>().ToList()) c.Dispose();
        _headerActions.Controls.Clear();
        foreach (var action in _currentView.CreateHeaderActions())
        {
            action.Margin = new Padding(S(8), 0, 0, 0);
            action.SizeChanged += (_, _) => UpdateHeaderActionsWidth();
            action.VisibleChanged += (_, _) => UpdateHeaderActionsWidth();
            _headerActions.Controls.Add(action);
        }
        _headerActions.ResumeLayout();
        UpdateHeaderActionsWidth();

        _nav.SelectedKey = _currentView.NavKey;
        _nav.Invalidate();
    }

    /// <summary>Sizes the action area to its buttons.</summary>
    private void UpdateHeaderActionsWidth()
    {
        _headerActions.Width = _headerActions.Controls.Cast<Control>().Where(c => c.Visible).Sum(c => c.Width + c.Margin.Horizontal);
        _header.PerformLayout();
    }

    private void LayoutHeader()
    {
        var left = Theme.PagePaddingX;
        var right = Math.Max(left, _header.Width - Theme.PagePaddingX);
        _headerActions.Location = new Point(right - _headerActions.Width, Math.Min(S(32), S(30) + _title.PreferredHeight - S(36)));
        _title.Bounds = new Rectangle(left, S(26), Math.Max(0, _headerActions.Left - S(12) - left), _title.PreferredHeight);
        _subtitle.Bounds = new Rectangle(left + 1, _title.Bottom + S(4), Math.Max(0, right - left), _subtitle.PreferredHeight);
    }

    private void ShowHub(Func<IShell, HubView> factory) => ShowView(factory(this));

    /// <summary>The editor is kept alive so the selected component survives switching screens.</summary>
    private void ShowPackageEditor()
    {
        if (Services.Session.Project is null)
            return;

        _editorView ??= new PackageEditorView(this, _packages);
        ShowView(_editorView);
    }

    private void ShowPrerequisites()
    {
        if (_currentView is PrerequisitesView) return;
        ShowView(new PrerequisitesView(this));
    }

    private void CloseProject()
    {
        _packages.Close();
        if (!Services.Session.HasProject && ReferenceEquals(_currentView, _editorView))
            ShowView(new HomeView(this, _packages));
    }

    public void SetStatus(string text, bool busy = false) => _status.SetText(text, busy);

    private void OnSessionChanged()
    {
        var session = Services.Session;
        var project = session.Project;

        Text = project is null
            ? "IntunePrepTool"
            : $"{project.FullName}{(project.IsDirty ? " •" : string.Empty)} — IntunePrepTool";

        if (project is null)
            _status.Package.Set("No package open", Theme.TextSecondary, Theme.NeutralSubtle, Icons.Package);
        else
            _status.Package.Set($"{project.FullName}{(project.IsDirty ? " •" : string.Empty)}   {project.LayoutDescription}", Theme.Accent, Theme.AccentSubtle, Icons.Package);

        _status.Customer.Set(session.CustomerName ?? Core.Customers.Customer.AllName, Theme.TextSecondary, Theme.NeutralSubtle, Icons.People);

        if (project is null && _editorView is not null && !ReferenceEquals(_currentView, _editorView))
        {
            _editorView.Dispose();
            _editorView = null;
        }

        if (_currentView is not null)
        {
            _title.Text = _currentView.Title;
            _subtitle.Text = _currentView.Subtitle;
        }
        _nav.Invalidate();
    }

    private void OnPrerequisitesChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            _nav.Invalidate();
            var service = Services.Prerequisites;
            if (service.IsBusy)
            {
                SetStatus("Checking prerequisites...", busy: true);
            }
            else if (service.LastCheckedUtc is not null)
            {
                var summary = service.Summary;
                SetStatus(summary.MissingRequired > 0
                    ? $"{summary.MissingRequired} required prerequisite(s) missing — open Prerequisites to install."
                    : summary.ActionCount > 0 ? $"Prerequisites: {summary.ActionCount} update(s) or recommended item(s) available." : "Ready");
            }
        });
    }

    private void Reload()
    {
        var current = _currentView;
        if (current is HomeView)
            ShowView(new HomeView(this, _packages));
        else
            current?.OnActivated();
        _ = Services.Prerequisites.CheckAllAsync();
        SetStatus("Reloaded");
    }

    private void ShowAbout()
    {
        var page = new TaskDialogPage
        {
            Caption = "About IntunePrepTool",
            Heading = $"IntunePrepTool {AppVersion}",
            Text = "Create Intune Win32 packages from MSI, MSIX, EXE, Winget, Chocolatey, PowerShell, scheduled tasks and Building Blocks.\n\nCreated by Rink Turksma."
                   + (Services.Update is { } update ? $"\n\nVersion {update.Version} is available. See Help > Release notes." : string.Empty),
            Icon = TaskDialogIcon.Information,
            Buttons = { TaskDialogButton.OK },
            Footnote = new TaskDialogFootnote(GitHubUrl)
        };
        TaskDialog.ShowDialog(this, page);
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"Could not open {url}\n\n{ex.Message}", "IntunePrepTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private bool _building;

    public async Task RunBuildAsync(ProgressForm progress)
    {
        if (_building) throw new InvalidOperationException("Another operation is already running.");
        _building = true;
        _nav.Enabled = _header.Enabled = false;
        var view = _currentView;
        if (view != null) view.Enabled = false;
        try
        {
            var work = progress.RunAsync();
            if (!work.IsCompleted && await Task.WhenAny(work, Task.Delay(250)) != work && !work.IsCompleted)
            {
                _host.Controls.Add(progress);
                progress.BringToFront();
            }
            await work;
        }
        finally
        {
            _host.Controls.Remove(progress);
            if (view != null) view.Enabled = true;
            _nav.Enabled = _header.Enabled = true;
            _building = false;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_building) return base.ProcessCmdKey(ref msg, keyData);
        var command = Commands.All.FirstOrDefault(c => c.ShortcutKeys != Keys.None && c.ShortcutKeys == keyData);
        if (command is not null && command.CanExecute() && command.Id != AppCommandId.Exit)
        {
            Commands.Execute(command.Id);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        // Others can edit the library at once. Without an answer this PC closes the session next time.
        Task.Run(Services.Library.Dispose).Wait(TimeSpan.FromSeconds(5));
        // Also ends a test that an AI tool started: its Windows Sandbox closes with it.
        if (Views.LocalAiServer.Running) Task.Run(Views.LocalAiServer.StopAsync).Wait(TimeSpan.FromSeconds(10));
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (_building) { e.Cancel = true; return; }
        if (e.Cancel) return;

        if (Services.Prerequisites.IsBusy &&
            MessageBox.Show(this, "An installation is still running. Close IntunePrepTool anyway?", "IntunePrepTool",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        if (!_packages.ConfirmDiscardChanges())
        {
            e.Cancel = true;
            return;
        }

        // Saved, or the user chose "Don't save".
        _drafts.Clear();
        _drafts.Dispose();
        Services.Settings.LastCustomer = Services.Session.CustomerName;
        Services.Settings.Save();
    }
}
