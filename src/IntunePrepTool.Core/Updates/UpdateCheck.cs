using System.Text.Json;
using System.Text.RegularExpressions;

namespace IntunePrepTool.Core.Updates;

/// <summary>
/// A release of IntunePrepTool itself: 1.7.3.0, 2.0.0-preview.35 or 2.0.0.
/// A final version is newer than every preview of it.
/// </summary>
public sealed partial record ReleaseVersion(Version Number, int? Preview) : IComparable<ReleaseVersion>
{
    public bool IsPreview => Preview is not null;

    /// <summary>Reads a version or a GitHub tag. Tags of 1.x look like "IntunePrepTool-1.7.3.0".</summary>
    public static ReleaseVersion? TryParse(string? text)
    {
        var match = Pattern().Match(text?.Trim() ?? string.Empty);
        if (!match.Success || !Version.TryParse(match.Groups["number"].Value, out var version)) return null;
        // Three parts, so 2.0 and 2.0.0 and 2.0.0.0 are the same. The fourth part of 1.x was always 0.
        var number = new Version(version.Major, version.Minor, Math.Max(0, version.Build));
        if (!match.Groups["preview"].Success) return new ReleaseVersion(number, null);
        return int.TryParse(match.Groups["preview"].Value, out var preview) ? new ReleaseVersion(number, preview) : null;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var result = Number.CompareTo(other.Number);
        return result != 0 ? result : (Preview ?? int.MaxValue).CompareTo(other.Preview ?? int.MaxValue);
    }

    public override string ToString() => IsPreview ? $"{Number}-preview.{Preview}" : Number.ToString();

    [GeneratedRegex(@"(?:^|[-vV])(?<number>\d+(?:\.\d+){1,3})(?:-preview\.?(?<preview>\d+))?$")]
    private static partial Regex Pattern();
}

/// <summary>A newer release that can be downloaded.</summary>
public sealed record AvailableUpdate(ReleaseVersion Version, string Url);

/// <summary>Looks on GitHub for a newer release. Only reads; downloading and installing is up to the user.</summary>
public sealed class UpdateCheck(HttpClient http)
{
    public const string Repository = "rink-turksma/IntunePrepTool";
    public const string ReleasesPage = $"https://github.com/{Repository}/releases";

    /// <summary>The newest release above <paramref name="current"/>, or null. Previews are only offered to preview users.</summary>
    public async Task<AvailableUpdate?> FindAsync(string current, CancellationToken ct = default)
    {
        if (ReleaseVersion.TryParse(current) is not { } installed) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases?per_page=30");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return Newest(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), installed);
    }

    internal static AvailableUpdate? Newest(string json, ReleaseVersion installed)
    {
        using var document = JsonDocument.Parse(json);
        AvailableUpdate? newest = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            var tag = release.TryGetProperty("tag_name", out var name) ? name.GetString() : null;
            if (ReleaseVersion.TryParse(tag) is not { } version) continue;
            var preview = version.IsPreview || release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            if (preview && !installed.IsPreview) continue;
            if (version.CompareTo(newest?.Version ?? installed) <= 0) continue;
            // The link is built from the tag, not taken from the answer, so it always points to this repository.
            newest = new AvailableUpdate(version, $"{ReleasesPage}/tag/{Uri.EscapeDataString(tag!)}");
        }
        return newest;
    }
}
