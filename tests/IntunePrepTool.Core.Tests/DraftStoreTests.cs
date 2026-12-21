using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class DraftStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-drafts").FullName;
    private string Drafts => Path.Combine(_root, "Drafts");

    public void Dispose() => Directory.Delete(_root, true);

    private static PackageProject Changed(string code)
    {
        var project = new PackageProject { Name = "Demo", Version = "2.0" };
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, project.Targets[0])).InstallCode = code;
        project.MarkDirty();
        return project;
    }

    [Fact]
    public void A_draft_is_offered_only_after_its_session_ended()
    {
        var crashed = new DraftStore(Drafts);
        crashed.Save(Changed("first"));
        crashed.Save(Changed("second"));
        using var next = new DraftStore(Drafts);
        Assert.Empty(next.Recoverable()); // still running
        crashed.Dispose(); // Windows does this when the process ends
        var draft = Assert.Single(next.Recoverable());
        Assert.Equal(("Demo 2.0", (string?)null), (draft.Name, draft.OriginalPath));
        var project = DraftStore.Restore(draft);
        Assert.True(project.IsDirty);
        Assert.Null(project.FilePath);
        Assert.Equal("second", Assert.IsType<PowerShellScriptComponent>(Assert.Single(project.Components)).InstallCode);
        next.Save(project);
        Assert.Equal(draft, Assert.Single(next.Recoverable())); // not its own draft
        DraftStore.Delete(draft);
        Assert.Empty(next.Recoverable());
    }

    [Fact]
    public void Clear_removes_the_draft_and_damaged_files_do_not_block_recovery()
    {
        var store = new DraftStore(Drafts);
        Assert.Empty(store.Recoverable());
        store.Clear(); // nothing saved yet: the folder does not exist
        store.Save(Changed("x"));
        store.Clear();
        store.Dispose();
        File.WriteAllText(Path.Combine(Drafts, "damaged.json"), "{");
        using var next = new DraftStore(Drafts);
        Assert.Empty(next.Recoverable());
        Assert.True(File.Exists(Path.Combine(Drafts, "damaged.json")));
        Assert.Equal(["damaged.json"], Directory.EnumerateFiles(Drafts).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void Recovery_never_overwrites_a_newer_or_missing_original(bool changedLater, bool removed, bool keepsPath)
    {
        var path = Path.Combine(_root, "demo.iptpkg");
        var project = Changed("saved");
        PackageProjectSerializer.Save(project, path);
        project.MarkDirty();
        using (var store = new DraftStore(Drafts))
        {
            store.Save(project);
            if (changedLater) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
            if (removed) File.Delete(path);
            store.Save(project); // a later draft must not accept the other version as its original
        }
        using var next = new DraftStore(Drafts);
        var restored = DraftStore.Restore(Assert.Single(next.Recoverable()));
        Assert.Equal(keepsPath ? path : null, restored.FilePath);
        Assert.True(restored.IsDirty);
    }
}
