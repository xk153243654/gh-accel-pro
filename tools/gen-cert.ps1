# Generate root CA and server certificate for GitHub Accel Pro
# Requires: Administrator privileges
# Output: cert\ca.cer, cert\server.pfx (password: ghaccel)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
if (-not $root) { $root = $PSScriptRoot }
$certDir = Join-Path $root 'cert'

Write-Host '=== GitHub Accel Pro - Certificate Setup ===' -ForegroundColor Cyan

# --- admin check ---
$id = [Security.Principal.WindowsIdentity]::GetCurrent()
$pr = New-Object Security.Principal.WindowsPrincipal($id)
if (-not $pr.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'ERROR: must run as Administrator' -ForegroundColor Red
    exit 1
}

New-Item -ItemType Directory -Force -Path $certDir | Out-Null

# --- domains to cover ---
$dns = @(
    'github.com', 'www.github.com', 'api.github.com', 'gist.github.com',
    'raw.githubusercontent.com', 'codeload.github.com',
    'objects.githubusercontent.com', 'avatars.githubusercontent.com',
    'user-images.githubusercontent.com', 'media.githubusercontent.com',
    'private-user-images.githubusercontent.com', 'gist.githubusercontent.com',
    'collector.github.com', 'alive.github.com',
    'github.githubassets.com', '*.githubusercontent.com'
)

Write-Host '1/4 Creating root CA...'
$ca = New-SelfSignedCertificate `
    -Subject 'CN=GitHub Accel Local CA, O=GhAccel, C=CN' `
    -KeyUsage CertSign, CRLSign, DigitalSignature `
    -KeyExportPolicy Exportable -KeyLength 2048 -KeyAlgorithm RSA -HashAlgorithm SHA256 `
    -CertStoreLocation 'Cert:\LocalMachine\My' -NotAfter (Get-Date).AddYears(10) `
    -TextExtension @('2.5.29.19={text}CA=true&pathlength=1')
Write-Host "    thumbprint: $($ca.Thumbprint)"

Write-Host '2/4 Signing server certificate...'
$san = ($dns | ForEach-Object { "DNS=$_" }) -join '&'
$srv = New-SelfSignedCertificate `
    -Subject 'CN=github.com, O=GhAccel, C=CN' `
    -Signer $ca -KeyExportPolicy Exportable -KeyLength 2048 -KeyAlgorithm RSA -HashAlgorithm SHA256 `
    -CertStoreLocation 'Cert:\LocalMachine\My' -NotAfter (Get-Date).AddYears(5) `
    -TextExtension @('2.5.29.19={text}CA=false', "2.5.29.17={text}$san")
Write-Host "    thumbprint: $($srv.Thumbprint)"

Write-Host '3/4 Exporting files...'
$pwd = ConvertTo-SecureString -String 'ghaccel' -Force -AsPlainText
Export-PfxCertificate -Cert $srv -FilePath (Join-Path $certDir 'server.pfx') -Password $pwd | Out-Null
Export-Certificate -Cert $ca  -FilePath (Join-Path $certDir 'ca.cer') -Type CERT | Out-Null
Write-Host '    cert\server.pfx  (password: ghaccel)'
Write-Host '    cert\ca.cer'

Write-Host '4/4 Trusting root CA (LocalMachine\Root)...'
Import-Certificate -FilePath (Join-Path $certDir 'ca.cer') -CertStoreLocation 'Cert:\LocalMachine\Root' | Out-Null

$ok = Get-ChildItem 'Cert:\LocalMachine\Root' | Where-Object { $_.Thumbprint -eq $ca.Thumbprint }
if ($ok) { Write-Host '    trusted OK' -ForegroundColor Green }
else     { Write-Host '    FAILED to trust' -ForegroundColor Red; exit 1 }

# cleanup temp certs from My store
Remove-Item "Cert:\LocalMachine\My\$($srv.Thumbprint)" -Force -ErrorAction SilentlyContinue
Remove-Item "Cert:\LocalMachine\My\$($ca.Thumbprint)"  -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host 'Done.' -ForegroundColor Green
Write-Host '  Remember: cert\server.pfx contains a private key - never commit it to git.'
