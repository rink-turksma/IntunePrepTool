using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace IntunePrepTool.Core.Prerequisites;

/// <summary>
/// Latest stable version of a package from a NuGet v2 (OData) feed:
/// the PowerShell Gallery and the Chocolatey community repository both use this API.
/// </summary>
public sealed class NuGetFeedClient(HttpClient http, string feedUrl)
{
    public const string PowerShellGallery = "https://www.powershellgallery.com/api/v2";
    public const string ChocolateyCommunity = "https://community.chocolatey.org/api/v2";

    public async Task<ToolVersion?> GetLatestVersionAsync(string packageId, CancellationToken ct = default)
    {
        var filter = Uri.EscapeDataString($"Id eq '{packageId}' and IsLatestVersion");
        var url = $"{feedUrl.TrimEnd('/')}/Packages()?$filter={filter}&$select=Id,Version,IsPrerelease";
        var xml = await http.GetStringAsync(url, ct).ConfigureAwait(false);
        return ParseLatestVersion(xml);
    }

    /// <summary>Takes the highest non-prerelease version from an OData Atom feed.</summary>
    public static ToolVersion? ParseLatestVersion(string atomXml)
    {
        XNamespace d = "http://schemas.microsoft.com/ado/2007/08/dataservices";
        var doc = XDocument.Parse(atomXml);

        return doc.Descendants(d + "Version")
            .Select(v => ToolVersion.TryParse(v.Value))
            .Where(v => v is { IsPrerelease: false })
            .Max();
    }
}

/// <summary>Latest release tag of a GitHub repository.</summary>
public sealed class GitHubReleaseClient(HttpClient http)
{
    public async Task<ToolVersion?> GetLatestVersionAsync(string owner, string repo, CancellationToken ct = default)
    {
        // 1. GitHub API (60 requests/hour without token, plenty for this).
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{owner}/{repo}/releases/latest");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var tag = ParseTagFromApi(json);
                if (tag is not null) return tag;
            }
        }
        catch (HttpRequestException)
        {
            // fall through to the redirect method
        }

        // 2. Fallback: github.com/<repo>/releases/latest redirects to .../releases/tag/<tag>.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var noRedirect = new HttpClient(handler) { Timeout = http.Timeout };
        noRedirect.DefaultRequestHeaders.UserAgent.ParseAdd("IntunePrepTool");
        using var head = new HttpRequestMessage(HttpMethod.Head, $"https://github.com/{owner}/{repo}/releases/latest");
        using var redirect = await noRedirect.SendAsync(head, ct).ConfigureAwait(false);
        return redirect.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
            ? ParseTagFromLocation(redirect.Headers.Location?.ToString())
            : null;
    }

    public static ToolVersion? ParseTagFromApi(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("tag_name", out var tag) ? ToolVersion.TryParse(tag.GetString()) : null;
    }

    public static ToolVersion? ParseTagFromLocation(string? location)
    {
        if (string.IsNullOrEmpty(location)) return null;
        var index = location.LastIndexOf("/tag/", StringComparison.OrdinalIgnoreCase);
        return index < 0 ? null : ToolVersion.TryParse(Uri.UnescapeDataString(location[(index + 5)..]));
    }

    /// <summary>The release tag as used in URLs (GitHub tags of the tools below start with "v").</summary>
    public static string TagFor(ToolVersion version) => "v" + version.Text;
}

/// <summary>Latest libwebp (WebP image tools) release for Windows x64.</summary>
public sealed partial class LibWebpReleaseClient(HttpClient http)
{
    public const string ReleaseIndex = "https://storage.googleapis.com/downloads.webmproject.org/releases/webp/index.html";

    public static string DownloadUrl(ToolVersion version) =>
        $"https://storage.googleapis.com/downloads.webmproject.org/releases/webp/libwebp-{version.Text}-windows-x64.zip";

    public async Task<ToolVersion?> GetLatestVersionAsync(CancellationToken ct = default) =>
        ParseLatestVersion(await http.GetStringAsync(ReleaseIndex, ct).ConfigureAwait(false));

    public static ToolVersion? ParseLatestVersion(string html) =>
        ZipPattern().Matches(html)
            .Select(m => ToolVersion.TryParse(m.Groups["v"].Value))
            .Where(v => v is { IsPrerelease: false })
            .Max();

    [GeneratedRegex(@"libwebp-(?<v>\d+\.\d+\.\d+(-rc\d+)?)-windows-x64\.zip")]
    private static partial Regex ZipPattern();
}
