using System.IO.Compression;

namespace IntunePrepTool.Core.Prerequisites;

/// <summary>Everything a check or install needs. Created per check run.</summary>
public sealed class PrerequisiteContext
{
    public required HttpClient Http { get; init; }
    public required string ToolsFolder { get; init; }
    public required PowerShellModuleScanner Modules { get; init; }
    public ModuleInstallScope ModuleScope { get; init; } = ModuleInstallScope.AllUsers;
    public bool IsElevated { get; init; }

    /// <summary>Folder of IntunePrepTool 1.x, checked for tools that were installed there.</summary>
    public string LegacyInstallFolder { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IntunePrepTool");

    public NuGetFeedClient PowerShellGallery => new(Http, NuGetFeedClient.PowerShellGallery);
    public NuGetFeedClient ChocolateyFeed => new(Http, NuGetFeedClient.ChocolateyCommunity);
    public GitHubReleaseClient GitHub => new(Http);
}

public interface IPrerequisite
{
    PrerequisiteInfo Info { get; }

    /// <summary>Order in an install plan (lower first).</summary>
    int InstallOrder { get; }

    Task<PrerequisiteStatus> CheckAsync(PrerequisiteContext context, CancellationToken ct);

    /// <summary>The step that installs or updates this item; null when it cannot be installed automatically.</summary>
    InstallStep? CreateInstallStep(PrerequisiteStatus status, PrerequisiteContext context);
}

/// <summary>Helper for latest-version lookups that must never break a check (offline, rate limit, ...).</summary>
internal static class Safe
{
    public static async Task<ToolVersion?> LatestAsync(Func<CancellationToken, Task<ToolVersion?>> lookup, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            return await lookup(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException or System.Text.Json.JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static async Task DownloadAsync(HttpClient http, string url, string destination, IProgress<string> log, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".download";
        log.Report($"Downloading {url}");
        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = File.Create(temp);
            await source.CopyToAsync(target, ct).ConfigureAwait(false);
        }
        File.Move(temp, destination, overwrite: true);
        log.Report($"Saved to {destination}");
    }

    public static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
}

// ---------------------------------------------------------------------------------------------
// PowerShell modules
// ---------------------------------------------------------------------------------------------

/// <summary>A PowerShell module from the PowerShell Gallery. Always checked against the newest version.</summary>
public sealed class PowerShellModulePrerequisite(PrerequisiteInfo info, string moduleName, int installOrder = 30) : IPrerequisite
{
    public PrerequisiteInfo Info { get; } = info;
    public string ModuleName { get; } = moduleName;
    public int InstallOrder { get; } = installOrder;

    public async Task<PrerequisiteStatus> CheckAsync(PrerequisiteContext context, CancellationToken ct)
    {
        var installed = context.Modules.GetInstalled(ModuleName);
        var latest = await Safe.LatestAsync(t => context.PowerShellGallery.GetLatestVersionAsync(ModuleName, t), ct).ConfigureAwait(false);
        var highest = installed.FirstOrDefault();

        string? detail = null;
        if (highest is not null)
        {
            detail = installed.Count > 1
                ? $"{installed.Count} versions installed; IntunePrepTool uses {highest.Version} ({ScopeText(highest.Scope)})."
                : $"Installed for {ScopeText(highest.Scope)}.";
        }

        return PrerequisiteStatus.From(highest?.Version, latest, highest?.Path, latest is null && highest is not null
            ? "Could not reach the PowerShell Gallery to check for a newer version."
            : detail);
    }

    /// <summary>Modules are installed together in one step by the planner (see <see cref="PrerequisiteService"/>).</summary>
    public InstallStep? CreateInstallStep(PrerequisiteStatus status, PrerequisiteContext context) => null;

