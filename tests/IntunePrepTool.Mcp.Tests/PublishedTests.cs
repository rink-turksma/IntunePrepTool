using System.Diagnostics;
using System.Text.Json;
using IntunePrepTool.Core.Ai;
using ModelContextProtocol.Client;

namespace IntunePrepTool.Mcp.Tests;

/// <summary>The finished IntunePrepTool.exe as MCP server, with a real MSI. Started by build\release.ps1.</summary>
public sealed class PublishedTests : IDisposable
{
    private sealed class PublishedFact : FactAttribute
    {
        public PublishedFact() { if (Exe is null) Skip = "Set IPT_PUBLISHED_EXE and IPT_PUBLISHED_MSI."; }
    }

    private static readonly string? Exe = Environment.GetEnvironmentVariable("IPT_PUBLISHED_EXE") is { Length: > 0 } exe ? exe : null;
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("IntunePrepTool published ");

    public void Dispose() => _work.Delete(true);

    [PublishedFact]
    public async Task The_exe_makes_and_updates_a_package_from_a_real_msi()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        File.Copy(Environment.GetEnvironmentVariable("IPT_PUBLISHED_MSI")!, Path.Combine(_work.FullName, "app.msi"));
        var watch = Stopwatch.StartNew();
        // The real clients start the exe themselves, see ClientTests. The SDK uses a shell, so spaces need a relative command.
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Path.GetFileName(Exe)!, WorkingDirectory = Path.GetDirectoryName(Exe),
            Arguments = [McpTools.ServerOption, "--package-root", _work.FullName, McpTools.AllowChanges]
        }), cancellationToken: limit.Token);
        Console.WriteLine($"MCP server in the exe answered after {watch.ElapsedMilliseconds} ms.");
        Assert.Equal(McpTools.For(AiAccess.Build), (await client.ListToolsAsync(cancellationToken: limit.Token)).Select(t => t.Name));

        async Task<JsonElement> Call(string tool, bool failed, params (string, object?)[] arguments)
        {
            var result = await client.CallToolAsync(tool, arguments.ToDictionary(a => a.Item1, a => a.Item2), cancellationToken: limit.Token);
            var data = Assert.IsType<JsonElement>(result.StructuredContent);
            Assert.True(failed == (result.IsError == true), data.GetRawText());
            return data;
        }
        var customers = new IntunePrepTool.Core.Customers.JsonCustomerRepository().GetAll(); // empty on a build server
        var package = await Call("ipt_create_msi", false, ("msi", "app.msi"), ("app", "System-x64"), ("customer", customers.FirstOrDefault()?.Name));
        Assert.StartsWith("IntunePrepTool", package.GetProperty("name").GetString());
        Assert.Matches(@"^\d+\.\d+", package.GetProperty("version").GetString());
        var path = package.GetProperty("path").GetString();
        var summary = await Call("ipt_inspect", false, ("path", path));
        Assert.Equal("System-x64", summary.GetProperty("apps")[0].GetProperty("key").GetString());
        var update = await Call("ipt_update", false, ("path", path), ("version", "99.0"), ("msi", "app.msi"));
        Assert.Contains("same ProductCode", update.GetProperty("notes")[0].GetString());
        var check = await Call("ipt_validate", false, ("path", update.GetProperty("path").GetString()));
        Assert.All(check.GetProperty("issues").EnumerateArray(), i => Assert.Contains(i.GetProperty("field").GetString(), new[] { "customer", "contentPrepTool", "windowsSandbox" })); // nothing about the package itself

        var next = update.GetProperty("path").GetString();
        if (check.GetProperty("ready").GetBoolean())
        {
            var build = await Call("ipt_build", false, ("path", next));
            while (build.GetProperty("state").GetString() == "running") build = await Call("ipt_status", false, ("job", build.GetProperty("job").GetInt32()));
            Assert.Equal("done", build.GetProperty("state").GetString());
            var file = build.GetProperty("builds")[0].GetProperty("file").GetString()!;
            Assert.Equal("install.ps1", Core.Upload.IntuneWinFile.Read(Path.Combine(_work.FullName, file)).SetupFile);
            Assert.Equal("current", (await Call("ipt_validate", false, ("path", next))).GetProperty("builds")[0].GetProperty("state").GetString());
        }
        else await Call("ipt_build", true, ("path", next));
        // A build server has no Windows Sandbox: nothing may run on the machine itself.
        if (!Core.Prerequisites.WindowsSandboxPrerequisite.IsAvailable)
            Assert.Contains("Nothing was tested", (await Call("ipt_test", true, ("path", next))).GetProperty("error").GetString());
    }
}
