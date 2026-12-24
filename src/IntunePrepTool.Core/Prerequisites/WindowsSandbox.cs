using System.Text;
using System.Text.Json;

namespace IntunePrepTool.Core.Prerequisites;

/// <summary>What this PC reports about the requirements of Windows Sandbox. Null = could not be read.</summary>
public sealed record SandboxFacts
{
    public string? Edition { get; init; }
    public int Build { get; init; }
    public string? InstallationType { get; init; }
    /// <summary>Win32_Processor.Architecture: 9 = x64, 12 = Arm64.</summary>
    public int? Architecture { get; init; }
    public int Cores { get; init; }
    public double MemoryGb { get; init; }
    public double FreeDiskGb { get; init; }
    public bool? Virtualization { get; init; }
    /// <summary>Win32_OptionalFeature.InstallState: 1 = on, 2 = off, 3 = not available. Null = Windows does not know the feature.</summary>
    public int? Feature { get; init; }
    public bool Program { get; init; }
    /// <summary>The feature was turned on after the last start of Windows.</summary>
    public bool RestartPending { get; init; }
}

/// <summary>Windows Sandbox (optional): tests and captures in a clean, temporary Windows.</summary>
public sealed class WindowsSandboxPrerequisite : IPrerequisite
{
    public const string Id = "windows-sandbox";
    public const string FeatureName = "Containers-DisposableClientVM";

    private readonly Func<PrerequisiteContext, CancellationToken, Task<SandboxFacts?>> _read;

    public WindowsSandboxPrerequisite(Func<PrerequisiteContext, CancellationToken, Task<SandboxFacts?>>? read = null) => _read = read ?? ReadAsync;

    public PrerequisiteInfo Info { get; } = new(
        Id, "Windows Sandbox",
        "A clean, temporary Windows that is thrown away when you close it. Your own PC stays untouched.",
        "Testing and capturing in a clean Windows", PrerequisiteLevel.Optional, PrerequisiteCategory.WindowsComponent);

    public int InstallOrder => 70;

    public static string ProgramPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsSandbox.exe");

    /// <summary>Quick check for the test and capture windows; the prerequisites screen does the full check.</summary>
    public static bool IsAvailable => OperatingSystem.IsWindows() && File.Exists(ProgramPath);

    public async Task<PrerequisiteStatus> CheckAsync(PrerequisiteContext context, CancellationToken ct)
    {
        var facts = await _read(context, ct).ConfigureAwait(false);
        return facts is null
            ? new(PrerequisiteState.Error, Detail: "Could not read the Windows features of this PC.")
            : Evaluate(facts);
    }

    /// <summary>The first requirement that is not met decides; the reason says what to do.</summary>
    public static PrerequisiteStatus Evaluate(SandboxFacts f)
    {
        static PrerequisiteStatus No(string reason) => new(PrerequisiteState.NotSupported, Detail: reason);

        if (string.Equals(f.InstallationType, "Server", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.InstallationType, "Server Core", StringComparison.OrdinalIgnoreCase))
            return No("Not available on Windows Server.");
        if (f.Edition?.StartsWith("Core", StringComparison.OrdinalIgnoreCase) == true)
            return No("Needs Windows Pro, Enterprise or Education. This is Windows Home.");
        if (f.Architecture is { } architecture and not (9 or 12))
            return No("Needs a 64-bit processor and 64-bit Windows.");
        if (f.Build < (f.Architecture == 12 ? 22621 : 18362))
            return No(f.Architecture == 12 ? "Needs Windows 11 22H2 or newer on Arm." : "Needs Windows 10 1903 or newer.");
        // Before the hardware: a feature that is on already may only need a restart.
        if (f.RestartPending || (f.Feature == 1 && !f.Program))
            return new(PrerequisiteState.RestartRequired, Detail: "Restart Windows to finish the installation.");
        if (f.Virtualization == false)
            return No("Virtualization is off. Turn on Intel VT-x or AMD-V in the BIOS/UEFI and check again.");
        // 4 GB in the requirements; firmware and graphics always reserve a part.
        if (f.MemoryGb is > 0 and < 3.5) return No($"Needs 4 GB memory; this PC has {f.MemoryGb:0.#} GB.");
        if (f.Cores == 1) return No("Needs at least 2 processor cores.");
        if (f.Feature == 1)
            return new(PrerequisiteState.Installed, Detail: "Ready. Choose it when you test an app or capture changes.", Location: ProgramPath);
        if (f.Feature is null) return No("This Windows does not offer the Windows Sandbox feature.");
        if (f.FreeDiskGb is > 0 and < 1) return No("Needs at least 1 GB free space on the Windows drive.");
        return new(PrerequisiteState.Missing, Detail: "This PC is suitable. Windows needs a restart after the installation.");
    }

