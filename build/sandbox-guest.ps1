param([switch]$Worker)
$ErrorActionPreference = 'Stop'
$work = 'C:\IptWork'
$engine = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$report = "$work\report.txt"

function Test-PackageStep($stage, $script, [int[]]$expected, $pattern) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    Add-Content $report "START $stage"
    $lines = & $engine -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$work\$script.ps1" |
        ForEach-Object { Add-Content $report "  $_"; $_ }
    $code = $LASTEXITCODE
    if ($code -notin $expected -or ($lines -join ' ') -notmatch $pattern) {
        throw "$stage ($code) $($lines -join ' ')"
    }
    Add-Content $report "PASS $stage ($code) $($timer.ElapsedMilliseconds) ms"
}

if ($Worker) {
    if ($PSScriptRoot -ne $work -or ![Security.Principal.WindowsIdentity]::GetCurrent().IsSystem -or
        !(Test-Path 'C:\Users\WDAGUtilityAccount') -or !(Test-Path "$work\version.txt")) { throw 'Sandbox worker only.' }
    try {
        Set-Location $work
        Set-Content $report 'Running as SYSTEM'
        $reg = 'HKLM:\SOFTWARE\Intune_Sandbox\Probe'
        $settings = 'HKLM:\SOFTWARE\Intune_Sandbox\Settings'
        $file = "$env:ProgramData\IptProbe\probe.ini"
        $exe = "$env:ProgramFiles\IntunePrepTool Preview\IntunePrepTool.exe"
        $version = Get-Content "$work\version.txt" -Raw
        foreach ($path in $reg,$settings,$exe,$file) {
            if (Test-Path $path) { throw "Expected a clean sandbox at $path" }
        }
        Test-PackageStep 'before install' detection 1 'Not detected: package version'
        Test-PackageStep 'MSI install' install @(0,3010) 'Windows Installer exit code: (0|3010)'
        if (!(Test-Path $exe) -or (Get-ItemPropertyValue $reg Version) -ne $version -or
            (Get-ItemPropertyValue $settings Mode) -ne 'test') { throw 'Unexpected installation state.' }
        Test-PackageStep 'installed' detection 0 '^Installed$'
        Set-ItemProperty $settings Mode 'changed'
        Test-PackageStep 'changed HKLM' detection 1 'Not detected: registry HKLM'
        Set-ItemProperty $settings Mode 'test'
        [IO.File]::WriteAllText($file,'tampered')
        Test-PackageStep 'changed file of equal length' detection 1 'Not detected: content of'
        Copy-Item "$work\probe.ini" $file -Force
        Set-ItemProperty $reg Version '0.1'
        Test-PackageStep 'wrong version' detection 1 'Not detected: package version'
        Set-ItemProperty $reg Version $version
        Test-PackageStep 'restored' detection 0 '^Installed$'
        Test-PackageStep 'MSI uninstall' uninstall @(0,3010) 'Windows Installer exit code: (0|3010)'
        foreach ($path in $reg,$settings,$exe,$file) {
            if (Test-Path $path) { throw "Not removed: $path" }
        }
        Test-PackageStep 'after uninstall' detection 1 'Not detected: package version'
        Add-Content $report 'SUCCESS'
    } catch { Add-Content $report "FAIL line $($_.InvocationInfo.ScriptLineNumber) $_" }
    finally { Set-Content "$work\finished" 'done' }
    return
}

if ($env:USERNAME -ne 'WDAGUtilityAccount' -or $PSScriptRoot -ne 'C:\IptInput' -or
    !(Test-Path 'C:\IptResult') -or (Test-Path $work)) { throw 'Fresh Windows Sandbox only.' }
$result = 'C:\IptResult'
$task = 'IptSandboxProbe'
try {
    Set-Content "$result\status.txt" 'Preparing guest'
    New-Item -ItemType Directory $work | Out-Null
    Copy-Item 'C:\IptInput\*' $work
    $action = New-ScheduledTaskAction -Execute $engine -Argument '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File C:\IptWork\guest.ps1 -Worker'
    Register-ScheduledTask -TaskName $task -User SYSTEM -Action $action -RunLevel Highest | Out-Null
    try {
        Start-ScheduledTask -TaskName $task
        $limit = (Get-Date).AddMinutes(8)
        while (!(Test-Path "$work\finished")) {
            if ((Get-Date) -ge $limit) { throw "Worker timeout ($((Get-ScheduledTaskInfo $task).LastTaskResult))" }
            Start-Sleep -Seconds 3
            if (Test-Path $report) { Copy-Item $report "$result\status.txt" -Force }
        }
        Copy-Item $report "$result\status.txt" -Force
    } finally { Unregister-ScheduledTask -TaskName $task -Confirm:$false }
} catch { Add-Content "$result\status.txt" "FAIL guest line $($_.InvocationInfo.ScriptLineNumber) $_" }
Set-Content "$result\done.txt" 'done'
# End only the disposable WDAG guest after returning its report.
if ($env:USERNAME -eq 'WDAGUtilityAccount' -and $PSScriptRoot -eq 'C:\IptInput' -and (Test-Path "$result\done.txt")) {
    & "$env:SystemRoot\System32\shutdown.exe" /s /t 0
}
