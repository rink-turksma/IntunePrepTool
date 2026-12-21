using System.Net;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.Core.Tests;

public class ToolVersionTests
{
    [Theory]
    [InlineData("v1.12.350", "1.12.350")]
    [InlineData("4.37.0.0", "4.37.0.0")]
    [InlineData("2.0", "2.0")]
    [InlineData("1.5.0-preview1", "1.5.0-preview1")]
    public void Parses_common_formats(string input, string text) => Assert.Equal(text, ToolVersion.Parse(input).Text);

    [Fact]
    public void Missing_parts_count_as_zero_and_prerelease_is_lower()
    {
        Assert.Equal(ToolVersion.Parse("2.0"), ToolVersion.Parse("2.0.0"));
        Assert.True(ToolVersion.Parse("1.4.4") < ToolVersion.Parse("1.5.0"));
        Assert.True(ToolVersion.Parse("1.5.0-preview") < ToolVersion.Parse("1.5.0"));
        Assert.True(ToolVersion.Parse("v1.8.7") > ToolVersion.Parse("1.8.6.0"));
    }

    [Fact]
    public void Status_from_versions()
    {
        Assert.Equal(PrerequisiteState.Missing, PrerequisiteStatus.From(null, ToolVersion.Parse("1.0")).State);
        Assert.Equal(PrerequisiteState.UpdateAvailable, PrerequisiteStatus.From(ToolVersion.Parse("1.0"), ToolVersion.Parse("1.1")).State);
        Assert.Equal(PrerequisiteState.UpToDate, PrerequisiteStatus.From(ToolVersion.Parse("1.1.0.0"), ToolVersion.Parse("1.1")).State);
        Assert.Equal(PrerequisiteState.Installed, PrerequisiteStatus.From(ToolVersion.Parse("1.1"), null).State);
    }
}

public class VersionSourceTests
{
    internal const string FeedXml = """
        <?xml version="1.0" encoding="utf-8"?><feed xml:base="https://www.powershellgallery.com/api/v2" xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">
        <entry><m:properties><d:Id>X</d:Id><d:Version>{0}</d:Version><d:IsPrerelease m:type="Edm.Boolean">false</d:IsPrerelease></m:properties></entry>
        </feed>
        """;

    [Fact]
    public void Parses_gallery_feed() =>
        Assert.Equal("1.5.0", NuGetFeedClient.ParseLatestVersion(string.Format(FeedXml, "1.5.0"))!.Text);

    [Fact]
    public void Parses_github_tags()
    {
        Assert.Equal("1.8.7", GitHubReleaseClient.ParseTagFromApi("""{"tag_name":"v1.8.7","name":"x"}""")!.Text);
        Assert.Equal("1.12.350", GitHubReleaseClient.ParseTagFromLocation("https://github.com/microsoft/winget-cli/releases/tag/v1.12.350")!.Text);
    }

    [Fact]
    public void Parses_libwebp_index() =>
        Assert.Equal("1.6.0", LibWebpReleaseClient.ParseLatestVersion(
            "<a>libwebp-1.4.0-windows-x64.zip</a><a>libwebp-1.6.0-windows-x64.zip</a><a>libwebp-1.7.0-rc1-windows-x64.zip</a><a>libwebp-1.5.0-linux.tar.gz</a>")!.Text);
}

public sealed class TempModuleRoot : IDisposable
{
    public string AllUsers { get; } = Directory.CreateTempSubdirectory("ipt-mod-all").FullName;
    public string CurrentUser { get; } = Directory.CreateTempSubdirectory("ipt-mod-user").FullName;

    public PowerShellModuleScanner Scanner => new([(AllUsers, ModuleInstallScope.AllUsers), (CurrentUser, ModuleInstallScope.CurrentUser)]);

    public void Add(string root, string name, string version)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, name, version)).FullName;
        File.WriteAllText(Path.Combine(dir, name + ".psd1"), $"@{{ ModuleVersion = '{version}' }}");
    }

    public void Dispose()
    {
        Directory.Delete(AllUsers, true);
        Directory.Delete(CurrentUser, true);
    }
}

public class ModuleScannerTests
{
    [Fact]
    public void Finds_highest_version_across_scopes_and_layouts()
    {
        using var root = new TempModuleRoot();
        root.Add(root.AllUsers, "IntuneWin32App", "1.4.4");
        root.Add(root.CurrentUser, "IntuneWin32App", "1.5.0");
        Directory.CreateDirectory(Path.Combine(root.AllUsers, "Flat"));
        File.WriteAllText(Path.Combine(root.AllUsers, "Flat", "Flat.psd1"), "@{ RootModule = 'x'; ModuleVersion = \"2.1.3\" }");

        var installed = root.Scanner.GetInstalled("IntuneWin32App");
        Assert.Equal(["1.5.0", "1.4.4"], installed.Select(m => m.Version.Text));
        Assert.Equal(ModuleInstallScope.CurrentUser, installed[0].Scope);
        Assert.Equal("2.1.3", root.Scanner.GetHighest("Flat")!.Version.Text);
        Assert.Contains("-RequiredVersion '1.5.0'", ModuleImports.ImportLine(root.Scanner, "IntuneWin32App"));
    }
}

