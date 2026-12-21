using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class DownloadedPackageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ipt-downloaded").FullName;
    private static readonly AppTarget SystemX86 = PackageProject.DefaultVariant;
    private static readonly AppTarget UserX64 = new(InstallContext.User, PackageArchitecture.X64);

    public void Dispose() => Directory.Delete(_folder, true);

    private void Put(string name, string content = "sample")
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private const string InnoManifest = """
        # Created by a tool
        PackageIdentifier: Contoso.Viewer
        PackageVersion: "2.10"
        PackageLocale: en-US
        Publisher: 'Contoso''s Lab'
        PackageName: Contoso Viewer # comment
        Description: |-
          Silent: no
          PackageName: wrong
        InstallerType: inno
        Installers:
        - Architecture: x64
          InstallerUrl: https://example.com/viewer.exe
          InstallerSwitches:
            Custom: /MERGETASKS=!desktopicon
          AppsAndFeaturesEntries:
          - Publisher: Someone else
        ManifestType: merged
        ManifestVersion: 1.6.0
        """;

    [Fact]
    public void Manifest_gives_name_version_and_silent_arguments()
    {
        var manifest = WingetManifest.Parse(InnoManifest);
        Assert.Equal(("Contoso Viewer", "2.10", "Contoso's Lab"), (manifest.Name, manifest.Version, manifest.Publisher));
        Assert.Equal("/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MERGETASKS=!desktopicon", manifest.InstallArguments);
    }

    [Theory]
    [InlineData("InstallerType: exe\nInstallerSwitches:\n  Silent: --quiet", "--quiet")]
    [InlineData("InstallerType: exe\nInstallerSwitches:\n  SilentWithProgress: /passive", "/passive")]
    [InlineData("InstallerType: nullsoft", "/S")]
    [InlineData("InstallerType: exe", null)]
    [InlineData("InstallerSwitches:\n  Silent: \"/a \\\"b c\\\"\"", "/a \"b c\"")]
    [InlineData("InstallerSwitches:\n  Silent: \"/a\\n/b\"", null)]
    [InlineData("Installers:\n- InstallerSwitches:\n    Silent: /x\n- InstallerSwitches:\n    Silent: /y", null)]
    [InlineData("InstallerSwitches:\n  Silent: /root\nInstallers:\n- InstallerSwitches:\n    Silent: /item", "/item")]
    [InlineData("not yaml at all { [", null)]
    public void Manifest_arguments(string yaml, string? expected) =>
        Assert.Equal(expected, WingetManifest.Parse(yaml).InstallArguments);

    [Fact]
    public void Exe_download_becomes_a_new_package_with_details_and_arguments()
    {
        Put("Contoso Viewer_2.10_Machine_X64_inno_en-US.exe");
        Put("Contoso Viewer_2.10_Machine_X64_inno_en-US.yaml", InnoManifest);
        Put(Path.Combine("Dependencies", "VCRedist.exe"));
        var download = DownloadedPackage.Read(_folder);
        var installer = Assert.Single(download.Installers);
        Assert.Single(download.Dependencies);
        Assert.Equal(SystemX86, DownloadedPackage.SuggestedVariant(installer));

        var project = DownloadedPackage.CreateProject(installer, UserX64, "Demo");
        var exe = Assert.IsType<ExeComponent>(download.AddTo(project, installer, UserX64));
        Assert.Equal([UserX64], project.Targets);
        Assert.Equal(("Contoso Viewer", "2.10", "Demo"), (project.Name, project.Version, project.CustomerName));
        Assert.Equal(installer.Path, exe.ExePath);
        Assert.EndsWith("/MERGETASKS=!desktopicon", exe.InstallArguments);
        Assert.Equal(ExeUninstallMode.Unconfigured, exe.UninstallMode);
    }

    [Fact]
    public void Msi_gets_the_product_code_and_custom_switches_only_in_the_system_app()
    {
        Put("app.msi");
        Put("app.yaml", "InstallerType: wix\nInstallerSwitches:\n  Custom: ALLUSERS=1");
        var download = DownloadedPackage.Read(_folder);
        var installer = Assert.Single(download.Installers);
        var project = DownloadedPackage.CreateProject(installer, SystemX86, null);
        project.AddApp(UserX64);
        var code = Guid.NewGuid().ToString("B");
        var system = (MsiComponent)download.AddTo(project, installer, SystemX86, _ => (code, "1.2.3"));
        var user = (MsiComponent)download.AddTo(project, installer, UserX64, _ => (code, "1.2.3"));
        Assert.Equal((code, "1.2.3", "/qn /norestart ALLUSERS=1"), (system.ProductCode, system.ProductVersion, system.InstallArguments));
        Assert.Equal("/qn /norestart", user.InstallArguments);
        Assert.Empty(system.Validate());
        Assert.Empty(user.Validate());
    }

    [Fact]
    public void A_failed_read_leaves_the_package_unchanged()
    {
        Put("bad.msix", "not a zip");
        Put("app.msi");
        var download = DownloadedPackage.Read(_folder);
        var project = new PackageProject { Name = "Demo" };
        foreach (var installer in download.Installers)
            Assert.ThrowsAny<Exception>(() => download.AddTo(project, installer, project.Targets[0], _ => throw new InvalidDataException()));
        Assert.Equal(2, download.Installers.Count);
        Assert.Empty(project.Components);
        Assert.Equal(new AppTarget(InstallContext.System, PackageArchitecture.X64),
            DownloadedPackage.SuggestedVariant(download.Installers.Single(i => i.Kind == ComponentKind.Msix)));
    }

    [Fact]
    public void Archives_and_portable_apps_are_explained_instead_of_added()
    {
        Put("tool.zip");
        Put("portable.exe");
        Put("portable.yaml", "InstallerType: portable");
        Put("License.xml");
        var download = DownloadedPackage.Read(_folder);
        Assert.Empty(download.Installers);
        Assert.Equal(2, download.Skipped.Count);
        Assert.Contains(download.Skipped, s => s.Contains("portable app", StringComparison.Ordinal));
    }

    [Fact]
    public void Msix_in_a_32_bit_system_app_warns_about_provisioning()
    {
        static bool Warns(AppTarget target) => new MsixComponent { Target = target }.Validate()
            .Any(i => i.Severity == ValidationSeverity.Warning && i.Message.Contains("64-bit", StringComparison.Ordinal));
        Assert.Equal([SystemX86], PackageProject.AllVariants.Where(Warns));
    }
}
