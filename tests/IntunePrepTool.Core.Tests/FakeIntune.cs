using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

/// <summary>Fake Graph (beta) + Azure Storage: records every request and answers like Intune does.</summary>
internal sealed class FakeIntune : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string Body)> Requests { get; } = [];
    public List<JsonObject> Apps { get; } = [];
    public string? Committed { get; private set; }
    /// <summary>The app that GET returns, for updates of an existing app.</summary>
    public JsonObject? Existing { get; init; }
    public bool FailPatch { get; init; }
    /// <summary>When set: these apps (ID, version) exist, others are not found.</summary>
    public Dictionary<string, string?>? Published { get; init; }
    private int _next;
    private bool _awaitingCommit;
    public bool FailStorage { get; init; }
    public bool StallStorage { get; init; }
    public int FirstBlockError;
    public int BlockListErrors;
    /// <summary>403 for this many requests to the first address of an app.</summary>
    public int Forbidden;
    public bool ForbiddenUntilRenewed { get; init; }
    public bool FailRenewal { get; init; }
    /// <summary>403 for every request once this many apps exist.</summary>
    public int ForbiddenFromApp { get; init; } = int.MaxValue;
    public int Renewals { get; private set; }
    private bool _renewed;
    public bool FailRelationships { get; init; }
    public bool DropRelationships { get; init; }
    public Action<JsonObject>? ChangeAssignment { get; init; }
    public bool AddAllDevices { get; init; }
    public Func<Uri, HttpResponseMessage>? AssignmentPage { get; init; }
    internal readonly Dictionary<string, JsonArray> Relationships = [];
    internal readonly Dictionary<string, JsonArray> Assignments = [];
    public bool DropFilterOnAssign { get; init; }
    public int PendingPolls { get; init; }
    private int _polls;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests) Requests.Add((request.Method, url, body));
        string json = "{}";
        if (url.StartsWith("https://storage.example/", StringComparison.Ordinal))
        {
            if (Apps.Count >= ForbiddenFromApp || url.Contains("sig=abc", StringComparison.Ordinal) &&
                (ForbiddenUntilRenewed || Interlocked.Decrement(ref Forbidden) >= 0))
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""
                        <?xml version="1.0" encoding="utf-8"?><Error><Code>AuthenticationFailed</Code><Message>Server failed to authenticate the request.</Message>
                        <AuthenticationErrorDetail>SAS identifier cannot be found for specified signed identifier</AuthenticationErrorDetail></Error>
                        """.Trim(), Encoding.UTF8, "application/xml")
                };
            if (StallStorage) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Interlocked.Exchange(ref FirstBlockError, 0) is > 0 and var status)
            {
                var error = new HttpResponseMessage((HttpStatusCode)status);
                error.Headers.RetryAfter = new(TimeSpan.Zero);
                return error;
            }
            if (url.Contains("comp=blocklist", StringComparison.Ordinal) && Interlocked.Decrement(ref BlockListErrors) >= 0)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return new HttpResponseMessage(HttpStatusCode.Created);
        }
        var path = url.Replace("https://graph.microsoft.com/beta/", string.Empty);
        if (request.Method == HttpMethod.Get && path.StartsWith("deviceAppManagement/mobileApps?", StringComparison.Ordinal))
            json = path.Contains("skiptoken", StringComparison.Ordinal)
                ? """{"value":[{"id":"old-2","displayName":"7-Zip","displayVersion":"23.01"}]}"""
                : """{"value":[{"id":"old-1","displayName":"Zoom","displayVersion":"5.0","publisher":"Zoom"}],"@odata.nextLink":"https://graph.microsoft.com/beta/deviceAppManagement/mobileApps?$skiptoken=x"}""";
        else if (request.Method == HttpMethod.Get && Published is not null && path.Split('/') is ["deviceAppManagement", "mobileApps", var published])
        {
            if (!Published.TryGetValue(published, out var version)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            json = new JsonObject { ["id"] = published, ["displayName"] = "Editor", ["displayVersion"] = version }.ToJsonString();
        }
        else if (request.Method == HttpMethod.Get && Existing is not null && path == "deviceAppManagement/mobileApps/old-1") json = Existing.ToJsonString();
        else if (request.Method == HttpMethod.Patch && FailPatch) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        else if (request.Method == HttpMethod.Get && path.StartsWith("groups/", StringComparison.Ordinal))
        {
            if (path.StartsWith("groups/gone", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            json = """{"id":"g1","displayName":"SG-Win-Devices"}""";
        }
        else if (request.Method == HttpMethod.Post && path == "deviceAppManagement/mobileApps")
        {
            Apps.Add(JsonNode.Parse(body)!.AsObject());
            json = $$"""{"id":"app-{{++_next}}"}""";
        }
        else if (request.Method == HttpMethod.Post && path.EndsWith("/contentVersions", StringComparison.Ordinal)) json = """{"id":"1"}""";
        else if (request.Method == HttpMethod.Post && path.EndsWith("/files", StringComparison.Ordinal))
        {
            _awaitingCommit = false;
            _renewed = false;
            json = """{"id":"file-1"}""";
        }
        else if (request.Method == HttpMethod.Get && path.EndsWith("/files/file-1", StringComparison.Ordinal))
            json = FailStorage ? """{"uploadState":"azureStorageUriRequestFailed"}"""
                : _polls++ < PendingPolls ? """{"uploadState":"azureStorageUriRequestPending"}"""
                : _renewed && !_awaitingCommit
                ? FailRenewal ? """{"uploadState":"azureStorageUriRenewalFailed"}""" : """{"uploadState":"azureStorageUriRenewalSuccess","azureStorageUri":"https://storage.example/blob?sig=new"}"""
                : !_awaitingCommit
                ? """{"uploadState":"azureStorageUriRequestSuccess","azureStorageUri":"https://storage.example/blob?sig=abc"}"""
                : """{"uploadState":"commitFileSuccess"}""";
        else if (request.Method == HttpMethod.Post && path.EndsWith("/updateRelationships", StringComparison.Ordinal))
        {
            if (FailRelationships)
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    { Content = new StringContent("""{"error":{"code":"BadRequest","message":"Supersedence not allowed"}}""", Encoding.UTF8, "application/json") };
            var id = path.Split('/')[2];
            var list = JsonNode.Parse(body)!["relationships"]!.AsArray();
            Relationships[id] = DropRelationships ? [] : JsonNode.Parse(list.ToJsonString())!.AsArray();
        }
        else if (request.Method == HttpMethod.Get && path.EndsWith("/relationships", StringComparison.Ordinal))
        {
            var id = path.Split('/')[2];
            json = new JsonObject { ["value"] = Relationships.TryGetValue(id, out var list) ? JsonNode.Parse(list.ToJsonString()) : new JsonArray() }.ToJsonString();
        }
        else if (request.Method == HttpMethod.Get && path.StartsWith("groups?", StringComparison.Ordinal))
            json = """{"value":[{"id":"g2","displayName":"SG-Win-Users","groupTypes":[],"securityEnabled":true},{"id":"g1","displayName":"SG-Win-Devices","groupTypes":["DynamicMembership"],"securityEnabled":true}]}""";
        else if (request.Method == HttpMethod.Get && path.StartsWith("deviceManagement/assignmentFilters", StringComparison.Ordinal))
            json = """{"value":[{"id":"f1","displayName":"Win11","platform":"windows10AndLater","assignmentFilterManagementType":"devices","rule":"(device.osVersion -startsWith \"10.0.22\")"},{"id":"f2","displayName":"iOS","platform":"iOS"},{"id":"f3","displayName":"Win apps","platform":"windows10AndLater","assignmentFilterManagementType":"apps"}]}""";
        else if (request.Method == HttpMethod.Post && path.EndsWith("/assign", StringComparison.Ordinal))
        {
            var id = path.Split('/')[2];
            var list = JsonNode.Parse(body)!["mobileAppAssignments"]!.AsArray();
            if (DropFilterOnAssign)
                foreach (var item in list) item!["target"]!.AsObject().Remove("deviceAndAppManagementAssignmentFilterId");
            foreach (var item in list.OfType<JsonObject>()) ChangeAssignment?.Invoke(item);
            if (AddAllDevices) list.Add(IntuneDirectory.Body(new AppAssignment { Target = AssignmentTargetKind.AllDevices }));
            Assignments[id] = JsonNode.Parse(list.ToJsonString())!.AsArray();
        }
        else if (request.Method == HttpMethod.Get && AssignmentPage is not null && request.RequestUri.AbsolutePath.EndsWith("/assignments", StringComparison.Ordinal))
            return AssignmentPage(request.RequestUri);
        else if (request.Method == HttpMethod.Get && path.EndsWith("/assignments", StringComparison.Ordinal))
        {
            var id = path.Split('/')[2];
            json = new JsonObject { ["value"] = Assignments.TryGetValue(id, out var list) ? JsonNode.Parse(list.ToJsonString()) : new JsonArray() }.ToJsonString();
        }
        else if (path.EndsWith("/renewUpload", StringComparison.Ordinal))
        {
            Renewals++;
            _renewed = true;
        }
        else if (path.EndsWith("/commit", StringComparison.Ordinal))
        {
            Committed = body;
            _awaitingCommit = true;
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
