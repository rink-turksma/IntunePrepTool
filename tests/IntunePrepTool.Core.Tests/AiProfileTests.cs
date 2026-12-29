using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.Core.Tests;

public sealed class AiProfileTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("IntunePrepTool AI ");
    private AiProfileManager Manager => new(_home.FullName);
    private string PathOf(string path) => Path.Combine(_home.FullName, path);
    private string Shared => PathOf(".agents/skills/intunepreptool/SKILL.md");
    private string Packages => _home.CreateSubdirectory("Pakketten één").FullName;

    private string Exe(string folder = "portable one")
    {
        var file = Path.Combine(_home.CreateSubdirectory(folder).FullName,
            OperatingSystem.IsWindows() ? "IntunePrepTool.Mcp.exe" : "IntunePrepTool.Mcp");
        File.WriteAllBytes(file, []);
        return file;
    }

    private string Seed(string path, string content)
    {
        var absolute = PathOf(path);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, Encoding.UTF8);
        return absolute;
    }

    [Theory]
    [InlineData(AiClient.ClaudeCode)]
    [InlineData(AiClient.ClaudeDesktop)]
    [InlineData(AiClient.CopilotCli)]
    [InlineData(AiClient.Codex)]
    public void Manual_examples_match_install_without_exposing_or_managing_other_settings(AiClient client)
    {
        _home.CreateSubdirectory("AppData/Roaming/Claude");
        var program = Seed("portable app/IntunePrepTool.exe", "");
        var manager = Manager;
        var path = manager.ManualSetup(client, program, Packages, AiAccess.Read).Path;
        Assert.False(File.Exists(path));
        var codex = client == AiClient.Codex;
        foreach (var access in Enum.GetValues<AiAccess>())
        {
            var sample = manager.ManualSetup(client, program, Packages, access);
            Assert.Equal(new[] { "--mcp", "--package-root", Packages }.Concat(McpTools.Options(access)), sample.Arguments);
            Assert.DoesNotContain("managed server", sample.Settings);
            Assert.DoesNotContain("private", sample.Settings);
            Assert.Equal(access > AiAccess.Read, sample.Settings.Contains(codex ? "default_tools_approval_mode" : "--allow-"));
            if (!codex)
            {
                var server = JsonElement.Parse(sample.Settings).GetProperty("mcpServers").GetProperty("intunepreptool");
                Assert.Equal(program, server.GetProperty("command").GetString());
                Assert.Equal(sample.Arguments, server.GetProperty("args").EnumerateArray().Select(v => v.GetString()));
                if (client == AiClient.CopilotCli) Assert.Equal("*", server.GetProperty("tools")[0].GetString());
            }
            Seed(path, sample.Settings);
            Assert.Equal(AiFileStatus.External, manager.Inspect(client).Server);
            Assert.Throws<InvalidOperationException>(() => manager.Remove(client));
            Assert.Equal(sample.Settings, File.ReadAllText(path));
            Seed(path, codex ? "model = 'private'" : """{"token":"private"}""");
        }
    }

    [Theory]
    [InlineData(AiClient.ClaudeCode, ".claude.json")]
    [InlineData(AiClient.CopilotCli, ".copilot/mcp-config.json")]
    [InlineData(AiClient.Codex, ".codex/config.toml")]
    public void Reinstall_relocate_and_remove_preserve_unrelated_settings(AiClient client, string path)
    {
        var toml = client == AiClient.Codex;
        var original = toml ? "# cliënt\r\nmodel = 'test'\r\n[mcp_servers.other]\r\ncommand = 'private'" :
            """{ "ü":"private", "mcpServers" : { "other" : { "command":"x" } }, "large":12345678901234567890 }""";
        var config = Seed(path, original);
        var before = File.ReadAllBytes(config);
        var manager = Manager;
        Assert.Equal(AiFileStatus.Absent, manager.Inspect(client).Server);
        var first = Exe();
        manager.Install(client, first, Packages, true);
        var installed = File.ReadAllBytes(config);
        var stamp = File.GetLastWriteTimeUtc(config);
        Assert.Equal(AiFileStatus.Managed, manager.Inspect(client).Server);
        Assert.Equal(AiFileStatus.Managed, manager.Inspect(client).Skill);
        Assert.Equal(Packages, manager.Inspect(client).PackageRoot);
        Assert.Equal(first, manager.Inspect(client).ServerPath);
        Assert.DoesNotContain("private", File.ReadAllText(PathOf(".IntunePrepTool/2.0/ai-registrations.json")));
        Manager.Install(client, first, Packages, true);
        Assert.Equal(installed, File.ReadAllBytes(config));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(config));

        File.Delete(first);
        var other = Exe("portable two");
        Manager.Install(client, other, Packages, false);
        var after = File.ReadAllText(config);
        Assert.Contains("portable two", after);
        Assert.Equal(other, Manager.Inspect(client).ServerPath);
        Assert.DoesNotContain("portable one", after);
        Assert.Equal(AiFileStatus.Absent, Manager.Inspect(client).Skill);
        Assert.Equal(AiFileStatus.Managed, Manager.Inspect(client).Server);
        Manager.Remove(client);
        Manager.Remove(client);
        Assert.Equal(before, File.ReadAllBytes(config));
        Assert.Equal(AiFileStatus.Absent, Manager.Inspect(client).Server);
    }

    [Theory]
    [InlineData(AiClient.CopilotCli, AiClient.Codex)]
    [InlineData(AiClient.Codex, AiClient.CopilotCli)]
    public void Shared_skill_survives_either_installation_order_and_Claude_is_independent(AiClient first, AiClient second)
    {
        var exe = Exe();
        Manager.Install(first, exe, Packages, true);
        Manager.Install(second, exe, Packages, true);
        Manager.Install(AiClient.ClaudeCode, exe, Packages, true);
        Assert.Equal(2, _home.GetFiles("SKILL.md", SearchOption.AllDirectories).Length);
        Assert.True(Manager.Inspect(second).Shared);
        var bytes = File.ReadAllBytes(Shared);
        Manager.Remove(first);
        Assert.Equal(bytes, File.ReadAllBytes(Shared));
        Assert.False(Manager.Inspect(second).Shared);
        Assert.Equal(AiFileStatus.Managed, Manager.Inspect(second).Server);
        Manager.Remove(second);
        Assert.False(File.Exists(Shared));
        Assert.Equal(AiFileStatus.Managed, Manager.Inspect(AiClient.ClaudeCode).Skill);
        Manager.Remove(AiClient.ClaudeCode);
        Assert.Empty(_home.GetFiles("SKILL.md", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(AiClient.ClaudeCode, ".claude.json", """{"mcpServers":{"intunepreptool":{"command":"personal"}}}""")]
    [InlineData(AiClient.Codex, ".codex/config.toml", "[mcp_servers.'intunepreptool']\ncommand='personal'")]
    [InlineData(AiClient.CopilotCli, ".copilot/mcp-config.json", """{"mcpServers":{"intunepreptool":null}}""")]
    public void Unmanaged_server_is_never_claimed(AiClient client, string path, string value)
    {
        var config = Seed(path, value);
        Assert.Equal(AiFileStatus.External, Manager.Inspect(client).Server);
        Assert.Throws<InvalidOperationException>(() => Manager.Install(client, Exe(), Packages, true));
        Assert.Throws<InvalidOperationException>(() => Manager.Remove(client));
        Assert.Equal(value, File.ReadAllText(config));
        Assert.Empty(_home.GetFiles("SKILL.md", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(AiClient.Codex, ".codex/config.toml", "model = [")]
    [InlineData(AiClient.CopilotCli, ".copilot/mcp-config.json", """{"mcpServers":{},"mcpServers":{}}""")]
    [InlineData(AiClient.ClaudeCode, ".claude.json", """{"mcpServers":false}""")]
    public void Invalid_settings_are_preserved(AiClient client, string path, string value)
    {
        var config = Seed(path, value);
        Assert.Throws<InvalidDataException>(() => Manager.Install(client, Exe(), Packages, true));
        Assert.Equal(value, File.ReadAllText(config));
        Assert.Empty(_home.GetFiles("SKILL.md", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(AiClient.ClaudeCode, ".claude.json")]
    [InlineData(AiClient.Codex, ".codex/config.toml")]
    [InlineData(AiClient.CopilotCli, ".copilot/mcp-config.json")]
    public void Edited_server_blocks_update_and_removal(AiClient client, string path)
    {
        var exe = Exe();
        Manager.Install(client, exe, Packages, true);
        var edited = File.ReadAllText(PathOf(path)).Replace("portable one", "personal");
        File.WriteAllText(PathOf(path), edited);
        Assert.Equal(AiFileStatus.Modified, Manager.Inspect(client).Server);
        Assert.Null(Manager.Inspect(client).ServerPath);
        Assert.Null(Manager.Inspect(client).PackageRoot);
        Assert.Throws<InvalidOperationException>(() => Manager.Install(client, exe, Packages, false));
        Assert.Throws<InvalidOperationException>(() => Manager.Remove(client));
        Assert.Equal(edited, File.ReadAllText(PathOf(path)));
        Assert.Equal(AiFileStatus.Managed, Manager.Inspect(client).Skill);
    }

    [Fact]
    public void Existing_alternative_skill_prevents_duplicate_but_allows_server_only()
    {
        var existing = Seed(".copilot/skills/intunepreptool/SKILL.md", "personal");
        Assert.Throws<InvalidOperationException>(() => Manager.Install(AiClient.CopilotCli, Exe(), Packages, true));
        Manager.Install(AiClient.CopilotCli, Exe(), Packages, false);
        Manager.Remove(AiClient.CopilotCli);
        Assert.Equal("personal", File.ReadAllText(existing));
        Assert.False(File.Exists(Shared));
    }

    [Fact]
    public void Edited_skill_and_user_files_survive_uninstall()
    {
        Manager.Install(AiClient.Codex, Exe(), Packages, true);
        File.WriteAllText(Shared, "custom");
        var extra = Seed(".agents/skills/intunepreptool/custom.txt", "keep");
        Assert.Throws<InvalidOperationException>(() => Manager.Install(AiClient.Codex, Exe(), Packages, true));
        Manager.Remove(AiClient.Codex);
        Assert.Equal("custom", File.ReadAllText(Shared));
        Assert.Equal("keep", File.ReadAllText(extra));
        Assert.Equal(AiFileStatus.External, Manager.Inspect(AiClient.Codex).Skill);
    }

    [Fact]
    public void Concurrent_edits_cancel_the_whole_transaction()
    {
        var one = Seed("one", "before");
        var two = Seed("two", "before");
        var changes = new ProfileChanges();
        changes.Set(one, "new");
        changes.Set(two, "new");
        File.WriteAllText(two, "edited");
        Assert.Throws<IOException>(() => changes.Commit());
        Assert.Equal("before", File.ReadAllText(one));
        Assert.Equal("edited", File.ReadAllText(two));
    }

    [Fact]
    public void Failure_during_commit_reverts_previous_change()
    {
        var first = Seed("one", "before");
        var changes = new ProfileChanges();
        changes.Set(first, "new");
        changes.Set(PathOf("folder/two"), "new");
        File.WriteAllText(PathOf("folder"), "block directory creation");
        Assert.ThrowsAny<IOException>(() => changes.Commit());
        Assert.Equal("before", File.ReadAllText(first));
        Assert.Equal("block directory creation", File.ReadAllText(PathOf("folder")));
    }

    [Theory]
    [InlineData(AiClient.Codex, ".codex/config.toml")]
    [InlineData(AiClient.CopilotCli, ".copilot/mcp-config.json")]
    [InlineData(AiClient.ClaudeCode, ".claude.json")]
    public void Empty_profiles_can_be_repaired_and_removed(AiClient client, string path)
    {
        var server = Exe();
        Manager.Install(client, server, Packages, true);
        File.Delete(PathOf(path));
        Assert.Equal(AiFileStatus.Missing, Manager.Inspect(client).Server);
        Manager.Install(client, server, Packages, true);
        Assert.Equal(AiFileStatus.Managed, Manager.Inspect(client).Server);
        Manager.Remove(client);
        Assert.Equal(server, Assert.Single(_home.GetFiles("*", SearchOption.AllDirectories)).FullName);
    }

    [Fact]
    public void Client_reformat_and_new_settings_survive_removal()
    {
        var path = Seed(".claude.json", """{"language":"nl"}""");
        Manager.Install(AiClient.ClaudeCode, Exe(), Packages, true);
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        json["mcpServers"]!["newServer"] = "untouched";
        File.WriteAllText(path, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Manager.Remove(AiClient.ClaudeCode);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(File.ReadAllText(path)),
            JsonElement.Parse("""{"language":"nl","mcpServers":{"newServer":"untouched"}}""")));
    }

    [Fact]
    public void Codex_settings_appended_after_install_remain_separate()
    {
        var path = Seed(".codex/config.toml", "model = 'test'");
        Manager.Install(AiClient.Codex, Exe(), Packages, true);
        File.AppendAllText(path, "[mcp_servers.other]\ncommand = 'personal'");
        Manager.Remove(AiClient.Codex);
        Assert.Equal("model = 'test'\n[mcp_servers.other]\ncommand = 'personal'", File.ReadAllText(path));
    }

    [Fact]
    public void Claude_app_uses_its_package_folder_and_keeps_its_settings()
    {
        Assert.Null(AiProfileManager.ClaudeAppFolder(_home.FullName));
        Assert.Throws<DirectoryNotFoundException>(() => Manager.Install(AiClient.ClaudeDesktop, Exe(), Packages, true));
        Assert.Equal(AiFileStatus.Absent, Manager.Inspect(AiClient.ClaudeDesktop).Server);
        var older = Seed("AppData/Roaming/Claude/config.json", "{}");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-30));
        var store = Seed("AppData/Local/Packages/Claude_abc/LocalCache/Roaming/Claude/config.json", "{}");
        File.SetLastWriteTimeUtc(store, DateTime.UtcNow.AddDays(-20));
        Assert.Equal(Path.GetDirectoryName(store), AiProfileManager.ClaudeAppFolder(_home.FullName));
        const string settings = """{ "preferences": { "sidebar": true } }""";
        var config = Seed("AppData/Local/Claude-Data/claude_pzs8sxrjxfjjc/claude_desktop_config.json", settings);
        File.SetLastWriteTimeUtc(config, DateTime.UtcNow.AddDays(-40)); // the older places do not count any more, also when they are newer
        Seed("AppData/Local/Claude-Data/readme.txt", "x");
        Assert.Equal(Path.GetDirectoryName(config), AiProfileManager.ClaudeAppFolder(_home.FullName));

        Manager.Install(AiClient.ClaudeDesktop, Exe(), Packages, true, AiAccess.Build);
        var server = JsonElement.Parse(File.ReadAllText(config).TrimStart('\uFEFF')).GetProperty("mcpServers").GetProperty("intunepreptool");
        Assert.Equal(["command", "args"], server.EnumerateObject().Select(p => p.Name));
        var status = Manager.Inspect(AiClient.ClaudeDesktop);
        Assert.Equal((AiFileStatus.Managed, AiFileStatus.Absent, AiAccess.Build), (status.Server, status.Skill, status.Access));
        Assert.False(File.Exists(Shared)); // skills of the app are in the account
        Assert.Equal("{}", File.ReadAllText(older).TrimStart('\uFEFF'));
        Manager.Remove(AiClient.ClaudeDesktop);
        Assert.Equal(settings, File.ReadAllText(config).TrimStart('\uFEFF'));
    }

    [Theory]
    [InlineData("AppData/Local/Claude-Data")]
    [InlineData("AppData/Roaming/Claude")]
    public void Claude_app_registration_in_the_wrong_folder_moves(string wrong)
    {
        // As Preview 51 left it: the entry in a folder that the app does not read, and the registration in our own list.
        const string settings = """{"theme":"dark"}""";
        Seed("AppData/Roaming/Claude/claude_desktop_config.json", settings);
        Manager.Install(AiClient.ClaudeDesktop, Exe(), Packages, false, AiAccess.Upload);
        var registered = File.ReadAllText(PathOf("AppData/Roaming/Claude/claude_desktop_config.json"));
        var misplaced = Seed(wrong + "/claude_desktop_config.json", registered.TrimStart('\uFEFF'));
        if (wrong != "AppData/Roaming/Claude") File.Delete(PathOf("AppData/Roaming/Claude/claude_desktop_config.json"));
        var config = Seed("AppData/Local/Claude-Data/claude_pzs8sxrjxfjjc/claude_desktop_config.json", """{"mcpServers":{}}""");

        Assert.Equal(AiFileStatus.Missing, Manager.Inspect(AiClient.ClaudeDesktop).Server);
        Manager.Install(AiClient.ClaudeDesktop, Exe(), Packages, false, AiAccess.Upload);
        Assert.Equal((AiFileStatus.Managed, AiAccess.Upload), (Manager.Inspect(AiClient.ClaudeDesktop).Server, Manager.Inspect(AiClient.ClaudeDesktop).Access));
        Assert.Contains("intunepreptool", File.ReadAllText(config));
        Assert.Equal(settings, File.ReadAllText(misplaced).TrimStart('\uFEFF'));
        Manager.Remove(AiClient.ClaudeDesktop);
        Assert.Equal("""{"mcpServers":{}}""", File.ReadAllText(config).TrimStart('\uFEFF'));
    }

    [Fact]
    public void Skill_is_saved_as_an_uploadable_folder_or_as_text()
    {
        var zip = PathOf("intunepreptool.zip");
        AiProfileManager.SaveSkill(zip);
        using (var archive = System.IO.Compression.ZipFile.OpenRead(zip))
            Assert.Equal("intunepreptool/SKILL.md", Assert.Single(archive.Entries).FullName);
        AiProfileManager.SaveSkill(PathOf("SKILL.md"));
        Assert.StartsWith("---\nname: intunepreptool\n", File.ReadAllText(PathOf("SKILL.md")));
    }

    [Fact]
    public void Packages_are_listed_by_name_with_the_last_changed_first()
    {
        File.SetLastWriteTimeUtc(Seed("list/Old.iptpkg", "x"), DateTime.UtcNow.AddDays(-2));
        Seed("list/Demo 2.0/Demo 2.0.iptpkg", "x");
        Seed("list/readme.txt", "x");
        Assert.Equal([Path.Combine("Demo 2.0", "Demo 2.0.iptpkg"), "Old.iptpkg"], PackageFolder.Packages(PathOf("list"), 20));
        Assert.Single(PackageFolder.Packages(PathOf("list"), 1));
        Assert.Empty(PackageFolder.Packages(PathOf("missing"), 1));
    }

    public void Dispose() => _home.Delete(true);

    [Theory]
    [InlineData(AiClient.ClaudeCode)]
    [InlineData(AiClient.Codex)]
    [InlineData(AiClient.CopilotCli)]
    public void Permission_for_changes_is_off_by_default_and_saved_per_client(AiClient client)
    {
        var home = Directory.CreateTempSubdirectory("ipt permission ").FullName;
        try
        {
            var server = Path.Combine(home, OperatingSystem.IsWindows() ? "IntunePrepTool.Mcp.exe" : "IntunePrepTool.Mcp");
            File.WriteAllText(server, "");
            var manager = new AiProfileManager(home);
            manager.Install(client, server, home, includeSkill: false);
            Assert.Equal(AiAccess.Read, manager.Inspect(client).Access);
            manager.Install(client, server, home, includeSkill: false, AiAccess.Upload);
            var status = manager.Inspect(client);
            Assert.Equal((AiFileStatus.Managed, AiAccess.Upload, home), (status.Server, status.Access, status.PackageRoot));
            Assert.All(Enum.GetValues<AiClient>().Where(c => c != client), c => Assert.Equal(AiAccess.Read, manager.Inspect(c).Access));
            manager.Install(client, server, home, includeSkill: false);
            Assert.Equal(AiAccess.Read, manager.Inspect(client).Access);
        }
        finally { Directory.Delete(home, true); }
    }
}
