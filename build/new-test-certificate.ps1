<#
.SYNOPSIS
Creates your own code signing certificate for test builds, until releases are signed with SignPath.

.DESCRIPTION
The private key stays in your Windows account on this PC and cannot be exported. The public part is saved as a .cer file.
Nobody else trusts this certificate, so Windows SmartScreen still warns. It does show that a file came from this PC
and was not changed. Do not ask users to trust it.
This script does not change which certificates Windows trusts.

.EXAMPLE
.\build\new-test-certificate.ps1
.\build\release.ps1 -SelfSigned
#>
[CmdletBinding()]
param([ValidateRange(1, 36)][int]$Months = 24)

$ErrorActionPreference = 'Stop'
$subject = 'CN=IntunePrepTool test signing' # release.ps1 -SelfSigned looks for this name
$existing = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
    Where-Object { $_.Subject -eq $subject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
    Sort-Object NotAfter -Descending | Select-Object -First 1

if ($existing) { $certificate = $existing; Write-Host 'Using the certificate you already have.' }
else {
    $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject -KeyAlgorithm RSA -KeyLength 3072 `
        -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddMonths($Months)
    Write-Host 'Certificate created.'
}

$folder = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\signing'
New-Item -ItemType Directory -Path $folder -Force | Out-Null
$file = Join-Path $folder 'IntunePrepTool-test-signing.cer'
Export-Certificate -Cert $certificate -FilePath $file -Force | Out-Null

Write-Host "Thumbprint : $($certificate.Thumbprint)"
Write-Host "Valid until: $($certificate.NotAfter.ToString('yyyy-MM-dd'))"
Write-Host "Public part: $file"
Write-Host 'Next: .\build\release.ps1 -SelfSigned'
