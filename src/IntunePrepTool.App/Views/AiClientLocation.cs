using System.Diagnostics;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.App.Views;

internal sealed record AiClientLocation(string? Path, string? Version, string? Override, bool App = false)
{
    internal static AiClientLocation Find(AiClient client, string home)
    {
        if (client == AiClient.ClaudeDesktop) return new(AiProfileManager.ClaudeAppFolder(home), null, null);
        var (command, variable, folder) = client switch
        {
            AiClient.ClaudeCode => ("claude", "CLAUDE_CONFIG_DIR", ".claude"),
            AiClient.Codex => ("codex", "CODEX_HOME", ".codex"),
            AiClient.CopilotCli => ("copilot", "COPILOT_HOME", ".copilot"),
            _ => throw new ArgumentOutOfRangeException(nameof(client))
        };
        // The windows app of the same maker uses the same settings as its command line.
        var local = System.IO.Path.Combine(home, "AppData", "Local");
        var app = client switch
        {
            AiClient.Codex => Any(System.IO.Path.Combine(local, "Packages"), "OpenAI.Codex_*"),
            AiClient.CopilotCli => Any(local, "copilot-desktop-*") || Any(local, "com.github.githubapp"),
            _ => false
        };
        var custom = Environment.GetEnvironmentVariable(variable);
        var alternate = !string.IsNullOrWhiteSpace(custom) &&
            !string.Equals(System.IO.Path.TrimEndingDirectorySeparator(custom),
                System.IO.Path.Combine(home, folder), StringComparison.OrdinalIgnoreCase);

        // Detection is advisory. Do not execute a PATH command or interpret a shim as a version.
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Append(System.IO.Path.Combine(home, ".local", "bin"))
            .Append(System.IO.Path.Combine(home, "AppData", "Local", "Microsoft", "WindowsApps"));
        foreach (var directory in candidates.Select(p => p.Trim().Trim('"')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!System.IO.Path.IsPathFullyQualified(directory) || directory.StartsWith('\\')) continue;
            foreach (var extension in new[] { ".exe", ".cmd", ".bat", ".ps1" })
            {
                var file = System.IO.Path.Combine(directory, command + extension);
                if (!File.Exists(file)) continue;
                string? version = null;
                if (extension == ".exe")
                {
                    try { version = FileVersionInfo.GetVersionInfo(file).ProductVersion; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
                }
                return new(file, version, alternate ? variable : null, app);
            }
        }
        return new(null, null, alternate ? variable : null, app);

        static bool Any(string folder, string pattern)
        {
            try { return Directory.Exists(folder) && Directory.EnumerateDirectories(folder, pattern).Any(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }
}
