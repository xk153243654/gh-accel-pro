# Publish this project to your GitHub account using the REST API.
# No git / gh CLI required - only a Personal Access Token.
#
# Usage:
#   .\tools\publish.ps1 -Token ghp_xxxxxxxxxxxx -RepoName gh-accel-pro
#
# Optional:
#   -Private          create a private repo (default: public)
#   -Owner <name>     target account/org (default: the token's own user)
#   -Description "..." 
#
# Token scopes needed: repo (for private) or public_repo (for public)
# Create one at: https://github.com/settings/tokens

param(
    [Parameter(Mandatory=$true)][string]$Token,
    [Parameter(Mandatory=$true)][string]$RepoName,
    [string]$Owner = '',
    [string]$Description = 'GitHub accelerator for Windows: browse github.com in your browser without a VPN, by local MITM relay. Includes full reverse-engineering notes.',
    [switch]$Private
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
if (-not $root) { $root = $PSScriptRoot }

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$headers = @{
    'Authorization'        = "Bearer $Token"
    'Accept'               = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
    'User-Agent'           = 'gh-accel-publisher'
}

function Api {
    param([string]$Method, [string]$Url, $Body)
    if ($Body) {
        $json = $Body | ConvertTo-Json -Depth 6 -Compress
        return Invoke-RestMethod -Method $Method -Uri $Url -Headers $headers `
            -Body ([Text.Encoding]::UTF8.GetBytes($json)) -ContentType 'application/json; charset=utf-8'
    }
    return Invoke-RestMethod -Method $Method -Uri $Url -Headers $headers
}

Write-Host '=== 1/4 verify token ===' -ForegroundColor Cyan
try {
    $me = Api 'GET' 'https://api.github.com/user'
    Write-Host "    logged in as: $($me.login)" -ForegroundColor Green
    if (-not $Owner) { $Owner = $me.login }
} catch {
    Write-Host "    token invalid: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

Write-Host '=== 2/4 create repository ===' -ForegroundColor Cyan
$repoUrl = "https://api.github.com/repos/$Owner/$RepoName"
$exists = $false
try { Api 'GET' $repoUrl | Out-Null; $exists = $true } catch { }

if ($exists) {
    Write-Host "    repo already exists: $Owner/$RepoName (will overwrite files)" -ForegroundColor Yellow
} else {
    $body = @{
        name        = $RepoName
        description = $Description
        private     = [bool]$Private
        auto_init   = $false
    }
    if ($Owner -ne $me.login) {
        $r = Api 'POST' "https://api.github.com/orgs/$Owner/repos" $body
    } else {
        $r = Api 'POST' 'https://api.github.com/user/repos' $body
    }
    Write-Host "    created: $($r.html_url)" -ForegroundColor Green
}

Write-Host '=== 3/4 upload files ===' -ForegroundColor Cyan

# 目录扫描（不硬编码中文名 —— PowerShell 5.1 读无 BOM 的 UTF-8 脚本会把中文变乱码）
$files = New-Object System.Collections.Generic.List[string]
foreach ($n in @('README.md','LICENSE','.gitignore')) {
    if (Test-Path (Join-Path $root $n)) { $files.Add($n) }
}
foreach ($pair in @(@('docs','*.md'), @('src','*.cs'), @('tools','*'))) {
    $dir = Join-Path $root $pair[0]
    if (Test-Path $dir) {
        Get-ChildItem $dir -File -Filter $pair[1] | Sort-Object Name | ForEach-Object {
            $files.Add($pair[0] + '\' + $_.Name)
        }
    }
}
if (Test-Path (Join-Path $root 'assets\app.ico')) { $files.Add('assets\app.ico') }
$ok = 0
$fail = 0
foreach ($rel in $files) {
    $full = Join-Path $root $rel
    if (-not (Test-Path $full)) {
        Write-Host "    SKIP (missing): $rel" -ForegroundColor DarkGray
        continue
    }
    $apiPath = ($rel -replace '\\', '/')
    $b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($full))

    # check if file already exists (need its sha to update)
    $sha = $null
    try {
        $existing = Api 'GET' "$repoUrl/contents/$([uri]::EscapeDataString($apiPath))"
        $sha = $existing.sha
    } catch { }

    $body = @{
        message = "add $apiPath"
        content = $b64
        branch  = 'main'
    }
    if ($sha) { $body.sha = $sha }

    try {
        Api 'PUT' "$repoUrl/contents/$([uri]::EscapeDataString($apiPath))" $body | Out-Null
        Write-Host "    OK   $apiPath" -ForegroundColor Green
        $ok++
    } catch {
        Write-Host "    FAIL $apiPath : $($_.Exception.Message)" -ForegroundColor Red
        $fail++
    }
}

Write-Host '=== 4/4 done ===' -ForegroundColor Cyan
Write-Host "    uploaded: $ok   failed: $fail"
Write-Host "    repo: https://github.com/$Owner/$RepoName" -ForegroundColor Green

if ($fail -gt 0) { exit 2 }
