namespace IntunePrepTool.App.Commands;

/// <summary>Texts, shortcuts and planned-feature descriptions for all commands.</summary>
internal static class CommandDefinitions
{
    public static CommandRegistry CreateRegistry()
    {
        var r = new CommandRegistry();

        // Start
        r.Add(new(AppCommandId.Home, "&Home") { ShortcutKeys = Keys.Control | Keys.H });
        r.Add(new(AppCommandId.PackageLibrary, "Package Library"));
        r.Add(new(AppCommandId.Reload, "&Refresh / Reload") { ShortcutKeys = Keys.F5 });
        r.Add(new(AppCommandId.Exit, "E&xit") { ShortcutKeys = Keys.Alt | Keys.F4 });

        // Package
        r.Add(new(AppCommandId.NewPackageWizard, "&New package (wizard)...") { ShortcutKeys = Keys.Control | Keys.N });
        r.Add(new(AppCommandId.OpenPackage, "&Open package...") { ShortcutKeys = Keys.Control | Keys.O });
        r.Add(new(AppCommandId.SavePackage, "&Save package") { ShortcutKeys = Keys.Control | Keys.S });
        r.Add(new(AppCommandId.SavePackageAs, "Save package &as...") { ShortcutKeys = Keys.Control | Keys.Shift | Keys.S });
        r.Add(new(AppCommandId.ClosePackage, "&Close package"));
        r.Add(new(AppCommandId.PackageEditor, "Package &editor") { ShortcutKeys = Keys.F2 });
        r.Add(new(AppCommandId.UpdateExistingPackage, "&Update existing package...")
        {
            PlannedDescription = "Open an existing package, clone it to a new version folder, replace the source files and rebuild. Replaces 'Update MSI package' and 'Update EXE package' from 1.x."
        });

        r.Add(new(AppCommandId.AddToLibrary, "Add package to &library..."));
        r.Add(new(AppCommandId.AddExistingToLibrary, "Add existing package to library..."));

        // Build
        r.Add(new(AppCommandId.GenerateScripts, "&Generate install.ps1 / uninstall.ps1") { ShortcutKeys = Keys.Control | Keys.G,
            PlannedDescription = "Generate install, uninstall and detection scripts for MSI and PowerShell actions." });
        r.Add(new(AppCommandId.TestInstall, "Test &install") {
            PlannedDescription = "Review install.ps1 and run a local test with live output." });
        r.Add(new(AppCommandId.TestUninstall, "Test &uninstall") {
            PlannedDescription = "Review uninstall.ps1 and run a local test with live output." });
        r.Add(new(AppCommandId.CreateIntunewin, "Create .&intunewin file") { ShortcutKeys = Keys.Control | Keys.B,
            PlannedDescription = "Package the source folder with the Microsoft Win32 Content Prep Tool (IntuneWinAppUtil.exe)." });
        r.Add(new(AppCommandId.OpenPackageFolder, "Open package &folder") {
            PlannedDescription = "Open the package source folder of the current package in Explorer." });
        r.Add(new(AppCommandId.OpenGeneratedSource, "Open generated source"));
        r.Add(new(AppCommandId.OpenBuildOutput, "Open build output"));
        r.Add(new(AppCommandId.CreateDocumentation, "Create &documentation"));

        // Upload
        r.Add(new(AppCommandId.UploadToIntune, "&Upload package to Intune...") { ShortcutKeys = Keys.Control | Keys.U,
            PlannedDescription = "Upload the current package to one or more tenants, with logo, assignments (all users / all devices) and the option to copy assignments from the previous version." });
        r.Add(new(AppCommandId.UploadExistingIntunewin, "Upload &existing .intunewin...") {
            PlannedDescription = "Upload a .intunewin file that was created earlier (config.csv / package file of an older package)." });
        r.Add(new(AppCommandId.ChangeAssignments, "Change &assignments in Intune..."));

        // Download
        r.Add(new(AppCommandId.DownloadFromWinget, "Source from &Winget...") {
            PlannedDescription = "Search Winget and download the installer (MSI, MSIX or EXE) to the customer's download folder, then add it to a package." });
        r.Add(new(AppCommandId.DownloadFromMsStore, "From Microsoft &Store link...") {
            PlannedDescription = "Download an app using a Microsoft Store link, e.g. https://apps.microsoft.com/detail/9NKSQGP7F2NH." });

        // Tools
        r.Add(new(AppCommandId.SearchWinget, "Search &Winget") {
            PlannedDescription = "Search the Winget repository, show package details and available versions." });
        r.Add(new(AppCommandId.SearchChocolatey, "Search &Chocolatey") {
            PlannedDescription = "Search the Chocolatey repository (optionally approved packages only) and show package details." });
        r.Add(new(AppCommandId.CaptureRegistry, "Capture registry and files…"));
        r.Add(new(AppCommandId.CaptureInSandbox, "Capture settings in Windows &Sandbox…"));
        r.Add(new(AppCommandId.FindUninstallStrings, "Find &uninstall strings") {
            PlannedDescription = "Search the uninstall registry keys (64-bit and WOW6432Node) on this device for product codes and uninstall strings." });
        r.Add(new(AppCommandId.OpenMsiWithOrca, "Open MSI with &Orca...") {
            PlannedDescription = "Open an MSI file in Orca to inspect properties or create an MST transform." });
        r.Add(new(AppCommandId.WingetRemediation, "Winget &remediation (detection / remediate)...") {
            PlannedDescription = "Create detection.ps1 and remediate.ps1 for an Intune Remediation that keeps a Winget app up to date." });

        // Settings
        r.Add(new(AppCommandId.Customers, "&Organizations / Customers...") {
            PlannedDescription = "Manage customers and the default for all organizations: one folder per customer with Packages, Downloads and BuildingBlocks subfolders. Import from the 1.x config_customerinfo.csv." });
        r.Add(new(AppCommandId.Tenants, "&Tenants (App registrations)...") {
            PlannedDescription = "Add tenants with an Entra ID app registration for uploading. Authentication uses a certificate in the current user's certificate store; no secrets." });
        r.Add(new(AppCommandId.Prerequisites, "&Prerequisites...") {
            PlannedDescription = "Check and install the required tools: Winget, Chocolatey, Orca, the Win32 Content Prep Tool, required PowerShell modules and the libwebp image converter." });

        r.Add(new(AppCommandId.LibrarySettings, "Library"));
        r.Add(new(AppCommandId.TenantZones, "Tenant &zones"));
        r.Add(new(AppCommandId.Templates, "&Templates"));
        r.Add(new(AppCommandId.AiSkills, "AI: skills & MCP"));
        r.Add(new(AppCommandId.Appearance, "&Appearance"));

        // Help
        r.Add(new(AppCommandId.HelpBasicSetup, "How to: &Basic setup"));
        r.Add(new(AppCommandId.HelpBuildingBlocks, "How to: Building &Blocks"));
        r.Add(new(AppCommandId.HelpGitHub, "&GitHub repository"));
        r.Add(new(AppCommandId.HelpReleaseNotes, "&Release notes"));
        r.Add(new(AppCommandId.About, "&About IntunePrepTool"));

        return r;
    }
}
