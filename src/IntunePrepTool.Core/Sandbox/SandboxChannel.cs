using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Sandbox;

/// <summary>The Sandbox (or its agent) does not answer any more.</summary>
public sealed class SandboxClosedException(string message) : Exception(message);

/// <summary>
/// Gives commands to the agent in Windows Sandbox and follows the answer. Everything goes through files in two folders.
/// Whatever comes back is written by software under test: it is only read as text with a size limit, never executed.
/// </summary>
public sealed class SandboxChannel(string commandFolder, string resultFolder)
{
    public const string AliveFile = "alive.txt";
    private const int MaxLine = 4000;
    private const long MaxLog = 16 * 1024 * 1024;
    private int _next = 1;
    private string? _beat;
    private readonly Stopwatch _silence = Stopwatch.StartNew();

    internal TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(400);
    /// <summary>Generous: a busy Sandbox can pause for a while.</summary>
    internal TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(60);

    public string ResultFolder => resultFolder;

    /// <summary>On the PC: whether the window of Windows Sandbox is open. A closed window is then noticed at once.</summary>
    internal Func<bool>? IsOpen { get; init; }
    private bool _wasOpen;
    private int _checks, _closed;

    /// <summary>True after the first sign of life.</summary>
    public bool Seen => _beat != null;

    /// <summary>Notes a new sign of life. Throws when there was none for too long.</summary>
    public void CheckAlive()
    {
        if (IsOpen != null && _checks++ % 4 == 0)
        {
            // Windows can start more than one process one after the other; a short gap is not the end.
            if (IsOpen()) { _wasOpen = true; _closed = 0; }
            else if (_wasOpen && Seen && ++_closed > 2) throw new SandboxClosedException("Windows Sandbox was closed.");
        }
        var beat = ReadText(Path.Combine(resultFolder, AliveFile), 100);
        if (!string.IsNullOrEmpty(beat) && beat != _beat)
        {
            _beat = beat;
            _silence.Restart();
        }
        else if (_beat != null && _silence.Elapsed > SilenceLimit)
            throw new SandboxClosedException("Windows Sandbox was closed or does not answer any more.");
    }

    public async Task WaitReadyAsync(TimeSpan limit, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            CheckAlive();
            if (Seen) return;
            if (clock.Elapsed > limit)
                throw new SandboxClosedException("Windows Sandbox did not start in time. Close it, or restart Windows, and try again.");
            await Task.Delay(Poll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Runs install, uninstall or detection of one app and returns the exit code.</summary>
    public async Task<int> RunAsync(string action, int app, IProgress<string>? output, CancellationToken ct)
    {
        var name = _next++.ToString("0000", CultureInfo.InvariantCulture);
        var command = Path.Combine(commandFolder, name + ".cmd");
        await File.WriteAllTextAsync(command + ".tmp", $"{action}|{app}", ct).ConfigureAwait(false);
        File.Move(command + ".tmp", command);

        var log = new LogTail(Path.Combine(resultFolder, name + ".log"));
        _silence.Restart();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            CheckAlive();
            // The agent sends the last output before the exit code.
            var exit = ReadText(Path.Combine(resultFolder, name + ".exit"), 20);
            var error = ReadText(Path.Combine(resultFolder, name + ".error"), 2000);
            log.Read(output, last: exit != null || error != null);
            if (int.TryParse(exit, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var code)) return code;
            if (!string.IsNullOrWhiteSpace(error)) throw new InvalidOperationException($"The Sandbox could not run {action}: {Clean(error)}");
            await Task.Delay(Poll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The uninstall entries of the Sandbox. Unusable items are left out: the list only leads to suggestions that the user reviews.</summary>
    public async Task<IReadOnlyList<UninstallEntry>> ReadInstalledAsync(CancellationToken ct)
    {
        var name = _next.ToString("0000", CultureInfo.InvariantCulture);
        await RunAsync("apps", 0, null, ct).ConfigureAwait(false);
        return ParseInstalled(ReadText(Path.Combine(resultFolder, name + ".json"), 4 * 1024 * 1024));
    }

    private sealed record InstalledItem(string? Context, string? View, string? Key, string? DisplayName, string? DisplayVersion, string? Publisher,
        string? UninstallString, string? QuietUninstallString, string? InstallDate);

    internal static IReadOnlyList<UninstallEntry> ParseInstalled(string? json)
    {
        List<InstalledItem?>? items;
        try { items = JsonSerializer.Deserialize<List<InstalledItem?>>(json ?? ""); }
        catch (JsonException ex) { throw new InvalidDataException("The Sandbox returned an unreadable list of installed apps.", ex); }
        static bool Fits(string? text) => text is null || text.Length <= MaxLine && !text.Any(char.IsControl);
        return [.. (items ?? []).OfType<InstalledItem>()
            .Where(i => i.Context is "System" or "User" && i.View is "Registry32" or "Registry64" && !string.IsNullOrWhiteSpace(i.Key) && !i.Key.Contains('\\') &&
                new[] { i.Key, i.DisplayName, i.DisplayVersion, i.Publisher, i.UninstallString, i.QuietUninstallString, i.InstallDate }.All(Fits))
            .Select(i => new UninstallEntry(Enum.Parse<InstallContext>(i.Context!), i.View!, i.Key!, string.IsNullOrWhiteSpace(i.DisplayName) ? i.Key! : i.DisplayName,
                i.DisplayVersion ?? "", i.Publisher ?? "", i.UninstallString ?? "", i.QuietUninstallString ?? "", i.InstallDate ?? ""))
            .DistinctBy(e => e.Location, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Text written by the other side; null when it isn't there (yet). Links are never followed.</summary>
    public static string? ReadText(string path, int limit)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[limit];
            return new UTF8Encoding(false).GetString(bytes, 0, stream.ReadAtLeast(bytes, limit, false)).Trim('\uFEFF', ' ', '\r', '\n');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string Clean(string line)
    {
        if (line.Length > MaxLine) line = line[..MaxLine] + "…";
        return string.Concat(line.Select(c => char.IsControl(c) && c != '\t' ? ' ' : c)).TrimEnd();
    }

    private sealed class LogTail(string path)
    {
        private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
        private readonly StringBuilder _line = new();
        private long _position;

        public void Read(IProgress<string>? output, bool last)
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && _position < MaxLog)
                {
                    using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    stream.Seek(_position, SeekOrigin.Begin);
                    var bytes = new byte[64 * 1024];
                    var chars = new char[64 * 1024 + 1];
                    int read;
                    while (_position < MaxLog && (read = stream.Read(bytes)) > 0)
                    {
                        _position += read;
                        foreach (var c in chars.AsSpan(0, _decoder.GetChars(bytes, 0, read, chars, 0)))
                        {
                            if (c == '\n') Send(output);
                            else if (_line.Length <= MaxLine) _line.Append(c);
                        }
                    }
                    if (_position >= MaxLog) { _line.Clear().Append("The output is too long; the rest is not shown."); Send(output); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // still being written; the next round reads on
            if (last && _line.Length > 0) Send(output);
        }

        private void Send(IProgress<string>? output)
        {
            var text = Clean(_line.ToString().Trim('\uFEFF', '\r'));
            _line.Clear();
            if (text.Length > 0) output?.Report(text);
        }
    }
}