    public InstallStep? CreateInstallStep(PrerequisiteStatus status, PrerequisiteContext context) =>
        status.State != PrerequisiteState.Missing ? null :
            new PowerShellInstallStep("Turn on Windows Sandbox", RequiresAdmin: true, InstallOrder,
                $$"""
                Write-Output 'Turning on Windows Sandbox (this can take a few minutes)...'
                $iptFeature = Enable-WindowsOptionalFeature -Online -FeatureName '{{FeatureName}}' -All -NoRestart -WarningAction SilentlyContinue -ErrorAction Stop
                if ($iptFeature.RestartNeeded) {
                    $iptMarker = {{Safe.Quote(MarkerPath(context))}}
                    New-Item -ItemType Directory -Path (Split-Path -LiteralPath $iptMarker) -Force | Out-Null
                    [IO.File]::WriteAllText($iptMarker, [DateTime]::UtcNow.ToString('o'))
                    Write-Output 'Windows Sandbox is turned on. Restart Windows to finish.'
                }
                else { Write-Output 'Windows Sandbox is turned on.' }
                """);

    private static string MarkerPath(PrerequisiteContext context) => Path.Combine(context.ToolsFolder, "windows-sandbox-restart.txt");

    internal static bool RestartPending(string marker, DateTime startedUtc)
    {
        try
        {
            return File.Exists(marker) && DateTime.TryParse(File.ReadAllText(marker).Trim(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var enabled) && enabled.ToUniversalTime() > startedUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Reads only; none of this needs administrator rights.
    internal const string FactsScript = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $nt = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
        $cpu = @(Get-CimInstance Win32_Processor -Property Architecture, NumberOfCores, VirtualizationFirmwareEnabled)
        $pc = Get-CimInstance Win32_ComputerSystem -Property HypervisorPresent, TotalPhysicalMemory
        $feature = Get-CimInstance Win32_OptionalFeature -Filter "Name='Containers-DisposableClientVM'"
        $disk = Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='$env:SystemDrive'"
        [pscustomobject]@{
            Edition = [string]$nt.EditionID
            Build = [int]$nt.CurrentBuildNumber
            InstallationType = [string]$nt.InstallationType
            Architecture = [int]$cpu[0].Architecture
            Cores = [int]($cpu | Measure-Object NumberOfCores -Sum).Sum
            MemoryGb = [math]::Round($pc.TotalPhysicalMemory / 1GB, 1)
            FreeDiskGb = [math]::Round($disk.FreeSpace / 1GB, 1)
            Virtualization = [bool]($pc.HypervisorPresent -or $cpu[0].VirtualizationFirmwareEnabled)
            Feature = if ($feature) { [int]$feature.InstallState } else { $null }
        } | ConvertTo-Json -Compress
        """;

    internal static SandboxFacts? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<SandboxFacts>(json); }
        catch (JsonException) { return null; }
    }

    private static async Task<SandboxFacts?> ReadAsync(PrerequisiteContext context, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var command = Convert.ToBase64String(Encoding.Unicode.GetBytes(FactsScript));
        var output = await LocalEnvironment.RunAndReadAsync(LocalEnvironment.WindowsPowerShellPath,
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {command}", TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
        return Parse(output) is not { } facts ? null : facts with
        {
            Program = File.Exists(ProgramPath),
            RestartPending = RestartPending(MarkerPath(context), DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64))
        };
    }
}