    private static string ScopeText(ModuleInstallScope scope) => scope == ModuleInstallScope.AllUsers ? "all users" : "the current user";
}

// ---------------------------------------------------------------------------------------------
// Tools
// ---------------------------------------------------------------------------------------------

/// <summary>Microsoft Win32 Content Prep Tool (IntuneWinAppUtil.exe), kept in the IntunePrepTool tools folder.</summary>
public sealed class ContentPrepToolPrerequisite : IPrerequisite
{
    private const string Owner = "microsoft";
    private const string Repo = "Microsoft-Win32-Content-Prep-Tool";

    public PrerequisiteInfo Info { get; } = new(
        "intunewinapputil", "Win32 Content Prep Tool",
        "Microsoft's IntuneWinAppUtil.exe that converts a source folder into a .intunewin file.",
        "Creating .intunewin files", PrerequisiteLevel.Required, PrerequisiteCategory.Tool);

    public int InstallOrder => 10;

    public static string ExePath(PrerequisiteContext context) => Path.Combine(context.ToolsFolder, "IntuneWinAppUtil.exe");

    public async Task<PrerequisiteStatus> CheckAsync(PrerequisiteContext context, CancellationToken ct)
    {
        var candidates = new[] { ExePath(context), Path.Combine(context.LegacyInstallFolder, "IntuneWinAppUtil.exe") };
        var found = candidates
            .Select(p => (Path: p, Version: LocalEnvironment.FileVersion(p)))
            .Where(x => x.Version is not null)
            .OrderByDescending(x => x.Version)
            .FirstOrDefault();

        // The GitHub release tag (v1.8.7) does not match the exe's file version (6.2509.50.0), so the
        // latest exe (about 60 KB) is fetched once and its file version is compared instead.
        var tag = await Safe.LatestAsync(t => context.GitHub.GetLatestVersionAsync(Owner, Repo, t), ct).ConfigureAwait(false);
        var latest = tag is null ? null : await Safe.LatestAsync(t => LatestFileVersionAsync(context, tag, t), ct).ConfigureAwait(false);

        var detail = tag is null ? null : $"Latest release on GitHub: {GitHubReleaseClient.TagFor(tag)}.";
        return PrerequisiteStatus.From(found.Version, latest, found.Path, latest is null ? null : detail);
    }

    private static async Task<ToolVersion?> LatestFileVersionAsync(PrerequisiteContext context, ToolVersion tag, CancellationToken ct)
    {
        var cache = Path.Combine(Path.GetTempPath(), "IntunePrepTool", $"IntuneWinAppUtil-{GitHubReleaseClient.TagFor(tag)}.exe");
        if (!File.Exists(cache))
            await Safe.DownloadAsync(context.Http, DownloadUrl(tag), cache, new Progress<string>(), ct).ConfigureAwait(false);
        return LocalEnvironment.FileVersion(cache);
    }

    private static string DownloadUrl(ToolVersion? tag) =>
        $"https://raw.githubusercontent.com/{Owner}/{Repo}/{(tag is null ? "master" : GitHubReleaseClient.TagFor(tag))}/IntuneWinAppUtil.exe";

    public InstallStep? CreateInstallStep(PrerequisiteStatus status, PrerequisiteContext context) =>
        new DirectInstallStep(status.IsInstalled ? "Update Win32 Content Prep Tool" : "Download Win32 Content Prep Tool", InstallOrder, async (log, ct) =>
        {
            // status.LatestVersion is the exe's file version; the download needs the release tag.
            var tag = await context.GitHub.GetLatestVersionAsync(Owner, Repo, ct).ConfigureAwait(false);
            await Safe.DownloadAsync(context.Http, DownloadUrl(tag), ExePath(context), log, ct).ConfigureAwait(false);
        });
}

/// <summary>Windows Package Manager (winget).</summary>
public sealed class WingetPrerequisite : IPrerequisite
{
    public PrerequisiteInfo Info { get; } = new(
        "winget", "Winget (Windows Package Manager)",
        "Part of App Installer. Installed or repaired with Repair-WinGetPackageManager from the Microsoft.WinGet.Client module.",
        "Winget components, searching and downloading installers", PrerequisiteLevel.Recommended, PrerequisiteCategory.Tool);

