using System.Text.Json;
using System.Text.RegularExpressions;

namespace IntunePrepTool.Core.Packaging;

/// <summary>
/// The few values IntunePrepTool uses from the manifest that "winget download" writes next to the installer.
/// This is a small reader for the simple YAML of WinGet manifests, not a general YAML parser. Anything it does
/// not understand is left empty, so the user fills it in.
/// </summary>
public sealed record WingetManifest(string? Name, string? Version, string? Publisher, string? InstallerType, string? Silent, string? Custom)
{
    /// <summary>
    /// Install arguments for an unattended installation: the switches of the manifest, otherwise the defaults
    /// WinGet itself uses for a known installer technology. Null when neither is known.
    /// </summary>
    public string? InstallArguments
    {
        get
        {
            var silent = Silent ?? InstallerType?.ToLowerInvariant() switch
            {
                "nullsoft" => "/S",
                "inno" => "/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                "burn" => "/quiet /norestart",
                _ => null
            };
            return silent is null ? Custom : Custom is null ? silent : $"{silent} {Custom}";
        }
    }

    public static WingetManifest Read(string path)
    {
        const int limit = 1024 * 1024;
        if (new FileInfo(path).Length > limit) throw new InvalidDataException("The WinGet manifest exceeds 1 MiB.");
        return Parse(File.ReadAllText(path));
    }

    internal static WingetManifest Parse(string yaml)
    {
        // Scalars per path, e.g. "PackageName" or "Installers/InstallerSwitches/Silent". A list item adds a value.
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var parents = new List<(int Indent, string Key)>();
        foreach (var raw in yaml.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var text = line.TrimStart(' ');
            var indent = line.Length - text.Length;
            while (text.StartsWith("- ", StringComparison.Ordinal))
            {
                var rest = text[2..].TrimStart(' ');
                indent += text.Length - rest.Length;
                text = rest;
            }
            var match = Regex.Match(text, @"\A([A-Za-z][A-Za-z0-9]*):(?:\s+(.*))?\z", RegexOptions.CultureInvariant);
            if (!match.Success) continue;
            while (parents.Count > 0 && parents[^1].Indent >= indent) parents.RemoveAt(parents.Count - 1);
            var key = match.Groups[1].Value;
            parents.Add((indent, key));
            if (Scalar(match.Groups[2].Value) is not { } value) continue;
            var path = string.Join('/', parents.Select(p => p.Key));
            if (!values.TryGetValue(path, out var list)) values[path] = list = [];
            list.Add(value);
        }

        // An installer entry overrides the value on the top level. Entries that disagree give no answer.
        string? Find(string key)
        {
            var found = values.GetValueOrDefault("Installers/" + key) ?? values.GetValueOrDefault(key);
            return found?.Distinct(StringComparer.Ordinal).ToArray() is [var single] ? single : null;
        }

        return new WingetManifest(Find("PackageName"), Find("PackageVersion"), Find("Publisher"),
            Find("NestedInstallerType") ?? Find("InstallerType"),
            Find("InstallerSwitches/Silent") ?? Find("InstallerSwitches/SilentWithProgress"),
            Find("InstallerSwitches/Custom"));
    }

    private static string? Scalar(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || "|>&*[{!".Contains(text[0])) return null;
        if (text[0] == '\'')
        {
            var single = Regex.Match(text, @"\A'((?:[^']|'')*)'\s*(?:#.*)?\z");
            text = single.Success ? single.Groups[1].Value.Replace("''", "'") : "";
        }
        else if (text[0] == '"')
        {
            var quoted = Regex.Match(text, @"\A(""(?:[^""\\]|\\.)*"")\s*(?:#.*)?\z");
            try { text = quoted.Success ? JsonSerializer.Deserialize<string>(quoted.Groups[1].Value) ?? "" : ""; }
            catch (JsonException) { text = ""; }
        }
        else text = Regex.Replace(text, @"\s+#.*\z", "");
        text = text.Trim();
        return text.Length == 0 || text.Any(char.IsControl) ? null : text;
    }
}
