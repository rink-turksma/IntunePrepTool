using System.Text.RegularExpressions;
using IntunePrepTool.Core.Packaging;
using static IntunePrepTool.Core.Building.ScriptBuilder;

namespace IntunePrepTool.Core.Building;

/// <summary>
/// The registry key with the package version that install.ps1 writes after everything succeeded, like version 1.x did:
/// SOFTWARE\Intune_&lt;customer&gt;\&lt;app name&gt;. detection.ps1 compares the version first, then checks each action.
/// </summary>
public static partial class PackageRegistration
{
    public const string VersionValue = "Version";

    [GeneratedRegex(@"^\d{1,9}(\.\d{1,9}){0,3}$")]
    private static partial Regex Numeric();

    /// <summary>Only dotted numbers can be compared as "or newer".</summary>
    public static bool CanCompare(string version) => Numeric().IsMatch(version.Trim());

    private static string Clean(string name)
    {
        var clean = string.Concat(name.Select(c => c == '\\' || char.IsControl(c) ? '_' : c)).Trim();
        return clean.Length > 200 ? clean[..200].TrimEnd() : clean;
    }

    private static string Root(PackageProject project) =>
        @"SOFTWARE\" + (string.IsNullOrWhiteSpace(project.CustomerName) ? "IntunePrepTool" : "Intune_" + Clean(project.CustomerName));

    /// <summary>Key path below the hive.</summary>
    public static string KeyPath(PackageProject project, Win32AppDefinition app)
    {
        var name = Clean(app.DisplayName);
        // Two apps with the same name would overwrite each other's version.
        var shared = project.GetWin32Apps().Count(a => a.Context == app.Context && Clean(a.DisplayName).Equals(name, StringComparison.OrdinalIgnoreCase)) > 1;
        return $@"{Root(project)}\{name}{(shared ? $" ({app.Key})" : "")}";
    }

    /// <summary>The path as Registry Editor shows it on 64-bit Windows.</summary>
    public static string DisplayPath(PackageProject project, Win32AppDefinition app)
    {
        var path = KeyPath(project, app);
        return app.Context == InstallContext.User ? @"HKCU\" + path
            : @"HKLM\" + (app.Architecture == PackageArchitecture.X86 ? path.Insert(@"SOFTWARE\".Length, @"WOW6432Node\") : path);
    }

    private static ScriptBuilder Open(ScriptBuilder script, Win32AppDefinition app) =>
        script.Line($"$registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey('{(app.Context == InstallContext.System ? "LocalMachine" : "CurrentUser")}', '{app.Architecture.RegistryView()}')");

    private static ScriptBuilder Variables(ScriptBuilder script, PackageProject project, Win32AppDefinition app) =>
        script.Line($"$registrationPath = {Quote(KeyPath(project, app))}").Line($"$packageVersion = {Quote(project.Version.Trim())}");

    private static ScriptBuilder ReadVersion(ScriptBuilder script) =>
        script.Line("    $registeredVersion = $null")
            .Line("    $key = $registry.OpenSubKey($registrationPath)")
            .Line($"    if ($null -ne $key) {{ try {{ $registeredVersion = $key.GetValue('{VersionValue}') }} finally {{ $key.Dispose() }} }}");

    /// <summary>At the start of install.ps1: when a repeated installation fails, the package must not look installed.</summary>
    internal static void WriteStart(ScriptBuilder script, PackageProject project, Win32AppDefinition app)
    {
        script.Comment("Registration of this package version. It is written again when everything has succeeded.");
        Open(Variables(script, project, app), app).Line("try {");
        ReadVersion(script).Line("    if ($null -ne $registeredVersion -and [string]$registeredVersion -eq $packageVersion) { $registry.DeleteSubKeyTree($registrationPath, $false) }")
            .Line("} finally { $registry.Dispose() }");
    }

    internal static void WriteCompleted(ScriptBuilder script, PackageProject project, Win32AppDefinition app)
    {
        script.Line().Comment("Everything succeeded: register the version for detection.");
        Open(Variables(script, project, app), app).Line("try {")
            .Line("    $key = $registry.CreateSubKey($registrationPath)")
            .Line("    try {")
            .Line($"        $key.SetValue('Name', {Quote(app.DisplayName)}, 'String')")
            .Line($"        $key.SetValue('Publisher', {Quote(project.Publisher.Trim())}, 'String')")
            .Line("        $key.SetValue('InstalledOn', [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'), 'String')")
            .Line($"        $key.SetValue('{VersionValue}', $packageVersion, 'String')")
            .Line("    } finally { $key.Dispose() }")
            .Line("} finally { $registry.Dispose() }")
            .Line("Write-Output \"Registered version $packageVersion in $registrationPath\"");
    }

    internal static void WriteRemoved(ScriptBuilder script, PackageProject project, Win32AppDefinition app)
    {
        script.Line().Comment("Remove the registration, unless another version of this package has replaced it.");
        Open(Variables(script, project, app), app).Line("try {");
        ReadVersion(script)
            .Line("    if ($null -ne $registeredVersion -and [string]$registeredVersion -ne $packageVersion) { Write-Output \"Keeping the registration of version $registeredVersion\" }")
            .Line("    else {")
            .Line("        $registry.DeleteSubKeyTree($registrationPath, $false)")
            .Line($"        $rootPath = {Quote(Root(project))}")
            .Line("        $root = $registry.OpenSubKey($rootPath)")
            .Line("        if ($null -ne $root) {")
            .Line("            try { $empty = $root.SubKeyCount -eq 0 -and $root.ValueCount -eq 0 } finally { $root.Dispose() }")
            .Line("            if ($empty) { $registry.DeleteSubKey($rootPath, $false) }")
            .Line("        }")
            .Line("    }")
            .Line("} finally { $registry.Dispose() }");
    }

    internal static void WriteDetection(ScriptBuilder script, PackageProject project, Win32AppDefinition app)
    {
        var newer = app.DetectNewerVersion && CanCompare(project.Version);
        script.Line().Comment($"Package version {project.Version.Trim()}{(newer ? " or newer" : "")}, written by install.ps1");
        Open(Variables(script, project, app), app).Line("try {");
        ReadVersion(script).Line("} finally { $registry.Dispose() }")
            .Line("$check = \"package version $packageVersion in $registrationPath\"")
            .Line("if ($null -eq $registeredVersion) { Exit-NotDetected }")
            .Line("$check = \"$check (found $registeredVersion)\"");
        if (!newer)
        {
            script.Line("if ([string]$registeredVersion -ne $packageVersion) { Exit-NotDetected }");
            return;
        }
        script.Line("function ConvertTo-PackageVersion([string]$text) {")
            .Line(@"    if ($text -notmatch '^\d{1,9}(\.\d{1,9}){0,3}$') { return $null }")
            .Line("    return [version]((@($text.Split('.')) + @('0', '0', '0'))[0..3] -join '.')")
            .Line("}")
            .Line("$found = ConvertTo-PackageVersion $registeredVersion")
            .Line("if ($null -eq $found -or $found -lt (ConvertTo-PackageVersion $packageVersion)) { Exit-NotDetected }");
    }
}
