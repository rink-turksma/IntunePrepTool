namespace IntunePrepTool.Core.Net;

/// <summary>The shared HttpClient of the app (Graph, downloads, Azure Storage uploads).</summary>
public static class HttpClients
{
    // Note (v21): a larger socket send buffer (v20, 4 MB) did not speed up uploads; it only hid the real
    // progress (data counted as sent while still in the buffer) and broke the stall detection. The OS default is used.
    public static HttpClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            // A blocked host (firewall that drops packets) fails after 30 s instead of hanging.
            ConnectTimeout = TimeSpan.FromSeconds(30),
            // Pick up DNS/proxy changes.
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // Parallel block uploads each need their own HTTP/1.1 connection.
            MaxConnectionsPerServer = 32
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("IntunePrepTool/2.0");
        return http;
    }
}
