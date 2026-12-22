using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class FileCaptureTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ipt-comparison-");

    [Fact]
    public void Detects_same_size_config_change_and_transfers_only_selected_files()
    {
        var path = Path.Combine(_root.FullName, "config.ini");
        var old = Path.Combine(_root.FullName, "removed.txt");
        File.WriteAllText(path, "old");
        File.WriteAllText(old, "old");
        var stamp = File.GetLastWriteTimeUtc(path);
        var first = new CaptureStats();
        var before = FileCapture.Read(_root.FullName, first, default);
        File.Delete(old);
        File.WriteAllText(path, "new");
        File.SetLastWriteTimeUtc(path, stamp);
        var sub = _root.CreateSubdirectory("extra");
        File.WriteAllText(Path.Combine(sub.FullName, "config.ini"), "second");
        File.WriteAllText(Path.Combine(sub.FullName, "ignore.log"), "private");
        var last = new CaptureStats();
        var after = FileCapture.Read(_root.FullName, last, default);
        var changes = FileCapture.Compare(before, after, first, last);
        Assert.Equal(5, changes.Count);
        Assert.Equal("Removed", changes.First().Kind);
        Assert.Single(changes, c => c.Kind == "Changed");
        var source = Path.Combine(_root.FullName, "source");
        var selected = changes.Where(c => !c.Item.Path.EndsWith(".log")).ToList();
        if (OperatingSystem.IsWindows())
        {
            var entries = FileCapture.Prepare(selected, InstallContext.User, true, source, default);
            Assert.All(entries, e => Assert.True(e.OnUninstall));
            Assert.Single(entries, e => e.Action == FileFolderAction.CreateFolder);
            Assert.Single(entries, e => e.Action == FileFolderAction.Remove);
            Assert.Equal(2, Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length);
            var changed = Assert.Single(entries, e => e.Overwrite);
            Assert.Equal("new", File.ReadAllText(Path.Combine(source, changed.SourcePath!)));
            File.WriteAllText(path, "different");
            Assert.Throws<IOException>(() => FileCapture.Prepare(selected, InstallContext.User, false, source, default));
            Assert.Equal(2, Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length);
        }
    }

    [Fact]
    public void Inaccessible_subtrees_never_turn_into_additions_or_deletions()
    {
        var partial = new CaptureStats();
        partial.Skip(@"C:\Config");
        CapturedFile[] items = [new(@"C:\Config\settings", false, 1, default, null)];
        Assert.Empty(FileCapture.Compare(items, [], new(), partial));
        Assert.Empty(FileCapture.Compare([], items, partial, new()));
        Assert.True(partial.Includes(@"C:\Config2\settings"));
        Assert.Throws<OperationCanceledException>(() => FileCapture.Read(_root.FullName, new(), new(true)));
        Assert.Throws<ArgumentException>(() => FileCapture.Read("", new(), default));
    }

    public void Dispose() => _root.Delete(true);
}
