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

    public void Dispose() => Directory.Delete(_root, true);
}
