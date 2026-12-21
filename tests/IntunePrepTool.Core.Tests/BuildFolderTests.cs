using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

public sealed class BuildFolderTests
{
    [Fact]
    public void Upload_plan_checks_only_the_selected_app_and_ignores_tenant_metadata()
    {
        var root = Directory.CreateTempSubdirectory("ipt checks ");
        try
        {
            var project = new PackageProject { Name = "Demo", ContextMode = PackageContextMode.SystemAndUser };
            foreach (var target in project.Targets.ToArray())
            {
                var ps = (PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, target);
                ps.SetCode(false, "Write-Output 'initial'");
            }
            var path = Path.Combine(root.FullName, "Demo.iptpkg");
            PackageProjectSerializer.Save(project, path);
            foreach (var app in project.GetWin32Apps())
            {
                var source = PackageSources.Prepare(project, app.Target);
                File.WriteAllText(Path.Combine(source, "settings.txt"), "settings");
                var generated = new ScriptGenerator().Generate(project, app, root.FullName);
                var folder = Directory.CreateDirectory(Path.Combine(root.FullName, app.Key, "output")).FullName;
                var entry = project.FindApp(app.Target)!;
                entry.LastIntuneWin = Path.Combine(folder, "install.intunewin");
                File.WriteAllText(entry.LastIntuneWin, "synthetic");
                var detection = IntuneUploader.DetectionScriptFor(entry.LastIntuneWin);
                Directory.CreateDirectory(Path.GetDirectoryName(detection)!);
                File.Copy(generated.DetectionScript, detection);
                entry.LastBuildFingerprint = BuildFingerprint.Complete(BuildFingerprint.Inputs(project, app), entry.LastIntuneWin, detection);
            }
            PackageProjectSerializer.Save(project, path);
            var reopened = PackageProjectSerializer.Load(path);
            var first = reopened.Targets.First();
            var second = reopened.Targets.Last();
            reopened.FindApp(first)!.IntuneAppIds["tenant"] = "example";
            Assert.Equal(2, IntuneUploader.Plan(reopened, reopened.Targets).Count);
            var action = (PowerShellScriptComponent)reopened.GetComponents(first).Single();
            action.InstallCode = "Write-Output 'changed'";
            Assert.Throws<InvalidOperationException>(() => IntuneUploader.Plan(reopened, [first]));
            Assert.Single(IntuneUploader.Plan(reopened, [second]));
            action.InstallCode = "Write-Output 'initial'";
            var extra = Path.Combine(reopened.SourceFolderFor(first)!, "added.txt");
            File.WriteAllText(extra, "added");
            Assert.Throws<InvalidOperationException>(() => IntuneUploader.Plan(reopened, [first]));
            File.Delete(extra);
            Assert.Single(IntuneUploader.Plan(reopened, [first]));
            File.AppendAllText(IntuneUploader.DetectionScriptFor(reopened.FindApp(first)!.LastIntuneWin!), "# changed");
            Assert.Throws<InvalidOperationException>(() => IntuneUploader.Plan(reopened, [first]));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Folders_follow_successful_outputs_and_skip_tests_and_incomplete_scripts()
    {
        var root = Directory.CreateTempSubdirectory("ipt-folders");
        try
        {
            var project = new PackageProject { Name = "Demo", ContextMode = PackageContextMode.SystemAndUser };
            Assert.Empty(BuildFolders.Latest(project, true));
            var path = Path.Combine(root.FullName, "Demo.1.iptpkg");
            PackageProjectSerializer.Save(project, path);
            var builds = Path.ChangeExtension(path, ".build");
            string Make(string stamp, AppTarget target, string leaf, params string[] files)
            {
                var dir = Directory.CreateDirectory(Path.Combine(builds, stamp, project.SourceFolderName(target), leaf));
                foreach (var f in files) File.WriteAllText(Path.Combine(dir.FullName, f), "test");
                return dir.FullName;
            }
            string[] scripts = ["install.ps1", "uninstall.ps1", "detection.ps1"];
            project.NormalizeApps();
            foreach (var app in project.Apps)
            {
                Make("20261221-100000-000", app.Target, "source", scripts);
                var dir = Make("20261221-100000-000", app.Target, "output", "install.intunewin");
                app.LastIntuneWin = Path.Combine(dir, "install.intunewin");
                app.LastBuildUtc = DateTime.UtcNow;
            }
            var target = project.Targets.First();
            var latest = Make("20261221-110000-000", target, "source", scripts);
            Make("20261221-110000-000", target, "output", "logo.png");
            Make("20261221-120000-000-test", target, "source", scripts);
            Make("20261221-130000-000", target, "source", "install.ps1");
            PackageProjectSerializer.Save(project, path);
            var loaded = PackageProjectSerializer.Load(path);
            Assert.Equal(latest, Assert.Single(BuildFolders.Latest(loaded, false)));
            Assert.Equal(2, BuildFolders.Latest(loaded, true).Count);
            Assert.All(BuildFolders.Latest(loaded, true), d => Assert.Contains("100000-000", d));
        }
        finally { root.Delete(true); }
    }
}
