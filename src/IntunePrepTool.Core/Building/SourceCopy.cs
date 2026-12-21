using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace IntunePrepTool.Core.Building;

// One instance per operation. Destinations are always inside a private staging directory.
internal sealed class SourceCopy(CancellationToken token, IProgress<string>? progress)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _bytes;
    private int _files;

    public void Check() => token.ThrowIfCancellationRequested();

    public void Copy(string from, string to)
    {
        Check();
        if (OperatingSystem.IsWindows())
        {
            // Keep the native copy semantics (timestamps, attributes and alternate streams).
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
                throw new IOException($"Could not copy {from}: {callbackError?.Message ?? new Win32Exception(error).Message}", callbackError);
            }
            _bytes += transferred;
        }
        else
        {
            File.Copy(from, to);
            _bytes += new FileInfo(to).Length;
        }
        _files++;
        Check();
    }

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

    public static void RemoveStaging(string path)
    {
        if (!Directory.Exists(path)) return;
        // A native copy may have preserved the source's read-only flag.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            if (file.IsReadOnly) file.IsReadOnly = false;
        Directory.Delete(path, recursive: true);
    }

    public void Finish()
    {
        if (_files > 0) progress?.Report($"Copied {_files} file(s) · {_bytes / 1048576d:N1} MiB.");
        Check();
    }
}
