using System.Text.Json;
using Microsoft.Win32;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Shell;

// Keep the machine inventory out of .iptpkg, package sources and upload output.
internal sealed class UninstallSnapshot
{
    internal string DirectoryPath { get; }
    internal UninstallSnapshot() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IntunePrepTool", "TestRuns", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}")) { }

    internal UninstallSnapshot(string directoryPath) => DirectoryPath = directoryPath;

    public List<string> Warnings { get; } = [];

    public void Capture(bool after) => WriteEntries(after, ReadInstalled());

    internal List<UninstallEntry> ReadInstalled()
    {
        var entries = new List<UninstallEntry>();
        foreach (var context in new[] { InstallContext.System, InstallContext.User })
        {
            Read(context, RegistryView.Registry32, entries);
            if (Environment.Is64BitOperatingSystem) Read(context, RegistryView.Registry64, entries);
        }
        return entries;
    }

    internal void WriteEntries(bool after, IEnumerable<UninstallEntry> entries)
    {
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(ExportPath(after), JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
    }

    private string ExportPath(bool after) => Path.Combine(DirectoryPath, after ? "after.json" : "before.json");

    public IReadOnlyList<UninstallSuggestion> Compare()
    {
        UninstallEntry[] Load(bool after) =>
            JsonSerializer.Deserialize<UninstallEntry[]>(File.ReadAllText(ExportPath(after))) ?? [];
        return Suggestions(Load(false), Load(true));
    }

    // HKCU can be shared by both registry views. Only collapse actually identical results.
    internal static UninstallSuggestion[] Suggestions(IEnumerable<UninstallEntry> before, IEnumerable<UninstallEntry> after) =>
        UninstallDiscovery.Compare(before, after)
            .DistinctBy(s => s.Entry.Context == InstallContext.User ? s.Entry with { View = "" } : s.Entry).ToArray();

    private void Read(InstallContext context, RegistryView view, List<UninstallEntry> entries)
    {
        var hive = context == InstallContext.System ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall == null) return;
            foreach (var subkey in uninstall.GetSubKeyNames())
            {
                try
                {
                    using var key = uninstall.OpenSubKey(subkey);
                    if (key == null) continue;
                    string Value(string name) =>
                        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
                    var normal = Value("UninstallString");
                    var quiet = Value("QuietUninstallString");
                    if (string.IsNullOrWhiteSpace(normal) && string.IsNullOrWhiteSpace(quiet)) continue;
                    var name = Value("DisplayName");
                    entries.Add(new(context, view.ToString(), subkey, name.Length == 0 ? subkey : name,
                        Value("DisplayVersion"), Value("Publisher"), normal, quiet, Value("InstallDate")));
                }
                catch (Exception ex) when (IsReadError(ex)) { Warnings.Add($"{hive}/{view}/{subkey}: {ex.Message}"); }
            }
        }
        catch (Exception ex) when (IsReadError(ex)) { Warnings.Add($"{hive}/{view}: {ex.Message}"); }
    }

    private static bool IsReadError(Exception error) => error is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
