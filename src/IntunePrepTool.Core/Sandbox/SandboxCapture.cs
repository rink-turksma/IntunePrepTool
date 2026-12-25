using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using Microsoft.Win32;

namespace IntunePrepTool.Core.Sandbox;

public sealed record CaptureChanges(IReadOnlyList<RegistryChange> Registry, IReadOnlyList<FileChange> Files, int Skipped, IReadOnlyList<string> Unreadable);

/// <summary>The state of the Sandbox: the registry of the user and the computer, the profile, ProgramData and Program Files.</summary>
public sealed class CaptureSnapshot
{
    private readonly List<(bool User, List<CapturedValue> Values, CaptureStats Stats)> _registry = [];
    private readonly List<(string Root, List<CapturedFile>? Files, CaptureStats Stats)> _files = [];

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static async Task<CaptureSnapshot> TakeAsync(CaptureFolders folders, PackageArchitecture machine, CancellationToken ct)
    {
        var snapshot = new CaptureSnapshot();
        var view = machine == PackageArchitecture.X86 ? RegistryView.Registry32 : RegistryView.Registry64;
        var registry = new[] { true, false }.Select(user => Task.Run(() =>
        {
            var stats = new CaptureStats();
            return (user, RegistryCapture.Read(user ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, user ? RegistryView.Registry64 : view, "Software", ct, stats), stats);
        }, ct)).ToArray();
        var files = folders.All.Select(root => Task.Run(() =>
        {
            var stats = new CaptureStats();
            try { return (root, (List<CapturedFile>?)FileCapture.Read(root, stats, ct), stats); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (root, null, stats); } // reported with the changes
        }, ct)).ToArray();
        snapshot._registry.AddRange(await Task.WhenAll(registry).ConfigureAwait(false));
        snapshot._files.AddRange(await Task.WhenAll(files).ConfigureAwait(false));
        return snapshot;
    }

    public CaptureChanges Compare(CaptureSnapshot after, CancellationToken ct)
    {
        var registry = new List<RegistryChange>();
        var files = new List<FileChange>();
        foreach (var (user, values, stats) in _registry)
        {
            var now = after._registry.Single(r => r.User == user);
            registry.AddRange(RegistryCapture.Compare(values, now.Values, ct).Where(c =>
                stats.Includes(c.ExportValue.Key, c.ExportValue.Name) && now.Stats.Includes(c.ExportValue.Key, c.ExportValue.Name)));
        }
        var unreadable = new List<string>();
        foreach (var (root, before, stats) in _files)
        {
            var now = after._files.SingleOrDefault(f => f.Root == root);
            if (before != null && now.Files != null) files.AddRange(FileCapture.Compare(before, now.Files, stats, now.Stats));
            else unreadable.Add(root);
        }
        return new(registry, files, after._registry.Sum(r => r.Stats.Skipped) + after._files.Sum(f => f.Stats.Skipped), unreadable);
    }
}

/// <summary>The chosen changes, on their way from the Sandbox to the package.</summary>
public sealed record SandboxCapture
{
    public const string FolderName = "capture";
    private const string DoneFile = "done.txt", MachineFile = "machine.reg", UserFile = "user.reg", FilesFile = "files.json";
    private const int MaxText = 32 * 1024 * 1024, MaxItems = 20_000;

    public List<RegistryEntry> MachineRegistry { get; init; } = [];
    public List<RegistryEntry> UserRegistry { get; init; } = [];
    public List<FileFolderEntry> MachineFiles { get; init; } = [];
    public List<FileFolderEntry> UserFiles { get; init; } = [];

    public int MachineCount => MachineRegistry.Count + MachineFiles.Count;
    public int UserCount => UserRegistry.Count + UserFiles.Count;

    private sealed record Item(bool User, FileFolderAction Action, string Destination, string? Source, bool Overwrite);

