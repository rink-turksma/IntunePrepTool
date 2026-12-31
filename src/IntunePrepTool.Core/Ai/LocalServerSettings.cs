using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Configuration;

namespace IntunePrepTool.Core.Ai;

/// <summary>
/// The connection for an AI tool that is not in the list. Most tools start the server themselves with a command; a tool that
/// only takes an address uses the server that the user starts in IntunePrepTool, with a key.
/// </summary>
public sealed class LocalServerSettings
{
    public const int DefaultPort = 47853;

    public int Port { get; set; } = DefaultPort;
    public string Key { get; set; } = "";
    public string? PackageRoot { get; set; }
    public AiAccess Access { get; set; }
    public AiLibrary? Library { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string Address => $"http://localhost:{Port}/mcp";

    private static string FileOf(string home) => Path.Combine(home, ".IntunePrepTool", "2.0", "ai-local-server.json");

    public static LocalServerSettings Load(string home)
    {
        var settings = JsonFileStore.Load<LocalServerSettings>(FileOf(home));
        if (settings.Port is < 1024 or > 65535) settings.Port = DefaultPort;
        if (!Enum.IsDefined(settings.Access)) settings.Access = AiAccess.Read;
        return settings;
    }

    public void Save(string home) => JsonFileStore.Save(FileOf(home), this);

    public void NewKey() => Key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Json(JsonObject server) =>
        new JsonObject { ["mcpServers"] = new JsonObject { [McpConfiguration.Name] = server } }.ToJsonString(Readable);

    /// <summary>For a tool that starts the server itself. The common form; some tools call the outer part "servers".</summary>
    public static string CommandSettings(string server, string root, AiAccess access, AiLibrary? library = null) => Json(new JsonObject
    {
        ["command"] = server, ["args"] = new JsonArray([.. McpConfiguration.Arguments(server, root, access, library).Select(a => (JsonNode)a)])
    });

    /// <summary>For a tool that takes an address. Contains the key.</summary>
    public string AddressSettings() => Json(new JsonObject
    {
        ["type"] = "http", ["url"] = Address, ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + Key }
    });
}
