using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.Mcp.Tests;

/// <summary>
/// The real AI clients against the local server, in a temporary profile and with a scripted model: no account, no tokens
/// and nothing in the profile of the user. Runs only when IPT_AI_CLIENTS is a folder with the npm packages.
/// </summary>
public sealed class ClientTests : IDisposable
{
    private sealed class ClientTheory : TheoryAttribute
    {
        public ClientTheory() { if (Clients is null) Skip = "Set IPT_AI_CLIENTS to a folder with the installed npm packages."; }
    }

    private static readonly string? Clients = Environment.GetEnvironmentVariable("IPT_AI_CLIENTS");
    private readonly string _work = Directory.CreateTempSubdirectory("IntunePrepTool AI client ").FullName;

    // The clients can keep files open for a moment after they exit.
    public void Dispose()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try { Directory.Delete(_work, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(500); }
        }
    }

    [ClientTheory]
    [InlineData(AiClient.ClaudeCode, true)]
    [InlineData(AiClient.ClaudeCode, false)]
    [InlineData(AiClient.Codex, true)]
    [InlineData(AiClient.CopilotCli, true)]
    [InlineData(AiClient.CopilotCli, false)]
    public async Task A_real_client_finds_the_server_and_reads_a_package(AiClient client, bool allowed)
    {
        var home = Directory.CreateDirectory(Path.Combine(_work, "home folder")).FullName;
        var packages = Directory.CreateDirectory(Path.Combine(_work, "my packages")).FullName;
        File.WriteAllText(Path.Combine(packages, "demo.iptpkg"),
            """{"name":"Demo","version":"1.2.3","customerName":"Example","components":[{"$kind":"powershell","context":"System","architecture":"X64","installCode":"$token = 'private-value'"}]}""");
        // A path with spaces, like Program Files.
        var server = Directory.CreateDirectory(Path.Combine(_work, "Program Files", "Mcp")).FullName;
        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory)) File.Copy(file, Path.Combine(server, Path.GetFileName(file)));
        var manager = new AiProfileManager(home);
        manager.Install(client, Path.Combine(server, OperatingSystem.IsWindows() ? "IntunePrepTool.Mcp.exe" : "IntunePrepTool.Mcp"), packages, true);

        using var model = new ScriptedModel("ipt_inspect", new JsonObject { ["path"] = "demo.iptpkg" });
        var output = "";
        // Codex starts a conversation after one second, also when a server is still starting. It remembers the tools
        // once the server has answered, so a cold start is only visible in the first session.
        for (var session = 0; session < (client == AiClient.Codex ? 3 : 1) && model.ToolResult is null; session++)
            output = await RunAsync(client, home, packages, model.Url, allowed);
        Assert.True(model.ToolResult is not null, "The tool was not called. " + output);
        if (allowed)
        {
            Assert.Contains("\"name\":\"Demo\"", model.ToolResult);
            Assert.Contains("\"version\":\"1.2.3\"", model.ToolResult);
        }
        else Assert.DoesNotContain("1.2.3", model.ToolResult);
        Assert.All(model.Requests, r => Assert.DoesNotContain("private-value", r));
        Assert.Contains("intunepreptool", model.Requests[0]); // the skill or the tool is announced to the model

        if (allowed)
        {
            // The same client with "Create, build and test": a new version, with files on disk as the result.
            manager.Install(client, manager.Inspect(client).ServerPath!, packages, true, access: AiAccess.Build);
            using var second = new ScriptedModel("ipt_update", new JsonObject { ["path"] = "demo.iptpkg", ["version"] = "2.0" });
            for (var session = 0; session < 3 && second.ToolResult is null; session++)
                output = await RunAsync(client, home, packages, second.Url, allowed, "ipt_update");
            // Codex exec cannot ask, so it refuses tools that write. That is the answer we want without a person.
            if (client == AiClient.Codex) Assert.False(File.Exists(Path.Combine(packages, "Demo 2.0", "Demo 2.0.iptpkg")));
            else Assert.True(File.Exists(Path.Combine(packages, "Demo 2.0", "Demo 2.0.iptpkg")), second.ToolResult + output);
        }

        // The client may have rewritten its settings: our entry is still recognized and can be removed.
        Assert.Equal(AiFileStatus.Managed, manager.Inspect(client).Server);
        manager.Remove(client);
        Assert.Equal(AiFileStatus.Absent, manager.Inspect(client).Server);
    }

    private async Task<string> RunAsync(AiClient client, string home, string folder, string url, bool allowed, string tool = "ipt_inspect")
    {
        const string prompt = "Summarize demo.iptpkg";
        var environment = new Dictionary<string, string>
        {
            ["HOME"] = home, ["USERPROFILE"] = home,
            ["APPDATA"] = Path.Combine(home, "AppData", "Roaming"), ["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local")
        };
        string package;
        string[] arguments;
        switch (client)
        {
            case AiClient.ClaudeCode:
                package = "@anthropic-ai/claude-code";
                arguments = ["-p", prompt, .. allowed ? new[] { "--allowedTools", "mcp__intunepreptool__" + tool } : []];
                environment["ANTHROPIC_BASE_URL"] = url;
                environment["ANTHROPIC_API_KEY"] = "stub";
                environment["DISABLE_AUTOUPDATER"] = environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
                break;
            case AiClient.Codex:
                package = "@openai/codex";
                arguments = ["exec", "--skip-git-repo-check", "-c", "model_provider=stub", "-c", "model=stub", "-c", "model_providers.stub.name=stub",
                    "-c", $"model_providers.stub.base_url={url}/v1", "-c", "model_providers.stub.wire_api=responses", prompt];
                // Codex asks Windows for the profile folder and ignores USERPROFILE.
                environment["CODEX_HOME"] = Path.Combine(home, ".codex");
                environment["RUST_LOG"] = "warn,codex_mcp=debug,codex_rmcp_client=debug,rmcp=info";
                break;
            default:
                package = "@github/copilot";
                arguments = ["-p", prompt, .. allowed ? new[] { "--allow-tool", $"intunepreptool({tool})" } : []];
                environment["COPILOT_PROVIDER_BASE_URL"] = url + "/v1";
                environment["COPILOT_PROVIDER_API_KEY"] = "stub";
                environment["COPILOT_MODEL"] = "stub";
                environment["COPILOT_AUTO_UPDATE"] = "false";
                break;
        }
        var root = Path.Combine(Clients!, "node_modules", package);
        var bin = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "package.json")))!["bin"]!.AsObject().Single().Value!.ToString();
        var program = Path.GetFullPath(Path.Combine(root, bin));
        var start = new ProcessStartInfo(program.EndsWith(".js", StringComparison.Ordinal) ? "node" : program)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (start.FileName == "node") start.ArgumentList.Add(program);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // Nothing of the signed-in user: no keys, no settings of a session that runs this test.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase) || k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("OPENAI", StringComparison.OrdinalIgnoreCase) || k.StartsWith("CODEX", StringComparison.OrdinalIgnoreCase) || k.StartsWith("COPILOT", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("GITHUB", StringComparison.OrdinalIgnoreCase) || k.StartsWith("GH_", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        foreach (var (name, value) in environment) start.Environment[name] = value;

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); return "The client did not stop within 120 seconds."; }
        var text = await output + await errors;
        return $"Exit code {process.ExitCode}. {text[..Math.Min(text.Length, 12000)]}";
    }
}
