using System.Net;
using IntunePrepTool.Core.Updates;

namespace IntunePrepTool.Core.Tests;

public class UpdateCheckTests
{
    private static ReleaseVersion V(string text) => ReleaseVersion.TryParse(text)!;

    [Theory]
    [InlineData("IntunePrepTool-1.7.3.0", "1.7.3")]
    [InlineData("v2.0.0-preview.36", "2.0.0-preview.36")]
    [InlineData("IntunePrepTool-2.0.0", "2.0.0")]
    [InlineData("2.1", "2.1.0")]
    public void Reads_versions_and_tags(string tag, string expected) => Assert.Equal(expected, V(tag).ToString());

    [Theory]
    [InlineData("Powershell")]
    [InlineData("Intune")]
    [InlineData("2.0.0-alpha1")]
    [InlineData("")]
    [InlineData(null)]
    public void Ignores_other_tags(string? tag) => Assert.Null(ReleaseVersion.TryParse(tag));

    [Fact]
    public void Orders_old_preview_and_final()
    {
        string[] order = ["1.7.3.0", "2.0.0-preview.9", "2.0.0-preview.35", "2.0.0", "2.0.1-preview.40", "2.0.1"];
        for (var i = 1; i < order.Length; i++)
            Assert.True(V(order[i]).CompareTo(V(order[i - 1])) > 0, $"{order[i]} should be newer than {order[i - 1]}");
        Assert.Equal(0, V("2.0.0.0").CompareTo(V("2.0")));
    }

    private const string Releases = """
        [
          { "tag_name": "v2.1.0", "draft": true, "prerelease": false },
          { "tag_name": "v2.0.1-preview.40", "draft": false, "prerelease": true },
          { "tag_name": "Powershell", "draft": false, "prerelease": false },
          { "tag_name": "v2.0.0", "draft": false, "prerelease": false, "html_url": "https://example.com/other" },
          { "tag_name": "IntunePrepTool-1.7.3.0", "draft": false, "prerelease": false }
        ]
        """;

    [Fact]
    public void Previews_are_only_offered_to_preview_users()
    {
        Assert.Equal("2.0.1-preview.40", UpdateCheck.Newest(Releases, V("2.0.0-preview.35"))!.Version.ToString());
        Assert.Null(UpdateCheck.Newest(Releases, V("2.0.0")));
        Assert.Equal("2.0.0", UpdateCheck.Newest(Releases, V("1.7.3"))!.Version.ToString());
        Assert.Null(UpdateCheck.Newest(Releases, V("2.0.1-preview.40")));
    }

    [Fact]
    public async Task Link_points_to_the_own_repository()
    {
        using var http = new HttpClient(new Answer(Releases));
        var update = await new UpdateCheck(http).FindAsync("1.7.3");
        Assert.Equal("https://github.com/rink-turksma/IntunePrepTool/releases/tag/v2.0.0", update!.Url);
        Assert.Null(await new UpdateCheck(http).FindAsync("local build"));
    }

    private sealed class Answer(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}
