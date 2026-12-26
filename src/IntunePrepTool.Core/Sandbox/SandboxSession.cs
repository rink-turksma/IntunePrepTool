using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.Core.Sandbox;

/// <summary>One Win32 app for the Sandbox; the source folder holds install.ps1, uninstall.ps1 and detection.ps1.</summary>
public sealed record SandboxApp(string Name, InstallContext Context, string SourceFolder)
{
    public static SandboxApp From(GeneratedApp app) => new(app.App.DisplayName, app.App.Context, app.SourceFolder);
}

public sealed record SandboxOptions
{
    public required IReadOnlyList<SandboxApp> Apps { get; init; }
    /// <summary>Internet in the Sandbox. Needed for web installers, Winget and Chocolatey.</summary>
    public bool Network { get; init; } = true;
    /// <summary>Folder with IntunePrepTool.exe; the capture window then opens in the Sandbox.</summary>
    public string? CaptureToolFolder { get; init; }
    public string? Theme { get; init; }

    /// <summary>The user follows the capture in the chat of an AI client.</summary>
    public bool Chat { get; init; }
    /// <summary>The bitness in which the capture reads HKEY_LOCAL_MACHINE: that of the System app in the package.</summary>
    public PackageArchitecture MachineView { get; init; } = PackageArchitecture.X64;
}

/// <summary>What the agent and the capture window in the Sandbox need to know.</summary>
public sealed record SandboxJob(bool Capture, string? Theme, PackageArchitecture MachineView, IReadOnlyList<SandboxJobApp> Apps, bool Chat = false);
public sealed record SandboxJobApp(string Name, string Context);

/// <summary>
/// One Windows Sandbox. The package is mapped read-only; only an empty result folder is writable for the Sandbox.
/// </summary>
public sealed class SandboxSession : IDisposable
{
    public const string AppsFolder = @"C:\IptApps", InputFolder = @"C:\IptInput", GuestResultFolder = @"C:\IptResult",
        ToolFolder = @"C:\IptTool", WorkFolder = @"C:\IptWork";
    private static readonly string[] ProcessNames = ["WindowsSandbox", "WindowsSandboxClient", "WindowsSandboxRemoteSession", "vmmemWindowsSandbox"];

    public static string DefaultRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntunePrepTool", "Sandbox");

    private readonly string _folder;
    private bool _started, _closing, _disposed;
    private DateTime _startedAt;

    public string ConfigurationFile { get; }
    public SandboxChannel Channel { get; }
    public string ResultFolder { get; }

    private SandboxSession(string folder)
    {
        _folder = folder;
        ResultFolder = Path.Combine(folder, "result");
        ConfigurationFile = Path.Combine(folder, "IntunePrepTool.wsb");
        Channel = new SandboxChannel(Path.Combine(folder, "input", "commands"), ResultFolder) { IsOpen = IsRunning };
    }

    /// <summary>Passes on what the user said in the chat. The capture window in the Sandbox reads it.</summary>
    public void Send(CaptureStep step) => step.Write(Path.Combine(_folder, "input"));

