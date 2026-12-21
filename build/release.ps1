<#
.SYNOPSIS
Checks and builds a release of IntunePrepTool: MSI, portable zip, checksums and, for stable, a WinGet manifest.

.DESCRIPTION
Run on Windows with the .NET 10 SDK. Nothing is published, uploaded or installed.
The version comes from Directory.Build.props; raise BuildNumber there first.
Output: artifacts\release\<version>

.PARAMETER Channel
preview (default) installs next to 1.x. stable replaces 1.x and any preview.

.PARAMETER CertificateThumbprint
Signs the exe and the MSI with this code signing certificate from your certificate store.

.PARAMETER SelfSigned
Signs with the test certificate of build\new-test-certificate.ps1. For test builds: Windows does not trust it.
Without one of these two parameters the exe and the MSI stay unsigned.

.PARAMETER Stage
All (default) does everything. The GitHub workflow uses two stages with SignPath in between:
Build checks, builds and leaves the exe and MSI in artifacts\unsigned\<version>.
Finish takes the signed exe and MSI from -SignedFolder and makes the zip, checksums and manifest.

.PARAMETER SkipEditorSmoke
Skips the screen checks, for a machine without a desktop session. The result is then marked as incomplete.

.EXAMPLE
.\build\release.ps1 -SelfSigned
.EXAMPLE
.\build\release.ps1 -Channel stable -CertificateThumbprint 0123456789ABCDEF0123456789ABCDEF01234567
#>
[CmdletBinding()]
param(
    [ValidateSet('preview', 'stable')][string]$Channel = 'preview',
    [string]$CertificateThumbprint,
    [switch]$SelfSigned,
    [ValidateSet('All', 'Build', 'Finish')][string]$Stage = 'All',
    [string]$SignedFolder,
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [switch]$SkipEditorSmoke
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
$root = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $root
$notes = New-Object System.Collections.Generic.List[string]

function Step([string]$text) { Write-Host "`n== $text" -ForegroundColor Cyan }

function Invoke-Checked([string]$what, [scriptblock]$command) {
    $global:LASTEXITCODE = 0
    & $command | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$what failed with exit code $LASTEXITCODE." }
}

function Get-SigningCertificate {
    if ($SelfSigned -and $CertificateThumbprint) { throw 'Use -SelfSigned or -CertificateThumbprint, not both.' }
    if ($SelfSigned) {
        $found = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
            Where-Object { $_.Subject -eq 'CN=IntunePrepTool test signing' -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
            Sort-Object NotAfter -Descending | Select-Object -First 1
        if (-not $found) { throw 'No test certificate found. Run build\new-test-certificate.ps1 first.' }
        return $found
    }
    if ($CertificateThumbprint) {
        $wanted = $CertificateThumbprint -replace '[^0-9A-Fa-f]'
        $found = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -CodeSigningCert |
            Where-Object { $_.Thumbprint -eq $wanted } | Select-Object -First 1
        if (-not $found) { throw "No code signing certificate with thumbprint $wanted." }
        return $found
    }
}

function Add-Signature([string]$file) {
    if (-not $certificate) { return }
    $result = Set-AuthenticodeSignature -FilePath $file -Certificate $certificate -HashAlgorithm SHA256 -TimestampServer $TimestampUrl
    # A self-signed certificate is not trusted, so Windows reports UnknownError or NotTrusted although the signature is intact.
    $accepted = if ($certificate.Subject -eq $certificate.Issuer) { 'Valid', 'UnknownError', 'NotTrusted' } else { 'Valid' }
    if ("$($result.Status)" -notin $accepted -or -not $result.SignerCertificate -or $result.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
        throw "Signing $file failed: $($result.Status), $($result.StatusMessage)"
    }
    # Without a time stamp the signature ends together with the certificate.
    if (-not $result.TimeStamperCertificate) { throw "No time stamp on $file. Is $TimestampUrl reachable?" }
    Write-Host "Signed $(Split-Path -Leaf $file) with $($certificate.Subject)"
}

$certificate = Get-SigningCertificate # before the build, so a missing certificate shows at once

Step 'Version'
$project = 'src\IntunePrepTool.App\IntunePrepTool.App.csproj'
$properties = (& dotnet msbuild $project -getProperty:Version -getProperty:FileVersion "-p:Channel=$Channel" | Out-String | ConvertFrom-Json).Properties
$version = $properties.Version
$fileVersion = $properties.FileVersion
$out = Join-Path $root "artifacts\release\$version"
if (Test-Path -LiteralPath $out) { throw "$out already exists. Raise BuildNumber in Directory.Build.props, or move that folder away." }
Write-Host "IntunePrepTool $version (file version $fileVersion), channel $Channel"

$name = "IntunePrepTool-$version-x64"
$work = Join-Path $root "artifacts\release-work\$version-$(Get-Date -Format HHmmss)"
$codeFile = Join-Path $root "artifacts\unsigned\$version.productcode"

if ($Stage -ne 'Finish') {
    # Everything is built in a separate folder, so a running IntunePrepTool does not block the build.
    $common = @('-c', 'Release', "-p:Channel=$Channel", "-p:BaseOutputPath=bin\Release-$Channel\")

    Step 'Known vulnerabilities in NuGet packages'
    Invoke-Checked 'Restore' { dotnet restore IntunePrepTool.slnx "-p:Channel=$Channel" }
    $audit = (& dotnet list $project package --vulnerable --include-transitive | Out-String)
    if ($LASTEXITCODE -ne 0) { $notes.Add('The vulnerability check could not run.'); Write-Warning $notes[$notes.Count - 1] }
    elseif ($audit -match '>\s+\S+') { Write-Host $audit; throw 'A NuGet package has a known vulnerability.' }
    else { Write-Host 'None found.' }

    Step 'Build without warnings'
    Invoke-Checked 'Build' { dotnet build IntunePrepTool.slnx --no-restore -m:1 -warnaserror @common }

    Step 'Tests'
    Invoke-Checked 'Tests' { dotnet test tests\IntunePrepTool.Core.Tests --no-build @common }

    Step 'Screen checks (EditorSmoke)'
    if ($SkipEditorSmoke) { $notes.Add('EditorSmoke was skipped.'); Write-Warning $notes[$notes.Count - 1] }
    else { Invoke-Checked 'EditorSmoke' { dotnet run --project tests\IntunePrepTool.EditorSmoke --no-build @common } }

    Step 'Publish'
    $payload = Join-Path $work 'payload'
    Invoke-Checked 'Publish' {
        dotnet publish $project -c Release -r win-x64 --self-contained "-p:Channel=$Channel" -p:PublishSingleFile=true -p:DebugType=embedded -o $payload
    }
    $exe = Join-Path $payload 'IntunePrepTool.exe'
    $actual = (Get-Item -LiteralPath $exe).VersionInfo
    if ($actual.FileVersion -ne $fileVersion -or $actual.ProductVersion -ne $version) {
        throw "The exe reports $($actual.ProductVersion) / $($actual.FileVersion), expected $version / $fileVersion."
    }
    Copy-Item LICENSE (Join-Path $payload 'LICENSE.txt')
    Copy-Item THIRD-PARTY-NOTICES.txt $payload
    $extra = Get-ChildItem -LiteralPath $payload -File | Where-Object { $_.Name -notin 'IntunePrepTool.exe', 'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt' }
    if ($extra) { throw "Unexpected files next to the exe, not part of the MSI: $($extra.Name -join ', ')" }
    Add-Signature $exe

    Step 'MSI'
    Invoke-Checked 'Tool restore' { dotnet tool restore }
    $files = Join-Path $work 'files'
    New-Item -ItemType Directory -Path $files | Out-Null
    $productCode = [guid]::NewGuid().ToString('B').ToUpperInvariant() # a new one for every build, as Windows Installer requires
    Invoke-Checked 'MSI build' {
        dotnet wix build installer\Package.wxs -arch x64 -pdbtype none -d "Channel=$Channel" -d "Version=$fileVersion" -d "ProductCode=$productCode" -d "SourceDir=$payload" `
            -d "IconFile=src\IntunePrepTool.App\Resources\IntunePrepTool.ico" -o (Join-Path $files "$name.msi")
    }
    Add-Signature (Join-Path $files "$name.msi")
    Copy-Item -LiteralPath $exe -Destination $files

    if ($Stage -eq 'Build') {
        $unsigned = Join-Path $root "artifacts\unsigned\$version"
        if (Test-Path -LiteralPath $unsigned) { throw "$unsigned already exists. Move it away first." }
        New-Item -ItemType Directory -Path (Split-Path -Parent $unsigned) -Force | Out-Null
        Move-Item -LiteralPath $files -Destination $unsigned
        [IO.File]::WriteAllText($codeFile, $productCode)
        Remove-Item -LiteralPath $work -Recurse -Force
        foreach ($note in $notes) { Write-Warning $note }
        Write-Host "Ready for signing: $unsigned"
        return
    }
}
else {
    if (-not $SignedFolder) { throw 'Finish needs -SignedFolder.' }
    $files = (Resolve-Path -LiteralPath $SignedFolder).ProviderPath
    $productCode = [IO.File]::ReadAllText($codeFile).Trim()
    $certificate = $null
}

Step 'Portable zip'
$exe = Join-Path $files 'IntunePrepTool.exe'
$built = Join-Path $work 'out'
$portable = Join-Path $work 'portable'
New-Item -ItemType Directory -Path $built, $portable | Out-Null
$msi = Join-Path $built "$name.msi"
Copy-Item -LiteralPath (Join-Path $files "$name.msi") -Destination $msi
if ($Stage -eq 'Finish') {
    foreach ($file in $exe, $msi) {
        $signature = Get-AuthenticodeSignature -FilePath $file
        # The SignPath test certificate is not trusted; a broken or missing signature is never accepted.
        if (-not $signature.SignerCertificate -or "$($signature.Status)" -notin 'Valid', 'UnknownError', 'NotTrusted') {
            throw "$file has no usable signature: $($signature.Status), $($signature.StatusMessage)"
        }
        Write-Host "$(Split-Path -Leaf $file): $($signature.Status), $($signature.SignerCertificate.Subject)"
        if ("$($signature.Status)" -ne 'Valid') { $notes.Add("$(Split-Path -Leaf $file) is signed with a certificate that Windows does not trust.") }
        if ($Channel -eq 'stable' -and "$($signature.Status)" -ne 'Valid') { throw 'A stable release needs a trusted signature.' }
    }
}
Copy-Item -LiteralPath $exe -Destination $portable
Copy-Item LICENSE (Join-Path $portable 'LICENSE.txt')
Copy-Item THIRD-PARTY-NOTICES.txt $portable
Compress-Archive -Path (Join-Path $portable '*') -DestinationPath (Join-Path $built "$name-portable.zip")

Step 'Checksums'
$sums = Get-ChildItem -LiteralPath $built -File | Sort-Object Name | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
}
[IO.File]::WriteAllLines((Join-Path $built 'SHA256SUMS.txt'), [string[]]$sums)
$sums | Out-Host

if ($Channel -eq 'stable') {
    Step 'WinGet manifest'
    $id = 'rink-turksma.IntunePrepTool'
    $folder = New-Item -ItemType Directory -Path (Join-Path $built "winget\$version")
    $hash = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash
    $header = "PackageIdentifier: $id`nPackageVersion: $version`n"
    $footer = "ManifestVersion: 1.6.0`n"
    $manifest = @{
        "$id.yaml"              = $header + "DefaultLocale: en-US`nManifestType: version`n" + $footer
        "$id.installer.yaml"    = $header + "InstallerType: wix`nScope: machine`nUpgradeBehavior: install`nInstallers:`n- Architecture: x64`n" +
            "  InstallerUrl: https://github.com/rink-turksma/IntunePrepTool/releases/download/v$version/$name.msi`n" +
            "  InstallerSha256: $hash`n  ProductCode: '$productCode'`nManifestType: installer`n" + $footer
        "$id.locale.en-US.yaml" = $header + "PackageLocale: en-US`nPublisher: Rink Turksma`nPublisherUrl: https://github.com/rink-turksma`n" +
            "PackageName: IntunePrepTool`nPackageUrl: https://intunepreptool.com`nLicense: MIT`n" +
            "ShortDescription: Create, test and upload Win32 apps for Microsoft Intune.`nManifestType: defaultLocale`n" + $footer
    }
    foreach ($file in $manifest.Keys) { [IO.File]::WriteAllText((Join-Path $folder.FullName $file), $manifest[$file]) }
    Write-Host "Check with: winget validate --manifest `"$(Join-Path $out "winget\$version")`""
}

# Only a complete build gets the final folder name.
New-Item -ItemType Directory -Path (Split-Path -Parent $out) -Force | Out-Null
Move-Item -LiteralPath $built -Destination $out
Remove-Item -LiteralPath $work -Recurse -Force

Step 'Result'
if (-not $certificate -and $Stage -eq 'All') { $notes.Add('The exe and MSI are not signed. Windows SmartScreen will warn users.') }
elseif ($SelfSigned) { $notes.Add('Signed with your own test certificate. Other PCs do not trust it and SmartScreen will still warn.') }
Get-ChildItem -LiteralPath $out -File | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize | Out-Host
foreach ($note in $notes) { Write-Warning $note }
Write-Host "Ready in $out"
Write-Host 'Next: run build\test-install.ps1 with the MSI on a test machine, as administrator.'
