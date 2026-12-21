using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class ComponentCopyTests
{
    private static readonly AppTarget System64 = new(InstallContext.System, PackageArchitecture.X64);
    private static readonly AppTarget User86 = new(InstallContext.User, PackageArchitecture.X86);

    private static PackageProject Project()
    {
        var project = new PackageProject { Name = "Demo" };
        project.AddApp(User86);
        return project;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Every_component_type_copies_to_an_independent_component(ComponentKind kind)
    {
        var project = Project();
        var original = project.AddComponent(kind, System64);
        original.DisplayName = "Original";
        var copy = ComponentCopy.Create(original, System64);
        project.InsertCopy(original, copy);
        copy.DisplayName = "Changed";
        Assert.Equal(original.GetType(), copy.GetType());
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal("Original", original.DisplayName);
        Assert.Equal([original, copy], project.Components);
        Assert.True(project.IsDirty);
    }

    public static TheoryData<ComponentKind> Kinds => [.. ComponentCatalog.All.Select(d => d.Kind)];

    [Fact]
    public void Same_app_copy_sits_next_to_the_original_and_other_app_uses_install_order()
    {
        var project = Project();
        var first = (RegistryComponent)project.AddComponent(ComponentKind.Registry, System64);
        first.Entries.Add(new() { KeyPath = @"SOFTWARE\Contoso", ValueName = "A", Value = "1" });
        var last = project.AddComponent(ComponentKind.ScheduledTask, System64);
        var script = project.AddComponent(ComponentKind.ScheduledTask, User86);
        var here = (RegistryComponent)ComponentCopy.Create(first, System64);
        project.InsertCopy(first, here);
        var there = (RegistryComponent)ComponentCopy.Create(first, User86);
        project.InsertCopy(first, there);
        Assert.Equal([first, here, last, there, script], project.Components);
        Assert.Equal("HKCU", there.Hive);
        there.Entries[0].Value = "2";
        Assert.Equal("1", first.Entries[0].Value);
        Assert.Equal(User86, there.Target);
    }

    [Fact]
    public void Settings_that_belong_to_the_other_app_are_reset()
    {
        var exe = new ExeComponent { Target = System64, ExePath = "setup.exe", DetectionKey = @"SOFTWARE\x", DetectionView = "Registry64" };
        Assert.Null(((ExeComponent)ComponentCopy.Create(exe, User86)).DetectionKey);
        Assert.Equal(exe.DetectionKey, ((ExeComponent)ComponentCopy.Create(exe, System64)).DetectionKey);
        var script = new PowerShellScriptComponent { Target = System64, InstallCode = "1" };
        Assert.False(((PowerShellScriptComponent)ComponentCopy.Create(script, User86)).Force64BitPowerShell);
        Assert.True(((PowerShellScriptComponent)ComponentCopy.Create(script, System64)).Force64BitPowerShell);
        var task = new ScheduledTaskComponent { Target = System64, TaskName = "Update" };
        Assert.Equal("Update copy", ((ScheduledTaskComponent)ComponentCopy.Create(task, System64)).TaskName);
        Assert.Equal("Update", ((ScheduledTaskComponent)ComponentCopy.Create(task, User86)).TaskName);
        var bundle = new MsixComponent
        {
            Target = new(InstallContext.User, PackageArchitecture.X64), MinimumVersion = "2.0.0.0",
            Metadata = new("Demo", "CN=Demo", "2026.1.0.0", "Demo_1234567890abc", "x64", true, "2.0.0.0")
        };
        Assert.Null(((MsixComponent)ComponentCopy.Create(bundle, System64)).MinimumVersion);
        Assert.Throws<InvalidOperationException>(() => ComponentCopy.Create(new ChocolateyComponent { Target = System64 }, User86));
    }

    [Fact]
    public void File_actions_take_their_source_files_to_the_other_app()
    {
        var root = Directory.CreateTempSubdirectory("ipt-copy").FullName;
        try
        {
            string from = Path.Combine(root, "system"), to = Path.Combine(root, "user");
            Directory.CreateDirectory(Path.Combine(from, "sub"));
            var relative = Path.Combine("sub", "settings.json");
            File.WriteAllText(Path.Combine(from, relative), "{}");
            var files = new FileFolderComponent { Target = System64 };
            files.Items.Add(new() { SourcePath = relative, DestinationPath = @"%ProgramData%\Contoso\settings.json" });
            files.Items.Add(new() { SourcePath = relative, DestinationPath = @"%ProgramData%\Contoso\second.json" });
            files.Items.Add(new() { Action = FileFolderAction.CreateFolder, DestinationPath = @"%ProgramData%\Contoso\Logs" });
            Assert.Empty(ComponentCopy.RequiredSources(files, System64));
            var sources = ComponentCopy.RequiredSources(files, User86);
            Assert.Equal([relative], sources);
            var copy = (FileFolderComponent)ComponentCopy.Create(files, User86);
            ComponentCopy.MapSources(copy, sources, PackageSources.ImportFiles(to, sources.Select(s => Path.Combine(from, s)).ToList(), default, null));
            Assert.Equal(["settings.json", "settings.json", null], copy.Items.Select(i => i.SourcePath));
            Assert.True(File.Exists(Path.Combine(to, "settings.json")));
            Assert.Equal(relative, files.Items[0].SourcePath);
            Assert.Empty(copy.Items.Select(i => i.Id).Intersect(files.Items.Select(i => i.Id)));
            Assert.Empty(copy.Validate());
        }
        finally { Directory.Delete(root, true); }
    }
}
