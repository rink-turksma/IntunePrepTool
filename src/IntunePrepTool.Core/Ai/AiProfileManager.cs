using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IntunePrepTool.Core.Ai;

/// <summary>ClaudeDesktop is the Claude app for Windows with chat, Cowork and Code. Claude Code is its command line.</summary>
public enum AiClient { ClaudeCode, Codex, CopilotCli, ClaudeDesktop }
public enum AiFileStatus { Absent, Managed, External, Modified, Missing }
public sealed record AiProfileStatus(AiFileStatus Server, AiFileStatus Skill, bool SkillRequested, bool Shared,
    string? ServerPath = null, string? PackageRoot = null, AiAccess Access = AiAccess.Read);

/// <summary>Manages user-scoped registrations in an explicitly selected profile. Does not launch any client.</summary>
public sealed class AiProfileManager
{
    private sealed record Registration(string ServerHash, bool SkillRequested, bool CreatedFile, bool CreatedContainer);
    private sealed class State
    {
        public Dictionary<AiClient, Registration> Clients { get; init; } = [];
        public Dictionary<string, string> SkillHashes { get; init; } = [];
    }

    private readonly string _home;
    private readonly string _stateFile;

    public AiProfileManager(string home)
    {
        if (!Path.IsPathFullyQualified(home) || !Directory.Exists(home))
            throw new ArgumentException("Choose an existing, absolute profile folder.", nameof(home));
        _home = Path.GetFullPath(home);
        _stateFile = Path.Combine(_home, ".IntunePrepTool", "2.0", "ai-registrations.json");
    }

    private string Config(AiClient client) => client switch
    {
        AiClient.ClaudeCode => Path.Combine(_home, ".claude.json"),
        AiClient.Codex => Path.Combine(_home, ".codex", "config.toml"),
        AiClient.CopilotCli => Path.Combine(_home, ".copilot", "mcp-config.json"),
        AiClient.ClaudeDesktop => Path.Combine(ClaudeAppFolder(_home) ?? Path.Combine(_home, "AppData", "Local", "Claude-Data"), "claude_desktop_config.json"),
        _ => throw new ArgumentOutOfRangeException(nameof(client))
    };

    /// <summary>
    /// The data folder of the Claude app. It depends on how the app was installed, and an older installation leaves its
    /// folder behind, so take the one that was used last. Null when the app is not installed.
    /// </summary>
    public static string? ClaudeAppFolder(string home)
    {
        var local = Path.Combine(home, "AppData", "Local");
        var packages = new DirectoryInfo(Path.Combine(local, "Packages"));
        var skipLinks = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var folders = new List<string> { Path.Combine(local, "Claude-Data"), Path.Combine(home, "AppData", "Roaming", "Claude") };
        if (packages.Exists)
            folders.AddRange(packages.EnumerateDirectories("Claude_*", skipLinks).Select(p => Path.Combine(p.FullName, "LocalCache", "Roaming", "Claude")));
        return folders.Select(f => new DirectoryInfo(f)).Where(d => d.Exists)
            .Select(d => (d.FullName, Used: d.EnumerateFileSystemInfos("*", skipLinks).Select(f => f.LastWriteTimeUtc).DefaultIfEmpty().Max()))
            .OrderByDescending(d => d.Used).FirstOrDefault().FullName;
    }

    /// <summary>The Claude app takes skills from the account of the user, not from a folder on this PC.</summary>
    public static bool ReadsSkillFolder(AiClient client) => client != AiClient.ClaudeDesktop;

    private static string Group(AiClient client) => client == AiClient.ClaudeCode ? ".claude" : ".agents";