    public int InstallOrder => 40;

    public async Task<PrerequisiteStatus> CheckAsync(PrerequisiteContext context, CancellationToken ct)
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        var exe = File.Exists(alias) ? alias : "winget.exe";
        var output = await LocalEnvironment.RunAndReadAsync(exe, "--version", TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        var installed = ToolVersion.TryParse(output?.Trim());

        var latest = await Safe.LatestAsync(t => context.GitHub.GetLatestVersionAsync("microsoft", "winget-cli", t), ct).ConfigureAwait(false);
        return PrerequisiteStatus.From(installed, latest, installed is null ? null : exe);
    }

    public InstallStep? CreateInstallStep(PrerequisiteStatus status, PrerequisiteContext context) =>
        new PowerShellInstallStep(status.IsInstalled ? "Update Winget" : "Install Winget", RequiresAdmin: true, InstallOrder,
            $"""
            Install-IptModule -Name 'Microsoft.WinGet.Client' -Scope {context.ModuleScope}
            Import-Module -Name 'Microsoft.WinGet.Client' -Force -ErrorAction Stop
            Write-Output 'Running Repair-WinGetPackageManager -Latest (this can take a few minutes)...'
            Repair-WinGetPackageManager -Latest -Force -AllUsers
            Write-Output 'Winget is installed / up to date.'
            """);
}

/// <summary>Chocolatey (optional): searching packages and installing Orca.</summary>
public sealed class ChocolateyPrerequisite : IPrerequisite
{
    public PrerequisiteInfo Info { get; } = new(
        "chocolatey", "Chocolatey",
        "Package manager used to search Chocolatey packages on this device and to install Orca.",
        "Searching Chocolatey packages, installing Orca", PrerequisiteLevel.Optional, PrerequisiteCategory.Tool);

    public int InstallOrder => 50;

    public static string ChocoPath =>
        Path.Combine(Environment.GetEnvironmentVariable("ChocolateyInstall")
                     ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey"), "choco.exe");

    public async Task<PrerequisiteStatus> CheckAsync(PrerequisiteContext context, CancellationToken ct)
    {
        var installed = LocalEnvironment.FileVersion(ChocoPath);
        var latest = await Safe.LatestAsync(t => context.ChocolateyFeed.GetLatestVersionAsync("chocolatey", t), ct).ConfigureAwait(false);
        return PrerequisiteStatus.From(installed, latest, installed is null ? null : ChocoPath);
    }

    public InstallStep? CreateInstallStep(PrerequisiteStatus status, PrerequisiteContext context) =>
        status.IsInstalled
            ? new PowerShellInstallStep("Update Chocolatey", true, InstallOrder,
                "& (Join-Path $env:ProgramData 'chocolatey\\bin\\choco.exe') upgrade chocolatey -y --no-progress\nif ($LASTEXITCODE -ne 0) { throw \"choco exited with $LASTEXITCODE\" }")
            : new PowerShellInstallStep("Install Chocolatey", true, InstallOrder,
                """
                Set-ExecutionPolicy Bypass -Scope Process -Force
                Invoke-Expression ((New-Object System.Net.WebClient).DownloadString('https://community.chocolatey.org/install.ps1'))
                """);
}

/// <summary>Orca MSI editor (optional). Installed with Chocolatey, or from the 1.x installer if present.</summary>
public sealed class OrcaPrerequisite : IPrerequisite
{
    public PrerequisiteInfo Info { get; } = new(
        "orca", "Orca",
        "Microsoft's MSI table editor. Installed via Chocolatey (package 'orca').",
        "Inspecting MSI files, creating MST transforms", PrerequisiteLevel.Optional, PrerequisiteCategory.Tool);

    public int InstallOrder => 60;

    public static string OrcaPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Orca", "Orca.exe");

