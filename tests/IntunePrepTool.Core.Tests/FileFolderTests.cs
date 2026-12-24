using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class FileFolderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt files ' test ").FullName;
    private readonly PackageProject _project = new() { Name = "Files", CustomerName = TestCustomer.New() };
    private FileFolderComponent Add()
    {
        var files = (FileFolderComponent)_project.AddComponent(ComponentKind.FileFolder, InstallContext.System);
        PackageProjectSerializer.Save(_project, Path.Combine(_root, "Files.iptpkg"));
        return files;
    }

    private GeneratedApp Build() => new ScriptGenerator().Generate(_project, _project.GetWin32Apps().Single(), _root);

    // Keep checking the System scripts, but run their version registration under TestCustomer in HKCU.
    // The Sandbox test exercises the unmodified HKLM variant as SYSTEM.
    private GeneratedApp BuildForLocalTest(bool hasReceipts = true)
    {
        var app = Build();
        foreach (var path in new[] { app.InstallScript, app.UninstallScript, app.DetectionScript })
        {
            var script = File.ReadAllText(path);
            Assert.Contains("OpenBaseKey('LocalMachine'", script);
            Assert.Contains(@"SOFTWARE\Intune_" + _project.CustomerName + @"\Files", script);
            if (hasReceipts && path != app.DetectionScript)
                Assert.Contains("Join-Path $env:ProgramData", script);
            var isolated = script.Replace("OpenBaseKey('LocalMachine'", "OpenBaseKey('CurrentUser'")
                .Replace("$env:ProgramData", "$PSScriptRoot");
            Assert.DoesNotContain("LocalMachine", isolated);
            File.WriteAllText(path, isolated, System.Text.Encoding.UTF8);
        }
        return app;
    }

    [Fact]
    public async Task Install_and_uninstall_copy_a_tree_and_preserve_unrelated_files()
    {
        if (!OperatingSystem.IsWindows()) return;
        var files = Add();
        var input = Directory.CreateDirectory(Path.Combine(_root, "My files")).FullName;
        Directory.CreateDirectory(Path.Combine(input, "empty"));
        File.WriteAllText(Path.Combine(input, "existing.txt"), "new");
        File.WriteAllText(Path.Combine(input, "O'Brien [1].txt"), "package");
        var source = PackageSources.Import(_project, files.Target, input);
        var dest = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var existing = Path.Combine(dest, "existing.txt");
        var copied = Path.Combine(dest, "O'Brien [1].txt");
        File.WriteAllText(existing, "old");
        files.Items.Add(new() { SourcePath = source, DestinationPath = dest });
        files.Items.Add(new() { Action = FileFolderAction.Remove, OnUninstall = true, DestinationPath = copied });
        files.Items.Add(new() { Action = FileFolderAction.Remove, OnUninstall = true, DestinationPath = Path.Combine(dest, "empty") });
        var app = BuildForLocalTest(hasReceipts: false);
        async Task Run(string script, int expected)
        {
            var result = await new PackageTestRunner(script).RunAsync(false);
            Assert.True(result.ExitCode == expected, result.Output);
        }
        await Run(app.DetectionScript, 1);
        await Run(app.InstallScript, 0);
        Assert.Equal("old", File.ReadAllText(existing));
        Assert.Equal("package", File.ReadAllText(copied));
        Assert.True(Directory.Exists(Path.Combine(dest, "empty")));
        await Run(app.DetectionScript, 0);
        await Run(app.UninstallScript, 0);
        Assert.False(File.Exists(copied));
        Assert.True(File.Exists(existing));
        await Run(app.DetectionScript, 1);
    }

    [Fact]
    public async Task Linked_cleanup_survives_reinstall_and_keeps_skipped_changed_and_unrelated_files()
    {
        if (!OperatingSystem.IsWindows()) return;
        var files = Add();
        var original = Directory.CreateDirectory(Path.Combine(_root, "copy")).FullName;
        var dest = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        Directory.CreateDirectory(Path.Combine(original, "empty"));
        foreach (var name in new[] { "remove.ini", "changed.ini", "keep.ini" })
            File.WriteAllText(Path.Combine(original, name), "package");
        File.WriteAllText(Path.Combine(dest, "keep.ini"), "package");
        File.WriteAllText(Path.Combine(dest, "extra.txt"), "untouched");
        files.Items.Add(new() { SourcePath = PackageSources.Import(_project, files.Target, original),
            DestinationPath = dest, RemoveOnUninstall = true });
        files.Items.Add(new() { Action = FileFolderAction.CreateFolder, DestinationPath = Path.Combine(_root, "generated"),
            RemoveOnUninstall = true });
        var existing = Path.Combine(_root, "existing.ini");
        File.WriteAllText(existing, "old");
        files.Items.Add(new() { SourcePath = Path.Combine(files.Items[0].SourcePath!, "remove.ini"),
            DestinationPath = existing, Overwrite = true, RemoveOnUninstall = true });
        var saved = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(_project));
        Assert.Equal(files.Items[0].Id, ((FileFolderComponent)saved.Components[0]).Items[0].Id);
        var app = BuildForLocalTest();
        Assert.Single(app.UninstallSteps);
        async Task Run(string path)
        {
            var result = await new PackageTestRunner(path).RunAsync(false);
            Assert.True(result.ExitCode == 0, result.Output);
        }
        await Run(app.InstallScript);
        Assert.True(File.Exists(Path.Combine(dest, "remove.ini")));
        File.WriteAllText(Path.Combine(dest, "changed.ini"), "custom");
        await Run(app.InstallScript);
        await Run(app.UninstallScript);
        await Run(app.UninstallScript);
        Assert.False(File.Exists(Path.Combine(dest, "remove.ini")));
        Assert.False(Directory.Exists(Path.Combine(dest, "empty")));
        Assert.False(Directory.Exists(Path.Combine(_root, "generated")));
        Assert.Equal("package", File.ReadAllText(Path.Combine(dest, "keep.ini")));
        Assert.Equal("custom", File.ReadAllText(Path.Combine(dest, "changed.ini")));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(dest, "extra.txt")));
        Assert.Equal("package", File.ReadAllText(existing));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Partial_copy_can_be_cleaned_up_directly_or_after_retry(bool retry)
    {
        if (!OperatingSystem.IsWindows()) return;
        var files = Add();
        var source = Directory.CreateDirectory(Path.Combine(_root, "input")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        foreach (var name in new[] { "a.ini", "z.ini" })
            File.WriteAllText(Path.Combine(source, name), "package");
        var conflict = Directory.CreateDirectory(Path.Combine(target, "z.ini")).FullName;
        files.Items.Add(new() { SourcePath = PackageSources.Import(_project, files.Target, source),
            DestinationPath = target, RemoveOnUninstall = true });
        var app = BuildForLocalTest();
        var first = await new PackageTestRunner(app.InstallScript).RunAsync(false);
        Assert.NotEqual(0, first.ExitCode);
        var copied = Path.Combine(target, "a.ini");
        Assert.True(File.Exists(copied), first.Output);
        if (retry)
        {
            Directory.Delete(conflict);
            var receipt = Directory.GetFiles(Path.Combine(app.SourceFolder, "IntunePrepTool", "FileActions")).Single();
            File.AppendAllText(receipt, "incomplete");
            var result = await new PackageTestRunner(app.InstallScript).RunAsync(false);
            Assert.True(result.ExitCode == 0, result.Output);
            Assert.True(File.Exists(conflict));
        }
        var cleanup = await new PackageTestRunner(app.UninstallScript).RunAsync(false);
        Assert.True(cleanup.ExitCode == 0, cleanup.Output);
        Assert.False(File.Exists(copied));
        Assert.False(File.Exists(conflict));
        Assert.Equal(!retry, Directory.Exists(conflict));
        Assert.True(Directory.Exists(target));
    }

    [Fact]
    public async Task Linked_actions_remove_child_before_parent()
    {
        if (!OperatingSystem.IsWindows()) return;
        var files = Add();
        var target = Path.Combine(_root, "parent");
        foreach (var folder in new[] { target, Path.Combine(target, "child") })
            files.Items.Add(new() { Action = FileFolderAction.CreateFolder, DestinationPath = folder, RemoveOnUninstall = true });
        var app = BuildForLocalTest();
        foreach (var path in new[] { app.InstallScript, app.UninstallScript })
        {
            var result = await new PackageTestRunner(path).RunAsync(false);
            Assert.True(result.ExitCode == 0, result.Output);
            Assert.Equal(path == app.InstallScript, Directory.Exists(target));
        }
    }

    [Fact]
    public void Rebuilding_refreshes_the_shared_file_list_for_all_scripts()
    {
        var files = Add();
        var input = Directory.CreateDirectory(Path.Combine(_root, "input")).FullName;
        File.WriteAllText(Path.Combine(input, "before.ini"), "one");
        var source = PackageSources.Import(_project, files.Target, input);
        foreach (var target in new[] { "first", "second" })
            files.Items.Add(new() { SourcePath = source, DestinationPath = Path.Combine(_root, target), RemoveOnUninstall = true });
        var generator = new ScriptGenerator();
        var definition = _project.GetWin32Apps().Single();
        var previous = generator.Generate(_project, definition, Path.Combine(_root, "v1"));
        var folder = Path.Combine(_project.SourceFolderFor(files.Target)!, source);
        File.Move(Path.Combine(folder, "before.ini"), Path.Combine(folder, "after.ini"));
        var current = generator.Generate(_project, definition, Path.Combine(_root, "v2"));
        Assert.True(File.Exists(Path.Combine(previous.SourceFolder, source, "before.ini")));
        Assert.True(File.Exists(Path.Combine(current.SourceFolder, source, "after.ini")));
        foreach (var path in new[] { current.InstallScript, current.DetectionScript, current.UninstallScript })
        {
            var script = File.ReadAllText(path);
            Assert.DoesNotContain("before.ini", script);
            Assert.Equal(2, script.Split("after.ini").Length - 1);
        }
    }

    [Fact]
    public async Task Large_tree_detects_missing_last_file_and_cleans_up_after_repair()
    {
        if (!OperatingSystem.IsWindows()) return;
        var files = Add();
        var input = Directory.CreateDirectory(Path.Combine(_root, "bulk")).FullName;
        for (var i = 0; i < 16; i++)
        {
            var folder = Directory.CreateDirectory(Path.Combine(input, $"part{i:D2}")).FullName;
            for (var j = 0; j < 64; j++)
                File.WriteAllText(Path.Combine(folder, $"{j:D2}.ini"), $"part {i} file {j}");
        }
        var target = Path.Combine(_root, "bulk-target");
        files.Items.Add(new() { SourcePath = PackageSources.Import(_project, files.Target, input),
            DestinationPath = target, RemoveOnUninstall = true });
        var app = BuildForLocalTest();
        async Task Run(string path, int expected = 0)
        {
            var result = await new PackageTestRunner(path).RunAsync(false);
            Assert.True(result.ExitCode == expected, result.Output);
        }
        await Run(app.InstallScript);
        Assert.Equal(1024, Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count());
        var last = Path.Combine(target, "part15", "63.ini");
        File.Delete(last);
        await Run(app.DetectionScript, 1);
        await Run(app.InstallScript);
        Assert.Equal("part 15 file 63", File.ReadAllText(last));
        await Run(app.DetectionScript);
        await Run(app.UninstallScript);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void User_destination_substitutes_portable_variables()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Contoso", "reader.ini");
        Assert.Equal(@"%APPDATA%\Contoso\reader.ini", FileFolderEntry.SuggestedDestination(path, InstallContext.User));
        Assert.Equal(path, FileFolderEntry.SuggestedDestination(path, InstallContext.System));
    }

    [Fact]
    public void Standalone_file_survives_version_update()
    {
        var files = Add();
        var path = Path.Combine(_root, "config.ini");
        File.WriteAllText(path, "source");
        var name = PackageSources.Import(_project, files.Target, path);
        files.Items.Add(new() { SourcePath = name, DestinationPath = @"%ProgramData%\Demo\config.ini", Overwrite = true });
        File.WriteAllText(path, "changed");
        Assert.Throws<IOException>(() => PackageSources.Import(_project, files.Target, path));
        var update = PackageUpdate.Create(_project, "2", _root);
        var app = new ScriptGenerator().Generate(update, update.GetWin32Apps().Single(), _root);
        Assert.Equal("source", File.ReadAllText(Path.Combine(app.SourceFolder, name)));
        Assert.Contains("$dest, $true", File.ReadAllText(app.InstallScript));
        Assert.Empty(app.UninstallSteps);
    }

    [Theory]
    [InlineData(@"..\private.txt", @"C:\Demo\test.txt")]
    [InlineData("test", @"C:\")]
    [InlineData("test", @"%TEMP%\..\test")]
    [InlineData("test", @"C:\Demo\*")]
    [InlineData(@"C:\outside", @"C:\Demo\test.txt")]
    public void Rejects_unsafe_paths(string source, string destination)
    {
        var files = Add();
        files.Items.Add(new() { SourcePath = source, DestinationPath = destination });
        Assert.NotEmpty(files.Validate());
        Assert.Throws<InvalidOperationException>(() => Build());
    }

    [Fact]
    public void Missing_source_and_recursive_import_do_not_build()
    {
        var files = Add();
        files.Items.Add(new() { SourcePath = "missing", DestinationPath = @"%TEMP%\example" });
        Assert.Throws<IOException>(() => PackageSources.Import(_project, files.Target, _root));
        Assert.Null(_project.SourceFolderFor(files.Target));
        Assert.Throws<InvalidOperationException>(() => Build());
        PackageSources.Prepare(_project, files.Target);
        Assert.Throws<FileNotFoundException>(() => Build());
    }

    public void Dispose() => Directory.Delete(_root, true);
}
