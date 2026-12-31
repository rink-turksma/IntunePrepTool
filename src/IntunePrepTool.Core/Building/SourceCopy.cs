using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IntunePrepTool.Core.Building;

// One instance per operation. Destinations are always inside a private staging directory.
internal sealed class SourceCopy(CancellationToken token, IProgress<string>? progress)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _bytes;
    private int _files, _unblocked;

    private bool _abortable;

    public void Check() => token.ThrowIfCancellationRequested();

    /// <summary>Reads and copies that stop at once on Cancel, also while a network path does not answer.</summary>
    public void Run(Action action)
    {
        if (_abortable) { action(); return; }
        _abortable = true;
        try { BlockingIo.Run(action, token); }
        finally { _abortable = false; }
    }

    public void Copy(string from, string to) =>
        Run(() => Retry(() => CopyOnce(from, to), () => File.Delete(to), Path.GetFileName(from), RetryDelay));

    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private const int Attempts = 3;

    // Wi-Fi roaming or a short VPN drop should not throw away a copy of several GB.
    internal void Retry(Action copy, Action discard, string name, TimeSpan delay)
    {
        for (var attempt = 1; ; attempt++)
        {
            Check();
            try
            {
                copy();
                return;
            }
            catch (IOException ex) when (attempt < Attempts && BlockingIo.IsConnectionLoss(ex))
            {
                progress?.Report($"Connection lost while copying {name}. Trying again ({attempt + 1} of {Attempts})…");
                token.WaitHandle.WaitOne(delay * attempt);
                Check();
                try { discard(); }
                catch (IOException) { } // the next attempt reports the real problem
            }
            catch (IOException ex) when (BlockingIo.IsConnectionLoss(ex))
            {
                throw new IOException($"{ex.Message} The connection was lost {Attempts} times. Check the network or VPN and try again.", ex);
            }
        }
    }

    private void CopyOnce(string from, string to)
    {
        Check();
        if (OperatingSystem.IsWindows())
        {
            // Keep the native copy semantics (timestamps, attributes and alternate streams, except for the mark of a download).
            Exception? callbackError = null;
            long transferred = 0;
            uint Report(long size, long done, long streamSize, long streamDone, uint streamNumber,
                uint reason, nint source, nint target, nint data)
            {
                transferred = done;
                try
                {
                    if (_clock.ElapsedMilliseconds >= 500 || (_bytes == 0 && done == 0 && size >= 1048576))
                    {
                        progress?.Report($"{_files} files complete · {(_bytes + done) / 1048576d:N1} MiB copied · {Path.GetFileName(from)}");
                        _clock.Restart();
                    }
                }
                catch (Exception ex) { callbackError = ex; }
                return token.IsCancellationRequested || callbackError != null ? 1u : 0u; // PROGRESS_CANCEL / CONTINUE
            }

            if (!CopyFileExW(NativePath(from), NativePath(to), Report, 0, 0, 1)) // COPY_FILE_FAIL_IF_EXISTS
            {
                var error = Marshal.GetLastWin32Error();
                Check();
                if (callbackError != null) throw new InvalidOperationException($"Could not copy {from}: {callbackError.Message}", callbackError);
                throw new IOException($"Could not copy {from}: {new Win32Exception(error).Message}", unchecked((int)0x80070000 | error));
            }
            _bytes += transferred;
        }
        else
        {
            File.Copy(from, to);
            _bytes += new FileInfo(to).Length;
        }
        _files++;
        switch (Unblock(to))
        {
            case true: _unblocked++; break;
            case null: progress?.Report($"{Path.GetFileName(to)} could not be unblocked. Windows may still ask about it in a test on this PC."); break;
        }
        Check();
    }

    private const string DownloadMark = ":Zone.Identifier";

    /// <summary>
    /// The same as Unblock in the properties of a file: removes the mark that Windows gives a download. Content, signature, time and
    /// attributes stay. Only for files of a package, never for the original of the user.
    /// </summary>
    /// <returns>True: it was blocked. False: it was not. Null: it still is.</returns>
    internal static bool? Unblock(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var mark = NativePath(path + DownloadMark);
        if (GetFileAttributesW(mark) == uint.MaxValue) return false;
        var file = new FileInfo(path);
        try
        {
            // The build remembers its sources by their time, so that may not change.
            var time = file.LastWriteTimeUtc;
            var locked = file.IsReadOnly;
            if (locked) file.IsReadOnly = false;
            try
            {
                if (!DeleteFileW(mark)) return null;
                file.LastWriteTimeUtc = time;
            }
            finally { if (locked) file.IsReadOnly = true; }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return GetFileAttributesW(mark) == uint.MaxValue ? true : null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileAttributesW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool DeleteFileW(string path);

    private static string NativePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 248 || full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private delegate uint CopyProgress(long size, long done, long streamSize, long streamDone,
        uint streamNumber, uint reason, nint source, nint target, nint data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CopyFileExW(string source, string destination, CopyProgress callback,
        nint data, nint cancel, uint flags);

    // On Windows a recently written file can be open briefly without delete sharing.
    // Retry only the final rename. Directory.Move never replaces a competing destination.
    public static void PublishDirectory(string source, string destination, CancellationToken token)
    {
        MoveWithRetry(() => Directory.Move(source, destination), token);
    }

    internal static void MoveWithRetry(Action move, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                move();
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 5 &&
                ex is IOException or UnauthorizedAccessException && (ex.HResult & 0xffff) is 5 or 32 or 33)
            {
                // 50, 100, 200, 400, 800 ms. All production callers run on a worker thread.
                token.WaitHandle.WaitOne(50 << attempt);
            }
        }
    }

    // Temporary folders of this process that could not be removed, for instance because the share was gone.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Leftovers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Removes a private staging folder. Never throws for file errors: that would hide why the operation itself stopped.
    /// What remains is reported and removed before the next operation in the same location.
    /// </summary>
    public static void RemoveStaging(string path, IProgress<string>? progress = null)
    {
        if (TryRemove(path))
        {
            Leftovers.TryRemove(path, out _);
            return;
        }
        Leftovers[path] = 0;
        progress?.Report($"The temporary folder could not be removed yet: {path}. IntunePrepTool tries again before the next operation in this location.");
    }

    /// <summary>Removes what an earlier operation of this process had to leave behind inside this folder.</summary>
    public static void RemoveLeftovers(string folder, CancellationToken token)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        foreach (var path in Leftovers.Keys.Where(p => Path.GetFullPath(p).StartsWith(parent, StringComparison.OrdinalIgnoreCase)))
            if (BlockingIo.Run(() => TryRemove(path), token)) Leftovers.TryRemove(path, out _);
    }

    private static bool TryRemove(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!Directory.Exists(path)) return Directory.Exists(Path.GetDirectoryName(path)); // false: the location itself is unreachable
                // A native copy may have preserved the source's read-only flag.
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
                    if (file.IsReadOnly) file.IsReadOnly = false;
                Directory.Delete(path, recursive: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A virus scanner or an aborted network call can hold a file for a moment.
                if (attempt == 3 || BlockingIo.IsConnectionLoss(ex)) return false;
                Thread.Sleep(100 << attempt);
            }
        }
    }

    public void Finish()
    {
        if (_files > 0) progress?.Report($"Copied {_files} file(s) · {_bytes / 1048576d:N1} MiB{(_unblocked == 0 ? "" : $" · {_unblocked} unblocked")}.");
        Check();
    }
}