public class PrerequisiteServiceTests
{
    /// <summary>Answers gallery queries with a fixed version per module id.</summary>
    private sealed class FakeGallery(Dictionary<string, string> latest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            var id = latest.Keys.FirstOrDefault(k => url.Contains($"'{k}'"));
            return Task.FromResult(id is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Format(VersionSourceTests.FeedXml, latest[id])) });
        }
    }

    private static (PrerequisiteService Service, TempModuleRoot Root) Create(ModuleInstallScope scope = ModuleInstallScope.AllUsers)
    {
        var root = new TempModuleRoot();
        var http = new HttpClient(new FakeGallery(new()
        {
            ["Microsoft.Graph.Authentication"] = "2.42.0",
            ["Microsoft.Graph.Applications"] = "2.42.0",
            ["Microsoft.Graph.Identity.SignIns"] = "2.42.0",
            ["IntuneWin32App"] = "1.5.0",
        }));

        var items = PrerequisiteCatalog.CreateDefault().OfType<PowerShellModulePrerequisite>()
            .Where(m => m.ModuleName.StartsWith("Microsoft.Graph") || m.ModuleName == "IntuneWin32App")
            .Cast<IPrerequisite>().ToList();

        var service = new PrerequisiteService(items, () => new PrerequisiteContext
        {
            Http = http,
            ToolsFolder = root.AllUsers,
            Modules = root.Scanner,
            ModuleScope = scope
        });
        return (service, root);
    }

    [Fact]
    public async Task Detects_updates_and_aligns_graph_modules()
    {
        var (service, root) = Create();
        using var _ = root;
        root.Add(root.AllUsers, "IntuneWin32App", "1.4.4");
        root.Add(root.AllUsers, "Microsoft.Graph.Authentication", "2.42.0");
        root.Add(root.AllUsers, "Microsoft.Graph.Applications", "2.27.0");

        await service.CheckAllAsync();

        Assert.Equal(PrerequisiteState.UpdateAvailable, service.GetStatus("module-intunewin32app").State);
        Assert.Equal(PrerequisiteState.UpToDate, service.GetStatus("module-graph-auth").State);
        Assert.Equal(PrerequisiteState.UpdateAvailable, service.GetStatus("module-graph-apps").State);
        Assert.Equal(PrerequisiteState.Missing, service.GetStatus("module-graph-signins").State);

        // Selecting one Graph module installs every Graph module that is behind, at the same version.
        var plan = service.BuildPlan(["module-graph-apps", "module-intunewin32app"]);
        var step = Assert.IsType<PowerShellInstallStep>(Assert.Single(plan.Steps));
        Assert.True(step.RequiresAdmin);
        Assert.Equal(
            ["IntuneWin32App 1.5.0", "Microsoft.Graph.Applications 2.42.0", "Microsoft.Graph.Identity.SignIns 2.42.0"],
            plan.Modules.OrderBy(m => m.Name).Select(m => $"{m.Name} {m.Version}"));
        Assert.Contains("Install-IptModule -Name 'IntuneWin32App' -Version '1.5.0' -Scope AllUsers", step.Script);
    }

    [Fact]
    public async Task Current_user_scope_needs_no_admin()
    {
        var (service, root) = Create(ModuleInstallScope.CurrentUser);
        using var _ = root;
        await service.CheckAllAsync();

        var plan = service.BuildPlan(service.RecommendedActions);
        Assert.False(plan.NeedsAdmin);
        Assert.Contains("-Scope CurrentUser", Assert.IsType<PowerShellInstallStep>(Assert.Single(plan.Steps)).Script);
        Assert.Equal(1, service.Summary.MissingRequired); // IntuneWin32App
    }

    [Fact]
    public void Composed_script_keeps_going_after_a_failed_step()
    {
        var script = PowerShellScripts.Compose(
        [
            new PowerShellInstallStep("Step 'A'", true, 1, "throw 'x'"),
            new PowerShellInstallStep("Step B", true, 2, "Write-Output 'b'")
        ]);

        Assert.Contains("FAILED: Step ''A''", script);
        Assert.Contains("function Install-IptModule", script);
        Assert.True(script.IndexOf("Step B", StringComparison.Ordinal) > script.IndexOf("Step ''A''", StringComparison.Ordinal));
    }
}
