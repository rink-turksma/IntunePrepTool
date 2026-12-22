namespace IntunePrepTool.Core.Packaging;

/// <summary>
/// Bitness of a Win32 app. The generated scripts always run in this bitness (they relaunch in the
/// right Windows PowerShell when Intune starts the other one), so registry paths and Program Files
/// behave the same on every device.
/// </summary>
public enum PackageArchitecture
{
    /// <summary>64-bit process: HKLM\SOFTWARE, Program Files. Requires a 64-bit Windows.</summary>
    X64,

    /// <summary>32-bit process: HKLM\SOFTWARE\WOW6432Node, Program Files (x86). Runs on 32-bit and 64-bit Windows.</summary>
    X86
}

/// <summary>The bitness choice made in the package wizard. <see cref="Both"/> doubles the number of Win32 apps.</summary>
public enum ArchitectureMode
{
    X64,
    X86,
    Both
}

/// <summary>
/// One Win32 app. The zero-based instance stays stable across reordering and deletion.
/// </summary>
public readonly record struct AppTarget(InstallContext Context, PackageArchitecture Architecture, int Instance = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public AppTarget Variant => this with { Instance = 0 };
    public string Suffix => Instance == 0 ? "" : $" #{Instance + 1}";

    public AppTarget NextAvailable(IEnumerable<AppTarget> existing)
    {
        var used = existing.ToHashSet();
        var candidate = Variant;
        while (used.Contains(candidate)) candidate = candidate with { Instance = candidate.Instance + 1 };
        return candidate;
    }

    /// <summary>Stable key stored in the package file, e.g. "System-x64".</summary>
    public string Key => $"{Context}-{Architecture.ShortName()}" + (Instance == 0 ? "" : $"-{Instance + 1}");

    public static bool TryParse(string? key, out AppTarget target)
    {
        target = default;
        var parts = key?.Split('-') ?? [];
        if (parts.Length is not (2 or 3) || !Enum.TryParse<InstallContext>(parts[0], true, out var context)
            || !Enum.IsDefined(context)) return false;
        var number = 1;
        if (parts.Length == 3 && (!int.TryParse(parts[2], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out number) || number < 2)) return false;
        PackageArchitecture? architecture = parts[1].ToLowerInvariant() switch
        {
            "x64" => PackageArchitecture.X64,
            "x86" => PackageArchitecture.X86,
            _ => null
        };
        if (architecture is null) return false;
        target = new AppTarget(context, architecture.Value, number - 1);
        return true;
    }

    /// <summary>"System app", or "System app (64-bit)" when the package has both bitnesses.</summary>
    public string DisplayName(bool showArchitecture) =>
        (showArchitecture ? $"{Context.DisplayName()} app ({Architecture.DisplayName()})" : $"{Context.DisplayName()} app") + Suffix;

    public override string ToString() => Key;
}

public static class ArchitectureExtensions
{
    public static bool Includes(this ArchitectureMode mode, PackageArchitecture architecture) => mode switch
    {
        ArchitectureMode.Both => true,
        ArchitectureMode.X64 => architecture == PackageArchitecture.X64,
        ArchitectureMode.X86 => architecture == PackageArchitecture.X86,
        _ => false
    };

    public static IEnumerable<PackageArchitecture> Architectures(this ArchitectureMode mode)
    {
        if (mode.Includes(PackageArchitecture.X64)) yield return PackageArchitecture.X64;
        if (mode.Includes(PackageArchitecture.X86)) yield return PackageArchitecture.X86;
    }

    public static int Count(this ArchitectureMode mode) => mode == ArchitectureMode.Both ? 2 : 1;

    public static string DisplayName(this PackageArchitecture architecture) =>
        architecture == PackageArchitecture.X86 ? "32-bit" : "64-bit";

    public static string ShortName(this PackageArchitecture architecture) =>
        architecture == PackageArchitecture.X86 ? "x86" : "x64";

    public static string DisplayName(this ArchitectureMode mode) => mode switch
    {
        ArchitectureMode.X64 => "64-bit",
        ArchitectureMode.X86 => "32-bit",
        ArchitectureMode.Both => "64-bit + 32-bit",
        _ => mode.ToString()
    };

    /// <summary>.NET registry view that matches what an installer of this bitness writes to.</summary>
    public static string RegistryView(this PackageArchitecture architecture) =>
        architecture == PackageArchitecture.X86 ? "Registry32" : "Registry64";

    /// <summary>Intune requirement: operating system architectures the app may install on.</summary>
    public static string IntuneRequirement(this PackageArchitecture architecture) =>
        architecture == PackageArchitecture.X86 ? "x86 and x64" : "x64";
}
