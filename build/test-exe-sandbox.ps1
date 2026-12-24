# Test the local installer solely in a disposable, offline Windows Sandbox.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Installer)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$hash = '81470EB5917705FA0DF03181B8112422671842BDCEC5252A7894975B38058C91'
if ((Get-FileHash -LiteralPath $Installer).Hash -ne $hash -or
    (Get-AuthenticodeSignature -LiteralPath $Installer).Status -ne 'Valid') { throw 'Expected signed Notepad++ 8.6.7 x64.' }

$run = (New-Item -ItemType Directory -Path (Join-Path $root "artifacts\exe-probe\$([guid]::NewGuid().ToString('N'))")).FullName
Write-Output "Test folder $run"
$inbox = (New-Item -ItemType Directory "$run\input").FullName
$result = (New-Item -ItemType Directory "$run\result").FullName
dotnet publish "$root\tests\IntunePrepTool.EditorSmoke" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:NuGetAudit=false -p:DebugType=None -o "$run\publish" -m:1
if ($LASTEXITCODE) { throw 'EditorSmoke publish failed.' }
Copy-Item -LiteralPath "$run\publish\IntunePrepTool.EditorSmoke.exe" -Destination $inbox
Copy-Item -LiteralPath $Installer -Destination "$inbox\npp.8.6.7.Installer.x64.exe"
@'
$ErrorActionPreference = 'Stop'
if ($env:USERNAME -ne 'WDAGUtilityAccount' -or $PSScriptRoot -ne 'C:\IptExeInput' -or
    !(Test-Path 'C:\IptExeResult') -or (Test-Path 'C:\IptExeWork')) { throw 'Fresh Windows Sandbox only.' }
$report = 'C:\IptExeResult\status.txt'
try {
    Set-Content $report 'Preparing isolated EXE test'
    New-Item -ItemType Directory C:\IptExeWork | Out-Null
    Copy-Item 'C:\IptExeInput\*.exe' C:\IptExeWork
    Set-Location C:\IptExeWork
    $p = Start-Process .\IntunePrepTool.EditorSmoke.exe -ArgumentList '--sandbox-exe' -WindowStyle Hidden -PassThru -RedirectStandardOutput .\out.txt -RedirectStandardError .\err.txt
    # Windows PowerShell 5.1 needs the process handle retained while waiting to read ExitCode reliably.
    $null = $p.Handle
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!$p.WaitForExit(3000)) {
        if ($clock.Elapsed.TotalMinutes -gt 6) { throw 'EXE test timeout' }
        Get-Content .\out.txt | Set-Content $report
    }
    $p.WaitForExit()
    $lines = @(Get-Content .\out.txt)
    $lines | Set-Content $report
    if ($null -eq $p.ExitCode) { throw 'EditorSmoke exit code unavailable' }
    if ($p.ExitCode -ne 0) { throw "EditorSmoke exit $($p.ExitCode) $(Get-Content .\err.txt -Raw)" }
    if ($lines[-1] -ne 'PASS detection after uninstall') { throw 'Incomplete test report' }
    Add-Content $report "EditorSmoke exit $($p.ExitCode)"
    Add-Content $report 'SUCCESS'
} catch { Add-Content $report "FAIL $_" }
Set-Content 'C:\IptExeResult\done.txt' 'done'
if ($env:USERNAME -eq 'WDAGUtilityAccount' -and $PSScriptRoot -eq 'C:\IptExeInput' -and (Test-Path 'C:\IptExeResult\done.txt')) {
    & "$env:SystemRoot\System32\shutdown.exe" /s /t 0
}
'@ | Set-Content "$inbox\guest.ps1" -Encoding UTF8
$wsb = "$run\probe.wsb"
@"
<Configuration>
  <Networking>Disable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <VGpu>Disable</VGpu>
  <AudioInput>Disable</AudioInput>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$([Security.SecurityElement]::Escape($inbox))</HostFolder>
      <SandboxFolder>C:\IptExeInput</SandboxFolder>
      <ReadOnly>true</ReadOnly>
    </MappedFolder>
    <MappedFolder>
      <HostFolder>$([Security.SecurityElement]::Escape($result))</HostFolder>
      <SandboxFolder>C:\IptExeResult</SandboxFolder>
      <ReadOnly>false</ReadOnly>
    </MappedFolder>
  </MappedFolders>
  <LogonCommand>
    <Command>powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File C:\IptExeInput\guest.ps1</Command>
  </LogonCommand>
</Configuration>
"@ | Set-Content $wsb -Encoding UTF8
if (Get-Process WindowsSandbox,WindowsSandboxClient,vmmemWindowsSandbox -ErrorAction SilentlyContinue) { throw 'Sandbox already running.' }
$clock = [Diagnostics.Stopwatch]::StartNew()
$process = Start-Process "$env:SystemRoot\System32\WindowsSandbox.exe" -ArgumentList ('"'+$wsb+'"') -WindowStyle Hidden -PassThru
while (!(Test-Path "$result\done.txt")) {
    if ($process.HasExited -and $process.ExitCode -ne 0) { throw "Windows Sandbox exited with $($process.ExitCode)" }
    if ($clock.Elapsed.TotalMinutes -gt 12) { throw "Windows Sandbox timeout. Check $result" }
    Start-Sleep -Seconds 3
}
$report = @(Get-Content "$result\status.txt")
$report
if ($report[-1] -ne 'SUCCESS') { throw 'EXE sandbox test failed.' }
Write-Output "Elapsed $($clock.Elapsed)"
