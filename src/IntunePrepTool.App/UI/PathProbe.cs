using System.Collections.Concurrent;

namespace IntunePrepTool.App.UI;

/// <summary>
/// "Does this file or folder exist?" for the screen. On an unreachable share Windows can take a minute to answer,
/// so the question runs in the background and the screen waits only a moment. Local paths answer at once.
/// </summary>
internal static class PathProbe
{
    private const int PatienceMilliseconds = 250;

    private static readonly ConcurrentDictionary<string, Task<bool>> Running = new(StringComparer.OrdinalIgnoreCase);

    public static void Folder(Control owner, string? path, Action<bool> apply) => Check(owner, path, folder: true, apply);

    /// <summary>The answer, or null when the location doesn't respond in time.</summary>
    public static bool? File(string? path) => string.IsNullOrWhiteSpace(path) ? false : Answer(Start(path, folder: false));

    public static bool? Folder(string? path) => string.IsNullOrWhiteSpace(path) ? false : Answer(Start(path, folder: true));

    /// <summary>Calls <paramref name="apply"/> at once, or later on the UI thread when the location is slow.</summary>
    private static async void Check(Control owner, string? path, bool folder, Action<bool> apply)
    {
        if (string.IsNullOrWhiteSpace(path)) { apply(false); return; }
        var (task, isNew) = Start(path, folder);
        if (Answer((task, isNew)) is { } known) { apply(known); return; }
        var result = await task;
        if (!owner.IsDisposed) apply(result);
    }

    // Only the first question about a slow path waits. Later ones, for instance after every key press, don't.
    private static bool? Answer((Task<bool> Task, bool IsNew) probe) =>
        probe.Task.Wait(probe.IsNew ? PatienceMilliseconds : 0) ? probe.Task.Result : null;

    private static (Task<bool> Task, bool IsNew) Start(string path, bool folder)
    {
        var key = (folder ? "D|" : "F|") + path;
        if (Running.TryGetValue(key, out var busy)) return (busy, false);
        var task = Task.Factory.StartNew(() => folder ? Directory.Exists(path) : System.IO.File.Exists(path),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Running[key] = task;
        task.ContinueWith(_ => Running.TryRemove(key, out Task<bool>? _), TaskScheduler.Default);
        return (task, true);
    }
}
