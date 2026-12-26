using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Ai;
using Tomlyn;
using Tomlyn.Model;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace IntunePrepTool.Mcp.Tests;

public sealed partial class ServerTests : IDisposable
{
    private static readonly string ServerPath = Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "IntunePrepTool.Mcp.exe" : "IntunePrepTool.Mcp");
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "IntunePrepTool.Mcp.dll");
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("IntunePrepTool MCP test ");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private CancellationToken Token => _timeout.Token;

    private Task<McpClient> ConnectAsync(string? packageRoot = null, params string[] options) =>
        McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            // A Windows shell can split the SDK command when both the executable and root
            // contain spaces. Pass both paths as arguments. The raw stdio test runs the exe directly.
            Command = "dotnet",
            Arguments = packageRoot is null
                ? [ServerDll]
                : [ServerDll, "--package-root", packageRoot, .. options],
            WorkingDirectory = _work.FullName,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["HOME"] = _work.FullName,
                ["USERPROFILE"] = _work.FullName,
                ["LOCALAPPDATA"] = _work.FullName,
                ["APPDATA"] = _work.FullName
            }
        }), cancellationToken: Token);

    [Fact]
    public async Task Discovery_and_info_match_the_build_without_a_configured_profile()
    {
        await using (var client = await ConnectAsync())
        {
            var tool = Assert.Single(await client.ListToolsAsync(cancellationToken: Token)).ProtocolTool;
            Assert.Equal("ipt_info", tool.Name);
            Assert.True(tool.Annotations?.ReadOnlyHint);
            Assert.False(tool.Annotations?.OpenWorldHint);
            Assert.Empty(tool.InputSchema.GetProperty("properties").EnumerateObject());
            Assert.False(tool.InputSchema.GetProperty("additionalProperties").GetBoolean());

            var result = await client.CallToolAsync(tool.Name, new Dictionary<string, object?>(), cancellationToken: Token);
            Assert.NotEqual(true, result.IsError);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            var data = Assert.IsType<JsonElement>(result.StructuredContent);
            Assert.True(JsonElement.DeepEquals(data, JsonElement.Parse(text)));
            Assert.Equal(1, data.GetProperty("schema").GetInt32());
            Assert.Equal("simple", data.GetProperty("mode").GetString());
            Assert.Equal(tool.Name, Assert.Single(data.GetProperty("tools").EnumerateArray()).GetString());
            Assert.NotNull(client.ServerInfo);
            Assert.Equal("intunepreptool", client.ServerInfo.Name);
            Assert.Equal(typeof(ServerTests).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
                data.GetProperty("version").GetString());
            Assert.Equal(client.ServerInfo.Version, data.GetProperty("version").GetString());
            Assert.Equal(5, data.EnumerateObject().Count());
            Assert.Empty(data.GetProperty("packages").EnumerateArray());
        }
        Assert.Empty(_work.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("unknown_tool")]
    [InlineData("ipt_inspect")]
    [InlineData("ipt_info")]
    public async Task Invalid_requests_are_rejected_without_echoing_input_or_breaking_the_session(string name)
    {
        await using var client = await ConnectAsync();
        var args = new Dictionary<string, object?>();
        if (name == "ipt_info") args.Add("unexpected", "private fixture value");
        var error = await Assert.ThrowsAsync<McpProtocolException>(() =>
            client.CallToolAsync(name, args, cancellationToken: Token).AsTask());
        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
        Assert.DoesNotContain("private fixture value", error.Message);
        var valid = await client.CallToolAsync("ipt_info", cancellationToken: Token);
        Assert.NotEqual(true, valid.IsError);
        Assert.NotNull(valid.StructuredContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, AiClient.ClaudeCode)]
    [InlineData(true, AiClient.Codex)]
    [InlineData(true, AiClient.CopilotCli)]
    [InlineData(true, AiClient.ClaudeDesktop)]
    public async Task Stdio_only_emits_compact_protocol_messages_and_stops_on_eof(bool inspect, AiClient? profile = null)
    {
        var start = new ProcessStartInfo(ServerPath)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _work.FullName,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        if (inspect)
        {
            if (profile is { } client)
                ApplyTestRegistration(start, client);
            else
            {
                start.ArgumentList.Add("--package-root");
                start.ArgumentList.Add(_work.FullName);
            }
            File.WriteAllText(Path.Combine(_work.FullName, "demo.iptpkg"),
                """{"name":"Demo","version":"1.0","customerName":"Example","components":[]}""");
        }
        using var process = Process.Start(start)!;
        try
        {
            var errors = process.StandardError.ReadToEndAsync(Token);
            async Task<JsonElement> Request(string line, int id)
            {
                await process.StandardInput.WriteLineAsync(line.AsMemory(), Token);
                var response = await process.StandardOutput.ReadLineAsync(Token);
                Assert.NotNull(response);
                if (id == 2) Assert.InRange(Encoding.UTF8.GetByteCount(response), 1, 1024);
                var message = JsonElement.Parse(response);
                Assert.Equal("2.0", message.GetProperty("jsonrpc").GetString());
                Assert.Equal(id, message.GetProperty("id").GetInt32());
                return message.GetProperty("result");
            }

            var init = await Request("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""", 1);
            Assert.True(init.GetProperty("capabilities").TryGetProperty("tools", out _));
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            if (profile is not null)
            {
                var info = await Request("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"ipt_info","arguments":{}}}""", 3);
                var tools = info.GetProperty("structuredContent").GetProperty("tools");
                Assert.Equal(McpTools.For(AiAccess.Read), tools.EnumerateArray().Select(t => t.GetString()));
            }
            var result = await Request(inspect
                ? """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"ipt_inspect","arguments":{"path":"demo.iptpkg"}}}"""
                : """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"ipt_info","arguments":{}}}""", 2);
            Assert.Equal(inspect ? "Demo" : "simple", result.GetProperty("structuredContent").GetProperty(inspect ? "name" : "mode").GetString());
            process.StandardInput.Close();
            await process.WaitForExitAsync(Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await process.StandardOutput.ReadToEndAsync(Token));
            Assert.Empty(await errors);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    private void ApplyTestRegistration(ProcessStartInfo start, AiClient client)
    {
        var home = _work.CreateSubdirectory("temporary profile").FullName;
        if (client == AiClient.ClaudeDesktop) Directory.CreateDirectory(Path.Combine(home, "AppData", "Local", "Claude-Data", "claude_pzs8sxrjxfjjc"));
        var manager = new AiProfileManager(home);
        manager.Install(client, ServerPath, _work.FullName, true);
        if (client == AiClient.Codex)
        {
            var toml = File.ReadAllText(Path.Combine(home, ".codex", "config.toml"));
            var config = TomlSerializer.Deserialize<TomlTable>(toml)!;
            var servers = Assert.IsType<TomlTable>(config["mcp_servers"]);
            var server = Assert.IsType<TomlTable>(servers["intunepreptool"]);
            start.FileName = Assert.IsType<string>(server["command"]);
            foreach (var arg in Assert.IsType<TomlArray>(server["args"]))
                start.ArgumentList.Add(Assert.IsType<string>(arg));
        }
        else
        {
            var file = client switch
            {
                AiClient.ClaudeCode => ".claude.json",
                AiClient.ClaudeDesktop => "AppData/Local/Claude-Data/claude_pzs8sxrjxfjjc/claude_desktop_config.json",
                _ => ".copilot/mcp-config.json"
            };
            var config = JsonElement.Parse(File.ReadAllText(Path.Combine(home, file)));
            var server = config.GetProperty("mcpServers").GetProperty("intunepreptool");
            if (client != AiClient.ClaudeDesktop) Assert.Equal(client == AiClient.ClaudeCode ? "stdio" : "local", server.GetProperty("type").GetString());
            start.FileName = server.GetProperty("command").GetString()!;
            foreach (var arg in server.GetProperty("args").EnumerateArray()) start.ArgumentList.Add(arg.GetString()!);
        }
        Assert.Equal(ServerPath, start.FileName);
        Assert.Equal(["--package-root", _work.FullName], start.ArgumentList);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        _work.Delete(recursive: true);
    }
}
