using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class SourceCopyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-copy-").FullName;

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private string Input(string name, string content = "test")
    {
        var path = Path.GetFullPath(Path.Combine(_root, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Large_file_can_be_interrupted_and_retried_with_original_timestamp()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Input("payload.bin");
        using (var stream = File.OpenWrite(path)) stream.SetLength(64L * 1024 * 1024);
        File.SetLastWriteTimeUtc(path, new DateTime(2023, 5, 10, 0, 0, 0, DateTimeKind.Utc));
        var folder = Path.Combine(_root, "source");
        using var cancel = new CancellationTokenSource();
        var progress = new InlineProgress(line =>
        {
            if (line.Contains("payload.bin")) cancel.Cancel();
        });
        Assert.Throws<OperationCanceledException>(() => PackageSources.ImportFiles(folder, [path], cancel.Token, progress));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
        var name = PackageSources.ImportFiles(folder, [path], default, null).Single();
        var copy = new FileInfo(Path.Combine(folder, name));
        Assert.Equal(64L * 1024 * 1024, copy.Length);
        Assert.Equal(File.GetLastWriteTimeUtc(path), copy.LastWriteTimeUtc);
    }

    [Fact]
    public void Readonly_input_remains_readonly_when_cancelled()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Input("readonly.ini");
        var folder = Path.Combine(_root, "source");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            using var cancel = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() => PackageSources.ImportFiles(folder, [path], cancel.Token,
                new InlineProgress(_ => cancel.Cancel())));
            Assert.Empty(Directory.GetFileSystemEntries(folder));
            Assert.True(new FileInfo(path).IsReadOnly);
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public void Failed_publish_removes_only_the_new_build_logo()
    {
        var project = new PackageProject { Name = "Demo", FilePath = Path.Combine(_root, "Demo.iptpkg"), CompanyPortalLogoPng = [1,2,3] };
        var component = (FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, InstallContext.System);
        component.Items.Add(new() { Action = FileFolderAction.CreateFolder, DestinationPath = @"%ProgramData%\Demo" });
        var app = project.GetWin32Apps().Single();
        var build = Path.Combine(_root, app.SourceFolderName);
        var conflict = new InlineProgress(_ => Directory.CreateDirectory(Path.Combine(build, "source")));
        var generator = new ScriptGenerator();
        Assert.Throws<IOException>(() => generator.Generate(project, app, _root, false, default, conflict));
        var logo = Path.Combine(build, "output", "logo.png");
        Assert.False(File.Exists(logo));
        Directory.Delete(Path.Combine(build, "source"));
        File.WriteAllText(logo, "existing");
        Assert.Throws<IOException>(() => generator.Generate(project, app, _root));
        Assert.Equal("existing", File.ReadAllText(logo));
    }

    [Fact]
    public void Final_move_retries_transient_locks_and_honours_cancellation()
    {
        if (!OperatingSystem.IsWindows()) return;
        var calls = 0;
        SourceCopy.MoveWithRetry(() =>
        {
            if (++calls == 1) throw new IOException("Sharing violation", unchecked((int)0x80070020));
            if (calls == 2) throw new UnauthorizedAccessException();
        }, default);
        Assert.Equal(3, calls);
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => SourceCopy.MoveWithRetry(() =>
        {
            cancel.Cancel();
            throw new UnauthorizedAccessException();
        }, cancel.Token));
        calls = 0;
        Assert.Throws<IOException>(() => SourceCopy.MoveWithRetry(() =>
        {
            calls++;
            throw new IOException("Already exists", unchecked((int)0x800700b7));
        }, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Build_does_not_package_an_interrupted_import()
    {
        var source = Path.Combine(_root, "source");
        var leftover = Input($"source/.import-{Guid.NewGuid():N}/partial.bin");
        var staging = Directory.CreateDirectory(Path.Combine(_root, "staging")).FullName;
        var error = Assert.Throws<IOException>(() => PackageSources.CopyExtras(source, staging, new()));
        Assert.Contains("Unfinished import", error.Message);
        Assert.True(File.Exists(leftover));
        Assert.Empty(Directory.GetFileSystemEntries(staging));
    }

    [Fact]
    public void Batch_conflict_keeps_previous_sources_and_does_not_add_earlier_items()
    {
        var source = Path.Combine(_root, "source");
        var existing = Input("source/b.txt", "original");
        var selection = new[] { Input("a.txt"), Input("b.txt") };
        Assert.Throws<IOException>(() => PackageSources.ImportFiles(source, selection, default, null));
        Assert.Equal(existing, Directory.GetFileSystemEntries(source).Single());
        Assert.Equal("original", File.ReadAllText(existing));
    }

    [Fact]
    public void Failed_final_move_rolls_back_earlier_items_without_overwriting_a_new_file()
    {
        var source = Path.Combine(_root, "source");
        var selection = new[] { Input("a.txt"), Input("b.txt") };
        var concurrent = new InlineProgress(_ => Input("source/b.txt", "other process"));
        Assert.Throws<IOException>(() => PackageSources.ImportFiles(source, selection, default, concurrent));
        Assert.Equal("other process", File.ReadAllText(Directory.GetFileSystemEntries(source).Single()));
    }

    [Fact]
    public void Cancel_before_commit_keeps_tree_and_preexisting_files()
    {
        var existing = Input("source/old.txt");
        var source = Path.GetDirectoryName(existing)!;
        var input = Input("folder/sub/a.txt", "demo");
        using var cancel = new CancellationTokenSource();
        var report = new InlineProgress(_ => cancel.Cancel());
        Assert.Throws<OperationCanceledException>(() => PackageSources.ImportFiles(source,
            [Path.Combine(_root,"folder"), Input("second.txt")], cancel.Token, report));
        Assert.Equal(existing, Directory.GetFileSystemEntries(source).Single());
        Assert.Equal("demo", File.ReadAllText(input));
        var names = PackageSources.ImportFiles(source, [Path.Combine(_root,"folder"), existing], default, null);
        Assert.Equal(["folder", "old.txt"], names);
        Assert.Equal("demo", File.ReadAllText(Path.Combine(source, "folder", "sub", "a.txt")));
    }

    [Fact]
    public async Task Installer_paths_change_only_after_success()
    {
        var project = new PackageProject { Name = "Demo", FilePath = Path.Combine(_root, "Demo.iptpkg") };
        var msi = (MsiComponent)project.AddComponent(ComponentKind.Msi, InstallContext.System);
        var original = msi.MsiPath = Input("demo.msi");
        var transform = msi.MstPath = Input("demo.mst");
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PackageSources.PrepareAsync(project, msi, cancel.Token, new InlineProgress(_ => cancel.Cancel())));
        Assert.Null(project.SourceFolderFor(msi.Target));
        Assert.Equal(original, msi.MsiPath);
        Assert.Equal(transform, msi.MstPath);
        var root = await PackageSources.PrepareAsync(project, msi, default, null);
        Assert.Equal(Path.Combine(root,"demo.msi"), msi.MsiPath);
        Assert.Equal(Path.Combine(root,"demo.mst"), msi.MstPath);
        Assert.Equal(root, await PackageSources.PrepareAsync(project, msi, default, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancelled_generation_cleans_staging_and_allows_retry(bool test)
    {
        var project = new PackageProject { Name = "Demo", FilePath = Path.Combine(_root, "Demo.iptpkg") };
        var component = (FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, InstallContext.System);
        var file = PackageSources.Import(project, component.Target, Input("data.ini"));
        component.Items.Add(new() { SourcePath = file, DestinationPath = @"%ProgramData%\Demo\data.ini" });
        var app = project.GetWin32Apps().Single();
        using var cancel = new CancellationTokenSource();
        var generator = new ScriptGenerator();
        var progress = new InlineProgress(_ => cancel.Cancel());
        var root = Path.Combine(_root, "run");
        Assert.Throws<OperationCanceledException>(() => generator.Generate(project, app, root, test, cancel.Token, progress));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(root, app.SourceFolderName)));
        var generated = generator.Generate(project, app, root, test);
        Assert.True(File.Exists(generated.InstallScript));
        Assert.Equal(!test, File.Exists(generated.UninstallScript));
    }

    /// <summary>Only Windows has this mark. A system without it has nothing to remove.</summary>
    [Fact]
    public void Downloads_are_unblocked_in_the_package_and_the_original_stays_as_it_is()
    {
        if (!OperatingSystem.IsWindows()) return;
        static bool Blocked(string file) => File.Exists(file + ":Zone.Identifier");
        var time = new DateTime(2026, 12, 31, 18, 34, 15, DateTimeKind.Utc);
        string Download(string name, bool readOnly = false)
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "Downloads", Path.GetDirectoryName(name)!)).FullName, Path.GetFileName(name));
            File.WriteAllText(file, name);
            File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            File.SetLastWriteTimeUtc(file, time);
            if (readOnly) File.SetAttributes(file, FileAttributes.ReadOnly);
            Assert.True(Blocked(file));
            return file;
        }
        var source = Path.Combine(_root, "Editor.sources", "source");
        string[] downloads = [Download("setup.msi"), Download("fixed.exe", readOnly: true), Download("tool\\deep\\library.dll")];
        var log = new List<string>();
        PackageSources.ImportFiles(source, [downloads[0], downloads[1], Path.Combine(_root, "Downloads", "tool")], default, new InlineProgress(log.Add));
        string[] copies = [Path.Combine(source, "setup.msi"), Path.Combine(source, "fixed.exe"), Path.Combine(source, "tool", "deep", "library.dll")];
        Assert.All(downloads, f => Assert.True(Blocked(f)));
        Assert.All(copies, f => Assert.Equal((false, time), (Blocked(f), File.GetLastWriteTimeUtc(f))));
        Assert.Equal("setup.msi", File.ReadAllText(copies[0]));
        Assert.True(new FileInfo(copies[1]).IsReadOnly);
        Assert.Contains(log, l => l.Contains("3 unblocked"));

        // A file that the user put in the source folder, chosen from there or once more from the downloads.
        File.WriteAllText(copies[0] + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        PackageSources.ImportFiles(source, [copies[0]], default, null, flatFiles: true);
        Assert.False(Blocked(copies[0]));
        File.WriteAllText(copies[0] + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        PackageSources.ImportFiles(source, [downloads[0]], default, null, flatFiles: true);
        Assert.False(Blocked(copies[0]));

        // Also what a build copies from a source folder of before.
        File.WriteAllText(copies[2] + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        PackageSources.CopyExtras(source, build, new(StringComparer.OrdinalIgnoreCase), copy: new SourceCopy(default, null));
        Assert.All(Directory.GetFiles(build, "*", SearchOption.AllDirectories), f => Assert.False(Blocked(f)));

        // Beyond 260 characters the name of the mark needs the long form.
        var deep = Path.Combine(_root, new string('a', 120), new string('b', 120));
        Directory.CreateDirectory(deep);
        new SourceCopy(default, null).Copy(downloads[0], Path.Combine(deep, "setup.msi"));
        Assert.False(Blocked(Path.Combine(deep, "setup.msi")));
        foreach (var file in new[] { downloads[1], copies[1], Path.Combine(build, "fixed.exe") }) File.SetAttributes(file, FileAttributes.Normal);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
