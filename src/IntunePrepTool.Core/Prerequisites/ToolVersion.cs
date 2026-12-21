using System.Text.RegularExpressions;

namespace IntunePrepTool.Core.Prerequisites;

/// <summary>
/// A version as shown by a tool ("v1.12.350", "4.37.0.0", "2.0", "1.5.0-preview1").
/// Compares on the numeric part; missing parts count as 0 so "2.0" equals "2.0.0".
/// </summary>
public sealed partial class ToolVersion : IComparable<ToolVersion>, IEquatable<ToolVersion>
{
    private ToolVersion(string text, Version value, bool isPrerelease)
    {
        Text = text;
        Value = value;
        IsPrerelease = isPrerelease;
    }

    /// <summary>The version as written by the source, without a leading "v".</summary>
    public string Text { get; }

    /// <summary>Normalized to four parts.</summary>
    public Version Value { get; }

    public bool IsPrerelease { get; }

    public static ToolVersion? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var match = VersionPattern().Match(text.Trim());
        if (!match.Success)
            return null;

        var parts = match.Groups["num"].Value.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToList();
        while (parts.Count < 4) parts.Add(0);
        if (parts.Count > 4) parts = parts.Take(4).ToList();

        var clean = match.Groups["num"].Value + match.Groups["pre"].Value;
        return new ToolVersion(clean, new Version(parts[0], parts[1], parts[2], parts[3]), match.Groups["pre"].Success && match.Groups["pre"].Length > 0);
    }

    public static ToolVersion Parse(string text) =>
        TryParse(text) ?? throw new FormatException($"'{text}' is not a version.");

    public int CompareTo(ToolVersion? other)
    {
        if (other is null) return 1;
        var c = Value.CompareTo(other.Value);
        if (c != 0) return c;
        // 1.0.0-preview < 1.0.0
        return IsPrerelease == other.IsPrerelease ? 0 : IsPrerelease ? -1 : 1;
    }

    public bool Equals(ToolVersion? other) => other is not null && CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is ToolVersion v && Equals(v);
    public override int GetHashCode() => HashCode.Combine(Value, IsPrerelease);
    public override string ToString() => Text;

    public static bool operator <(ToolVersion a, ToolVersion b) => a.CompareTo(b) < 0;
    public static bool operator >(ToolVersion a, ToolVersion b) => a.CompareTo(b) > 0;
    public static bool operator <=(ToolVersion a, ToolVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(ToolVersion a, ToolVersion b) => a.CompareTo(b) >= 0;

    [GeneratedRegex(@"^[vV]?(?<num>\d+(\.\d+){0,5})(?<pre>-[0-9A-Za-z\.\-]+)?")]
    private static partial Regex VersionPattern();
}
