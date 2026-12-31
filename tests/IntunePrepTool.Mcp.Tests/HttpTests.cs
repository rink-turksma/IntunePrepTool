using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Persistence;
using ModelContextProtocol.Client;

namespace IntunePrepTool.Mcp.Tests;

/// <summary>The server on an address of this PC, with the client of the SDK and with raw requests.</summary>
public sealed class HttpTests : IAsyncLifetime
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly DirectoryInfo _work = Directory.CreateTempSubdirectory("ipt http ");
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false });
    private readonly int _port = FreePort();
    private McpHttpServer _server = null!;
    private Uri Address => new($"http://localhost:{_port}/mcp");

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    public Task InitializeAsync()
    {
        PackageProjectSerializer.Save(new PackageProject { Name = "Demo", Version = "1.0" }, Path.Combine(_work.FullName, "Demo.iptpkg"));
        _server = McpHttpServer.Start(_work.FullName, AiAccess.Read, _port, Key);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _http.Dispose();
        _work.Delete(true);
    }

    [Fact]
    public async Task A_client_with_the_key_uses_the_tools_that_are_allowed()
    {
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = Address, TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Key }
        }, _http));
        Assert.Equal("intunepreptool", client.ServerInfo?.Name);
        Assert.Equal(McpTools.For(AiAccess.Read), (await client.ListToolsAsync()).Select(t => t.Name));
        var info = Assert.IsType<JsonElement>((await client.CallToolAsync("ipt_info", new Dictionary<string, object?>())).StructuredContent);
        Assert.Equal("Demo.iptpkg", Assert.Single(info.GetProperty("packages").EnumerateArray()).GetString());
        var demo = Assert.IsType<JsonElement>((await client.CallToolAsync("ipt_inspect", new Dictionary<string, object?> { ["path"] = "Demo.iptpkg" })).StructuredContent);
        Assert.Equal("Demo", demo.GetProperty("name").GetString());
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.CallToolAsync("ipt_info", new Dictionary<string, object?>()).AsTask()));
        await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(() => client.CallToolAsync("ipt_build", new Dictionary<string, object?> { ["path"] = "Demo.iptpkg" }).AsTask());
    }

    private const string List = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""";

    private async Task<HttpStatusCode> Send(string? key, string body = List, string path = "/mcp", HttpMethod? method = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, new Uri(Address, path)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (key is not null) request.Headers.TryAddWithoutValidation("Authorization", key);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        // On Linux, .NET refuses another host itself and can then answer the next request on that connection with an empty 200.
        // Windows has its own server for this.
        if (headers.Any(h => h.Name == "Host")) request.Headers.ConnectionClose = true;
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.OK) Assert.DoesNotContain("ipt_", text);
        return response.StatusCode;
    }

    [Fact]
    public async Task Everything_else_is_refused()
    {
        Assert.Equal(HttpStatusCode.OK, await Send("Bearer " + Key));
        foreach (var key in new[] { null, "", "Bearer", "Bearer ", "Bearer " + Key[..^1], "Bearer " + Key + "0", "Basic " + Key, Key })
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(key));
        // A web page, also when its own name points to this PC.
        Assert.Equal(HttpStatusCode.Forbidden, await Send("Bearer " + Key, headers: ("Origin", "https://example.com")));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("Bearer " + Key, headers: ("Origin", "null")));
        Assert.Equal(HttpStatusCode.OK, await Send("Bearer " + Key, headers: ("Origin", "http://localhost:6274")));
        Assert.True(await Send("Bearer " + Key, headers: ("Host", "example.com")) is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.NotFound, await Send("Bearer " + Key, path: "/other"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, await Send("Bearer " + Key, method: HttpMethod.Delete));
        Assert.Equal(HttpStatusCode.BadRequest, await Send("Bearer " + Key, "no json"));
        Assert.Equal(HttpStatusCode.Accepted, await Send("Bearer " + Key, """{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        Assert.Equal(HttpStatusCode.OK, await Send("Bearer " + Key)); // still running
    }

    [Fact]
    public async Task A_second_server_on_the_port_fails_and_a_stopped_one_frees_it()
    {
        Assert.ThrowsAny<HttpListenerException>(() => McpHttpServer.Start(_work.FullName, AiAccess.Read, _port, Key));
        Assert.Throws<ArgumentException>(() => McpHttpServer.Start(_work.FullName, AiAccess.Read, FreePort(), "short"));
        await _server.DisposeAsync();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Send("Bearer " + Key));
        _server = McpHttpServer.Start(_work.FullName, AiAccess.Build, _port, Key);
        Assert.Equal(HttpStatusCode.OK, await Send("Bearer " + Key));
    }
}
