using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace IntunePrepTool.Core.Ai;

/// <summary>Edits only the named server. Other entries can contain credentials and must stay local.</summary>
internal static class McpConfiguration
{
    internal const string Name = "intunepreptool";
    private const string Approval = "default_tools_approval_mode";
    private const string Begin = "# IntunePrepTool managed server";
    private const string End = "# End IntunePrepTool managed server";

    public static string[] Arguments(string command, string root, AiAccess access, AiLibrary? library = null) =>
    [
        .. Path.GetFileNameWithoutExtension(command).Equals("IntunePrepTool.Mcp", StringComparison.OrdinalIgnoreCase) || command.EndsWith(".Mcp", StringComparison.Ordinal) ? [] : new[] { McpTools.ServerOption },
        "--package-root", root, .. McpTools.Options(access, library)
    ];

    public static string Entry(AiClient client, string command, string root, AiAccess access, bool managed = true, AiLibrary? library = null)
    {
        var args = Arguments(command, root, access, library);
        return client switch
        {
            // Codex runs these tools without a question by default. The other clients ask by themselves.
            AiClient.Codex => (managed ? Begin + "\n" : "") +
                $"[mcp_servers.{Name}]\ncommand = {JsonSerializer.Serialize(command)}\nargs = {JsonSerializer.Serialize(args)}" +
                (access > AiAccess.Read ? $"\n{Approval} = \"writes\"" : "") + (managed ? "\n" + End : ""),
            AiClient.ClaudeCode => JsonSerializer.Serialize(new { type = "stdio", command, args }),
            AiClient.ClaudeDesktop => JsonSerializer.Serialize(new { command, args }),
            AiClient.CopilotCli => JsonSerializer.Serialize(new { type = "local", command, args, tools = new[] { "*" } }),
            _ => throw new ArgumentOutOfRangeException(nameof(client))
        };
    }

    // Called only for an entry matching our registration hash. Never execute these values.
    public static (string Command, string Root, AiAccess Access, AiLibrary? Library) Paths(AiClient client, string entry)
    {
        if (client == AiClient.Codex)
        {
            var table = TomlSerializer.Deserialize<TomlTable>(entry)!;
            var servers = (TomlTable)table["mcp_servers"]!;
            var server = (TomlTable)servers[Name]!;
            var values = (TomlArray)server["args"]!;
            return Read((string)server["command"]!, values.Select(v => (string)v!).ToList());
        }
        var json = JsonElement.Parse(entry);
        var args = json.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToList();
        return Read(json.GetProperty("command").GetString()!, args!);

        static (string, string, AiAccess, AiLibrary?) Read(string command, List<string> args) =>
            (command, args[args.IndexOf("--package-root") + 1], McpTools.Access(args), AiLibrary.Find(args));
    }

    public static string? Read(AiClient client, string? content)
    {
        if (content is null) return null;
        if (client == AiClient.Codex) return TomlEntry(content);
        var (_, entry) = JsonEntries(content);
        // Clients may reformat JSON on shutdown. Ignore whitespace and escape differences.
        return entry is null ? null : JsonSerializer.Serialize(JsonElement.Parse(content[entry.ValueStart..entry.End]));
    }

    public static bool NeedsContainer(AiClient client, string? text) =>
        client != AiClient.Codex && (text is null || JsonEntries(text).Servers is null);

    public static string Edit(AiClient client, string? content, string? entry, bool removeEmptyContainer)
    {
        var next = client == AiClient.Codex
            ? EditToml(content ?? "", entry)
            : EditJson(content ?? "{}", entry, removeEmptyContainer);
        if (Read(client, next) != entry) throw Invalid();
        return next;
    }

    private static InvalidDataException Invalid() =>
        new("Cannot safely edit the MCP configuration. Check the client settings.");

    private static string? TomlEntry(string content)
    {
        TomlTable config;
        try { config = TomlSerializer.Deserialize<TomlTable>(content) ?? throw Invalid(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw Invalid(); }

        var start = content.IndexOf(Begin, StringComparison.Ordinal);
        var end = content.IndexOf(End, StringComparison.Ordinal);
        if (config.TryGetValue("mcp_servers", out var value))
        {
            if (value is not TomlTable servers) throw Invalid();
            if (servers.TryGetValue(Name, out var item))
            {
                if (start < 0 && end < 0) return "external";
                if (start < 0 || end <= start || item is not TomlTable server ||
                    !server.ContainsKey("command") || !server.ContainsKey("args") ||
                    server.Keys.Any(k => k is not ("command" or "args" or Approval))) throw Invalid();
                return content[start..(end + End.Length)].ReplaceLineEndings("\n");
            }
        }
        if (start >= 0 || end >= 0) throw Invalid();
        return null;
    }

    private static string EditToml(string text, string? entry)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var start = text.IndexOf(Begin, StringComparison.Ordinal);
        if (start < 0) return text + newline + entry?.ReplaceLineEndings(newline) + newline;
        int end = text.IndexOf(End, StringComparison.Ordinal) + End.Length;
        if (entry is not null) return text[..start] + entry.ReplaceLineEndings(newline) + text[end..];
        if (end < text.Length && text[end] == '\r') end++;
        if (end < text.Length && text[end] == '\n') end++;
        if (end == text.Length && text.AsSpan(0, start).EndsWith(newline)) start -= newline.Length;
        return text.Remove(start, end - start);
    }

    private sealed record Property(int Start, int ValueStart, int End);

    private static (Property? Servers, Property? Entry) JsonEntries(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw Invalid();
            var servers = FindProperty(text, 0, "mcpServers");
            return (servers, servers is null ? null : FindProperty(text, servers.ValueStart, Name));
        }
        catch (JsonException) { throw Invalid(); }
    }

    // Work on original text ranges to preserve formatting, numeric precision and other settings.
    private static Property? FindProperty(string text, int offset, string key)
    {
        var bytes = Encoding.UTF8.GetBytes(text[offset..]);
        int Position(long i) => offset + Encoding.UTF8.GetCharCount(bytes, 0, checked((int)i));
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw Invalid();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var match = reader.ValueTextEquals(key);
            var start = reader.TokenStartIndex;
            reader.Read();
            var value = reader.TokenStartIndex;
            reader.Skip();
            if (match) return new(Position(start), Position(value), Position(reader.BytesConsumed));
        }
        return null;
    }

    private static string EditJson(string text, string? value, bool removeEmptyContainer)
    {
        var (servers, entry) = JsonEntries(text);
        if (entry is null)
        {
            if (value is null) return text;
            var at = (servers?.ValueStart ?? text.IndexOf('{')) + 1;
            var field = $"\"{Name}\":{value}";
            if (servers is null) field = "\"mcpServers\":{" + field + "}";
            if (!text.AsSpan(at).TrimStart().StartsWith("}")) field += ",";
            return text.Insert(at, field);
        }
        if (value is not null) return text[..entry.ValueStart] + value + text[entry.End..];

        var result = RemoveProperty(text, entry);
        if (removeEmptyContainer && JsonEntries(result).Servers is { } container &&
            result[container.ValueStart..container.End] == "{}")
            return RemoveProperty(result, container);
        return result;
    }

    private static string RemoveProperty(string text, Property entry)
    {
        int start = entry.Start, end = entry.End;
        var after = text.AsSpan(end).TrimStart();
        if (after.StartsWith(",")) end = text.Length - after.Length + 1;
        else
        {
            var before = text.AsSpan(0, start).TrimEnd();
            if (before.EndsWith(",")) start = before.Length - 1;
        }
        return text.Remove(start, end - start);
    }
}
