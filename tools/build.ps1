# Build GitHub Accel Pro into a single exe
# Requires: .NET Framework 4.x (ships with Windows), no SDK needed
# Output: build\GitHubAccelPro.exe

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
if (-not $root) { $root = $PSScriptRoot }

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path $csc)) {
    Write-Host 'ERROR: csc.exe not found (.NET Framework 4.x required)' -ForegroundColor Red
    exit 1
}

$buildDir = Join-Path $root 'build'
New-Item -ItemType Directory -Force -Path $buildDir | Out-Null

$out = Join-Path $buildDir 'GitHubAccelPro.exe'
$icon = Join-Path $root 'assets\app.ico'

$sources = @(
    (Join-Path $root 'src\ProxyCore.cs'),
    (Join-Path $root 'src\ProForm.cs'),
    (Join-Path $root 'src\ProMain.cs')
)
foreach ($s in $sources) {
    if (-not (Test-Path $s)) {
        Write-Host "ERROR: missing source $s" -ForegroundColor Red
        exit 1
    }
}

$args = @(
    '/nologo',
    '/target:winexe',
    '/platform:anycpu',
    '/optimize+',
    '/codepage:65001',
    '/r:System.dll',
    '/r:System.Core.dll',
    '/r:System.Windows.Forms.dll',
    '/r:System.Drawing.dll',
    "/out:$out"
)
if (Test-Path $icon) { $args += "/win32icon:$icon" }
$args += $sources

Write-Host '=== Building ===' -ForegroundColor Cyan
& $csc $args

if (Test-Path $out) {
    $kb = [math]::Round((Get-Item $out).Length / 1KB, 1)
    Write-Host "OK  $out  ($kb KB)" -ForegroundColor Green
} else {
    Write-Host 'BUILD FAILED' -ForegroundColor Red
    exit 1
}
