namespace IntunePrepTool.Core.Packaging.Components;

public enum RegistryValueKind
{
    String,
    ExpandString,
    DWord,
    QWord,
    MultiString,
    Binary
}

/// <summary>How detection.ps1 checks the result of one registry or file action.</summary>
public enum DetectionRule
{
    /// <summary>Registry: the value is equal. Files and folders: they exist.</summary>
    Default,
    /// <summary>Registry only: the value exists, whatever its data is.</summary>
    Exists,
    /// <summary>Copied files only: size and content are equal to the package.</summary>
    Content,
    /// <summary>Not checked. The package version is always checked.</summary>
    None
}

public enum RegistryAction
{
    SetValue,
    RemoveValue,
    RemoveKey
}

public sealed class RegistryEntry
{
    public bool OnUninstall { get; set; }
    /// <summary>Key path below the hive, e.g. SOFTWARE\Contoso\App. The hive follows from the component context.</summary>
    public string KeyPath { get; set; } = string.Empty;
    public string ValueName { get; set; } = string.Empty;
    public RegistryValueKind ValueKind { get; set; } = RegistryValueKind.String;
    public string Value { get; set; } = string.Empty;
    public RegistryAction Action { get; set; } = RegistryAction.SetValue;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public DetectionRule Detection { get; set; }

    internal static byte[] ParseBytes(string input) =>
        Convert.FromHexString(System.Text.RegularExpressions.Regex.Replace(input, @"[\s,]", ""));

    internal bool IsValidValue()
    {
        return ValueKind switch
        {
            RegistryValueKind.DWord => uint.TryParse(Value, out _),
            RegistryValueKind.QWord => ulong.TryParse(Value, out _),
            RegistryValueKind.Binary => Value.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(Value, @"^\s*(?:[a-fA-F0-9]{2}[\s,]*)+$"),
            _ => !Value.Contains('\0')
        };
    }
}

public sealed class RegistryComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.Registry;

    public List<RegistryEntry> Entries { get; set; } = [];

    /// <summary>HKLM for System context, HKCU for User context.</summary>
    public string Hive => Context == InstallContext.System ? "HKLM" : "HKCU";

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        if (Entries.Count == 0)
            yield return Error("Add at least one registry value.");

        foreach (var entry in Entries)
        {
            var parts = entry.KeyPath.Split('\\');
            bool softwareValue = entry.KeyPath.Equals("Software", StringComparison.OrdinalIgnoreCase) && entry.Action != RegistryAction.RemoveKey;
            if ((parts.Length < 2 && !softwareValue) || parts.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or "..") ||
                entry.KeyPath.IndexOfAny([':', '/', '\0', '\r', '\n']) >= 0 ||
                System.Text.RegularExpressions.Regex.IsMatch(parts[0], @"^(HK(LM|CU|CR|U|CC)|HKEY_.*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                yield return Error($"Use a key path below {Hive}, e.g. SOFTWARE\\Contoso.");
            if (!Enum.IsDefined(entry.Action) || !Enum.IsDefined(entry.ValueKind))
                yield return Error("Choose a supported registry action and type.");
            if (entry.Action == RegistryAction.SetValue && !entry.IsValidValue())
                yield return Error($"Check the {entry.ValueKind} data for '{entry.ValueName}'.");
        }
    }
}

public enum ShortcutLocation
{
    Desktop,
    StartMenu,
    Startup
}

public sealed class ShortcutEntry
{
    public string Name { get; set; } = string.Empty;

    /// <summary>File path or URL (a URL creates a web link, like the old Weblink option).</summary>
    public string Target { get; set; } = string.Empty;
    public string? Arguments { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? IconPath { get; set; }
    public ShortcutLocation Location { get; set; } = ShortcutLocation.Desktop;
    public string? StartMenuFolder { get; set; }

    public bool IsWebLink => Uri.TryCreate(Target, UriKind.Absolute, out var uri)
                             && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}

public sealed class ShortcutComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.Shortcut;

