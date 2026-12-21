using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace IntunePrepTool.Core.Tenants;

/// <summary>An error returned by Microsoft Graph, with its HTTP status and Graph error code.</summary>
public sealed class GraphException(HttpStatusCode status, string code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>Minimal Microsoft Graph v1.0 client (JSON in, JSON out) with a bearer token.</summary>
public sealed class GraphApi(HttpClient http, string accessToken, string baseUrl = GraphApi.BaseUrl)
{
    public const string BaseUrl = "https://graph.microsoft.com/v1.0/";

    /// <summary>Intune Win32 app upload uses the beta endpoint (rules, file commit), like the IntuneWin32App module.</summary>
    public const string BetaUrl = "https://graph.microsoft.com/beta/";

    public Task<JsonObject> GetAsync(string path, CancellationToken ct = default) => SendAsync(HttpMethod.Get, path, null, ct);

    public Task<JsonObject> PostAsync(string path, JsonObject body, CancellationToken ct = default) => SendAsync(HttpMethod.Post, path, body, ct);

    public Task<JsonObject> PatchAsync(string path, JsonObject body, CancellationToken ct = default) => SendAsync(HttpMethod.Patch, path, body, ct);

    public Task<JsonObject> DeleteAsync(string path, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, path, null, ct);

    private async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? path : baseUrl + path.TrimStart('/'));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = response.StatusCode.ToString();
            var message = text;
            try
            {
                var error = JsonNode.Parse(text)?["error"];
                code = error?["code"]?.GetValue<string>() ?? code;
                message = error?["message"]?.GetValue<string>() ?? message;
            }
            catch (System.Text.Json.JsonException) { }
            throw new GraphException(response.StatusCode, code, $"{(int)response.StatusCode} {code}: {message}");
        }

        return string.IsNullOrWhiteSpace(text) ? [] : JsonNode.Parse(text) as JsonObject ?? [];
    }

    /// <summary>
    /// Retries a call that fails because a new object has not replicated yet in Entra ID
    /// (e.g. a service principal right after its application was created).
    /// </summary>
    public static async Task<T> RetryWhileReplicatingAsync<T>(Func<Task<T>> call, IProgress<string>? progress,
        CancellationToken ct, int attempts = 8, int delaySeconds = 5)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call().ConfigureAwait(false);
            }
            catch (GraphException ex) when (attempt < attempts &&
                (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.BadRequest || ex.Code.Contains("NotFound", StringComparison.OrdinalIgnoreCase)))
            {
                progress?.Report($"Waiting for Entra ID to replicate ({attempt}/{attempts - 1})…");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct).ConfigureAwait(false);
            }
        }
    }
}
