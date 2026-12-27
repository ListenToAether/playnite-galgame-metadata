#requires -Version 5.1
<#
.SYNOPSIS
    Creates (or reuses) the GitHub Release for the plugin packages and uploads the five .pext assets.
.DESCRIPTION
    - Runs tools\pack.ps1 first unless -SkipPack is specified.
    - Verifies exactly five non-empty .pext files exist locally before calling any GitHub API.
    - Only creates a new Release when GET release returns HTTP 404; 401/403/500/network errors are rethrown.
    - Existing same-name release assets are deleted via GitHub API and re-uploaded (replaced, never skipped).
#>
[CmdletBinding()]
param(
    [string]$Token = $env:GH_TOKEN,
    [string]$Owner = 'ListenToAether',
    [string]$Repo = 'playnite-galgame-metadata',
    [string]$Tag = 'v1.0',
    [string]$Title,
    [string]$NotesFile,
    [string]$SpecFile,
    [string]$Version = '1.0',
    [string]$DistDir,
    [switch]$SkipPack,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
if (-not $DistDir) { $DistDir = Join-Path $root 'dist' }
if (-not $Title) { $Title = $Tag }
if (-not $NotesFile) {
    $candidateNotes = Join-Path $root ("docs\release-notes-" + $Tag.TrimStart('v', 'V') + ".md")
    if (Test-Path -LiteralPath $candidateNotes -PathType Leaf) {
        $NotesFile = $candidateNotes
    } else {
        $candidateNotes = Join-Path $root ("docs\release-notes-v" + $Version + ".md")
        if (Test-Path -LiteralPath $candidateNotes -PathType Leaf) { $NotesFile = $candidateNotes }
    }
}

# Always pack fresh .pext files unless explicitly skipped.
if (-not $SkipPack) {
    $packScript = Join-Path $PSScriptRoot 'pack.ps1'
    Write-Host "Running pack.ps1 to build fresh .pext packages..." -ForegroundColor Cyan
    & $packScript -DistDir $DistDir -Version $Version
    if ($LASTEXITCODE -ne 0) { throw "tools\pack.ps1 failed with exit code $LASTEXITCODE." }
}

# Validate local packages BEFORE touching the remote release.
$pextDir = Join-Path $DistDir 'pext'
$pext = @(Get-ChildItem -LiteralPath $pextDir -Filter '*.pext' -File -ErrorAction SilentlyContinue | Sort-Object Name)
if ($pext.Count -ne 5) {
    throw "Expected exactly 5 .pext files in $pextDir, found $($pext.Count). Run tools\pack.ps1 first or omit -SkipPack."
}
foreach ($f in $pext) {
    if ($f.Length -le 0) { throw "Package file is empty: $($f.FullName)" }
}

if ([string]::IsNullOrWhiteSpace($Token)) { throw 'No token: pass -Token or set $env:GH_TOKEN.' }

$encOwner = [Uri]::EscapeDataString($Owner)
$encRepo  = [Uri]::EscapeDataString($Repo)
$encTag   = [Uri]::EscapeDataString($Tag)

$api = "https://api.github.com/repos/$encOwner/$encRepo"
$headers = @{
    'Authorization'        = "Bearer $Token"
    'Accept'               = 'application/vnd.github+json'
    'X-GitHub-Api-Version' = '2022-11-28'
    'User-Agent'           = 'playnite-galgame-metadata-release-script'
}

function New-Release {
    $body = @{
        tag_name         = $Tag
        target_commitish = 'main'
        name             = $Title
        body             = ''
        draft            = $false
        prerelease       = $false
    }
    if ($NotesFile -and (Test-Path -LiteralPath $NotesFile -PathType Leaf)) {
        $body.body = [System.IO.File]::ReadAllText($NotesFile)
    }
    $json = $body | ConvertTo-Json -Depth 5
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
    return Invoke-RestMethod -Method Post -Uri "$api/releases" -Headers $headers -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 60
}

function Remove-Asset([long]$AssetId, [string]$AssetName) {
    $uri = "$api/releases/assets/$AssetId"
    try {
        Invoke-RestMethod -Method Delete -Uri $uri -Headers $headers -TimeoutSec 60 | Out-Null
    }
    catch {
        throw "Failed to delete existing release asset '$AssetName' (id $AssetId): $($_.Exception.Message)"
    }
    Write-Host "  deleted old asset: $AssetName (id $AssetId)" -ForegroundColor DarkYellow
}

function Upload-Asset([long]$ReleaseId, [string]$Path) {
    $name = Split-Path $Path -Leaf
    $uri = "https://uploads.github.com/repos/$encOwner/$encRepo/releases/$ReleaseId/assets?name=$([Uri]::EscapeDataString($name))"
    $data = [System.IO.File]::ReadAllBytes($Path)
    return Invoke-RestMethod -Method Post -Uri $uri -Headers $headers -Body $data -ContentType 'application/octet-stream' -TimeoutSec 300
}

# Reuse an existing release for the tag; only create on HTTP 404.
$release = $null
try {
    $release = Invoke-RestMethod -Method Get -Uri "$api/releases/tags/$encTag" -Headers $headers -TimeoutSec 60
    Write-Host "Release $Tag already exists (id $($release.id))." -ForegroundColor Yellow
}
catch {
    $statusCode = $null
    if ($_.Exception.Response -ne $null) {
        try { $statusCode = [int]$_.Exception.Response.StatusCode } catch { $statusCode = $null }
        if ($statusCode -eq $null -and $_.Exception.Response.PSObject.Properties['StatusCode']) {
            try { $statusCode = $_.Exception.Response.StatusCode.value__ } catch { }
        }
    }
    if ($statusCode -eq 404) {
        Write-Host "Release $Tag not found (HTTP 404). Creating release..." -ForegroundColor Cyan
        $release = New-Release
        Write-Host "Created release $Tag (id $($release.id))." -ForegroundColor Green
    } else {
        Write-Error "GET release '$Tag' failed (HTTP status: $statusCode). Not creating a new release on non-404 errors." -ErrorAction Continue
        throw
    }
}

foreach ($file in $pext) {
    $existing = @($release.assets | Where-Object { $_.name -eq $file.Name })
    foreach ($oldAsset in $existing) {
        Remove-Asset -AssetId ([long]$oldAsset.id) -AssetName $oldAsset.name
    }

    Write-Host "uploading $($file.Name) ($([math]::Round($file.Length / 1KB)) KB) ..." -ForegroundColor Cyan
    try {
        $asset = Upload-Asset $release.id $file.FullName
    } catch {
        throw "Failed to upload $($file.Name) to release $Tag after removing old asset(s): $($_.Exception.Message)"
    }
    Write-Host "  -> $($asset.browser_download_url)" -ForegroundColor Green
}

Write-Host ''
Write-Host "Release page: $($release.html_url)" -ForegroundColor Green
