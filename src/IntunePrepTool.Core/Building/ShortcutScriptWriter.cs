using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using static IntunePrepTool.Core.Building.ScriptBuilder;

namespace IntunePrepTool.Core.Building;

internal sealed class ShortcutScriptWriter : IComponentScriptWriter
{
    public ComponentKind Kind => ComponentKind.Shortcut;
    public IEnumerable<string> GetSourceFiles(PackageComponent component) => [];

    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (ShortcutComponent)component, Mode.Install);
    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (ShortcutComponent)component, Mode.Uninstall);
    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (ShortcutComponent)component, Mode.Detect);

    private enum Mode { Install, Uninstall, Detect }

    private static void Write(ScriptBuilder script, ShortcutComponent component, Mode mode)
    {
        bool system = component.Context == InstallContext.System;
        foreach (var link in component.Shortcuts)
        {
            var folder = link.Location switch
            {
                ShortcutLocation.Desktop => system ? "CommonDesktopDirectory" : "DesktopDirectory",
                ShortcutLocation.StartMenu => system ? "CommonPrograms" : "Programs",
                ShortcutLocation.Startup => system ? "CommonStartup" : "Startup",
                _ => throw new InvalidOperationException("Unknown shortcut location.")
            };
            var filename = link.Name + (link.IsWebLink ? ".url" : ".lnk");
            script.Line($"$links = [Environment]::GetFolderPath('{folder}', 'DoNotVerify')")
                .Line("if (-not $links) { throw 'Shortcut location unavailable.' }");
            if (link.Location == ShortcutLocation.StartMenu && !string.IsNullOrWhiteSpace(link.StartMenuFolder))
                script.Line($"$links = [IO.Path]::Combine($links, {Quote(link.StartMenuFolder)})");
            script.Line($"$linkPath = [IO.Path]::Combine($links, {Quote(filename)})");
            var target = link.IsWebLink ? Quote(new Uri(link.Target).AbsoluteUri) : Expand(link.Target);
            script.Line($"$linkTarget = {target}")
                .Line("$exists = [IO.File]::Exists($linkPath)")
                .Line("$matchesLink = $false");
            if (link.IsWebLink)
            {
                script.Line("$webLink = \"[InternetShortcut]$([Environment]::NewLine)URL=$linkTarget\"")
                    .Line("if ($exists) { $matchesLink = [IO.File]::ReadAllText($linkPath) -ceq $webLink }");
            }
            else
            {
                script.Line("$linkShell = New-Object -ComObject WScript.Shell")
                    .Line($"$linkArgs = {Expand(link.Arguments)}")
                    .Line("if ($exists) {")
                    .Line("    $existing = $linkShell.CreateShortcut($linkPath)")
                    .Line("    $matchesLink = $existing.TargetPath -eq $linkTarget -and $existing.Arguments -ceq $linkArgs")
                    .Line("}");
            }
            if (mode == Mode.Detect) script.Line("if (-not $matchesLink) { Exit-NotDetected }");
            else if (mode == Mode.Uninstall)
                script.Line("if ($matchesLink) { [IO.File]::Delete($linkPath) }");
            else
            {
                script.Line("if ($exists -and -not $matchesLink) { throw \"Different shortcut already exists: $linkPath\" }")
                    .Line("[void][IO.Directory]::CreateDirectory($links)");
                if (link.IsWebLink)
                    script.Line("[IO.File]::WriteAllText($linkPath, $webLink)");
                else
                {
                    script.Line("$shortcut = $linkShell.CreateShortcut($linkPath)")
                        .Line("$shortcut.TargetPath = $linkTarget")
                        .Line("$shortcut.Arguments = $linkArgs");
                    if (!string.IsNullOrWhiteSpace(link.WorkingDirectory))
                        script.Line($"$shortcut.WorkingDirectory = {Expand(link.WorkingDirectory)}");
                    if (!string.IsNullOrWhiteSpace(link.IconPath))
                        script.Line($"$shortcut.IconLocation = {Expand(link.IconPath)}");
                    script.Line("$shortcut.Save()");
                }
            }
        }
    }

    private static string Expand(string? value) => $"[Environment]::ExpandEnvironmentVariables({Quote(value ?? "")})";
}
