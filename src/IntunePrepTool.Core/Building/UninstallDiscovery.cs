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

public static class UninstallDiscovery
{
    private static readonly Regex Exe = new("""^\s*(?:"(?<path>[^"]+\.exe)"|(?<path>[^"]+?\.exe))(?=\s|$)\s*(?<args>.*)$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
    private static readonly Regex Msi = new(
        """^\s*"?(?:(?:[a-z]:\\Windows|%SystemRoot%|%windir%)\\(?:System32|SysWOW64|Sysnative)\\)?msiexec(?:\.exe)?"?\s+[/\-](?:i|x|uninstall|package)\s*"?(\{[0-9a-f-]{36}\})"?(?:\s|$)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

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
            return new(entry, added, ExeUninstallMode.MsiExec, code.ToString("B").ToUpperInvariant(), "/qn /norestart", true);

        var match = Exe.Match(command);
        if (!match.Success || !IsInstalledExe(match.Groups["path"].Value)) return null;
        var path = match.Groups["path"].Value;
        var file = path.Split('\\').Last().ToLowerInvariant();
        if (file is "cmd.exe" or "powershell.exe" or "pwsh.exe" or "rundll32.exe" or "wscript.exe" or "cscript.exe" or "mshta.exe")
            return null;
        return new(entry, added, ExeUninstallMode.OtherExe, path, match.Groups["args"].Value, quiet);
    }
}
