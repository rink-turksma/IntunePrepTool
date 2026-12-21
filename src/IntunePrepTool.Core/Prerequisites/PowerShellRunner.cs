using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace IntunePrepTool.Core.Prerequisites;

public sealed record PowerShellResult(int ExitCode, bool Cancelled, string Output)
{
    public bool Success => !Cancelled && ExitCode == 0;
}

/// <summary>
/// Runs a script in Windows PowerShell 5.1, optionally elevated (one UAC prompt).
/// Output is written to a log file by the script and read live, which also works for
/// elevated processes (whose output cannot be redirected).
/// </summary>
public sealed class PowerShellRunner
{
    private const string ExitMarker = "__IPT_EXIT__:";

    public async Task<PowerShellResult> RunAsync(string script, bool elevated, IProgress<string>? output = null, CancellationToken ct = default)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "IntunePrepTool", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var scriptPath = Path.Combine(workDir, "run.ps1");
        var logPath = Path.Combine(workDir, "output.log");
        var all = new StringBuilder();

        try
        {
            // UTF-8 with BOM so Windows PowerShell 5.1 reads non-ASCII characters correctly.
            await File.WriteAllTextAsync(scriptPath, Wrap(script, logPath), new UTF8Encoding(true), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(logPath, string.Empty, ct).ConfigureAwait(false);

            var startInfo = new ProcessStartInfo(LocalEnvironment.WindowsPowerShellPath,
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"");

            if (elevated)
            {
                startInfo.UseShellExecute = true;
                startInfo.Verb = "runas";
                startInfo.WindowStyle = ProcessWindowStyle.Hidden;
            }
            else
            {
                startInfo.UseShellExecute = false;
                startInfo.CreateNoWindow = true;
            }

            Process? process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                output?.Report("Administrator approval was declined. Nothing was changed.");
                return new PowerShellResult(-1, Cancelled: true, string.Empty);
            }

            if (process is null)
                return new PowerShellResult(-1, false, "PowerShell could not be started.");

            using (process)
            {
                long position = 0;
                int? markerExit = null;

                void ReadNew()
                {
                    using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (stream.Length <= position) return;
                    stream.Seek(position, SeekOrigin.Begin);
                    using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
                    var text = reader.ReadToEnd();
                    var lastNewline = text.LastIndexOf('\n');
                    if (lastNewline < 0) return; // wait for a complete line
                    var complete = text[..(lastNewline + 1)];
                    position += Encoding.UTF8.GetByteCount(complete);

                    foreach (var line in complete.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0))
                    {
                        if (line.StartsWith(ExitMarker, StringComparison.Ordinal))
                        {
                            markerExit = int.TryParse(line[ExitMarker.Length..], out var code) ? code : 1;
                            continue;
                        }
                        all.AppendLine(line);
                        output?.Report(line);
                    }
                }

                while (!process.HasExited)
                {
                    if (ct.IsCancellationRequested)
                    {
                        try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                        return new PowerShellResult(-1, true, all.ToString());
                    }

                    ReadNew();
                    await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
                }

                ReadNew();
                int exitCode;
                try { exitCode = process.ExitCode; }
                catch (InvalidOperationException) { exitCode = markerExit ?? 1; }

                return new PowerShellResult(markerExit ?? exitCode, false, all.ToString());
            }
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Wraps the script: every output stream goes to the log file, and errors become an exit code.</summary>
    internal static string Wrap(string script, string logPath) => $$"""
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $iptLog = {{Safe.Quote(logPath)}}
        $iptEncoding = New-Object System.Text.UTF8Encoding($false)
        function Write-IptLog([string]$Message) {
            [System.IO.File]::AppendAllText($iptLog, $Message + [Environment]::NewLine, $iptEncoding)
        }
        try {
            & {
        {{script}}
            } *>&1 | ForEach-Object { Write-IptLog (($_ | Out-String).TrimEnd()) }
            Write-IptLog '{{ExitMarker}}0'
            exit 0
        }
        catch {
            Write-IptLog ('ERROR: ' + $_.Exception.Message)
            Write-IptLog '{{ExitMarker}}1'
            exit 1
        }
        """;
}