    /// <summary>Writes the session folder. Nothing starts yet.</summary>
    public static SandboxSession Create(SandboxOptions options, string? root = null, CancellationToken ct = default, IProgress<string>? progress = null)
    {
        if (options.Apps.Count == 0) throw new InvalidOperationException("No app to install in the Sandbox.");
        var sessions = Path.Combine(root ?? DefaultRoot, "Sessions");
        if (!IsRunning()) RemoveOld(sessions);
        var folder = Path.Combine(sessions, Guid.NewGuid().ToString("N"));
        var session = new SandboxSession(folder);
        try
        {
            var input = Path.Combine(folder, "input");
            Directory.CreateDirectory(Path.Combine(input, "commands"));
            Directory.CreateDirectory(session.ResultFolder);
            var maps = new List<(string Host, string Guest, bool ReadOnly)>
            {
                (input, InputFolder, true), (session.ResultFolder, GuestResultFolder, false)
            };
            for (var i = 0; i < options.Apps.Count; i++)
            {
                var source = Path.GetFullPath(options.Apps[i].SourceFolder);
                if (!IsLocal(source))
                {
                    // Windows Sandbox maps folders of a local drive only.
                    progress?.Report($"Copying {options.Apps[i].Name} from the network…");
                    var copy = Path.Combine(folder, $"app{i}");
                    Directory.CreateDirectory(copy);
                    var copier = new SourceCopy(ct, progress);
                    copier.Run(() => PackageSources.CopyExtras(source, copy, new(StringComparer.OrdinalIgnoreCase), reserveScripts: false, copy: copier));
                    source = copy;
                }
                maps.Add((source, $@"{AppsFolder}\{i}", true));
            }
            if (options.CaptureToolFolder is { } tool) maps.Add((tool, ToolFolder, true));

            var job = new SandboxJob(options.CaptureToolFolder != null, options.Theme, options.MachineView,
                [.. options.Apps.Select(a => new SandboxJobApp(a.Name, a.Context.ToString()))], options.Chat);
            File.WriteAllText(Path.Combine(input, "job.json"), JsonSerializer.Serialize(job));
            File.WriteAllText(Path.Combine(input, "agent.ps1"), AgentScript());
            File.WriteAllText(session.ConfigurationFile, Configuration(maps, options).ToString(), Encoding.UTF8);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    internal static string AgentScript()
    {
        using var stream = typeof(SandboxSession).Assembly.GetManifestResourceStream("IntunePrepTool.Core.Sandbox.agent.ps1")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static XDocument Configuration(IEnumerable<(string Host, string Guest, bool ReadOnly)> maps, SandboxOptions options)
    {
        var capture = options.CaptureToolFolder != null;
        return new(new XElement("Configuration",
            new XElement("Networking", options.Network ? "Enable" : "Disable"),
            // In a capture the user sets up the app himself: pasting a server name or license must work.
            new XElement("ClipboardRedirection", capture ? "Enable" : "Disable"),
            new XElement("AudioInput", "Disable"),
            new XElement("VGpu", "Disable"),
            new XElement("MappedFolders", maps.Select(m => new XElement("MappedFolder",
                new XElement("HostFolder", m.Host), new XElement("SandboxFolder", m.Guest), new XElement("ReadOnly", m.ReadOnly ? "true" : "false")))),
            new XElement("LogonCommand", new XElement("Command",
                $@"powershell.exe -NoProfile -ExecutionPolicy Bypass{(capture ? " -WindowStyle Hidden" : "")} -File {InputFolder}\agent.ps1"))));
    }

    private static bool IsLocal(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetPathRoot(path) is not { Length: > 0 } drive) return false;
        return new DriveInfo(drive).DriveType == DriveType.Fixed;
    }

    /// <summary>What the agent changed in this Sandbox before the test; null when it says nothing.</summary>
    public string? Note => SandboxChannel.ReadText(Path.Combine(ResultFolder, "note.txt"), 500) is { Length: > 0 } text ? SandboxChannel.Clean(text) : null;

    /// <summary>Only one Windows Sandbox can be open at a time.</summary>
    public static bool IsRunning() => ProcessNames.Any(Any);

    private static bool Any(string name)
    {
        var found = Process.GetProcessesByName(name);
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (!WindowsSandboxPrerequisite.IsAvailable) throw new InvalidOperationException("Windows Sandbox is not installed. Install it on the Prerequisites page.");
        await Closing.WaitAsync(ct).ConfigureAwait(false); // the previous test or capture
        if (IsRunning()) throw new InvalidOperationException("Windows Sandbox is already open. Close it first: Windows can run only one at a time.");
        _startedAt = DateTime.Now;
        using (var process = Process.Start(new ProcessStartInfo(WindowsSandboxPrerequisite.ProgramPath, $"\"{ConfigurationFile}\"") { UseShellExecute = false })
            ?? throw new InvalidOperationException("Windows Sandbox could not be started."))
        {
            _started = true;
            // Newer Windows versions hand over to another process, so only a failure says something.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var ready = Channel.WaitReadyAsync(TimeSpan.FromMinutes(5), linked.Token);
            var ended = process.WaitForExitAsync(linked.Token);
            try
            {
                if (await Task.WhenAny(ready, ended).ConfigureAwait(false) == ended && ended.IsCompletedSuccessfully && process.ExitCode != 0)
                    throw new InvalidOperationException($"Windows Sandbox could not start (0x{process.ExitCode:X8}). Open it once from the Start menu to see the message of Windows.");
                await ready.ConfigureAwait(false);
            }
            finally { linked.Cancel(); }
        }
    }

    /// <summary>Asks the Sandbox to shut down. Windows then throws away everything in it.</summary>
    public void RequestClose()
    {
        try { File.WriteAllText(Path.Combine(_folder, "input", "close"), ""); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void RemoveOld(string sessions)
    {
        try
        {
            if (!Directory.Exists(sessions)) return;
            foreach (var old in Directory.GetDirectories(sessions)) SourceCopy.RemoveStaging(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Closes the Sandbox, but keeps the folder with its results until <see cref="Dispose"/>.
    /// Returns at once; <see cref="Closing"/> ends when Windows is ready for a new Sandbox.
    /// </summary>
    public void Close()
    {
        if (_closing || !_started || !IsRunning()) return;
        _closing = true;
        RequestClose();
        Background("Close Windows Sandbox", FinishClosing);
    }

    /// <summary>Closes the Sandbox when it is still open and removes the folder after that, or at the latest with the next session.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
        if (Closing.IsCompleted) { SourceCopy.RemoveStaging(_folder); return; }
        var closing = Closing;
        Background("Remove Sandbox session", () =>
        {
            closing.Wait();
            if (!IsRunning()) SourceCopy.RemoveStaging(_folder);
        });
    }

    /// <summary>A foreground thread: closing IntunePrepTool now must not leave the window of the Sandbox behind.</summary>
    private static void Background(string name, Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Closing = done.Task;
        new Thread(() =>
        {
            try { work(); }
            finally { done.SetResult(); }
        }) { Name = name }.Start();
    }

    public static Task Closing { get; private set; } = Task.CompletedTask;

    private void FinishClosing()
    {
        // The agent stops giving signs of life when it shuts Windows down.
        string? beat = null;
        for (int i = 0, same = 0; i < 60 && same < 8 && IsRunning(); i++)
        {
            Thread.Sleep(500);
            var now = SandboxChannel.ReadText(Path.Combine(ResultFolder, SandboxChannel.AliveFile), 100);
            same = now == beat ? same + 1 : 0;
            beat = now;
        }
        // Stopped while the Sandbox was still starting: the agent sees the request as soon as it runs.
        var limit = beat == null ? 240 : 60;
        while (limit-- > 0 && Any("vmmemWindowsSandbox")) Thread.Sleep(500);
        // The window stays open with a message that the connection was lost. It belongs to this session,
        // because a session only starts when no other Sandbox is open.
        foreach (var process in ProcessNames[..3].SelectMany(Process.GetProcessesByName))
            using (process)
                try
                {
                    if (process.StartTime >= _startedAt) { process.Kill(); process.WaitForExit(5000); }
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { } // already gone
        for (var i = 0; i < 20 && IsRunning(); i++) Thread.Sleep(500);
    }
}
