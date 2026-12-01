<#
.SYNOPSIS
  Tests, publishes and packages Tapti Lab Connector into an MSI.

.DESCRIPTION
  1. dotnet test (Release)
  2. dotnet publish the service, the Settings app and the updater: win-x64, self-contained, single file
  3. optional: sign the three programs (-SignCert)
  4. build the WiX installer -> artifacts\TaptiLabConnector-Setup-<version>.msi
  5. optional: sign the MSI

  The code-signing certificate is bought by the owner (Tapti Technology). Without -SignCert the
  MSI is unsigned and Windows SmartScreen warns when it is opened, and connectors never auto-install
  it: the updater only installs packages signed by the publisher HMS names
  (LabConnector:Update:PublisherThumbprint).

  The updater only installs packages signed by a certificate whose thumbprint is compiled into it
  (-PublisherThumbprint, comma-separated; taken from -SignCert when not given, and must match it when both
  are given). A build without either has auto-update disabled ("Updates disabled: unsigned build").

.EXAMPLE
  .\build.ps1
  .\build.ps1 -SignCert C:\certs\tapti-codesign.pfx -SignPassword (Read-Host -AsSecureString)
#>
[CmdletBinding()]
param(
    [string] $SignCert,
    [SecureString] $SignPassword,
    [string] $PublisherThumbprint,
    [string] $TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Set-Location -LiteralPath $PSScriptRoot

$artifacts = Join-Path $PSScriptRoot 'artifacts'
# One build node and no compiler server left running afterwards: packaging runs rarely, and a
# lingering compiler server holds gigabytes of memory on the build PC.
$buildArgs = @('-m:1', '-p:UseSharedCompilation=false')
$publish = Join-Path $artifacts 'publish'

function Invoke-Step([string] $title, [scriptblock] $command) {
    Write-Host "==> $title" -ForegroundColor Cyan
    & $command
    if ($LASTEXITCODE -ne 0) {
        throw "$title failed (exit code $LASTEXITCODE)."
    }
}

function Find-SignTool {
    $onPath = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $found = Get-ChildItem -Path $kits -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if (-not $found) {
        throw 'signtool.exe was not found. Install the Windows 10/11 SDK (Signing Tools) or put signtool on PATH.'
    }
    return $found.FullName
}

function Invoke-Sign([string[]] $files) {
    if (-not $SignCert) { return }
    if (-not (Test-Path -LiteralPath $SignCert)) { throw "Certificate not found: $SignCert" }
    $signtool = Find-SignTool
    $arguments = @('sign', '/f', $SignCert, '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256')
    if ($SignPassword) {
        $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($SignPassword))
        $arguments += @('/p', $plain)
    }
    Invoke-Step "Sign $($files.Count) file(s)" { & $signtool @arguments @files }
}

# The publisher the updater will accept, pinned into it at publish time.
$pinned = ($PublisherThumbprint -replace '\s', '').ToUpperInvariant()
if ($SignCert) {
    if (-not (Test-Path -LiteralPath $SignCert)) { throw "Certificate not found: $SignCert" }
    $certPassword = if ($SignPassword) { $SignPassword } else { New-Object SecureString }
    $signingCert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($SignCert, $certPassword)
    $signingThumbprint = $signingCert.Thumbprint.ToUpperInvariant()
    if (-not $pinned) {
        $pinned = $signingThumbprint
    } elseif (($pinned -split ',') -notcontains $signingThumbprint) {
        throw "-PublisherThumbprint ($pinned) does not include the signing certificate ($signingThumbprint)."
    }
}
if ($pinned -and ($pinned -split ',' | Where-Object { $_ -notmatch '^[0-9A-F]{40}$' })) {
    throw "-PublisherThumbprint must be 40-hex thumbprints separated by commas."
}

Invoke-Step 'Run tests' {
    dotnet test (Join-Path $PSScriptRoot 'tests\Tapti.LabConnector.Tests') -c Release @buildArgs
}

if (Test-Path -LiteralPath $publish) {
    Remove-Item -LiteralPath $publish -Recurse -Force
}

$publishArgs = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=none') + $buildArgs

Invoke-Step 'Publish service' {
    dotnet publish (Join-Path $PSScriptRoot 'src\Tapti.LabConnector.Service') @publishArgs -o (Join-Path $publish 'Service')
}
Invoke-Step 'Publish Settings app' {
    dotnet publish (Join-Path $PSScriptRoot 'src\Tapti.LabConnector.Settings') @publishArgs -o (Join-Path $publish 'Settings')
}
Invoke-Step 'Publish updater' {
    dotnet publish (Join-Path $PSScriptRoot 'src\Tapti.LabConnector.Updater') @publishArgs "-p:PinnedPublisherThumbprints=$($pinned -replace ',', '%2C')" -o (Join-Path $publish 'Updater')
}
if (-not $pinned) {
    Write-Host 'Updater built WITHOUT a pinned publisher: connectors with this build never auto-update.' -ForegroundColor Yellow
}

Invoke-Sign @(
    (Join-Path $publish 'Service\Tapti.LabConnector.Service.exe'),
    (Join-Path $publish 'Settings\Tapti.LabConnector.Settings.exe'),
    (Join-Path $publish 'Updater\Tapti.LabConnector.Updater.exe'))

Invoke-Step 'Build installer' {
    dotnet build (Join-Path $PSScriptRoot 'installer\Tapti.LabConnector.Installer\Tapti.LabConnector.Installer.wixproj') -c Release @buildArgs
}

$msi = Get-ChildItem -Path $artifacts -Filter 'TaptiLabConnector-Setup-*.msi' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msi) { throw 'The installer build reported success but no MSI was found in artifacts.' }
Invoke-Sign @($msi.FullName)

Write-Host ''
Write-Host "Installer: $($msi.FullName) ($([math]::Round($msi.Length / 1MB, 1)) MB)" -ForegroundColor Green
# What HMS needs to offer this build as an automatic update (appsettings LabConnector:Update:*).
Write-Host "SHA-256 (LabConnector:Update:Sha256): $((Get-FileHash -LiteralPath $msi.FullName -Algorithm SHA256).Hash.ToLowerInvariant())"
if ($SignCert) {
    $signer = (Get-AuthenticodeSignature -LiteralPath $msi.FullName).SignerCertificate
    if ($signer) { Write-Host "Publisher thumbprint (LabConnector:Update:PublisherThumbprint): $($signer.Thumbprint)" }
}
if (-not $SignCert) {
    Write-Host 'Not signed: pass -SignCert <pfx> (the code-signing certificate is an owner purchase).' -ForegroundColor Yellow
}