    public List<ShortcutEntry> Shortcuts { get; set; } = [];

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        if (Shortcuts.Count == 0)
            yield return Error("Add at least one shortcut.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Shortcuts)
        {
            if (!Enum.IsDefined(s.Location)) yield return Error("Choose a shortcut location.");
            if (string.IsNullOrWhiteSpace(s.Name) || s.Name.IndexOfAny(FileFolderEntry.InvalidNameChars) >= 0 ||
                s.Name.EndsWith('.') || s.Name.EndsWith(' ') || s.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                s.Name.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                yield return Error("Enter a valid shortcut name without an extension.");
            if (string.IsNullOrWhiteSpace(s.Target) || s.Target.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
                (!s.IsWebLink && !FileFolderEntry.IsDestination(s.Target)))
                yield return Error("Use an absolute target path or an HTTP(S) URL.");
            if (s.Location == ShortcutLocation.StartMenu && !string.IsNullOrWhiteSpace(s.StartMenuFolder) &&
                !FileFolderEntry.IsRelativeSource(s.StartMenuFolder))
                yield return Error("The Start menu folder must be a relative path.");
            var folder = s.Location == ShortcutLocation.StartMenu ? s.StartMenuFolder : "";
            if (!names.Add($"{s.Location}/{folder}/{s.Name}"))
                yield return Error($"Duplicate shortcut: {s.Name}.");
        }
    }
}

public enum FileFolderAction
{
    Copy,
    CreateFolder,
    Remove
}

public sealed class FileFolderEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public bool RemoveOnUninstall { get; set; }
    public bool OnUninstall { get; set; }
    public FileFolderAction Action { get; set; } = FileFolderAction.Copy;
    public string? SourcePath { get; set; }
    public string DestinationPath { get; set; } = string.Empty;
    public bool Overwrite { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public DetectionRule Detection { get; set; }

    /// <summary>The rule that applies: content can only be compared when existing files are overwritten.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DetectionRule EffectiveDetection => Detection == DetectionRule.Content && (Action != FileFolderAction.Copy || !Overwrite) ? DetectionRule.Default : Detection;

    public static string SuggestedDestination(string selected, InstallContext context)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
        if (context == InstallContext.User)
        {
            foreach (var name in new[] { "LOCALAPPDATA", "APPDATA", "USERPROFILE" })
            {
                var root = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(root) && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    return $"%{name}%" + path[root.Length..];
            }
        }
        return path;
    }

    public string InFolder(string folder)
    {
        var leaf = Path.GetFileName(DestinationPath.TrimEnd('\\'));
        if (string.IsNullOrWhiteSpace(leaf) || leaf.StartsWith('%'))
            leaf = Path.GetFileName(SourcePath) ?? "";
        return Path.Combine(folder, leaf);
    }

    /// <summary>Not allowed in Windows file names. The paths are for Windows devices, also when this code runs elsewhere.</summary>
    internal static readonly char[] InvalidNameChars =
        [.. "<>:\"|?*/\\", .. Enumerable.Range(0, 32).Select(i => (char)i)];

    internal static bool IsRelativeSource(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !Path.IsPathRooted(value) &&
        value.Split('\\', '/').All(part => !string.IsNullOrWhiteSpace(part) && !part.EndsWith('.') &&
            !part.EndsWith(' ') && part.IndexOfAny(InvalidNameChars) < 0);

    internal static bool IsDestination(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        System.Text.RegularExpressions.Regex.IsMatch(value, @"^(?:[a-zA-Z]:|%[\w()]+%)\\") &&
        IsRelativeSource(value[(value.IndexOf('\\') + 1)..].TrimEnd('\\'));
}

public sealed class FileFolderComponent : PackageComponent
{
    public override ComponentKind Kind => ComponentKind.FileFolder;

    public List<FileFolderEntry> Items { get; set; } = [];

    protected override IEnumerable<ValidationIssue> ValidateCore()
    {
        if (Items.Count == 0)
            yield return Error("Add at least one file or folder action.");

        var ids = new HashSet<Guid>();
        foreach (var item in Items)
        {
            if (item.RemoveOnUninstall && (item.OnUninstall || item.Action == FileFolderAction.Remove))
                yield return Error("Automatic cleanup requires an install copy or create action.");
            if (item.Id == Guid.Empty || !ids.Add(item.Id))
                yield return Error("File actions must have unique identifiers.");
            if (!Enum.IsDefined(item.Action)) yield return Error("Choose a supported file action.");
            if (!FileFolderEntry.IsDestination(item.DestinationPath))
                yield return Error(@"Enter an absolute destination such as %LOCALAPPDATA%\Contoso\config.ini. Roots and wildcards are not allowed.");
            if (item.Action == FileFolderAction.Copy && !FileFolderEntry.IsRelativeSource(item.SourcePath))
                yield return Error("Choose a file or folder inside the package source.");
        }
    }
}
