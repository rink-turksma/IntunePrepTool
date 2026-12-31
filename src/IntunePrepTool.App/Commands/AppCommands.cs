namespace IntunePrepTool.App.Commands;

/// <summary>Every action in the application. Menus and buttons refer to these ids, never to handlers directly.</summary>
internal enum AppCommandId
{
    // Start
    Home,
    PackageLibrary,
    Reload,
    Exit,

    // Package
    NewPackageWizard,
    OpenPackage,
    SavePackage,
    SavePackageAs,
    ClosePackage,
    PackageEditor,
    UpdateExistingPackage,
    AddToLibrary,
    AddExistingToLibrary,

    // Build
    GenerateScripts,
    TestInstall,
    TestUninstall,
    CreateIntunewin,
    OpenPackageFolder,
    OpenGeneratedSource,
    OpenBuildOutput,
    CreateDocumentation,

    // Upload
    UploadToIntune,
    UploadExistingIntunewin,
    ChangeAssignments,

    // Download
    DownloadFromWinget,
    DownloadFromMsStore,

    // Tools
    SearchWinget,
    SearchChocolatey,
    FindUninstallStrings,
    CaptureRegistry,
    CaptureInSandbox,
    OpenMsiWithOrca,
    WingetRemediation,

    // Settings
    Customers,
    Tenants,
    Prerequisites,
    LibrarySettings,
    TenantZones,
    Templates,
    AiSkills,
    Appearance,

    // Help
    HelpBasicSetup,
    HelpBuildingBlocks,
    HelpGitHub,
    HelpReleaseNotes,
    About
}

internal sealed class AppCommand(AppCommandId id, string text)
{
    public AppCommandId Id { get; } = id;
    public string Text { get; } = text;
    public Keys ShortcutKeys { get; init; }
    public string? ToolTip { get; init; }

    /// <summary>Description used on the "coming soon" screen until the feature is built.</summary>
    public string? PlannedDescription { get; init; }

    public Action? Handler { get; set; }
    public Func<bool> CanExecute { get; set; } = static () => true;

    public bool IsImplemented => Handler is not null;
}

/// <summary>
/// Registry of all commands. A feature is "switched on" by calling <see cref="Handle"/>;
/// until then the command routes to <see cref="NotImplemented"/> (a placeholder screen).
/// </summary>
internal sealed class CommandRegistry
{
    private readonly Dictionary<AppCommandId, AppCommand> _commands = [];

    public event Action<AppCommand>? NotImplemented;

    public AppCommand this[AppCommandId id] => _commands[id];

    public IEnumerable<AppCommand> All => _commands.Values;

    public void Add(AppCommand command) => _commands.Add(command.Id, command);

    public void Handle(AppCommandId id, Action handler, Func<bool>? canExecute = null)
    {
        var command = _commands[id];
        command.Handler = handler;
        if (canExecute is not null)
            command.CanExecute = canExecute;
    }

    public void SetCanExecute(AppCommandId id, Func<bool> canExecute) => _commands[id].CanExecute = canExecute;

    public bool CanExecute(AppCommandId id) => _commands[id].CanExecute();

    public void Execute(AppCommandId id)
    {
        var command = _commands[id];
        if (!command.CanExecute())
            return;

        if (command.Handler is null)
            NotImplemented?.Invoke(command);
        else
            command.Handler();
    }
}
