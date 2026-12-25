# IntunePrepTool Sandbox agent. Runs only inside a fresh Windows Sandbox, never on the PC itself.
# Commands arrive as files (0001.cmd: "install|0"); output and exit codes go back as files.
param([switch]$Worker, [string]$Script, [string]$Log, [string]$Exit)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = 'C:\'
$work = $root + 'IptWork'
$engine = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$utf8 = New-Object System.Text.UTF8Encoding($false)

if ($Worker) {
    # Started by the agent as SYSTEM (System app) or as the Sandbox user (User app).
    $code = 1
    try {
        try { [Console]::OutputEncoding = $utf8 } catch { }
        Set-Location -LiteralPath (Split-Path $Script)
        $ErrorActionPreference = 'Continue'
        & $engine -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $Script 2>&1 |
            ForEach-Object { [IO.File]::AppendAllText($Log, "$_`r`n", $utf8) }
        $code = $LASTEXITCODE
    }
    catch { [IO.File]::AppendAllText($Log, "ERROR: $_`r`n", $utf8) }
    finally {
        [IO.File]::WriteAllText("$Exit.tmp", [string]$code)
        [IO.File]::Move("$Exit.tmp", $Exit)
    }
    return
}

if ($env:USERNAME -ne 'WDAGUtilityAccount') { throw 'Windows Sandbox only.' }
$in = $root + 'IptInput'
$out = $root + 'IptResult'
if (Test-Path $work) { throw 'This Windows Sandbox was used before.' }
New-Item -ItemType Directory -Path "$work\logs" -Force | Out-Null
Copy-Item "$in\agent.ps1" $work
$job = [IO.File]::ReadAllText("$in\job.json", $utf8) | ConvertFrom-Json
# Smart App Control looks up every file online. In the Sandbox that makes an MSI take minutes, and in newer Windows
# versions it blocks unsigned programs. Turned off here only: this Windows is thrown away afterwards.
$note = 'Smart App Control: not changed.'
try {
    $policy = 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy'
    $tool = "$env:SystemRoot\System32\CiTool.exe"
    $state = (Get-ItemProperty $policy -ErrorAction SilentlyContinue).VerifiedAndReputablePolicyState
    if ($env:USERNAME -eq 'WDAGUtilityAccount' -and $state -and (Test-Path $tool)) {
        Set-ItemProperty $policy VerifiedAndReputablePolicyState 0 -Type DWord
        '' | & $tool --refresh --json 2>&1 | Out-Null
        $note = 'Smart App Control is off in this Sandbox, so that installers run at normal speed.'
    }
}
catch { $note = "Smart App Control could not be turned off in this Sandbox: $_" }
[IO.File]::WriteAllText("$out\note.txt", $note, $utf8)
$commands = "$in\commands"
$results = $out
if ($job.Capture) {
    # The capture window in the Sandbox gives the commands; the PC only waits for the result.
    $commands = "$work\commands"
    $results = "$work\result"
    New-Item -ItemType Directory -Path $commands, $results -Force | Out-Null
}

function Write-Result([string]$Path, [string]$Text) {
    for ($try = 0; $try -lt 20; $try++) {
        try {
            [IO.File]::WriteAllText("$Path.tmp", $Text, $utf8)
            [IO.File]::Move("$Path.tmp", $Path)
            return
        }
        catch [IO.IOException] { Start-Sleep -Milliseconds 100 }
    }
}

function Send-Log([string]$From, [string]$To, [long]$Position) {
    # Only the new bytes; the file is still being written.
    if (!(Test-Path $From)) { return $Position }
    $source = [IO.File]::Open($From, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        if ($source.Length -le $Position) { return $Position }
        [void]$source.Seek($Position, 'Begin')
        $target = [IO.File]::Open($To, 'Append', 'Write', 'ReadWrite')
        try { $source.CopyTo($target) } finally { $target.Dispose() }
        return $source.Position
    }
    finally { $source.Dispose() }
}

function Get-InstalledApps {
    # The uninstall entries, for the suggestions of an EXE installer. The PC checks them before use.
    $list = New-Object System.Collections.ArrayList
    foreach ($context in 'System', 'User') {
        $hive = if ($context -eq 'System') { 'LocalMachine' } else { 'CurrentUser' }
        foreach ($view in 'Registry32', 'Registry64') {
            $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view)
            $uninstall = $base.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall')
            if (!$uninstall) { continue }
            foreach ($id in $uninstall.GetSubKeyNames()) {
                try { $key = $uninstall.OpenSubKey($id) } catch { continue }
                if (!$key) { continue }
                $entry = [ordered]@{ Context = $context; View = $view; Key = $id }
                foreach ($value in 'DisplayName', 'DisplayVersion', 'Publisher', 'UninstallString', 'QuietUninstallString', 'InstallDate') {
                    $entry[$value] = $key.GetValue($value, $null, 'DoNotExpandEnvironmentNames') -as [string]
                }
                $key.Dispose()
                if ($entry.UninstallString -or $entry.QuietUninstallString) { [void]$list.Add($entry) }
            }
            $uninstall.Dispose()
            $base.Dispose()
        }
    }
    return ConvertTo-Json -InputObject @($list) -Compress
}

