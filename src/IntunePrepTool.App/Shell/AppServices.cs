using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Prerequisites;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Updates;

namespace IntunePrepTool.App.Shell;

/// <summary>
/// The services the UI uses. Kept as one small object (no DI container) so it is easy to follow;
/// new services (script generator, uploader, ...) are added here as they are built.
/// </summary>
internal sealed class AppServices
{
    public required AppSettings Settings { get; init; }
    public required ICustomerRepository Customers { get; init; }
    public required ITenantRepository Tenants { get; init; }
    public required AppSession Session { get; init; }
    public required HttpClient Http { get; init; }
    public required PowerShellModuleScanner Modules { get; init; }
    public required PrerequisiteService Prerequisites { get; init; }

    /// <summary>Editing session of the package library.</summary>
    public LibraryEditing Library { get; } = new();

    /// <summary>A newer IntunePrepTool, once found (see <see cref="CheckForUpdateAsync"/>).</summary>
    public AvailableUpdate? Update { get; private set; }

    public event EventHandler? UpdateFound;

    /// <summary>Runs in the background at start. No connection or no answer is no reason to bother the user.</summary>
    public async Task CheckForUpdateAsync(string currentVersion)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Update = await new UpdateCheck(Http).FindAsync(currentVersion, timeout.Token);
            if (Update is not null) UpdateFound?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
        }
    }

    public static AppServices CreateDefault()
    {
        AppPaths.EnsureCreated();
        var settings = AppSettings.Load();
        if (settings.ThemeRevision < AppSettings.CurrentThemeRevision)
        {
            settings.ThemeName = AppSettings.DefaultThemeName;
            settings.ThemeRevision = AppSettings.CurrentThemeRevision;
            try { settings.Save(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var http = Core.Net.HttpClients.Create();
        var modules = new PowerShellModuleScanner();

        var prerequisites = new PrerequisiteService(
            PrerequisiteCatalog.CreateDefault(),
            () => new PrerequisiteContext
            {
                Http = http,
                ToolsFolder = AppPaths.ToolsFolder,
                Modules = modules,
                ModuleScope = settings.ModuleScope,
                IsElevated = LocalEnvironment.IsElevated
            });

        return new AppServices
        {
            Settings = settings,
            Customers = new JsonCustomerRepository(),
            Tenants = new JsonTenantRepository(),
            Session = new AppSession { CustomerName = settings.LastCustomer },
            Http = http,
            Modules = modules,
            Prerequisites = prerequisites
        };
    }
}

/// <summary>State of the running application: the open package and the selected customer.</summary>
internal sealed class AppSession
{
    private PackageProject? _project;
    private string? _customerName;

    /// <summary>Raised when a package is opened/closed or the open package changes.</summary>
    public event EventHandler? ProjectChanged;

    /// <summary>Raised when a different package is opened or the package is closed.</summary>
    public event EventHandler? ProjectReplaced;

    public event EventHandler? CustomerChanged;

    public PackageProject? Project => _project;

    public bool HasProject => _project is not null;

    public string? CustomerName
    {
        get => _customerName;
        set
        {
            if (string.Equals(_customerName, value, StringComparison.Ordinal)) return;
            _customerName = value;
            CustomerChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetProject(PackageProject? project)
    {
        if (_project is not null)
            _project.Changed -= OnProjectChanged;

        _project = project;

        if (_project is not null)
            _project.Changed += OnProjectChanged;

        ProjectReplaced?.Invoke(this, EventArgs.Empty);
        ProjectChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnProjectChanged(object? sender, EventArgs e) => ProjectChanged?.Invoke(this, EventArgs.Empty);
}
