using System.Diagnostics;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using ModelContextProtocol.Client;

namespace IntunePrepTool.Mcp.Tests;

/// <summary>
/// One library, real servers in processes of their own. Elsewhere than on Windows each has its own profile, like two PCs. Windows
/// always gives the real profile, so there this only runs on the build server, as two windows of one user.
/// </summary>
public sealed class TwoProcessTests : IDisposable
{
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ipt two processes ");
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromMinutes(3));
    private readonly LibraryLocation _library;
    private readonly string _packages;
    private readonly string? _realSettings;
    private CancellationToken Token => _limit.Token;
    private static bool TwoPcs => !OperatingSystem.IsWindows();
    private static bool Possible => TwoPcs || Environment.GetEnvironmentVariable("IPT_REQUIRE_SHARE") == "1" && !File.Exists(AppPaths.SettingsFile);

    public TwoProcessTests()
    {
        _packages = _work.CreateSubdirectory("packages").FullName;
        var folder = _work.CreateSubdirectory("library").FullName;
        _library = new(folder, LibraryStore.CreateLocal(folder).LibraryId, LibraryMode.Local);
        if (!Possible) return;
        var settings = new AppSettings { Library = _library };
        if (TwoPcs)
            foreach (var pc in new[] { "pc1", "pc2" })
            {
                Directory.CreateDirectory(Path.Combine(_work.FullName, pc, ".local", "share"));
                JsonFileStore.Save(Path.Combine(_work.FullName, pc, ".IntunePrepTool", "2.0", "settings.json"), settings);
            }
        else JsonFileStore.Save(_realSettings = AppPaths.SettingsFile, settings);
    }

    public void Dispose()
    {
        if (_realSettings is not null) File.Delete(_realSettings);
        _limit.Dispose();
        _work.Delete(true);
    }

    private static string[] Arguments(string packages, Guid library) =>
        [Path.Combine(AppContext.BaseDirectory, "IntunePrepTool.Mcp.dll"), "--package-root", packages, .. McpTools.Options(AiAccess.Build, new AiLibrary(library, Add: true))];

    private Dictionary<string, string?> Profile(string pc) => TwoPcs ? new() { ["HOME"] = Path.Combine(_work.FullName, pc), ["XDG_DATA_HOME"] = null, ["XDG_CONFIG_HOME"] = null } : [];

    private Task<McpClient> ConnectAsync(string pc) => McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
    {
        Command = "dotnet", Arguments = Arguments(_packages, _library.LibraryId), WorkingDirectory = _work.FullName, EnvironmentVariables = Profile(pc)
    }), cancellationToken: Token);

    /// <summary>A package with a current build, so that no Content Prep Tool is needed.</summary>
    private async Task<string> PackageAsync(string name, int megabytes = 0)
    {
        var project = new PackageProject { Name = name, Version = "1.0" };
        var target = new AppTarget(InstallContext.System, PackageArchitecture.X64);
        project.Apps.Add(new PackageApp { Key = target.Key });
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target)).SetCode(false, "Write-Output 'demo'");
        if (megabytes > 0)
        {
            var source = Directory.CreateDirectory(Path.Combine(_packages, name + ".sources")).FullName;
            File.WriteAllBytes(Path.Combine(source, "data.bin"), new byte[megabytes << 20]);
            project.Apps[0].SourceFolder = source;
        }
        PackageBuild.Record(project, [await PackageBuild.BuildAsync(project, project.GetWin32Apps()[0], Path.Combine(_packages, name + ".build"), new ScriptGenerator(),
            new Core.Tests.FakeIntuneWinBuilder(), null, Token)]);
        PackageProjectSerializer.Save(project, Path.Combine(_packages, name + ".iptpkg"));
        return name + ".iptpkg";
    }

    /// <summary>Like a person would: someone else is editing, so try again a little later.</summary>
    private async Task<(JsonElement Data, bool Failed, int Busy)> AddAsync(McpClient client, string path)
    {
        for (var busy = 0; ; busy++)
        {
            var answer = await client.CallToolAsync("ipt_library_add", new Dictionary<string, object?> { ["path"] = path, ["shared"] = true }, cancellationToken: Token);
            var data = Assert.IsType<JsonElement>(answer.StructuredContent);
            if (answer.IsError == true && data.GetProperty("error").GetString()!.Contains("editing or saving"))
            {
                await Task.Delay(Random.Shared.Next(20, 120), Token);
                continue;
            }
            return (data, answer.IsError == true, busy);
        }
    }

    [Fact]
    public async Task Two_servers_fill_one_library_without_losing_anything()
    {
        if (!Possible) return;
        string[] first = [await PackageAsync("A1"), await PackageAsync("A2"), await PackageAsync("A3"), await PackageAsync("Same")];
        string[] second = [await PackageAsync("B1"), await PackageAsync("B2"), await PackageAsync("B3"), "Same.iptpkg"];
        await using var one = await ConnectAsync("pc1");
        await using var two = await ConnectAsync("pc2");
        async Task<List<bool>> All(McpClient client, string[] paths)
        {
            var failed = new List<bool>();
            foreach (var path in paths) failed.Add((await AddAsync(client, path)).Failed);
            return failed;
        }
        var results = await Task.WhenAll(All(one, first), All(two, second));
        // Both tried the same package: exactly one of them added it.
        Assert.Equal([false, false, false], results[0][..3]);
        Assert.Equal([false, false, false], results[1][..3]);
        Assert.True(results[0][3] ^ results[1][3]);
        var library = LibraryStore.Open(_library.Folder);
        Assert.Equal(["A1", "A2", "A3", "B1", "B2", "B3", "Same"], library.Summaries.Values.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal((7, 7), (library.Revision, library.Versions.Count));
        foreach (var version in library.Versions) LibraryPackages.Read(library, version.VersionId, verify: true);
        Assert.Equal(7, Directory.GetFileSystemEntries(Path.Combine(_library.Folder, "versions")).Length);
        Assert.Null(LibraryWriter.Current(_library));
        Assert.Empty(LibraryWriter.Takeovers(_library));
    }

    [Fact]
    public async Task A_server_that_is_killed_halfway_leaves_a_correct_library()
    {
        if (!Possible) return;
        await PackageAsync("Before");
        await using (var client = await ConnectAsync("pc1")) Assert.False((await AddAsync(client, "Before.iptpkg")).Failed);
        await PackageAsync("Large", megabytes: 250);

        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _work.FullName, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in Arguments(_packages, _library.LibraryId)) start.ArgumentList.Add(argument);
        foreach (var (name, value) in Profile("pc1")) start.Environment[name] = value;
        using (var victim = Process.Start(start)!)
        {
            await victim.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""");
            Assert.NotNull(await victim.StandardOutput.ReadLineAsync(Token));
            await victim.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await victim.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"ipt_library_add","arguments":{"path":"Large.iptpkg","shared":true}}}""");
            var versions = Path.Combine(_library.Folder, "versions");
            var answer = victim.StandardOutput.ReadLineAsync(Token).AsTask();
            while (!Directory.EnumerateDirectories(versions, ".add-*").Any())
            {
                // Without this a refusal, or a copy that was too quick, would only end in a timeout.
                if (answer.IsCompleted) Assert.Fail("The server answered before it could be stopped: " + await answer);
                await Task.Delay(2, Token);
            }
            victim.Kill(entireProcessTree: true);
            await victim.WaitForExitAsync(Token);
        }

        // Readers see the library as it was, and the interrupted session is still there.
        var library = LibraryStore.Open(_library.Folder);
        Assert.Equal(["Before"], library.Summaries.Values.Select(e => e.Name));
        Assert.NotNull(LibraryWriter.Current(_library));
        if (TwoPcs)
        {
            // Another PC cannot know whether that session has ended.
            await using var other = await ConnectAsync("pc2");
            var busy = await other.CallToolAsync("ipt_library_add", new Dictionary<string, object?> { ["path"] = "Large.iptpkg", ["shared"] = true }, cancellationToken: Token);
            Assert.True(busy.IsError);
        }
        // The same PC can, and what was left behind disappears.
        await using var again = await ConnectAsync("pc1");
        Assert.False((await AddAsync(again, "Large.iptpkg")).Failed);
        library = LibraryStore.Open(_library.Folder);
        Assert.Equal(2, library.Versions.Count);
        foreach (var version in library.Versions) LibraryPackages.Read(library, version.VersionId, verify: true);
        Assert.Equal(2, Directory.GetFileSystemEntries(Path.Combine(_library.Folder, "versions")).Length);
        Assert.Null(LibraryWriter.Current(_library));
        Assert.Empty(LibraryWriter.Takeovers(_library));
    }
}
