# From Windows PowerShell on the host. Never invoke install.ps1 on the host.
[CmdletBinding()]
param([switch]$PrepareOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$msi = Join-Path $root 'artifacts\release\2.0.0-preview.43\IntunePrepTool-2.0.0-preview.43-x64.msi'
$hash = 'E19246511ABFBF2C2B14CB470355135B5A1A8306832EF45BDA8B9DB064210A7A'
if ((Get-FileHash -LiteralPath $msi).Hash -ne $hash) { throw 'Expected the verified local Preview 43 MSI.' }
$project = Join-Path $root 'tests\IntunePrepTool.EditorSmoke'
dotnet build $project -c Release --no-restore -p:BaseOutputPath=bin/Probe43/ -m:1
if ($LASTEXITCODE) { throw 'Build failed. Restore the solution first.' }
$run = (New-Item -ItemType Directory -Path (Join-Path $root "artifacts\system-test\$([Guid]::NewGuid().ToString('N'))")).FullName
Write-Output "Test folder $run"
& "$project\bin\Probe43\Release\net10.0-windows\IntunePrepTool.EditorSmoke.exe" --prepare-system-probe $msi $run
if ($LASTEXITCODE) { throw 'Could not generate test package.' }
$source = Get-Content "$run\source.txt" -Raw
if ((Get-FileHash -LiteralPath (Join-Path $source (Split-Path $msi -Leaf))).Hash -ne $hash) { throw 'Unexpected MSI in source.' }
Copy-Item "$PSScriptRoot\sandbox-guest.ps1" "$source\guest.ps1"
Copy-Item "$run\version.txt" $source
foreach ($script in Get-ChildItem -LiteralPath $source -Filter '*.ps1') {
    $errors = $null
    [void][Management.Automation.Language.Parser]::ParseFile($script.FullName,[ref]$null,[ref]$errors)
    if ($errors) { throw "$script $errors" }
}
$result = (New-Item -ItemType Directory -Path "$run\result").FullName
$wsb = "$run\probe.wsb"
$config = @"
<Configuration>
  <Networking>Disable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <VGpu>Disable</VGpu>
  <AudioInput>Disable</AudioInput>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$([Security.SecurityElement]::Escape($source))</HostFolder>
      <SandboxFolder>C:\IptInput</SandboxFolder>
      <ReadOnly>true</ReadOnly>
    </MappedFolder>
    <MappedFolder>
      <HostFolder>$([Security.SecurityElement]::Escape($result))</HostFolder>
      <SandboxFolder>C:\IptResult</SandboxFolder>
      <ReadOnly>false</ReadOnly>
    </MappedFolder>
  </MappedFolders>
  <LogonCommand>
    <Command>powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File C:\IptInput\guest.ps1</Command>
  </LogonCommand>
</Configuration>
"@
[void][xml]$config
Set-Content -LiteralPath $wsb -Value $config -Encoding UTF8
if ($PrepareOnly) { return }
if (Get-Process WindowsSandbox,WindowsSandboxClient,WindowsSandboxServer,vmmemWindowsSandbox -ErrorAction SilentlyContinue) {
    throw 'Windows Sandbox already active.'
}
$clock = [Diagnostics.Stopwatch]::StartNew()
$process = Start-Process "$env:SystemRoot\System32\WindowsSandbox.exe" -ArgumentList ('"'+$wsb+'"') -WindowStyle Hidden -PassThru
while (!(Test-Path "$result\done.txt")) {
    if ($process.HasExited -and $process.ExitCode -ne 0) { throw "Windows Sandbox exited with $($process.ExitCode)" }
    if ($clock.Elapsed.TotalMinutes -gt 12) { throw "Windows Sandbox timeout. Check $result" }
    Start-Sleep -Seconds 2
}
$report = Get-Content "$result\status.txt"
$report
if ($report[-1] -ne 'SUCCESS') { throw 'Sandbox test failed.' }
Write-Output "Elapsed $($clock.Elapsed)"
