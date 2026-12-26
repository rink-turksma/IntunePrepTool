using System.Text.Json;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.Core.Tests;

public sealed class AiServerCopyTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("ipt copy ").FullName;
    public void Dispose() => Directory.Delete(_home, true);

    private string Exe(string name, string version)
    {
        var file = Path.Combine(_home, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, version);
        return file;
    }

    private AiServerCopy Copy(string exe) => new(_home, exe, [Path.Combine(_home, "Program Files")], path => Version.Parse(File.ReadAllText(path)));

    [Fact]
    public void Portable_versions_share_one_copy_and_an_older_one_never_replaces_it()
    {
        var old = Copy(Exe("IntunePrepTool-v53.exe", "2.0.0.53"));
        Assert.True(old.IsCopy);
        Assert.False(old.RefreshWhenUsed()); // no client uses it yet
        Assert.False(File.Exists(old.Target));
        Assert.True(old.Refresh());
        Assert.False(old.Refresh());

        var next = Copy(Exe("new/IntunePrepTool-v54.exe", "2.0.0.54"));
        Assert.Equal(old.Target, next.Target);
        Assert.True(next.RefreshWhenUsed());
        Assert.Equal("2.0.0.54", File.ReadAllText(next.Target));
        Assert.False(old.Refresh());
        Assert.Equal("2.0.0.54", File.ReadAllText(next.Target));
        Assert.Equal(["IntunePrepTool.exe"], Directory.GetFiles(Path.GetDirectoryName(next.Target)!).Select(Path.GetFileName));
    }

    [Fact]
    public void A_running_copy_is_replaced_next_to_it()
    {
        var old = Copy(Exe("IntunePrepTool-v53.exe", "2.0.0.53"));
        old.Refresh();
        var next = Copy(Exe("IntunePrepTool-v54.exe", "2.0.0.54"));
        // Like a running program: it can be renamed, not overwritten or deleted.
        using (File.Open(old.Target, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = OperatingSystem.IsWindows() ? FileShare.Read | FileShare.Delete : FileShare.Read }))
            Assert.True(next.Refresh());
        Assert.Equal("2.0.0.54", File.ReadAllText(next.Target));
    }

    [Theory]
    [InlineData("Program Files/IntunePrepTool/IntunePrepTool.exe", false)]
    [InlineData("build/IntunePrepTool.exe", true)]
    public void An_installed_program_and_a_build_folder_are_used_in_place(string path, bool loose)
    {
        var exe = Exe(path, "2.0.0.54");
        if (loose) File.WriteAllText(Path.ChangeExtension(exe, ".dll"), "");
        var copy = Copy(exe);
        Assert.Equal(exe, copy.Target);
        Assert.False(copy.Refresh() || copy.RefreshWhenUsed());
    }

    [Fact]
    public void Settings_for_another_tool_hold_the_command_or_the_address()
    {
        var command = JsonElement.Parse(LocalServerSettings.CommandSettings(@"C:\Tools\IntunePrepTool.exe", @"C:\Pakketten één", AiAccess.Build)).GetProperty("mcpServers").GetProperty("intunepreptool");
        Assert.Equal(@"C:\Tools\IntunePrepTool.exe", command.GetProperty("command").GetString());
        Assert.Equal(["--mcp", "--package-root", @"C:\Pakketten één", "--allow-changes"], command.GetProperty("args").EnumerateArray().Select(a => a.GetString()));

        var settings = LocalServerSettings.Load(_home);
        Assert.Equal((LocalServerSettings.DefaultPort, "", AiAccess.Read), (settings.Port, settings.Key, settings.Access));
        settings.NewKey();
        var first = settings.Key;
        settings.NewKey();
        Assert.Equal(48, settings.Key.Length);
        Assert.NotEqual(first, settings.Key);
        settings.Save(_home);
        var loaded = LocalServerSettings.Load(_home);
        var address = JsonElement.Parse(loaded.AddressSettings()).GetProperty("mcpServers").GetProperty("intunepreptool");
        Assert.Equal("Bearer " + settings.Key, address.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.StartsWith("http://localhost:", address.GetProperty("url").GetString());
        settings.Port = 80;
        settings.Save(_home);
        Assert.Equal(LocalServerSettings.DefaultPort, LocalServerSettings.Load(_home).Port);
    }
}
