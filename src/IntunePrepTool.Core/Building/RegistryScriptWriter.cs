using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using static IntunePrepTool.Core.Building.ScriptBuilder;

namespace IntunePrepTool.Core.Building;

internal sealed class RegistryScriptWriter : IComponentScriptWriter
{
    public ComponentKind Kind => ComponentKind.Registry;
    public IEnumerable<string> GetSourceFiles(PackageComponent component) => [];

    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (RegistryComponent)component, false, false);
    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (RegistryComponent)component, true, false);
    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (RegistryComponent)component, false, true);

    private static void Write(ScriptBuilder script, RegistryComponent component, bool uninstall, bool detect)
    {
        var entries = component.Entries.Where(e => e.OnUninstall == uninstall && (!detect || e.Detection != DetectionRule.None)).ToList();
        if (entries.Count == 0) return;
        var hive = component.Context == InstallContext.System ? "LocalMachine" : "CurrentUser";
        var view = component.Architecture == PackageArchitecture.X86 ? "Registry32" : "Registry64";
        script.Line($"$registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey('{hive}', '{view}')").Line("try {");
        using (script.Indent())
        foreach (var e in entries)
        {
            if (detect) script.Line($"$check = {Quote(Describe(component, e))}");
            script.Line($"$path = {Quote(e.KeyPath)}").Line($"$name = {Quote(e.ValueName)}");
            if (e.Action == RegistryAction.SetValue) script.Line($"$value = {Value(e)}");
            var open = (detect, e.Action) switch
            {
                (false, RegistryAction.SetValue) => "CreateSubKey($path)",
                (false, RegistryAction.RemoveValue) => "OpenSubKey($path, $true)",
                _ => "OpenSubKey($path)"
            };
            script.Line($"$key = $registry.{open}").Line("try {");
            using (script.Indent())
            {
                if (detect)
                {
                    if (e.Action == RegistryAction.RemoveKey)
                        script.Line("if ($null -ne $key) { Exit-NotDetected }");
                    else if (e.Action == RegistryAction.RemoveValue)
                        script.Line("if ($null -ne $key -and $key.GetValueNames() -contains $name) { Exit-NotDetected }");
                    else if (e.Detection == DetectionRule.Exists)
                        script.Line("if ($null -eq $key -or $key.GetValueNames() -notcontains $name) { Exit-NotDetected }");
                    else
                        script.Line("if ($null -eq $key -or $key.GetValueNames() -notcontains $name) { Exit-NotDetected }")
                            .Line($"if ($key.GetValueKind($name) -ne '{e.ValueKind}') {{ Exit-NotDetected }}")
                            .Line("$actual = $key.GetValue($name, $null, 'DoNotExpandEnvironmentNames')")
                            .Line("if (-not [Collections.StructuralComparisons]::StructuralEqualityComparer.Equals($actual, $value)) { Exit-NotDetected }");
                }
                else if (e.Action == RegistryAction.SetValue)
                    script.Line($"$key.SetValue($name, $value, '{e.ValueKind}')");
                else if (e.Action == RegistryAction.RemoveValue)
                    script.Line("if ($null -ne $key) { $key.DeleteValue($name, $false) }");
                else
                    script.Line("if ($null -ne $key -and ($key.SubKeyCount -or $key.ValueCount)) { throw \"Key is not empty: $path\" }");
            }
            script.Line("} finally { if ($null -ne $key) { $key.Dispose() } }");
            if (!detect && e.Action == RegistryAction.RemoveKey)
                script.Line("$registry.DeleteSubKey($path, $false)");
        }
        script.Line("} finally { $registry.Dispose() }");
    }

    // Data is left out: detection output ends up in logs.
    internal static string Describe(RegistryComponent component, RegistryEntry e)
    {
        var name = string.IsNullOrEmpty(e.ValueName) ? "(Default)" : e.ValueName;
        return $@"registry {component.Hive}\{e.KeyPath}" + e.Action switch
        {
            RegistryAction.RemoveKey => " is removed",
            RegistryAction.RemoveValue => $" · {name} is removed",
            _ => $" · {name} {(e.Detection == DetectionRule.Exists ? "exists" : "has the value of the package")}"
        };
    }

    private static string Value(RegistryEntry e) => e.ValueKind switch
    {
        RegistryValueKind.DWord => $"[int]::Parse('{unchecked((int)uint.Parse(e.Value))}')",
        RegistryValueKind.QWord => $"[long]::Parse('{unchecked((long)ulong.Parse(e.Value))}')",
        RegistryValueKind.Binary => $"[Convert]::FromBase64String('{Convert.ToBase64String(RegistryEntry.ParseBytes(e.Value))}')",
        RegistryValueKind.MultiString => $"[string[]]@({string.Join(", ", e.Value.ReplaceLineEndings("\n").Split('\n').Select(Quote))})",
        _ => Quote(e.Value)
    };
}
