using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.Core.Sandbox;

public sealed record SandboxTestResult(bool Success, bool Warning, string Text);

/// <summary>One step of the test: detectBefore, install, detectAfter, uninstall or detectRemoved.</summary>
public sealed record SandboxStep(string Name, int ExitCode, double Seconds);

/// <summary>The test of one app in a clean Windows, the way Intune does it: detection, install, detection, uninstall, detection.</summary>
public sealed class SandboxTest(SandboxChannel channel, int app = 0)
{
    internal ProfileFolders Profile { get; init; } = ProfileFolders.Of(@"C:\Users\WDAGUtilityAccount", @"C:\Users\WDAGUT~1");
    private IReadOnlyList<UninstallEntry>? _before;
    private bool _restart;
    private readonly List<SandboxStep> _steps = [];

    /// <summary>The finished steps, also when a later step fails.</summary>
    public IReadOnlyList<SandboxStep> Steps => _steps;

    /// <summary>The app asked for a restart (exit code 3010 or 1641).</summary>
    public bool RestartNeeded => _restart;

    /// <summary>Remember the installed apps before the installation, to suggest uninstall settings for an EXE.</summary>
    public bool CompareApps { get; init; }

    /// <summary>The installation itself succeeded, whatever the detection says.</summary>
    public bool Installed { get; private set; }

    /// <summary>The uninstall entries that the installation added or changed.</summary>
    public async Task<IReadOnlyList<UninstallSuggestion>> FindUninstallAsync(CancellationToken ct) =>
        UninstallDiscovery.Suggest(_before ?? [], await channel.ReadInstalledAsync(ct).ConfigureAwait(false), Profile);

    public async Task<SandboxTestResult> InstallAsync(IProgress<string> output, CancellationToken ct)
    {
        if (await RunAsync("detectBefore", "detection", "Detection before the installation", output, ct).ConfigureAwait(false) == 0)
            return Failed("The detection script finds the app before it is installed.");
        output.Report("OK: not detected, as expected.");
        if (CompareApps)
            try { _before = await channel.ReadInstalledAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { output.Report(ex.Message); } // a new Windows has few entries of its own
        var code = await RunAsync("install", "install", "Install", output, ct).ConfigureAwait(false);
        if (code is not (0 or 3010 or 1641)) return Failed($"Installation: {Describe(code)}");
        _restart |= code != 0;
        Installed = true;
        output.Report($"OK: exit code {code}.");
        if (await RunAsync("detectAfter", "detection", "Detection after the installation", output, ct).ConfigureAwait(false) != 0)
            return Failed("Installed, but the detection script does not find the app.");
        output.Report("OK: detected.");
        return Done("Installed and detected");
    }

    public async Task<SandboxTestResult> UninstallAsync(IProgress<string> output, CancellationToken ct)
    {
        var code = await RunAsync("uninstall", "uninstall", "Uninstall", output, ct).ConfigureAwait(false);
        if (code is not (0 or 3010 or 1641)) return Failed($"Uninstall: {Describe(code)}");
        _restart |= code != 0;
        output.Report($"OK: exit code {code}.");
        if (await RunAsync("detectRemoved", "detection", "Detection after the uninstall", output, ct).ConfigureAwait(false) == 0)
            return Failed("Uninstalled, but the detection script still finds the app.");
        output.Report("OK: not detected any more.");
        return Done("Installed, detected and uninstalled");
    }

    private async Task<int> RunAsync(string step, string action, string title, IProgress<string> output, CancellationToken ct)
    {
        output.Report("");
        output.Report($"── {title}  ·  {DateTime.Now:T}");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var code = await channel.RunAsync(action, app, output, ct).ConfigureAwait(false);
        _steps.Add(new SandboxStep(step, code, Math.Round(watch.Elapsed.TotalSeconds, 1)));
        return code;
    }

    private static string Describe(int code) => PackageTestRunner.Describe(new PowerShellResult(code, false, ""));
    private static SandboxTestResult Failed(string text) => new(false, false, text);
    private SandboxTestResult Done(string text) => new(true, _restart, _restart ? $"{text}. The app asks for a restart." : $"{text}.");
}
