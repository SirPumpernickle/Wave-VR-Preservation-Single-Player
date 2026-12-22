<#
.SYNOPSIS
    Sets up (or removes) local HTTPS redirection for https://poly.googleapis.com -> 127.0.0.1
    so TheWaveVR's built-in Google Poly browser loads local .gltf/.glb models from data/models/.
.DESCRIPTION
    Run as Administrator:
      .\Setup-LocalPoly.ps1 -DataDir ".\data"
    To cleanly revert hosts + trusted certificate:
      .\Setup-LocalPoly.ps1 -Uninstall
#>
param(
    [string]$DataDir = "",
    [string]$CertPassword = "wave-local-poly",
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($DataDir)) {
    $DataDir = Join-Path $PSScriptRoot "data"
}
$hostsPath = "$env:SystemRoot\System32\drivers\etc\hosts"
$marker = "# WaveServer Local Poly"
$entry = "127.0.0.1 poly.googleapis.com $marker"
$friendlyName = "WaveServer Local Poly (poly.googleapis.com)"

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    throw "Please run this script in an elevated (Administrator) PowerShell window."
}

if ($Uninstall) {
    if (Test-Path $hostsPath) {
        $lines = Get-Content $hostsPath | Where-Object { $_ -notmatch [regex]::Escape($marker) }
        Set-Content -Path $hostsPath -Value $lines -Encoding ASCII
        Write-Host "Removed poly.googleapis.com entry from $hostsPath" -ForegroundColor Green
    }

    foreach ($storePath in @("Cert:\LocalMachine\Root", "Cert:\CurrentUser\Root", "Cert:\LocalMachine\My")) {
        Get-ChildItem $storePath -ErrorAction SilentlyContinue |
            Where-Object { $_.FriendlyName -eq $friendlyName -or $_.Subject -eq "CN=poly.googleapis.com" } |
            ForEach-Object {
                Remove-Item $_.PSPath -Force
                Write-Host "Removed certificate from $storePath ($($_.Thumbprint))" -ForegroundColor Green
            }
    }

    $pfx = Join-Path $DataDir "poly-cert.pfx"
    if (Test-Path $pfx) {
        Remove-Item $pfx -Force
        Write-Host "Removed $pfx" -ForegroundColor Green
    }
    exit 0
}

$resolvedData = [System.IO.Path]::GetFullPath($DataDir)
New-Item -ItemType Directory -Force -Path $resolvedData | Out-Null
$pfxPath = Join-Path $resolvedData "poly-cert.pfx"

# 1. Create self-signed certificate for poly.googleapis.com (RSA 2048, SHA-256, 10-year validity)
$cert = New-SelfSignedCertificate `
    -DnsName "poly.googleapis.com", "localhost" `
    -Subject "CN=poly.googleapis.com" `
    -FriendlyName $friendlyName `
    -KeyAlgorithm RSA `
    -KeyLength 2048 `
    -HashAlgorithm SHA256 `
    -KeyExportPolicy Exportable `
    -NotAfter (Get-Date).AddYears(10) `
    -CertStoreLocation "Cert:\LocalMachine\My"

# 2. Export PFX for WaveServer
$securePw = ConvertTo-SecureString -String $CertPassword -Force -AsPlainText
Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $securePw | Out-Null
Write-Host "Exported server certificate to $pfxPath" -ForegroundColor Green

# 3. Trust the public certificate in LocalMachine\Root (used by UnityWebRequest / Schannel on Windows)
$cerPath = Join-Path $resolvedData "poly-cert.cer"
Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null
Import-Certificate -FilePath $cerPath -CertStoreLocation "Cert:\LocalMachine\Root" | Out-Null
Remove-Item $cerPath -Force -ErrorAction SilentlyContinue
Write-Host "Installed trusted root certificate for poly.googleapis.com" -ForegroundColor Green

# 4. Add hosts entry if not already present
$hostsContent = Get-Content $hostsPath -Raw -ErrorAction SilentlyContinue
if ($hostsContent -notmatch "poly\.googleapis\.com") {
    Add-Content -Path $hostsPath -Value "`r`n$entry" -Encoding ASCII
    Write-Host "Added '$entry' to $hostsPath" -ForegroundColor Green
} else {
    Write-Host "hosts file already contains a poly.googleapis.com entry." -ForegroundColor Yellow
}

Write-Host ""
Write-Host "Local Poly HTTPS setup complete!" -ForegroundColor Cyan
Write-Host "Drop .gltf or .glb 3D models into: $(Join-Path $resolvedData 'models')" -ForegroundColor Cyan
Write-Host "Start WaveServer and browse models in-game via Google Poly!" -ForegroundColor Cyan
Write-Host "To undo later, run: .\Setup-LocalPoly.ps1 -Uninstall" -ForegroundColor Gray