function Start-Step([string]$Name, [string]$File, [string]$Context) {
    $arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File $work\agent.ps1 -Worker -Script $File -Log $work\logs\$Name.log -Exit $work\logs\$Name.exit"
    if ($Context -ne 'System') {
        $process = Start-Process $engine -ArgumentList $arguments -WindowStyle Hidden -PassThru
        [void]$process.Handle
        return $process
    }
    # The same account as the Intune Management Extension.
    $action = New-ScheduledTaskAction -Execute $engine -Argument $arguments
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero)
    Register-ScheduledTask -TaskName "Ipt$Name" -User 'SYSTEM' -RunLevel Highest -Action $action -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName "Ipt$Name"
    return $null
}

if ($job.Capture) {
    # A local copy, started without the shell: no security question about a shared folder.
    $tool = (New-Item -ItemType Directory -Path "$work\tool").FullName
    Copy-Item ($root + 'IptTool\IntunePrepTool.exe') $tool
    $start = New-Object System.Diagnostics.ProcessStartInfo("$tool\IntunePrepTool.exe", '--sandbox-capture')
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $tool
    [void][System.Diagnostics.Process]::Start($start)
}
else {
    $Host.UI.RawUI.WindowTitle = 'IntunePrepTool'
    Write-Host "`n  IntunePrepTool uses this Windows Sandbox to test your package." -ForegroundColor Cyan
    Write-Host "  Follow the test in IntunePrepTool on your own PC.`n"
}

$beat = 0
$next = 1
$phase = 'idle'
$position = 0
while ($true) {
    $beat++
    try { [IO.File]::WriteAllText("$out\alive.txt", [string]$beat) } catch [IO.IOException] { }
    if ($job.Capture) { try { [IO.File]::WriteAllText("$results\alive.txt", [string]$beat) } catch [IO.IOException] { } }
    if (Test-Path "$in\close") { break }
    $name = $next.ToString('0000')
    try {
        $command = if ($phase -eq 'idle' -and (Test-Path "$commands\$name.cmd")) { [IO.File]::ReadAllText("$commands\$name.cmd").Trim() }
        if ($command -eq 'apps|0') {
            Write-Result "$results\$name.json" (Get-InstalledApps)
            Write-Result "$results\$name.exit" '0'
            $next++
        }
        elseif ($command) {
            $action, $index = $command -split '\|'
            if ($action -notin 'install', 'uninstall', 'detection') { throw "Unknown command $action" }
            $index = [int]$index
            $app = @($job.Apps)[$index]
            if (!$job.Capture) { Write-Host "  $(Get-Date -Format T)  $action  $($app.Name)" }
            $folder = "$work\app$index"
            $position = 0
            if (Test-Path $folder) { $phase = 'start' }
            else {
                Write-Result "$results\$name.log" "Copying the package into the Sandbox...`r`n"
                $copy = Start-Process robocopy.exe -ArgumentList "$($root)IptApps\$index $folder /E /R:1 /W:1 /NP /NFL /NDL /NJH /NJS" -WindowStyle Hidden -PassThru
                [void]$copy.Handle
                $phase = 'copy'
            }
        }
        if ($phase -eq 'copy' -and $copy.HasExited) {
            if ($copy.ExitCode -ge 8) { throw "The package could not be copied (robocopy $($copy.ExitCode))." }
            $phase = 'start'
        }
        if ($phase -eq 'start') {
            $process = Start-Step $name "$folder\$action.ps1" $app.Context
            $idle = 0
            $phase = 'run'
        }
        if ($phase -eq 'run') {
            $ended = Test-Path "$work\logs\$name.exit"
            $position = Send-Log "$work\logs\$name.log" "$results\$name.log" $position
            if (!$ended) {
                $active = if ($process) { !$process.HasExited } else { (Get-ScheduledTask "Ipt$Name").State -in 'Running', 'Queued' }
                $idle = if ($active) { 0 } else { $idle + 1 }
                if ($idle -gt 15) { throw 'The script stopped without a result.' }
            }
            else {
                Write-Result "$results\$name.exit" ([IO.File]::ReadAllText("$work\logs\$name.exit"))
                $phase = 'idle'
                $next++
            }
        }
    }
    catch {
        Write-Result "$results\$name.error" "$_"
        $phase = 'idle'
        $next++
    }
    Start-Sleep -Milliseconds 400
}
# Ends only this disposable Windows; the folders of the PC stay as they are.
if ($env:USERNAME -eq 'WDAGUtilityAccount') { & "$env:SystemRoot\System32\shutdown.exe" /s /t 0 }
