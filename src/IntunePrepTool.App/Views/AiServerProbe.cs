using System.Diagnostics;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.App.Views;

/// <summary>Probe the app's local sidecar. Never start a command taken from a client profile.</summary>
internal static class AiServerProbe
{
    internal static string Executable(string appDirectory) =>
        Path.Combine(appDirectory, "Mcp", "IntunePrepTool.Mcp.exe");

    internal static bool Available(string appDirectory)
    {
        var path = Executable(appDirectory);
        try
        {
            return File.Exists(path) && !new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint)
                && PackageFolder.Accessible(new DirectoryInfo(Path.GetDirectoryName(path)!));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static async Task<string> CheckAsync(string appDirectory, string packageRoot, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        if (!Available(appDirectory) || PackageFolder.Resolve(packageRoot) is not { } root)
            throw new InvalidOperationException("Check the MCP server and package folder.");

        var start = new ProcessStartInfo(Executable(appDirectory))
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.Combine(appDirectory, "Mcp"),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "--package-root", root }
        };
        using var process = Process.Start(start) ?? throw new IOException("Unable to start the local server.");
        try
        {
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            async Task<JsonElement> Request(string line, int id)
            {
                await process.StandardInput.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
                var response = await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
                if (response is null) throw new EndOfStreamException();
                var json = JsonElement.Parse(response);
                if (json.GetProperty("jsonrpc").GetString() != "2.0" || json.GetProperty("id").GetInt32() != id)
                    throw new InvalidDataException();
                return json.GetProperty("result");
            }

            var init = await Request("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"IntunePrepTool","version":"1"}}}""", 1).ConfigureAwait(false);
            if (init.GetProperty("serverInfo").GetProperty("name").GetString() != "intunepreptool")
                throw new InvalidDataException();
            const string initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
            await process.StandardInput.WriteLineAsync(initialized.AsMemory(), token).ConfigureAwait(false);
            var info = await Request("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"ipt_info","arguments":{}}}""", 2).ConfigureAwait(false);
            var data = info.GetProperty("structuredContent");
            var tools = data.GetProperty("tools").EnumerateArray().Select(t => t.GetString()).ToArray();
            if (data.GetProperty("mode").GetString() != "simple" ||
                !tools.Contains("ipt_info") || !tools.Contains("ipt_inspect"))
                throw new InvalidDataException();
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException();
            return data.GetProperty("version").GetString() ?? throw new InvalidDataException();
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { } // Exited between the check and Kill.
            }
        }
    }
}
