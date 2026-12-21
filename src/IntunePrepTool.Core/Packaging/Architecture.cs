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
/// One Win32 app of a package: a context combined with a bitness. A package has 1 to 4 of these
/// (System/User × 64-bit/32-bit). Components belong to exactly one target.
/// </summary>
public readonly record struct AppTarget(InstallContext Context, PackageArchitecture Architecture)
{
    /// <summary>Stable key stored in the package file, e.g. "System-x64".</summary>
    public string Key => $"{Context}-{Architecture.ShortName()}";

    public static bool TryParse(string? key, out AppTarget target)
    {
        target = default;
        var parts = key?.Split('-') ?? [];
        if (parts.Length != 2 || !Enum.TryParse<InstallContext>(parts[0], true, out var context)) return false;
        PackageArchitecture? architecture = parts[1].ToLowerInvariant() switch
        {
            "x64" => PackageArchitecture.X64,
            "x86" => PackageArchitecture.X86,
            _ => null
        };
        if (architecture is null) return false;
        target = new AppTarget(context, architecture.Value);
        return true;
    }

    /// <summary>"System app", or "System app (64-bit)" when the package has both bitnesses.</summary>
    public string DisplayName(bool showArchitecture) =>
        showArchitecture ? $"{Context.DisplayName()} app ({Architecture.DisplayName()})" : $"{Context.DisplayName()} app";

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