    public Task<PrerequisiteStatus> CheckAsync(PrerequisiteContext context, CancellationToken ct)
    {
        var installed = LocalEnvironment.FileVersion(OrcaPath);
        return Task.FromResult(installed is null
            ? new PrerequisiteStatus(PrerequisiteState.Missing, Detail: File.Exists(ChocolateyPrerequisite.ChocoPath) ? null : "Needs Chocolatey (installed first when selected).")
            : new PrerequisiteStatus(PrerequisiteState.UpToDate, installed, null, "Installed", OrcaPath));
    }

    public InstallStep? CreateInstallStep(PrerequisiteStatus status, PrerequisiteContext context)
    {
        var legacyMsi = Path.Combine(context.LegacyInstallFolder, "Installers", "Orca-x86_en-us.msi");
        return new PowerShellInstallStep("Install Orca", true, InstallOrder,
            $$"""
            $choco = Join-Path $env:ProgramData 'chocolatey\bin\choco.exe'
            $legacyMsi = {{Safe.Quote(legacyMsi)}}
            if (Test-Path -LiteralPath $choco) {
                & $choco install orca -y --no-progress
                if ($LASTEXITCODE -ne 0) { throw "choco exited with $LASTEXITCODE" }
            }
            elseif (Test-Path -LiteralPath $legacyMsi) {
                $p = Start-Process msiexec.exe -ArgumentList '/i', "`"$legacyMsi`"", '/qn', '/norestart' -Wait -PassThru
                if ($p.ExitCode -ne 0) { throw "msiexec exited with $($p.ExitCode)" }
            }
            else { throw 'Install Chocolatey first; it is used to install Orca.' }
            """);
    }
}

/// <summary>libwebp tools (dwebp.exe) to convert .webp logos to .png, kept in the IntunePrepTool tools folder.</summary>
public sealed class LibWebpPrerequisite : IPrerequisite
{
    public PrerequisiteInfo Info { get; } = new(
        "libwebp", "WebP image converter (libwebp)",
        "Google's dwebp.exe. App logos from Winget and the Microsoft Store are often .webp; Intune needs .png.",
        "Converting .webp app logos to .png", PrerequisiteLevel.Optional, PrerequisiteCategory.Tool);

    public int InstallOrder => 20;

    public static string Folder(PrerequisiteContext context) => Path.Combine(context.ToolsFolder, "libwebp");
    public static string DwebpPath(PrerequisiteContext context) => Path.Combine(Folder(context), "dwebp.exe");

