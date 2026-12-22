using System.IO.Compression;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Building;

namespace IntunePrepTool.Core.Tests;

public sealed class MsixMetadataTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-msix-").FullName;
    private const string Identity = """
        <Identity Name="Microsoft.Windows.Photos" Publisher="CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US" Version="10.20.30.0" ProcessorArchitecture="x64" />
        """;
    private const string Family = "Microsoft.Windows.Photos_8wekyb3d8bbwe";

    private string Archive(string extension, string manifest)
    {
        var path = Path.Combine(_root, "sample" + extension);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry(extension.EndsWith("bundle", StringComparison.OrdinalIgnoreCase)
            ? "AppxMetadata/AppxBundleManifest.xml" : "AppxManifest.xml").Open());
        writer.Write(manifest);
        return path;
    }

    [Theory]
    [InlineData(".msix")]
    [InlineData(".APPX")]
    public void Reads_family_using_windows_identity(string extension)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Archive(extension, $"<Package xmlns=\"urn:test\">{Identity}</Package>");
        var info = MsixMetadata.Read(path);
        Assert.Equal(Family, info.FamilyName);
        Assert.Equal("10.20.30.0", info.SuggestedMinimum(InstallContext.System));
        Assert.Equal("x64", info.Architectures);
        Assert.False(info.IsBundle);
    }

    [Theory]
    [InlineData(".msixbundle", "3.4.5.0", "3.4.5.0")]
    [InlineData(".appxbundle", "5.0.0.0", null)]
    public void Bundle_uses_application_versions_and_ignores_resources(string extension, string secondVersion, string? expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Archive(extension, $"""
            <Bundle xmlns="urn:bundle">{Identity}<Packages>
              <Package Type="application" Architecture="x64" Version="3.4.5.0"/>
              <Package Type="application" Architecture="x86" Version="{secondVersion}"/>
              <Package Type="resource" Architecture="neutral" Version="1.0.0.0"/>
            </Packages></Bundle>
            """);
        var info = MsixMetadata.Read(path);
        Assert.True(info.IsBundle);
        Assert.Equal(Family, info.FamilyName);
        Assert.Equal("x64, x86", info.Architectures);
        Assert.Equal(expected, info.SuggestedMinimum(InstallContext.User));
        Assert.Null(info.SuggestedMinimum(InstallContext.System));
    }

    [Theory]
    [InlineData("<Package/>")]
    [InlineData("<Package><Identity Name='x' Version='2.3' Publisher='CN=x'/></Package>")]
    [InlineData("<!DOCTYPE Package><Package/>")]
    [InlineData("<Bundle>")]
    public void Invalid_manifest_is_rejected(string xml)
    {
        Assert.Throws<InvalidDataException>(() => MsixMetadata.Read(Archive(".msix", xml)));
    }

    // Nothing is installed here: act as if install.ps1 has registered this version.
    internal static string Registered(string detection)
    {
        const string check = "if ($null -eq $registeredVersion) { Exit-NotDetected }";
        Assert.Contains(check, detection);
        return detection.Replace(check, "$registeredVersion = $packageVersion");
    }

    [Theory]
    [InlineData(InstallContext.System)]
    [InlineData(InstallContext.User)]
    public async Task Detection_runs_against_simulated_package_inventory(InstallContext context)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Archive(".msix", $"<Package>{Identity}</Package>");
        var project = new PackageProject { Name = "Reader", ContextMode = PackageContextMode.SystemAndUser };
        var action = (MsixComponent)project.AddComponent(ComponentKind.Msix, context);
        action.SelectPackage(path, MsixMetadata.Read(path));
        var saved = PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(project));
        var app = saved.GetWin32Apps().Single(a => a.Context == context);
        var build = new ScriptGenerator().Generate(saved, app, _root);
        var detection = Registered(File.ReadAllText(build.DetectionScript));
        Assert.Contains("$minimumMsixVersion", File.ReadAllText(build.InstallScript));
        Assert.DoesNotContain("$minimumMsixVersion", File.ReadAllText(build.UninstallScript));
        foreach (var (version, match, expected) in new[]
        {
            ("10.9.30.0", true, 1), ("10.20.30.0", true, 0), ("11.0.0.0", true, 0),
            ("11.0.0.0", false, 1), ("unknown", true, 1)
        })
        {
            var name = match ? "Microsoft.Windows.Photos" : "Microsoft.Windows.Photos.Other";
            var inventory = $$"""
                function Get-AppxPackage {
                    [pscustomobject]@{PackageFamilyName='{{name}}_8wekyb3d8bbwe';Version='{{version}}'}
                }
                function Get-AppxProvisionedPackage {
                    param([switch]$Online)
                    [pscustomobject]@{PackageName='{{name}}_{{version}}_neutral_~_8wekyb3d8bbwe'}
                }
                """;
            File.WriteAllText(build.DetectionScript, inventory + Environment.NewLine + detection, System.Text.Encoding.UTF8);
            var result = await new PackageTestRunner(build.DetectionScript).RunAsync(false);
            Assert.True(result.ExitCode == expected, $"{version}: {result.Output}");
            if (expected == 0) Assert.Contains("Installed", result.Output);
        }
    }

    [Fact]
    public void Replacing_selected_package_requires_refresh_before_building()
    {
        if (!OperatingSystem.IsWindows()) return;
        var project = new PackageProject { Name = "Demo", ContextMode = PackageContextMode.User };
        var msix = (MsixComponent)project.AddComponent(ComponentKind.Msix, InstallContext.User);
        var path = Archive(".appx", $"<Package>{Identity}</Package>");
        msix.SelectPackage(path, MsixMetadata.Read(path));
        File.Delete(path);
        Archive(".appx", $"<Package>{Identity.Replace("10.20.30.0", "11.0.0.0")}</Package>");
        var generator = new ScriptGenerator();
        var app = project.GetWin32Apps().Single(a => a.Context == msix.Context);
        var error = Assert.Throws<InvalidOperationException>(() => generator.Generate(project, app, _root));
        Assert.Contains("manifest changed", error.Message);
        msix.SelectPackage(path, MsixMetadata.Read(path));
        Assert.Equal("11.0.0.0", msix.MinimumVersion);
        msix.Metadata = msix.Metadata! with { ApplicationVersion = "broken" };
        Assert.Contains(msix.Validate(), issue => issue.Message.Contains("saved manifest version"));
        msix.SelectPackage(path, MsixMetadata.Read(path));
        msix.MinimumVersion = "12.0.0.0";
        Assert.NotEmpty(msix.Validate());
        msix.MinimumVersion = "bad";
        Assert.NotEmpty(msix.Validate());
        msix.MinimumVersion = "";
        var build = generator.Generate(project, app, _root);
        Assert.DoesNotContain("$minimumMsixVersion", File.ReadAllText(build.DetectionScript));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