    /// <summary>Saves the skill for a client that is not in the list or that needs an upload: a zip with its folder, or only SKILL.md.</summary>
    public static void SaveSkill(string path)
    {
        if (!Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            File.WriteAllText(path, Template());
            return;
        }
        using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry($"{McpConfiguration.Name}/SKILL.md").Open());
        writer.Write(Template());
    }

    private string Skill(string group) => Path.Combine(_home, group, "skills", McpConfiguration.Name, "SKILL.md");

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Template()
    {
        using var stream = typeof(AiProfileManager).Assembly.GetManifestResourceStream("IntunePrepTool.Ai.Skill")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private State Load(ProfileChanges changes)
    {
        var text = changes.Read(_stateFile);
        if (text is null) return new();
        var state = JsonSerializer.Deserialize<State>(text, new JsonSerializerOptions { AllowDuplicateProperties = false });
        if (state?.Clients is null || state.SkillHashes is null ||
            state.Clients.Any(p => !Enum.IsDefined(p.Key) || p.Value is null))
            throw new InvalidDataException("Invalid AI registration history.");
        return state;
    }

    private static AiFileStatus Status(string? entry, string? hash) => (entry, hash) switch
    {
        (null, null) => AiFileStatus.Absent,
        (null, _) => AiFileStatus.Missing,
        (_, null) => AiFileStatus.External,
        _ => Hash(entry) == hash ? AiFileStatus.Managed : AiFileStatus.Modified
    };

    private AiProfileStatus Inspect(AiClient client, ProfileChanges files, State state)
    {
        var registration = state.Clients.GetValueOrDefault(client);
        var group = Group(client);
        var entry = McpConfiguration.Read(client, files.Read(Config(client)));
        var skill = ReadsSkillFolder(client) ? Status(files.Read(Skill(group)), state.SkillHashes.GetValueOrDefault(group)) : AiFileStatus.Absent;
        var shared = state.Clients.Any(p => p.Key != client && Group(p.Key) == group && p.Value.SkillRequested);
        var server = Status(entry, registration?.ServerHash);
        var paths = server == AiFileStatus.Managed ? McpConfiguration.Paths(client, entry!) : default;
        return new(server, skill, registration?.SkillRequested == true, shared, paths.Command, paths.Root, paths.Access);
    }

    public AiProfileStatus Inspect(AiClient client)
    {
        var files = new ProfileChanges();
        return Inspect(client, files, Load(files));
    }

    public void Install(AiClient client, string serverPath, string packageRoot, bool includeSkill, AiAccess access = AiAccess.Read)
    {
        // A portable copy can have another name, such as IntunePrepTool-v49.exe.
        if (!Path.IsPathFullyQualified(serverPath) || !File.Exists(serverPath) ||
            !Path.GetFileName(serverPath).StartsWith("IntunePrepTool", StringComparison.OrdinalIgnoreCase) ||
            OperatingSystem.IsWindows() && !Path.GetExtension(serverPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select the IntunePrepTool program.", nameof(serverPath));
        var root = PackageFolder.Resolve(packageRoot) ??
            throw new ArgumentException("Select a local package folder.", nameof(packageRoot));
        if (client == AiClient.ClaudeDesktop && ClaudeAppFolder(_home) is null) throw new DirectoryNotFoundException("The Claude app was not found.");
        var entry = McpConfiguration.Entry(client, Path.GetFullPath(serverPath), root, access);
        Apply(client, entry, includeSkill && ReadsSkillFolder(client));
    }

    public void Remove(AiClient client) => Apply(client, null, false);

    private void Apply(AiClient client, string? entry, bool includeSkill)
    {
        var files = new ProfileChanges();
        var state = Load(files);
        var status = Inspect(client, files, state);
        if (status.Server is AiFileStatus.External or AiFileStatus.Modified)
            throw new InvalidOperationException("The MCP entry is unmanaged or has been edited. It was left unchanged.");
        if (entry is null && !state.Clients.ContainsKey(client)) return;

        var group = Group(client);
        var skill = Skill(group);
        if (includeSkill)
        {
            if (status.Skill is AiFileStatus.External or AiFileStatus.Modified ||
                (group == ".agents" && (files.Read(Skill(".copilot")) is not null || files.Read(Skill(".codex")) is not null)))
                throw new InvalidOperationException("An existing or edited skill was found. Connect without installing a skill.");
            var template = Template();
            files.Set(skill, template);
            state.SkillHashes[group] = Hash(template);
        }
        else if (status.SkillRequested && !status.Shared)
        {
            // Always retain locally edited skills and any extra files in the folder.
            if (status.Skill == AiFileStatus.Managed) files.Set(skill, null);
            state.SkillHashes.Remove(group);
        }

        var path = Config(client);
        var text = files.Read(path);
        var previous = state.Clients.GetValueOrDefault(client);
        var createdFile = previous?.CreatedFile ?? (text is null);
        var createdContainer = previous?.CreatedContainer ?? McpConfiguration.NeedsContainer(client, text);
        var editServer = entry is null
            ? status.Server == AiFileStatus.Managed
            : status.Server == AiFileStatus.Missing || previous?.ServerHash != Hash(entry);
        if (editServer)
        {
            var updated = McpConfiguration.Edit(client, text, entry, createdContainer);
            var removeFile = entry is null && createdFile && updated is "" or "{}";
            files.Set(path, removeFile ? null : updated);
        }
        if (entry is null) state.Clients.Remove(client);
        else state.Clients[client] = new(Hash(entry), includeSkill, createdFile, createdContainer);
        files.Set(_stateFile, state.Clients.Count == 0 ? null : JsonSerializer.Serialize(state));
        files.Commit();
    }
}
