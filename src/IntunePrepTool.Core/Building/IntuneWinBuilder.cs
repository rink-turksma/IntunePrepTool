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
        if (!Directory.Exists(sourceFolder)) throw new DirectoryNotFoundException($"Source folder not found: {sourceFolder}");
        if (!File.Exists(Path.Combine(sourceFolder, setupFile))) throw new FileNotFoundException($"{setupFile} is missing in {sourceFolder}.");
        Directory.CreateDirectory(outputFolder);
        var result = Path.Combine(outputFolder, Path.GetFileNameWithoutExtension(setupFile) + ".intunewin");
        if (File.Exists(result)) File.Delete(result);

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

        progress?.Report($"IntuneWinAppUtil.exe -c \"{sourceFolder}\" -s {setupFile} -o \"{outputFolder}\" -q");
        var exitCode = await _run(startInfo, line => progress?.Report(line), cancellationToken).ConfigureAwait(false);
        if (exitCode != 0) throw new InvalidOperationException($"IntuneWinAppUtil.exe ended with exit code {exitCode}.");
        if (!File.Exists(result)) throw new FileNotFoundException($"IntuneWinAppUtil.exe did not create {result}.", result);
        progress?.Report($"Created {result} ({new FileInfo(result).Length / 1024.0:N0} KB)");
        return result;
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
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }
            return process.ExitCode;
        }
    }
}
