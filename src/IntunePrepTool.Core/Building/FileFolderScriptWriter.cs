using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using static IntunePrepTool.Core.Building.ScriptBuilder;

namespace IntunePrepTool.Core.Building;

internal sealed class FileFolderScriptWriter(string? staging = null, CancellationToken token = default) : IComponentScriptWriter
{
    private readonly Dictionary<string, (List<string> Directories, List<string> Files)> _payload =
        new(StringComparer.OrdinalIgnoreCase);

    public ComponentKind Kind => ComponentKind.FileFolder;
    public IEnumerable<string> GetSourceFiles(PackageComponent component) => [];

    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (FileFolderComponent)component, project, false, false);

    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (FileFolderComponent)component, project, true, false);

    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project) =>
        Write(script, (FileFolderComponent)component, project, false, true);

    private void Write(ScriptBuilder script, FileFolderComponent component, PackageProject project, bool uninstall, bool detect)
    {
        var actions = component.Items.Where(i => i.OnUninstall == uninstall && (!detect || i.EffectiveDetection != DetectionRule.None));
        // Keep explicit operations in editor order. Undo linked copies before their parent folders.
        if (uninstall) actions = actions.Concat(component.Items.Where(i => i.RemoveOnUninstall).Reverse());
        if (detect && actions.Any(i => i.EffectiveDetection == DetectionRule.Content) ||
            !detect && component.Items.Any(i => i.RemoveOnUninstall && i.Action == FileFolderAction.Copy))
            WriteHashFunction(script);
        foreach (var item in actions)
        {
            var cleanup = uninstall && item.RemoveOnUninstall;
            var track = !detect && item.RemoveOnUninstall;
            script.Line("$targetRoot = [Environment]::ExpandEnvironmentVariables(" + Quote(item.DestinationPath.TrimEnd('\\')) + ")")
                .Line(@"if ($targetRoot -notmatch '^[A-Za-z]:\\.' -or $targetRoot -match '%[^%]+%') { throw ""Invalid destination: $targetRoot"" }")
                .Line("$targetRoot = [IO.Path]::GetFullPath($targetRoot)")
                .Line("if ($targetRoot -eq [IO.Path]::GetPathRoot($targetRoot)) { throw 'Drive roots are not supported.' }");
            if (detect) script.Line($"$check = \"{(item.Action == FileFolderAction.Remove ? "removal of" : item.EffectiveDetection == DetectionRule.Content ? "content of" : "existence of")} $targetRoot\"");
            if (!detect) script.Line($"Write-Output \"{(cleanup ? "Cleanup" : item.Action)}: $targetRoot\"");
            if (item.Action == FileFolderAction.Remove)
            {
                if (detect) script.Line("if ([IO.File]::Exists($targetRoot) -or [IO.Directory]::Exists($targetRoot)) { Exit-NotDetected }");
                else script.Line("if ([IO.Directory]::Exists($targetRoot)) { [IO.Directory]::Delete($targetRoot, $false) }")
                    .Line("elseif ([IO.File]::Exists($targetRoot)) { [IO.File]::Delete($targetRoot) }");
                continue;
            }

            var directories = new List<string>();
            var files = new List<string>();
            if (item.Action == FileFolderAction.CreateFolder) directories.Add("");
            else
            {
                var root = project.SourceFolderFor(component.Target)
                    ?? throw new InvalidOperationException("Create the package source directory first.");
                var relative = item.SourcePath!.Replace('/', '\\');
                var source = Path.Combine(staging ?? root, relative);
                if (!_payload.TryGetValue(source, out var contents))
                    _payload[source] = contents = ReadPayload(source, relative);
                (directories, files) = contents;
                if (!detect && !cleanup)
                    script.Line($"$sourceRoot = [IO.Path]::Combine($PSScriptRoot, {Quote(relative)})");
            }

            if (track) BeginTracking(script, component, item, cleanup);
            if (!cleanup) Folders(script, directories, detect, track, false);
            if (files.Count > 0 && detect && item.EffectiveDetection == DetectionRule.Content)
            {
                script.Line("foreach ($record in @(");
                foreach (var file in files) script.Line("    " + Quote(Describe(Path.Combine(staging ?? project.SourceFolderFor(component.Target)!, item.SourcePath!.Replace('/', '\\')), file)));
                script.Line(")) {")
                    .Line("    $length, $hash, $part = $record.Split('|')")
                    .Line("    $dest = [IO.Path]::Combine($targetRoot, $part)")
                    .Line("    $check = \"content of $dest\"")
                    .Line("    if (-not [IO.File]::Exists($dest) -or [IO.FileInfo]::new($dest).Length -ne [long]$length) { Exit-NotDetected }")
                    .Line("    if ($hash -and (Get-IptCopyHash $dest) -ne $hash) { Exit-NotDetected }")
                    .Line("}");
            }
            else if (files.Count > 0)
            {
                BeginLoop(script, files);
                if (detect) script.Line("    $check = \"existence of $dest\"").Line("    if (-not [IO.File]::Exists($dest)) { Exit-NotDetected }");
                else if (cleanup)
                    script.Line("    if ($owned.ContainsKey($dest) -and [IO.File]::Exists($dest)) {")
                        .Line("        if ((Get-IptCopyHash $dest) -eq $owned[$dest]) { [IO.File]::Delete($dest) }")
                        .Line("        else { Write-Output \"Keeping modified file: $dest\" }")
                        .Line("    }");
                else
                {
                    if (!item.Overwrite) script.Line("    if ([IO.File]::Exists($dest)) { continue }");
                    if (track) script.Line("    $createdHere = $owned.ContainsKey($dest) -or -not [IO.File]::Exists($dest)");
                    script.Line("    $sourceFile = [IO.Path]::Combine($sourceRoot, $part)")
                        .Line("    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))")
                        .Line($"    [IO.File]::Copy($sourceFile, $dest, {(item.Overwrite ? "$true" : "$false")})");
                    if (track) script.Line("    if ($createdHere) {")
                        .Line("        $hash = Get-IptCopyHash $dest")
                        .Line("        if ($owned[$dest] -ne $hash) { $journal.WriteLine($hash + '|' + $dest) }")
                        .Line("    }");
                }
                script.Line("}");
            }
            if (cleanup)
            {
                Folders(script, directories.AsEnumerable().Reverse(), false, true, true);
                script.Line("if ([IO.File]::Exists($receipt)) { [IO.File]::Delete($receipt) }");
            }
            else if (track)
                script.Line("} finally { $journal.Dispose() }");
        }
    }

    // Intune runs detection often, so the content of large files is not read on every device: their size has to match.
    private const long HashLimit = 20 * 1024 * 1024;

    private static string Describe(string source, string part)
    {
        var file = new FileInfo(part.Length == 0 ? source : Path.Combine(source, part));
        var hash = "";
        if (file.Length <= HashLimit)
        {
            using var stream = file.OpenRead();
            hash = BitConverter.ToString(System.Security.Cryptography.SHA256.HashData(stream));
        }
        return $"{file.Length}|{hash}|{part}";
    }

    private (List<string>, List<string>) ReadPayload(string source, string relative)
    {
        var directories = new List<string>();
        var files = new List<string>();
        if (File.Exists(source)) files.Add("");
        else if (Directory.Exists(source)) Walk(source);
        else throw new FileNotFoundException($"Missing package source: {relative}", source);
        return (directories, files);

        void Walk(string directory)
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Linked folder is not supported: {directory}");
            directories.Add(directory == source ? "" : Path.GetRelativePath(source, directory));
            foreach (var child in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (Directory.Exists(child)) Walk(child);
                else files.Add(Path.GetRelativePath(source, child));
            }
        }
    }

    private static void BeginLoop(ScriptBuilder script, IEnumerable<string> paths)
    {
        script.Line("foreach ($part in @(");
        foreach (var path in paths) script.Line("    " + Quote(path));
        script.Line(")) {").Line("    $dest = [IO.Path]::Combine($targetRoot, $part)");
    }

    private static void Folders(ScriptBuilder script, IEnumerable<string> paths, bool detect, bool track, bool cleanup)
    {
        if (!paths.Any()) return;
        BeginLoop(script, paths);
        if (detect) script.Line("    if (-not [IO.Directory]::Exists($dest)) { Exit-NotDetected }");
        else if (cleanup)
            script.Line("    if ($owned[$dest] -eq 'directory' -and [IO.Directory]::Exists($dest) -and [IO.Directory]::GetFileSystemEntries($dest).Length -eq 0) {")
                .Line("        [IO.Directory]::Delete($dest, $false)")
                .Line("    }");
        else
        {
            if (track) script.Line("    $newFolder = -not [IO.Directory]::Exists($dest)");
            script.Line("    [void][IO.Directory]::CreateDirectory($dest)");
            if (track) script.Line("    if ($newFolder -and $owned[$dest] -ne 'directory') { $journal.WriteLine('directory|' + $dest) }");
        }
        script.Line("}");
    }

    private static void WriteHashFunction(ScriptBuilder script)
    {
        script.Line("function Get-IptCopyHash([string]$file) {")
            .Line("    $sha = [Security.Cryptography.SHA256]::Create()")
            .Line("    try {")
            .Line("        $stream = [IO.File]::OpenRead($file)")
            .Line("        try { return [BitConverter]::ToString($sha.ComputeHash($stream)) } finally { $stream.Dispose() }")
            .Line("    } finally { $sha.Dispose() }")
            .Line("}");
    }

    // Only consult the receipt for targets from the package. Never use a stored path as a deletion target.
    private static void BeginTracking(ScriptBuilder script, FileFolderComponent component, FileFolderEntry item, bool cleanup)
    {
        var root = component.Context == InstallContext.System ? "$env:ProgramData" : "$env:LOCALAPPDATA";
        script.Line($"$receipt = Join-Path {root} 'IntunePrepTool\\FileActions\\{component.Id:N}-{item.Id:N}.txt'")
            .Line("$owned = @{}")
            .Line("if ([IO.File]::Exists($receipt)) {")
            .Line("    foreach ($record in [IO.File]::ReadLines($receipt)) {")
            .Line("        $fields = $record.Split('|')")
            .Line("        if ($fields.Length -eq 2) { $owned[$fields[1]] = $fields[0] }")
            .Line("    }")
            .Line("}");
        if (cleanup) return;
        // Preserve previous successes even if the next copy fails. Separate an interrupted final line.
        script.Line("[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($receipt))")
            .Line("$journal = [IO.StreamWriter]::new($receipt, $true, [Text.UTF8Encoding]::new($false))")
            .Line("try {")
            .Line("    $journal.AutoFlush = $true")
            .Line("    if ($journal.BaseStream.Length -gt 0) {")
            .Line("        $tail = [IO.File]::Open($receipt, 'Open', 'Read', 'ReadWrite')")
            .Line("        try { $tail.Position = $tail.Length - 1; if ($tail.ReadByte() -ne 10) { $journal.WriteLine() } } finally { $tail.Dispose() }")
            .Line("    }");
    }
}
