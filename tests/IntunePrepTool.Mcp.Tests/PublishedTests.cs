using System.Diagnostics;
using System.Text.Json;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Packaging;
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
        var package = await Call("ipt_create", false, ("file", "app.msi"), ("app", "System-x64"), ("customer", customers.FirstOrDefault()?.Name));
        Assert.StartsWith("IntunePrepTool", package.GetProperty("name").GetString());
        Assert.Matches(@"^\d+\.\d+", package.GetProperty("version").GetString());
        var path = package.GetProperty("path").GetString();
        var summary = await Call("ipt_inspect", false, ("path", path));
        Assert.Equal("System-x64", summary.GetProperty("apps")[0].GetProperty("key").GetString());
        var update = await Call("ipt_update", false, ("path", path), ("version", "99.0"), ("file", "app.msi"));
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

    /// <summary>
    /// IPT_INSTALLERS is a folder with small real installers named after their technology, such as nullsoft.exe and inno.exe.
    /// </summary>
    [PublishedFact]
    public async Task The_exe_makes_packages_from_exe_msix_and_powershell()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        File.Copy(Exe!, Path.Combine(_work.FullName, "tool.exe"));
        using (var msix = System.IO.Compression.ZipFile.Open(Path.Combine(_work.FullName, "app.msix"), System.IO.Compression.ZipArchiveMode.Create))
        using (var writer = new StreamWriter(msix.CreateEntry("AppxManifest.xml").Open()))
            writer.Write("""<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Identity Name="Contoso.App" Publisher="CN=Contoso" Version="1.2.0.0" ProcessorArchitecture="x64"/></Package>""");
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Path.GetFileName(Exe)!, WorkingDirectory = Path.GetDirectoryName(Exe),
            Arguments = [McpTools.ServerOption, "--package-root", _work.FullName, McpTools.AllowChanges]
        }), cancellationToken: limit.Token);
        var customer = new IntunePrepTool.Core.Customers.JsonCustomerRepository().GetAll().FirstOrDefault()?.Name;
        async Task<JsonElement> Call(string tool, bool failed, params (string, object?)[] arguments)
        {
            var result = await client.CallToolAsync(tool, arguments.ToDictionary(a => a.Item1, a => a.Item2), cancellationToken: limit.Token);
            var data = Assert.IsType<JsonElement>(result.StructuredContent);
            Assert.True(failed == (result.IsError == true), data.GetRawText());
            return data;
        }

        // This program is not an installer: its arguments are not known.
        Assert.Contains("silent install arguments", (await Call("ipt_create", true, ("file", "tool.exe"), ("customer", customer))).GetProperty("error").GetString());
        var tool = await Call("ipt_create", false, ("file", "tool.exe"), ("customer", customer), ("arguments", "/none"), ("name", "Tool"));
        Assert.Matches(@"^\d+\.\d+", tool.GetProperty("version").GetString());
        var app = await Call("ipt_create", false, ("file", "app.msix"), ("customer", customer));
        Assert.Equal(("Contoso.App", "1.2.0.0", "System-x64"), (app.GetProperty("name").GetString(), app.GetProperty("version").GetString(), app.GetProperty("app").GetString()));
        var family = ((MsixComponent)PackageProjectSerializer.Load(Path.Combine(_work.FullName, app.GetProperty("path").GetString()!)).Components[0]).PackageFamilyName;
        Assert.Matches(@"^Contoso\.App_[a-z0-9]{13}$", family);
        var script = await Call("ipt_create", false, ("code", "Write-Output 'demo'\nexit 0"), ("uninstall_code", "exit 0"), ("customer", customer), ("name", "Settings"));

        foreach (var path in new[] { app, script }.Select(p => p.GetProperty("path").GetString()))
        {
            if (!(await Call("ipt_validate", false, ("path", path))).GetProperty("ready").GetBoolean()) continue; // no Content Prep Tool
            var build = await Call("ipt_build", false, ("path", path));
            while (build.GetProperty("state").GetString() == "running") build = await Call("ipt_status", false, ("job", build.GetProperty("job").GetInt32()));
            Assert.Equal("done", build.GetProperty("state").GetString());
        }

        var installers = Environment.GetEnvironmentVariable("IPT_INSTALLERS") is { Length: > 0 } folder ? Directory.GetFiles(folder, "*.exe") : [];
        foreach (var installer in installers)
        {
            var type = Path.GetFileNameWithoutExtension(installer);
            Assert.Equal(type, ExeMetadata.Read(installer).InstallerType);
            File.Copy(installer, Path.Combine(_work.FullName, type + ".exe"));
            var made = await Call("ipt_create", false, ("file", type + ".exe"), ("customer", customer), ("name", "Made with " + type));
            Assert.Contains(type, made.GetProperty("notes")[0].GetString());
            Assert.Matches(@"^\d+", made.GetProperty("version").GetString());
            Console.WriteLine($"Recognized {type}: version {made.GetProperty("version").GetString()}.");
        }
        if (!Core.Prerequisites.WindowsSandboxPrerequisite.IsAvailable)
            Assert.Contains("Nothing was installed", (await Call("ipt_exe_uninstall", true, ("path", tool.GetProperty("path").GetString()))).GetProperty("error").GetString());
    }
}
