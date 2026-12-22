using System.ComponentModel;
using System.Diagnostics;

namespace IntunePrepTool.Core.Building;

/// <summary>
/// Creates a .intunewin from a generated source folder with Microsoft's Win32 Content Prep Tool:
/// <c>IntuneWinAppUtil.exe -c &lt;source&gt; -s install.ps1 -o &lt;output&gt; -q</c>.
/// The result is &lt;output&gt;\install.intunewin.
/// </summary>
public sealed class IntuneWinBuilder : IIntuneWinBuilder
{
    /// <summary>Starts the tool and returns its exit code; output lines go to the callback. Replaceable in tests.</summary>
    public delegate Task<int> ProcessRunner(ProcessStartInfo startInfo, Action<string> output, CancellationToken ct);

    private readonly string _toolPath;
    private readonly ProcessRunner _run;

    public IntuneWinBuilder(string toolPath, ProcessRunner? run = null)
    {
        _toolPath = toolPath;
        _run = run ?? RunProcessAsync;
    }

    /// <summary>IntuneWinAppUtil.exe from the Prerequisites tools folder, or the 1.x install folder.</summary>
    public static string? FindTool(params string?[] folders) =>
        folders.Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => Path.Combine(f!, "IntuneWinAppUtil.exe"))
            .FirstOrDefault(File.Exists);

    public async Task<string> BuildAsync(string sourceFolder, string setupFile, string outputFolder,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = Path.Combine(outputFolder, Path.GetFileNameWithoutExtension(setupFile) + ".intunewin");
        // Never on the caller's thread: the folders can be on a slow share.
        var (files, size) = await Task.Run(() => BlockingIo.Run(() =>
        {
            if (!Directory.Exists(sourceFolder)) throw new DirectoryNotFoundException($"Source folder not found: {sourceFolder}");
            if (!File.Exists(Path.Combine(sourceFolder, setupFile))) throw new FileNotFoundException($"{setupFile} is missing in {sourceFolder}.");
            Directory.CreateDirectory(outputFolder);
            if (File.Exists(result)) File.Delete(result);
            var count = 0;
            long bytes = 0;
            foreach (var file in new DirectoryInfo(sourceFolder).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                count++;
                bytes += file.Length;
            }
            return (count, bytes);
        }, cancellationToken), cancellationToken).ConfigureAwait(false);
        foreach (var warning in SizeWarnings(size, FreeSpace(Path.GetTempPath()))) progress?.Report(warning);

        var startInfo = new ProcessStartInfo(_toolPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = outputFolder
        };
        foreach (var argument in new[] { "-c", sourceFolder, "-s", setupFile, "-o", outputFolder, "-q" })
            startInfo.ArgumentList.Add(argument);

        progress?.Report($"Packaging {files} file(s) · {size / 1048576d:N1} MiB");
        progress?.Report($"IntuneWinAppUtil.exe -c \"{sourceFolder}\" -s {setupFile} -o \"{outputFolder}\" -q");
        var complete = false;
        try
        {
            using var done = new CancellationTokenSource();
            var heartbeat = ReportWaitingAsync(progress, done.Token);
            int exitCode;
            try { exitCode = await _run(startInfo, line => progress?.Report(line), cancellationToken).ConfigureAwait(false); }
            finally
            {
                done.Cancel();
                await heartbeat.ConfigureAwait(false);
            }
            if (exitCode != 0) throw new InvalidOperationException($"IntuneWinAppUtil.exe ended with exit code {exitCode}.");
            var length = await Task.Run(() => BlockingIo.Run(() => File.Exists(result)
                ? new FileInfo(result).Length
                : throw new FileNotFoundException($"IntuneWinAppUtil.exe did not create {result}.", result), cancellationToken), cancellationToken).ConfigureAwait(false);
            progress?.Report($"Created {result} ({length / 1024.0:N0} KB)");
            complete = true;
            return result;
        }
        finally
        {
            // A half-written archive looks like a finished one in Explorer.
            if (!complete) await Task.Run(() => RemovePartial(result, progress), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Microsoft's documented limit for the size of one Win32 app.</summary>
    private const long IntuneLimit = 30L * 1024 * 1024 * 1024;

    /// <summary>Warnings only: the limit can change and the space the tool needs depends on the compression.</summary>
    internal static IEnumerable<string> SizeWarnings(long size, long? freeSpace)
    {
        if (size > IntuneLimit)
            yield return $"WARNING: the sources are {size / 1073741824d:N1} GB. Intune accepts Win32 apps up to 30 GB.";
        if (freeSpace is { } free && size > 100 * 1048576 && free < size * 2)
            yield return $"WARNING: {free / 1073741824d:N1} GB free on the drive with the temporary files. Packaging {size / 1073741824d:N1} GB may need about twice that size.";
    }

    internal static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // The tool itself is silent for minutes with a large package.
    private static async Task ReportWaitingAsync(IProgress<string>? progress, CancellationToken done)
    {
        if (progress is null) return;
        var watch = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), done).ConfigureAwait(false);
                progress.Report($"Still packaging… {watch.Elapsed:h\\:mm\\:ss}");
            }
        }
        catch (OperationCanceledException) { }
    }

    private static void RemovePartial(string file, IProgress<string>? progress)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(file);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4 || BlockingIo.IsConnectionLoss(ex))
                {
                    progress?.Report($"The incomplete archive could not be removed: {file}. Delete it yourself; don't upload it.");
                    return;
                }
                Thread.Sleep(100 << attempt);
            }
        }
    }

    private static async Task<int> RunProcessAsync(ProcessStartInfo startInfo, Action<string> output, CancellationToken ct)
    {
        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("IntuneWinAppUtil.exe could not be started.");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"IntuneWinAppUtil.exe could not be started: {ex.Message}", ex);
        }

        using (process)
        {
            process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) output(e.Data.TrimEnd()); };
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) output("ERROR: " + e.Data.TrimEnd()); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException) { }
                // Wait until it has really ended: only then its files are released.
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                throw;
            }
            return process.ExitCode;
        }
    }
}
