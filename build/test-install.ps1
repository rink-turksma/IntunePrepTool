<#
.SYNOPSIS
Installs the MSI, starts IntunePrepTool, and uninstalls it again. Only for a test machine.

.DESCRIPTION
Run as administrator, for example in Windows Sandbox or a virtual machine. Stops before it changes anything when
the same product is already installed. A stable MSI replaces 1.x, so it also stops when 1.x is present.

.EXAMPLE
.\build\test-install.ps1 -Msi .\artifacts\release\2.0.0-preview.35\IntunePrepTool-2.0.0-preview.35-x64.msi
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Msi)

$ErrorActionPreference = 'Stop'
$Msi = (Resolve-Path -LiteralPath $Msi).ProviderPath
$identity = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this as administrator.' }

function Get-Installed {
    Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -like 'IntunePrepTool*' }
}
function Invoke-Msi([string]$action, [string]$log) {
    $process = Start-Process msiexec.exe -ArgumentList "$action /qn /norestart /l*v `"$log`"" -Wait -PassThru
    if ($process.ExitCode -notin 0, 3010) { throw "msiexec $action ended with $($process.ExitCode). See $log" }
}

$present = @(Get-Installed)
if ($present) { throw "Already installed: $($present.DisplayName -join ', '). Use a clean test machine." }

$logs = Join-Path $env:TEMP "IntunePrepTool-install-$(Get-Date -Format yyyyMMdd-HHmmss)"
New-Item -ItemType Directory -Path $logs | Out-Null
$errorLog = Join-Path $env:LOCALAPPDATA 'IntunePrepTool\Logs\error.log'
$before = if (Test-Path $errorLog) { (Get-Item $errorLog).Length } else { 0 }

Invoke-Msi "/i `"$Msi`"" (Join-Path $logs 'install.log')
$entry = @(Get-Installed)
if ($entry.Count -ne 1) { throw "Expected one installed product, found $($entry.Count)." }
$failure = $null
try {
    $folder = Join-Path $env:ProgramFiles $entry[0].DisplayName
    $exe = Join-Path $folder 'IntunePrepTool.exe'
    if (-not (Test-Path -LiteralPath $exe)) { throw "$exe is missing." }
    $shortcut = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\$($entry[0].DisplayName).lnk"
    if (-not (Test-Path -LiteralPath $shortcut)) { throw "$shortcut is missing." }

    $app = Start-Process -FilePath $exe -PassThru
    Start-Sleep -Seconds 15
    if ($app.HasExited) { throw "IntunePrepTool stopped with exit code $($app.ExitCode)." }
    $app.Refresh()
    Write-Host "Started: '$($app.MainWindowTitle)', version $((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion)"
    Stop-Process -Id $app.Id
    $app.WaitForExit()
    $after = if (Test-Path $errorLog) { (Get-Item $errorLog).Length } else { 0 }
    if ($after -gt $before) { throw "IntunePrepTool logged an error in $errorLog" }
}
catch { $failure = $_ }

Invoke-Msi "/x $($entry[0].PSChildName)" (Join-Path $logs 'uninstall.log')
if (@(Get-Installed)) { throw 'The product is still registered after uninstall.' }
if (Test-Path -LiteralPath $folder) { throw "Files are left in $folder" }
if ($failure) { throw $failure }
Write-Host "Install, start and uninstall OK. Logs: $logs" -ForegroundColor Green