    public async Task<PrerequisiteStatus> CheckAsync(PrerequisiteContext context, CancellationToken ct)
    {
        ToolVersion? installed = null;
        string? location = null;

        var versionFile = Path.Combine(Folder(context), "version.txt");
        if (File.Exists(DwebpPath(context)))
        {
            location = DwebpPath(context);
            installed = File.Exists(versionFile) ? ToolVersion.TryParse(File.ReadAllText(versionFile).Trim()) : null;
        }
        else if (Directory.Exists(Path.Combine(context.LegacyInstallFolder, "libwebp")))
        {
            // 1.x layout: <ProgramFiles>\IntunePrepTool\libwebp\libwebp-1.6.0-windows-x64\bin\dwebp.exe
            var legacy = Directory.EnumerateFiles(Path.Combine(context.LegacyInstallFolder, "libwebp"), "dwebp.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (legacy is not null)
            {
                location = legacy;
                installed = ToolVersion.TryParse(legacy.Split(Path.DirectorySeparatorChar).FirstOrDefault(p => p.StartsWith("libwebp-", StringComparison.OrdinalIgnoreCase))?["libwebp-".Length..]);
            }
        }

        var latest = await Safe.LatestAsync(t => new LibWebpReleaseClient(context.Http).GetLatestVersionAsync(t), ct).ConfigureAwait(false);

        if (location is not null && installed is null)
            return new PrerequisiteStatus(PrerequisiteState.Installed, null, latest, "Installed (version unknown).", location);

        return PrerequisiteStatus.From(installed, latest, location);
    }

    public InstallStep? CreateInstallStep(PrerequisiteStatus status, PrerequisiteContext context) =>
        new DirectInstallStep(status.IsInstalled ? "Update libwebp" : "Download libwebp", InstallOrder, async (log, ct) =>
        {
            var version = status.LatestVersion
                          ?? await new LibWebpReleaseClient(context.Http).GetLatestVersionAsync(ct).ConfigureAwait(false)
                          ?? throw new InvalidOperationException("Could not determine the latest libwebp version.");

            var zip = Path.Combine(Path.GetTempPath(), $"libwebp-{version.Text}.zip");
            await Safe.DownloadAsync(context.Http, LibWebpReleaseClient.DownloadUrl(version), zip, log, ct).ConfigureAwait(false);

            var folder = Folder(context);
            Directory.CreateDirectory(folder);
            using (var archive = ZipFile.OpenRead(zip))
            {
                foreach (var entry in archive.Entries.Where(e => e.FullName.Contains("/bin/", StringComparison.OrdinalIgnoreCase) && e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                    entry.ExtractToFile(Path.Combine(folder, entry.Name), overwrite: true);
            }

            await File.WriteAllTextAsync(Path.Combine(folder, "version.txt"), version.Text, ct).ConfigureAwait(false);
            File.Delete(zip);
            log.Report($"libwebp {version} extracted to {folder}");
        });
}

/// <summary>The default list shown in the prerequisites screen.</summary>
public static class PrerequisiteCatalog
{
    public const string GraphGroup = "Microsoft Graph";

    public static IReadOnlyList<IPrerequisite> CreateDefault() =>
    [
        new ContentPrepToolPrerequisite(),

        new PowerShellModulePrerequisite(new("module-intunewin32app", "IntuneWin32App",
            "PowerShell module by Nickolaj Andersen that creates and uploads Win32 apps.",
            "Uploading apps to Intune", PrerequisiteLevel.Required, PrerequisiteCategory.PowerShellModule), "IntuneWin32App", 30),

        new PowerShellModulePrerequisite(new("module-msal", "MSAL.PS",
            "Sign-in library used by IntuneWin32App (installed together with it).",
            "Signing in for uploads", PrerequisiteLevel.Required, PrerequisiteCategory.PowerShellModule), "MSAL.PS", 31),

        new PowerShellModulePrerequisite(new("module-graph-auth", "Microsoft.Graph.Authentication",
            "Microsoft Graph sign-in. Graph modules are always kept at the same version.",
            "Adding tenants", PrerequisiteLevel.Recommended, PrerequisiteCategory.PowerShellModule, GraphGroup), "Microsoft.Graph.Authentication", 32),

        new PowerShellModulePrerequisite(new("module-graph-apps", "Microsoft.Graph.Applications",
            "Creates the app registration when you add a tenant.",
            "Adding tenants", PrerequisiteLevel.Recommended, PrerequisiteCategory.PowerShellModule, GraphGroup), "Microsoft.Graph.Applications", 33),

        new PowerShellModulePrerequisite(new("module-graph-signins", "Microsoft.Graph.Identity.SignIns",
            "Grants admin consent to the app registration.",
            "Adding tenants", PrerequisiteLevel.Recommended, PrerequisiteCategory.PowerShellModule, GraphGroup), "Microsoft.Graph.Identity.SignIns", 34),

        new PowerShellModulePrerequisite(new("module-winget-client", "Microsoft.WinGet.Client",
            "Official Winget PowerShell module.",
            "Searching Winget, installing Winget", PrerequisiteLevel.Recommended, PrerequisiteCategory.PowerShellModule), "Microsoft.WinGet.Client", 35),

        new WingetPrerequisite(),
        new ChocolateyPrerequisite(),
        new OrcaPrerequisite(),
        new LibWebpPrerequisite(),
        new WindowsSandboxPrerequisite(),
    ];
}
