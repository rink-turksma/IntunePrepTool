using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IntunePrepTool.Mcp.Tests;

/// <summary>
/// Stands in for the online model on localhost, so a real AI client can be tested without an account or tokens.
/// It asks for one tool and then stops. Speaks the protocols of the three clients.
/// </summary>
internal sealed class ScriptedModel : IDisposable
{
    private readonly HttpListener _listener;
    private readonly string _tool;
    private readonly JsonObject _arguments;

    /// <summary>Everything the client sent to the model.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>What the client reported back for the tool.</summary>
    public string? ToolResult { get; private set; }

    public string Url { get; }

    public ScriptedModel(string tool, JsonObject arguments)
    {
        _tool = tool;
        _arguments = arguments;
        for (var attempt = 0; ; attempt++)
        {
            Url = $"http://localhost:{Random.Shared.Next(20000, 60000)}";
            // Windows disposes a listener that could not start.
            _listener = new HttpListener();
            _listener.Prefixes.Add(Url + "/");
            try { _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 10) { }
        }
        _ = Task.Run(ServeAsync);
    }

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
            try { await AnswerAsync(context); }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { }
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        var path = context.Request.Url!.AbsolutePath;
        var request = body.Length == 0 ? null : JsonNode.Parse(body) as JsonObject;
        string answer;
        if (context.Request.HttpMethod != "POST" || request is null)
            answer = """{"object":"list","data":[{"id":"stub","object":"model"}],"models":[]}""";
        else if (path.EndsWith("/count_tokens", StringComparison.Ordinal)) answer = """{"input_tokens":1}""";
        else
        {
            lock (Requests) Requests.Add(body);
            answer = path.EndsWith("/messages", StringComparison.Ordinal) ? Anthropic(request)
                : path.EndsWith("/responses", StringComparison.Ordinal) ? Responses(request) : Completions(request);
            context.Response.ContentType = "text/event-stream";
        }
        await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer));
        context.Response.Close();
    }

    private static string Event(JsonObject data) => $"event: {data["type"]}\ndata: {data.ToJsonString()}\n\n";

    private static string Text(JsonNode? content) => content is JsonValue ? content.ToString() : content?.ToJsonString(new JsonSerializerOptions
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "";

    private string Anthropic(JsonObject request)
    {
        var names = request["tools"]?.AsArray().Select(t => t?["name"]?.ToString()).ToList() ?? [];
        var name = names.FirstOrDefault(n => n?.EndsWith("__" + _tool, StringComparison.Ordinal) == true);
        var results = request["messages"]!.AsArray().Select(m => m?["content"]).OfType<JsonArray>().SelectMany(c => c)
            .Where(c => c?["type"]?.ToString() == "tool_result").ToList();
        if (results.FirstOrDefault(r => r?["tool_use_id"]?.ToString() == "toolu_call") is { } result) ToolResult = Text(result["content"]);
        JsonObject? use = null;
        // Claude Code loads MCP tools on demand: look the tool up first, like a model does.
        if (name is null && names.Contains("ToolSearch") && results.Count == 0)
            use = new() { ["id"] = "toolu_search", ["name"] = "ToolSearch", ["input"] = new JsonObject { ["query"] = "select:mcp__intunepreptool__" + _tool } };
        else if (name is not null && ToolResult is null)
            use = new() { ["id"] = "toolu_call", ["name"] = name, ["input"] = _arguments.DeepClone() };
        var block = use is null ? new JsonObject { ["type"] = "text", ["text"] = "" }
            : new JsonObject { ["type"] = "tool_use", ["id"] = use["id"]!.DeepClone(), ["name"] = use["name"]!.DeepClone(), ["input"] = new JsonObject() };
        var delta = use is null ? new JsonObject { ["type"] = "text_delta", ["text"] = "Done" }
            : new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = use["input"]!.ToJsonString() };
        return Event(new() { ["type"] = "message_start", ["message"] = new JsonObject
               {
                   ["id"] = "m", ["type"] = "message", ["role"] = "assistant", ["model"] = "stub", ["content"] = new JsonArray(),
                   ["usage"] = new JsonObject { ["input_tokens"] = 1, ["output_tokens"] = 1 }
               } }) +
               Event(new() { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = block }) +
               Event(new() { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = delta }) +
               Event(new() { ["type"] = "content_block_stop", ["index"] = 0 }) +
               Event(new() { ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = use is null ? "end_turn" : "tool_use" },
                   ["usage"] = new JsonObject { ["output_tokens"] = 1 } }) +
               Event(new() { ["type"] = "message_stop" });
    }

    private string Responses(JsonObject request)
    {
        string? group = null, name = null;
        foreach (var tool in request["tools"]?.AsArray() ?? [])
        {
            var inner = tool?["type"]?.ToString() == "namespace" ? tool["tools"]!.AsArray() : [];
            if (inner.Any(t => t?["name"]?.ToString() == _tool)) (group, name) = (tool!["name"]!.ToString(), _tool);
            else if (tool?["name"]?.ToString().EndsWith(_tool, StringComparison.Ordinal) == true) name = tool["name"]!.ToString();
        }
        if (request["input"]!.AsArray().FirstOrDefault(i => i?["type"]?.ToString() == "function_call_output") is { } output) ToolResult = Text(output["output"]);
        var item = name is not null && ToolResult is null
            ? new JsonObject { ["type"] = "function_call", ["id"] = "f", ["call_id"] = "c", ["name"] = name, ["arguments"] = _arguments.ToJsonString() }
            : new JsonObject { ["type"] = "message", ["id"] = "m", ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = "Done" }) };
        if (group is not null && item["call_id"] is not null) item["namespace"] = group;
        return Event(new() { ["type"] = "response.created", ["response"] = new JsonObject { ["id"] = "r" } }) +
               Event(new() { ["type"] = "response.output_item.done", ["output_index"] = 0, ["item"] = item }) +
               Event(new() { ["type"] = "response.completed", ["response"] = new JsonObject
               {
                   ["id"] = "r", ["usage"] = new JsonObject { ["input_tokens"] = 1, ["output_tokens"] = 1, ["total_tokens"] = 2 }
               } });
    }

    private string Completions(JsonObject request)
    {
        var name = request["tools"]?.AsArray().Select(t => t?["function"]?["name"]?.ToString()).FirstOrDefault(n => n?.EndsWith(_tool, StringComparison.Ordinal) == true);
        if (request["messages"]!.AsArray().FirstOrDefault(m => m?["role"]?.ToString() == "tool") is { } output) ToolResult = Text(output["content"]);
        var call = name is not null && ToolResult is null;
        var delta = call
            ? new JsonObject { ["role"] = "assistant", ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = 0, ["id"] = "c", ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = name, ["arguments"] = _arguments.ToJsonString() } }) }
            : new JsonObject { ["role"] = "assistant", ["content"] = "Done" };
        static string Chunk(JsonObject delta, string? finish) => "data: " + new JsonObject
        {
            ["id"] = "c", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = "stub",
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish })
        }.ToJsonString() + "\n\n";
        return Chunk(delta, null) + Chunk([], call ? "tool_calls" : "stop") + "data: [DONE]\n\n";
    }
}
