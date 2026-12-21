namespace IntunePrepTool.Core.Building;

/// <summary>
/// Many setup and uninstall programs (NSIS, some Inno Setup and InstallShield variants) copy themselves
/// to %TEMP%, start that copy and exit at once with 0 while the copy is still working. Waiting for the
/// started EXE alone then reports success too early, and the next action (or the end of the test)
/// runs while the real uninstall is still busy.
///
/// The generated function waits for the whole process tree: every process whose parent is the
/// started EXE or one of its descendants. Windows keeps the parent process ID after the parent exits,
/// and the creation time check prevents adopting unrelated processes that reuse a process ID.
/// </summary>
internal static class ProcessTreeWait
{
    public const string FunctionName = "Wait-IptProcessTree";

    public static void WriteFunction(ScriptBuilder script) => script
        .Line()
        .Comment("Waits for the started EXE and every process it started (self-extracting or relaunching setups).")
        .Line($"function {FunctionName}([System.Diagnostics.Process]$Process, [int]$TimeoutMinutes = 60) {{")
        .Line("    $timer = [Diagnostics.Stopwatch]::StartNew()")
        .Line("    if (-not $Process.WaitForExit($TimeoutMinutes * 60000)) {")
        .Line("        throw \"Setup process $($Process.Id) still running after $TimeoutMinutes minutes. Check the installation before retrying.\"")
        .Line("    }")
        .Line("    $rootId = [uint32]$Process.Id")
        .Line("    $rootStart = $Process.StartTime")
        .Line("    $rootExit = $Process.ExitTime.AddSeconds(1)")
        .Line("    $tracked = @{}")
        .Line("    $reported = @{}")
        .Line("    while ($true) {")
        .Line("        $all = @(Get-CimInstance -ClassName Win32_Process -Property ProcessId, ParentProcessId, CreationDate, Name -ErrorAction Stop)")
        .Line("        do {")
        .Line("            $added = $false")
        .Line("            foreach ($candidate in $all) {")
        .Line("                $id = [uint32]$candidate.ProcessId")
        .Line("                if ($id -eq $rootId -or $tracked.ContainsKey($id)) { continue }")
        .Line("                $parent = [uint32]$candidate.ParentProcessId")
        .Line("                $created = $candidate.CreationDate")
        .Line("                $fromRoot = $parent -eq $rootId -and $created -ge $rootStart -and $created -le $rootExit")
        .Line("                $fromChild = $tracked.ContainsKey($parent) -and $created -ge $tracked[$parent]")
        .Line("                if ($fromRoot -or $fromChild) { $tracked[$id] = $created; $added = $true }")
        .Line("            }")
        .Line("        } while ($added)")
        .Line("        $running = @($all | Where-Object { $null -ne $_.CreationDate -and $tracked[[uint32]$_.ProcessId] -eq $_.CreationDate })")
        .Line("        if ($running.Count -eq 0) { return }")
        .Line("        foreach ($child in $running) {")
        .Line("            $id = [uint32]$child.ProcessId")
        .Line("            if (-not $reported.ContainsKey($id)) {")
        .Line("                $reported[$id] = $true")
        .Line("                Write-Output \"Waiting for $($child.Name) (PID $id), started by the setup program\"")
        .Line("            }")
        .Line("        }")
        .Line("        if ($timer.Elapsed.TotalMinutes -ge $TimeoutMinutes) {")
        .Line("            throw \"Stopped waiting after $TimeoutMinutes minutes. Still running: $(($running | ForEach-Object Name) -join ', ')\"")
        .Line("        }")
        .Line("        Start-Sleep -Seconds 2")
        .Line("    }")
        .Line("}");
}
