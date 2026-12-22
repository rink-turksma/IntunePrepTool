using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class ShortcutTests
{
    [Fact]
    public async Task Script_creates_and_removes_only_matching_links_in_a_sandbox()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("ipt-links");
        try
        {
            var project = new PackageProject { Name = "Links", CustomerName = TestCustomer.New(), ContextMode = PackageContextMode.User };
            var links = (ShortcutComponent)project.AddComponent(ComponentKind.Shortcut, InstallContext.User);
            links.Shortcuts.Add(new() { Name = "Example's site", Target = "https://example.com/?a=1&b=2" });
            links.Shortcuts.Add(new() { Name = "Editor", Target = @"%SystemRoot%\System32\notepad.exe", Arguments = "sample.txt" });
            var app = new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), root.FullName);
            async Task Run(string path, int expected)
            {
                var code = File.ReadAllText(path);
                const string folder = "[Environment]::GetFolderPath('DesktopDirectory', 'DoNotVerify')";
                Assert.Contains(folder, code);
                code = code.Replace(folder, ScriptBuilder.Quote(root.FullName));
                Assert.DoesNotContain("GetFolderPath", code);
                var temp = Path.Combine(root.FullName, Path.GetFileName(path));
                File.WriteAllText(temp, code, System.Text.Encoding.UTF8);
                var result = await new PackageTestRunner(temp).RunAsync(false);
                Assert.True(result.ExitCode == expected, result.Output);
            }
            await Run(app.InstallScript, 0);
            await Run(app.DetectionScript, 0);
            var web = Path.Combine(root.FullName, "Example's site.url");
            Assert.Contains("URL=https://example.com", File.ReadAllText(web));
            File.WriteAllText(web, "user edit");
            await Run(app.DetectionScript, 1);
            await Run(app.UninstallScript, 0);
            Assert.False(File.Exists(Path.Combine(root.FullName, "Editor.lnk")));
            Assert.Equal("user edit", File.ReadAllText(web));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Invalid_paths_are_rejected()
    {
        var links = new ShortcutComponent();
        links.Shortcuts.Add(new() { Name = @"..\test", Target = "https://example.com" });
        links.Shortcuts.Add(new() { Name = "Demo", Target = @"C:\Demo.exe", Location = ShortcutLocation.StartMenu, StartMenuFolder = @"..\outside" });
        Assert.Equal(2, links.Validate().Count());
    }
}
