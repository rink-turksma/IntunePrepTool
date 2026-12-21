using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Packaging;

/// <summary>Every building block a package can be composed of.</summary>
public enum ComponentKind
{
    Msi,
    Msix,
    Exe,
    Winget,
    Chocolatey,
    PowerShellScript,
    Registry,
    Shortcut,
    FileFolder,
    ScheduledTask
}

public enum ComponentCategory
{
    Installer,
    PackageManager,
    BuildingBlock,
    Automation
}

/// <summary>Static metadata about a component type: name, supported contexts, install order.</summary>
public sealed record ComponentDescriptor(
    ComponentKind Kind,
    string DisplayName,
    string Description,
    ComponentCategory Category,
    ContextSupport Supported,
    int InstallOrder,
    string? SystemHint,
    string? UserHint,
    string? UnsupportedHint,
    IReadOnlyList<string> PlannedSettings,
    Func<PackageComponent> Factory)
{
    public bool Supports(InstallContext context) => Supported.Supports(context);

    public string? HintFor(InstallContext context) =>
        !Supports(context) ? UnsupportedHint : context == InstallContext.System ? SystemHint : UserHint;
}

/// <summary>
/// The single source of truth for which component types exist.
/// The wizard, the package editor and the "Add component" menu are all generated from this list,
/// so adding a new component type later only requires a new entry here (plus its editor and script writer).
/// </summary>
public static class ComponentCatalog
{
    private static readonly ComponentDescriptor[] Descriptors =
    [
        new(ComponentKind.Msi, "MSI", "Windows Installer package (.msi), optionally with MST transform or MSP patch.",
            ComponentCategory.Installer, ContextSupport.Both, 10,
            SystemHint: "Installed per-machine with msiexec.",
            UserHint: "Requires an MSI that supports per-user installation.",
            UnsupportedHint: null,
            ["MSI file", "MST transform (optional)", "MSP patch (optional)", "Install parameters", "Uninstall parameters / Product code", "Detection: MSI product code"],
            () => new MsiComponent()),

        new(ComponentKind.Msix, "MSIX", "Modern app package (.msix / .msixbundle / .appx).",
            ComponentCategory.Installer, ContextSupport.Both, 20,
            SystemHint: "Provisioned for all users (Add-AppxProvisionedPackage).",
            UserHint: "Installed for the signed-in user (Add-AppxPackage).",
            UnsupportedHint: null,
            ["MSIX, Appx or bundle", "Dependencies", "Detection: package family and optional minimum version"],
            () => new MsixComponent()),

        new(ComponentKind.Exe, "EXE", "Setup executable with unattended install parameters.",
            ComponentCategory.Installer, ContextSupport.Both, 30,
            SystemHint: "Runs the setup as SYSTEM.",
            UserHint: "Runs the setup as the signed-in user (per-user installers).",
            UnsupportedHint: null,
            ["EXE file", "Install parameters (run with /? helper)", "Uninstall: same EXE, other EXE or MSIEXEC", "Detection: uninstall registry key"],
            () => new ExeComponent()),

        new(ComponentKind.Winget, "Winget", "Install an app from the Winget repository.",
            ComponentCategory.PackageManager, ContextSupport.Both, 40,
            SystemHint: "winget install --scope machine.",
            UserHint: "winget install --scope user.",
            UnsupportedHint: null,
            ["Winget ID (search)", "Version (optional)", "Locale (optional)", "Source (winget / msstore)"],
            () => new WingetComponent()),

        new(ComponentKind.Chocolatey, "Chocolatey", "Install an app from the Chocolatey repository.",
            ComponentCategory.PackageManager, ContextSupport.System, 50,
            SystemHint: "choco install as SYSTEM.",
            UserHint: null,
            UnsupportedHint: "Chocolatey installs machine-wide (System context only).",
            ["Package ID (search)", "Version (optional)", "--params", "Weekly / startup update task"],
            () => new ChocolateyComponent()),

        new(ComponentKind.PowerShellScript, "PowerShell script", "Import a .ps1 or edit code for install, uninstall or both.",
            ComponentCategory.Automation, ContextSupport.Both, 60,
            SystemHint: "Runs as SYSTEM.",
            UserHint: "Runs as the signed-in user.",
            UnsupportedHint: null,
            ["Install script", "Uninstall script", "Force 64-bit PowerShell"],
            () => new PowerShellScriptComponent()),

        new(ComponentKind.ScheduledTask, "Scheduled task", "Create a scheduled task that runs PowerShell code or a program.",
            ComponentCategory.Automation, ContextSupport.Both, 100,
            SystemHint: "Machine-wide task that runs as SYSTEM or as every signed-in user.",
            UserHint: "Task for the installing user only (at logon or on a schedule).",
            UnsupportedHint: null,
            ["Task name", "PowerShell code or program", "Run as SYSTEM or signed-in users", "Trigger: startup / logon / daily / weekly", "Time and days"],
            () => new ScheduledTaskComponent()),

        new(ComponentKind.Registry, "Registry", "Add, change or remove registry keys and values.",
            ComponentCategory.BuildingBlock, ContextSupport.Both, 70,
            SystemHint: "HKEY_LOCAL_MACHINE (HKLM).",
            UserHint: "HKEY_CURRENT_USER (HKCU).",
            UnsupportedHint: null,
            ["Key path", "Value name", "Type (String, DWord, QWord, ...)", "Value", "Action: set / remove", "Import .reg file"],
            () => new RegistryComponent()),

        new(ComponentKind.Shortcut, "Shortcuts", "Create shortcuts to applications, files or web links.",
            ComponentCategory.BuildingBlock, ContextSupport.Both, 80,
            SystemHint: "Public desktop / all users Start menu.",
            UserHint: "User desktop / user Start menu.",
            UnsupportedHint: null,
            ["Name", "Target (file or URL)", "Arguments", "Icon (.ico)", "Location: Desktop / Start menu / Startup"],
            () => new ShortcutComponent()),

        new(ComponentKind.FileFolder, "File or folder", "Copy, create or remove files and folders.",
            ComponentCategory.BuildingBlock, ContextSupport.Both, 90,
            SystemHint: "Machine locations (Program Files, ProgramData, ...).",
            UserHint: "User profile locations (%APPDATA%, %LOCALAPPDATA%, ...).",
            UnsupportedHint: null,
            ["Source file / folder", "Destination", "Action: copy / create folder / remove", "Overwrite"],
            () => new FileFolderComponent()),
    ];

    /// <summary>
    /// All component types in display order. Each category is contiguous, so menus and the wizard show
    /// every category heading once. The install order is <see cref="ComponentDescriptor.InstallOrder"/>, not this order.
    /// </summary>
    public static IReadOnlyList<ComponentDescriptor> All => Descriptors;

    public static ComponentDescriptor Get(ComponentKind kind) =>
        Descriptors.FirstOrDefault(d => d.Kind == kind)
        ?? throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown component kind.");

    public static PackageComponent Create(ComponentKind kind, InstallContext context)
    {
        var descriptor = Get(kind);
        if (!descriptor.Supports(context))
            throw new InvalidOperationException($"{descriptor.DisplayName} is not supported in {context.DisplayName()} context.");

        var component = descriptor.Factory();
        component.Context = context;
        return component;
    }

    public static string DisplayName(this ComponentCategory category) => category switch
    {
        ComponentCategory.Installer => "Installers",
        ComponentCategory.PackageManager => "Package managers",
        ComponentCategory.BuildingBlock => "Building Blocks",
        ComponentCategory.Automation => "Scripts and automation",
        _ => category.ToString()
    };
}
