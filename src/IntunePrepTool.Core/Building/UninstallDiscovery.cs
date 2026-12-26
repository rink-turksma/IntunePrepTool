using System.Text.RegularExpressions;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Building;

public static class InstallerArguments
{
    // Keep quotes and embedded spaces intact. Only fold explicit line boundaries.
    public static string SingleLine(string text) => text.ReplaceLineEndings(" ").Trim();
}

public sealed record UninstallEntry(InstallContext Context, string View, string Key, string Name, string Version,
    string Publisher, string Command, string QuietCommand, string InstallDate = "")
{
    public string Location => $"{(Context == InstallContext.User ? "HKCU" : "HKLM")} · {View} · {Key}";
}

public sealed record UninstallSuggestion(UninstallEntry Entry, bool IsNew, ExeUninstallMode Mode,
    string Target, string Arguments, bool Quiet)
{
    public override string ToString() =>
        $"{(IsNew ? "New" : "Changed")}   ·   {Entry.Name} {Entry.Version}   ·   {Entry.View}";

    public void ApplyTo(ExeComponent component)
    {
        if (component.Context != Entry.Context || Mode == ExeUninstallMode.Unconfigured)
            throw new InvalidOperationException("Choose a supported entry for this app's context.");
        component.UninstallMode = Mode;
        component.UninstallExePath = Mode == ExeUninstallMode.OtherExe ? Target : null;
        component.ProductCode = Mode == ExeUninstallMode.MsiExec ? Target : null;
        component.UninstallArguments = Arguments;
        component.DetectionKey = Entry.Key;
        component.DetectionView = Entry.View;
    }
}

/// <summary>
/// The profile of the user who tested the installer. A per-user installer registers its uninstaller with that full path,
/// which exists on no other device; the package needs %LOCALAPPDATA% and so on.
/// </summary>
public sealed record ProfileFolders(IReadOnlyList<(string Path, string Variable)> Folders)
{
    internal static readonly string[] Variables = ["LOCALAPPDATA", "APPDATA", "USERPROFILE"]; // from specific to general

    public static ProfileFolders Current() => new([.. Variables.Select(name => (Environment.GetEnvironmentVariable(name) ?? "", name))]);

    /// <summary>With the short name too: programs in the Sandbox often register that one.</summary>
    public static ProfileFolders Of(params string[] profiles) => new([.. profiles.SelectMany(p => new[]
        { ($@"{p}\AppData\Local", "LOCALAPPDATA"), ($@"{p}\AppData\Roaming", "APPDATA"), (p, "USERPROFILE") })]);

    public static bool IsPersonal(string? path) => path != null &&
        Regex.IsMatch(path, @"^[A-Z]:\\Users\\(?!Public\\)[^\\]+\\", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string Replace(string text)
    {
        foreach (var (path, variable) in Folders)
            if (path.Length > 3) text = text.Replace(path + "\\", $"%{variable}%\\", StringComparison.OrdinalIgnoreCase);
        return text;
    }
}

public static class UninstallDiscovery
{
    /// <summary>
    /// What an installer added or changed. HKCU can be shared by both registry views; only identical results are combined.
    /// Commands of a User app no longer point to the profile in which it was tested.
    /// </summary>
    public static UninstallSuggestion[] Suggest(IEnumerable<UninstallEntry> before, IEnumerable<UninstallEntry> after, ProfileFolders profile) =>
        [.. Compare(before, after).DistinctBy(s => s.Entry.Context == InstallContext.User ? s.Entry with { View = "" } : s.Entry)
            .Select(s => s.Entry.Context != InstallContext.User ? s :
                s with { Target = profile.Replace(s.Target), Arguments = profile.Replace(s.Arguments) })];

    private static readonly Regex Exe = new("""^\s*(?:"(?<path>[^"]+\.exe)"|(?<path>[^"]+?\.exe))(?=\s|$)\s*(?<args>.*)$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
    private static readonly Regex Msi = new(
        """^\s*"?(?:(?:[a-z]:\\Windows|%SystemRoot%|%windir%)\\(?:System32|SysWOW64|Sysnative)\\)?msiexec(?:\.exe)?"?\s+[/\-](?:i|x|uninstall|package)\s*"?(\{[0-9a-f-]{36}\})"?(?:\s|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>A command that the user or an AI client gives: msiexec with a ProductCode, or a program on the device. Null for anything else.</summary>
    public static UninstallSuggestion? FromCommand(string command, InstallContext context) =>
        Parse(new(context, "", "", "", "", "", command, ""), true, command.Trim(), true);

    public static bool IsInstalledExe(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        path.IndexOfAny(['"', '\r', '\n', '\0']) < 0 &&
        Regex.IsMatch(path, @"^(?:[A-Za-z]:\\|%[\w()]+%\\)") &&
        !path.EndsWith(@"\msiexec.exe", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<UninstallSuggestion> Compare(IEnumerable<UninstallEntry> before, IEnumerable<UninstallEntry> after)
    {
        var old = before.ToDictionary(e => e.Location, StringComparer.OrdinalIgnoreCase);
        var results = new List<UninstallSuggestion>();
        foreach (var entry in after)
        {
            var added = !old.TryGetValue(entry.Location, out var previous);
            if (!added && previous == entry) continue;
            if (string.IsNullOrWhiteSpace(entry.Command) && string.IsNullOrWhiteSpace(entry.QuietCommand)) continue;
            var suggestion = Parse(entry, added, entry.QuietCommand, true) ?? Parse(entry, added, entry.Command, false);
            results.Add(suggestion ?? new(entry, added, ExeUninstallMode.Unconfigured, "", "", false));
        }
        return results.OrderByDescending(c => c.IsNew).ThenBy(c => c.Entry.Name).ToList();
    }

    private static UninstallSuggestion? Parse(UninstallEntry entry, bool added, string command, bool quiet)
    {
        if (string.IsNullOrWhiteSpace(command) || command.IndexOfAny(['\r', '\n', '\0']) >= 0) return null;
        var msi = Msi.Match(command);
        if (msi.Success && Guid.TryParse(msi.Groups[1].Value, out var code) && code != Guid.Empty)
        {
            // Retain vendor properties and quoted arguments after the code. Supply silent defaults only when absent.
            var tail = command[msi.Length..].Trim();
            if (Regex.IsMatch(tail, @"(?i)(?:^|\s)(?:[/-](?:forcerestart|promptrestart)\b|REBOOT=(?!ReallySuppress\b))"))
                return null; // A restart request needs explicit manual review.
            var options = new List<string>();
            if (!Regex.IsMatch(tail, @"(?i)(?:^|\s)[/-](?:q\w*[!+_-]*|passive)(?:\s|$)")) options.Add("/qn");
            if (!Regex.IsMatch(tail, @"(?i)(?:^|\s)(?:[/-]norestart\b|REBOOT=)")) options.Add("/norestart");
            if (tail.Length > 0) options.Add(tail);
            return new(entry, added, ExeUninstallMode.MsiExec, code.ToString("B").ToUpperInvariant(), string.Join(" ", options), true);
        }

        var match = Exe.Match(command);
        if (!match.Success || !IsInstalledExe(match.Groups["path"].Value)) return null;
        var path = match.Groups["path"].Value;
        var file = path.Split('\\').Last().ToLowerInvariant();
        if (file is "cmd.exe" or "powershell.exe" or "pwsh.exe" or "rundll32.exe" or "wscript.exe" or "cscript.exe" or "mshta.exe")
            return null;
        return new(entry, added, ExeUninstallMode.OtherExe, path, match.Groups["args"].Value, quiet);
    }
}
