using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Ai;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace IntunePrepTool.Mcp;

/// <summary>
/// The MCP server on an address of this PC, for tools that cannot start a program. The user starts it in IntunePrepTool.
/// It answers only programs on this PC that know the key, and no web pages.
/// </summary>
internal sealed class McpHttpServer : IAsyncDisposable
{
    private const int MaxBody = 4 * 1024 * 1024;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly JobList _jobs = new(TimeSpan.FromSeconds(20));
    private readonly McpHost.ServerOptions _options;
    private readonly byte[] _key;
    private readonly Task _loop;

    private McpHttpServer(McpHost.ServerOptions options, int port, string key)
    {
        _options = options;
        _key = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        _listener.Prefixes.Add($"http://localhost:{port}/");
        _listener.Start();
        _loop = Task.Run(ListenAsync);
    }

    /// <summary>Throws <see cref="HttpListenerException"/> when the port is in use.</summary>
    public static McpHttpServer Start(string root, AiAccess access, int port, string key, AiLibrary? library = null) =>
        Start(new McpHost.ServerOptions(PackageInspector.Create(root) ?? throw new ArgumentException("Select a local package folder.", nameof(root)), access, ActionServices.ForThisPc(), library), port, key);

    internal static McpHttpServer Start(McpHost.ServerOptions options, int port, string key) =>
        key.Length < 32 ? throw new ArgumentException("The key is too short.", nameof(key)) : new(options, port, key);

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(async () =>
            {
                try { await AnswerAsync(context.Request, context.Response).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { TryStatus(context.Response, 500); }
                finally
                {
                    try { context.Response.Close(); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { } // the client went away
                }
            });
        }
    }

    private static void TryStatus(HttpListenerResponse response, int status)
    {
        try { response.StatusCode = status; }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { } // the answer started already
    }

    private static bool Local(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsLoopback;

    private async Task AnswerAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        // Only this PC. A web page in the browser is refused by its Origin, also when it calls this address under another name.
        if (request.RemoteEndPoint?.Address is not { } from || !IPAddress.IsLoopback(from) || !Local("http://" + request.UserHostName) ||
            request.Headers["Origin"] is { Length: > 0 } origin && !Local(origin))
        {
            response.StatusCode = 403;
            return;
        }
        if (request.Url?.AbsolutePath.TrimEnd('/') != "/mcp")
        {
            response.StatusCode = 404;
            return;
        }
        var given = request.Headers["Authorization"] is { } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : "";
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), _key))
        {
            response.StatusCode = 401;
            response.AddHeader("WWW-Authenticate", "Bearer");
            return;
        }
        if (request.HttpMethod != "POST")
        {
            response.StatusCode = 405; // every call stands on its own: no streams and no sessions to end
            response.AddHeader("Allow", "POST");
            return;
        }
        if (await ReadAsync(request.InputStream).ConfigureAwait(false) is not { } message)
        {
            response.StatusCode = 400;
            return;
        }
        if (message is not JsonRpcRequest)
        {
            response.StatusCode = 202; // a notification, for example that the client is ready: there is no session to tell it to
            response.ContentLength64 = 0;
            return;
        }
        response.ContentType = "text/event-stream";
        response.AddHeader("Cache-Control", "no-store");
        response.SendChunked = true;
        await using var transport = new StreamableHttpServerTransport { Stateless = true };
        await using var server = McpHost.Create(_options, _jobs, _ => transport);
        var run = server.RunAsync(_stop.Token);
        await transport.HandlePostRequestAsync(message, response.OutputStream, _stop.Token).ConfigureAwait(false);
        await transport.DisposeAsync().ConfigureAwait(false);
        try { await run.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private async Task<JsonRpcMessage?> ReadAsync(Stream body)
    {
        using var data = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int count;
        while ((count = await body.ReadAsync(buffer, _stop.Token).ConfigureAwait(false)) > 0)
        {
            if (data.Length + count > MaxBody) return null;
            data.Write(buffer, 0, count);
        }
        try { return JsonSerializer.Deserialize(data.ToArray(), McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage))) as JsonRpcMessage; }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Close();
        await _loop.ConfigureAwait(false);
        await _jobs.DisposeAsync().ConfigureAwait(false);
    }
}
