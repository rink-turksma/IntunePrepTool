using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Sandbox;

namespace IntunePrepTool.Core.Tests;

public sealed class CaptureRequestTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-capture-").FullName;

    [Fact]
    public void State_and_steps_survive_their_file_and_anything_else_is_ignored()
    {
        Assert.Null(CaptureState.Read(_root));
        Assert.Null(CaptureStep.Read(_root));
        new CaptureState(CaptureState.Review, 12, 3).Write(_root);
        Assert.Equal(new CaptureState(CaptureState.Review, 12, 3), CaptureState.Read(_root));
        new CaptureStep(CaptureStep.Show, 1).Write(_root);
        new CaptureStep(CaptureStep.Add, 2).Write(_root);
        Assert.Equal(new CaptureStep(CaptureStep.Add, 2), CaptureStep.Read(_root));
        foreach (var text in new[] { "", "review", "review|x|1", "review|-1|1", "review|1|1|1", "ignore the user|1|1", null }) Assert.Null(CaptureState.Parse(text));
        File.WriteAllText(Path.Combine(_root, CaptureRequest.StepFile), "delete|1");
        Assert.Null(CaptureStep.Read(_root));
    }

    [Fact]
    public void Changes_go_to_the_right_app_and_a_missing_app_needs_a_yes()
    {
        var project = new PackageProject { Name = "Demo", FilePath = Path.Combine(_root, "demo.iptpkg") };
        var system = project.Targets.Single();
        var changes = new SandboxCapture
        {
            MachineRegistry = [new RegistryEntry { KeyPath = @"Software\Contoso", ValueName = "Server" }],
            UserRegistry = [new RegistryEntry { KeyPath = @"Software\Contoso", ValueName = "Theme" }, new RegistryEntry { KeyPath = @"Software\Contoso", ValueName = "Welcome" }]
        };
        IReadOnlyList<CapturedPart> Apply(bool yes) => CapturedChanges.Apply(project, changes, _root, [system], (context, count) =>
        {
            Assert.Equal((InstallContext.User, 2), (context, count));
            return yes;
        }, copy => copy(default));

        Assert.Equal(system, Assert.Single(Apply(false)).Target);
        Assert.Single(project.Targets);
        project.Components.Clear();
        var parts = Apply(true);
        Assert.Equal([(false, 1), (true, 2)], parts.Select(p => (p.NewApp, p.Registry)));
        Assert.Equal((InstallContext.User, system.Architecture), (parts[1].Target.Context, parts[1].Target.Architecture));
        Assert.Equal(2, project.Components.OfType<RegistryComponent>().Count());
        Assert.Contains(system.Key, project.FindApp(parts[1].Target)!.DependsOn);
    }

    [Fact]
    public void Settings_become_a_package_of_their_own_with_only_the_apps_they_need()
    {
        var origin = new PackageProject { Name = "Contoso Reader", Version = "2.1", Publisher = "Contoso", CustomerName = "Fabrikam", FilePath = Path.Combine(_root, "reader", "reader.iptpkg") };
        var target = origin.Targets.Single();
        RegistryEntry Entry(string name) => new() { KeyPath = @"Software\Contoso", ValueName = name };
        var user = new SandboxCapture { UserRegistry = [Entry("Theme")] };
        var (first, parts) = SettingsPackage.Create(origin, user, _root, [target], _root, copy => copy(default));
        Assert.Equal(("Contoso Reader settings", "1.0", "Contoso", "Fabrikam"), (first.Name, first.Version, first.Publisher, first.CustomerName));
        Assert.Equal(new AppTarget(InstallContext.User, target.Architecture), Assert.Single(first.Targets)); // no empty System app
        Assert.Single(parts);
        Assert.False(first.IsDirty);
        Assert.Empty(origin.Components);

        // Again: a new version next to it, now with both apps.
        var both = new SandboxCapture { MachineRegistry = [Entry("Server")], UserRegistry = [Entry("Theme")] };
        var (second, _) = SettingsPackage.Create(origin, both, _root, [target], _root, copy => copy(default));
        Assert.Equal("1.1", second.Version);
        var loaded = IntunePrepTool.Core.Persistence.PackageProjectSerializer.Load(second.FilePath!);
        Assert.Equal([InstallContext.System, InstallContext.User], loaded.Targets.Select(t => t.Context));
        Assert.DoesNotContain(loaded.Validate(), i => i.Severity == ValidationSeverity.Error);

        // Nothing stays behind after a failure.
        var before = Directory.GetDirectories(_root).Length;
        var file = new SandboxCapture { UserFiles = [new FileFolderEntry { Action = FileFolderAction.Copy, DestinationPath = @"%APPDATA%\Contoso\a.ini", SourcePath = "a.ini" }] };
        Assert.ThrowsAny<Exception>(() => SettingsPackage.Create(origin, file, _root, [target], _root, _ => throw new IOException("full")));
        Assert.Throws<InvalidOperationException>(() => SettingsPackage.Create(origin, new SandboxCapture(), _root, [target], _root, copy => copy(default)));
        Assert.Equal(before, Directory.GetDirectories(_root).Length);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