    /// <summary>In the Sandbox: writes the chosen changes to the shared folder.</summary>
    public static void Write(string resultFolder, IEnumerable<RegistryChange> registry, IEnumerable<FileChange> files, CaptureFolders folders, CancellationToken ct, bool replaceExisting = false)
    {
        var target = Path.Combine(resultFolder, FolderName);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.CreateDirectory(target);
        foreach (var hive in registry.GroupBy(c => c.ExportValue.Key.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase)))
        {
            var text = RegistryCapture.Export(hive.Select(c => c.ExportValue));
            // The same check as on the PC, so that a problem shows up while the Sandbox is still open.
            RegistryImport.Parse(text, hive.Key ? InstallContext.User : InstallContext.System, false);
            File.WriteAllText(Path.Combine(target, hive.Key ? UserFile : MachineFile), text, new UTF8Encoding(false));
        }
        var items = new List<Item>();
        foreach (var context in files.GroupBy(f => IsUser(f, folders)))
        {
            var source = Path.Combine(target, context.Key ? "user" : "machine");
            var entries = FileCapture.Prepare([.. context], context.Key ? InstallContext.User : InstallContext.System, false, source, ct);
            items.AddRange(entries.Select(e => new Item(context.Key, e.Action, e.DestinationPath, e.SourcePath, e.Overwrite || replaceExisting && e.Action == FileFolderAction.Copy)));
        }
        File.WriteAllText(Path.Combine(target, FilesFile), JsonSerializer.Serialize(items));
        File.WriteAllText(Path.Combine(target, DoneFile), "done"); // last: from now on the PC reads the folder
    }

    public static bool IsUser(FileChange change, CaptureFolders folders) =>
        change.Item.Path.StartsWith(folders.Profile + "\\", StringComparison.OrdinalIgnoreCase);

    public static bool IsReady(string resultFolder) => SandboxChannel.ReadText(Path.Combine(resultFolder, FolderName, DoneFile), 20) == "done";

    /// <summary>
    /// On the PC. The software in the Sandbox could write anything here, so every item is checked again:
    /// only registry values and file actions that this app supports, no links and no paths outside the folder.
    /// </summary>
    public static SandboxCapture Read(string resultFolder)
    {
        var folder = Path.Combine(resultFolder, FolderName);
        CheckNoLink(folder);
        List<RegistryEntry> Registry(string name, InstallContext context)
        {
            var file = Path.Combine(folder, name);
            if (!File.Exists(file)) return [];
            return Limit(RegistryImport.Parse(Text(file), context, false));
        }
        var result = new SandboxCapture
        {
            MachineRegistry = Registry(MachineFile, InstallContext.System), UserRegistry = Registry(UserFile, InstallContext.User)
        };
        List<Item?>? items;
        try { items = JsonSerializer.Deserialize<List<Item?>>(Text(Path.Combine(folder, FilesFile))); }
        catch (JsonException ex) { throw new InvalidDataException("The Sandbox returned an unreadable list of files.", ex); }
        foreach (var item in Limit(items ?? []))
        {
            if (item is null || !Enum.IsDefined(item.Action) || !FileFolderEntry.IsDestination(item.Destination ?? ""))
                throw new InvalidDataException($"The Sandbox returned an unsupported file action: {item?.Destination}");
            if (item.Action == FileFolderAction.Copy)
            {
                if (!FileFolderEntry.IsRelativeSource(item.Source)) throw new InvalidDataException($"The Sandbox returned an unsupported source: {item.Source}");
                var path = Path.Combine(folder, item.User ? "user" : "machine");
                CheckNoLink(path);
                foreach (var part in item.Source!.Split('\\', '/')) CheckNoLink(path = Path.Combine(path, part));
            }
            (item.User ? result.UserFiles : result.MachineFiles).Add(new FileFolderEntry
            {
                Action = item.Action, DestinationPath = item.Destination!, SourcePath = item.Action == FileFolderAction.Copy ? item.Source : null, Overwrite = item.Overwrite
            });
        }
        return result;
    }

    /// <summary>Copies the captured files of one app into its package source.</summary>
    public static void ImportFiles(string resultFolder, bool user, IEnumerable<FileFolderEntry> entries, string source, CancellationToken ct, IProgress<string>? progress = null)
    {
        var folder = Path.Combine(resultFolder, FolderName, user ? "user" : "machine");
        var parts = entries.Where(e => e.Action == FileFolderAction.Copy).Select(e => e.SourcePath!.Split('\\', '/')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(name => Path.Combine(folder, name)).ToArray();
        // Refuses links inside the folders and never replaces something in the source.
        if (parts.Length > 0) PackageSources.ImportFiles(source, parts, ct, progress);
    }

    private static List<T> Limit<T>(List<T> items) => items.Count <= MaxItems ? items : throw new InvalidDataException($"More than {MaxItems:N0} changes. Choose fewer.");

    private static void CheckNoLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException($"The Sandbox returned a link instead of a file: {Path.GetFileName(path)}");
    }

    private static string Text(string file)
    {
        CheckNoLink(file);
        if (new FileInfo(file).Length > MaxText) throw new InvalidDataException("The Sandbox returned too much data.");
        return File.ReadAllText(file, new UTF8Encoding(false, true));
    }
}
