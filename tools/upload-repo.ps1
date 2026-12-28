#requires -Version 5.1
<#
.SYNOPSIS
    Syncs a local folder tree to a GitHub repository branch using the Git Data API.
.DESCRIPTION
    Safety guardrails:
      - -DryRun lists added/modified/deleted files and returns without any write API calls.
      - Non-DryRun requires -Yes or interactive 'YES' confirmation (Read-Host) before deleting.
      - Refuses to run if local file count is 0 or remote tree is truncated.
      - Deleting >50% of remote files or >10 files requires typing repository full name or 'YES'.
      - Ignores .git, .tools, secrets, .env, build outputs, binaries (unless -IncludeBinaries) and .gitignore.
#>
[CmdletBinding()]
param(
    [string]$Owner = 'ListenToAether',
    [string]$Repo = 'playnite-galgame-metadata',
    [string]$Branch = 'main',
    [string]$SourceDir,
    [string]$Message = 'chore: sync latest plugin sources',
    [switch]$DryRun,
    [switch]$Yes,
    [switch]$IncludeBinaries
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# GitHub token comes from the environment only (never a plaintext command-line parameter);
# when a write operation is needed and GH_TOKEN is unset, it is prompted as a SecureString.
$Token = $env:GH_TOKEN

if (-not $SourceDir) {
    $SourceDir = Split-Path -Parent $PSScriptRoot
}
if (-not (Test-Path -LiteralPath $SourceDir -PathType Container)) {
    throw "SourceDir 不存在或不是目录：$SourceDir"
}
$SourceDir = (Resolve-Path -LiteralPath $SourceDir).ProviderPath.TrimEnd('\')

# ---------------------------------------------------------------------------
# .gitignore pattern compiler (supports comments, negation '!', 'dir/', '/root', '*', '?', '**').
# ---------------------------------------------------------------------------
function ConvertTo-GitIgnoreRule {
    param([string]$RawLine)
    if ($null -eq $RawLine) { return $null }
    $line = $RawLine.Trim()
    if ($line.Length -eq 0 -or $line.StartsWith('#')) { return $null }

    $negated = $false
    if ($line.StartsWith('!')) { $negated = $true; $line = $line.Substring(1).Trim() }
    elseif ($line.StartsWith('\#') -or $line.StartsWith('\!')) { $line = $line.Substring(1) }

    $dirOnly = $false
    if ($line.EndsWith('/')) {
        $dirOnly = $true
        $line = $line.TrimEnd('/')
    }
    if ($line.Length -eq 0) { return $null }

    $anchored = $false
    if ($line.StartsWith('/')) {
        $anchored = $true
        $line = $line.TrimStart('/')
    }
    elseif ($line.Contains('/')) {
        $anchored = $true
    }

    $p = $line.Replace('\**/', [string][char]4).Replace('**/', [string][char]4)
    $p = $p.Replace('**', [string][char]1).Replace('*', [string][char]2).Replace('?', [string][char]3)
    $escaped = [Regex]::Escape($p)
    $patternRegex = $escaped.Replace([string][char]4, '(?:.*/)?').Replace([string][char]1, '.*').Replace([string][char]2, '[^/]*').Replace([string][char]3, '[^/]')

    if ($anchored) {
        $regex = "^$patternRegex(/|$)"
    } else {
        $regex = "(^|/)$patternRegex(/|$)"
    }

    return [PSCustomObject]@{
        Regex    = $regex
        Negated  = $negated
        DirOnly  = $dirOnly
        Raw      = $line
    }
}

$gitIgnoreRules = @()
$gitIgnoreFile = Join-Path $SourceDir '.gitignore'
if (Test-Path -LiteralPath $gitIgnoreFile -PathType Leaf) {
    foreach ($raw in [System.IO.File]::ReadAllLines($gitIgnoreFile)) {
        $rule = ConvertTo-GitIgnoreRule $raw
        if ($null -ne $rule) { $gitIgnoreRules += $rule }
    }
}

function Test-UploadIgnored {
    param([string]$RelativePath)
    $rel = $RelativePath.Replace('\', '/').TrimStart('/')

    # Always ignored (sensitive, VCS internals, local tooling caches) regardless of -IncludeBinaries.
    if ($rel -match '(?i)(^|/)(\.git|\.tools|node_modules|\.vs|\.audit-tmp|backups)(/|$)') { return $true }
    if ($rel -match '(?i)(^|/)\.env(\.|$)') { return $true }
    if ($rel -match '(?i)(^|/)[^/]*(secret|credential)[^/]*$') { return $true }
    if ($rel -match '(?i)(^|/)(\.token.*|tokens?\.(txt|json|ini|cfg)|gh_token(\.txt)?|\.gh[-_]?token)$') { return $true }

    # Binary / build-output exclusions (bypassed only with explicit -IncludeBinaries).
    if (-not $IncludeBinaries) {
        if ($rel -match '(?i)^dist/') { return $true }
        if ($rel -match '(?i)^releases/') { return $true }
        if ($rel -match '(?i)^tools/(probe|harness|ui)/') { return $true }
        if ($rel -match '(?i)\.pdb$') { return $true }
    }

    # Respect .gitignore rules in order (later rules override earlier ones, supporting '!' negation).
    $ignoredByGit = $false
    foreach ($rule in $gitIgnoreRules) {
        if ($IncludeBinaries -and $rule.Raw -match '^(/?dist/?|/?releases/?|/?tools/(probe|harness|ui)/?|\*\.pdb)$') { continue }
        if ($rel -match $rule.Regex) { $ignoredByGit = (-not $rule.Negated) }
    }
    return $ignoredByGit
}

function Get-GitBlobSha([string]$path) {
    $content = [IO.File]::ReadAllBytes($path)
    $header = [Text.Encoding]::ASCII.GetBytes("blob $($content.Length)`0")
    $buffer = New-Object byte[] ($header.Length + $content.Length)
    [Array]::Copy($header, 0, $buffer, 0, $header.Length)
    [Array]::Copy($content, 0, $buffer, $header.Length, $content.Length)
    $sha1 = [Security.Cryptography.SHA1]::Create()
    try { $hash = $sha1.ComputeHash($buffer) } finally { $sha1.Dispose() }
    return ([BitConverter]::ToString($hash) -replace '-', '').ToLowerInvariant()
}

# ---------------------------------------------------------------------------
# 1. Enumerate local files (filtered).
# ---------------------------------------------------------------------------
$local = @{}
$skippedCount = 0
foreach ($file in (Get-ChildItem -LiteralPath $SourceDir -Recurse -File -Force -ErrorAction Stop)) {
    $rel = $file.FullName.Substring($SourceDir.Length + 1).Replace('\', '/')
    if (Test-UploadIgnored $rel) {
        $skippedCount++
        continue
    }
    $local[$rel] = Get-GitBlobSha $file.FullName
}

Write-Host ("Source directory : {0}" -f $SourceDir)
Write-Host ("Local files kept : {0} (filtered out: {1}; IncludeBinaries={2})" -f $local.Count, $skippedCount, [bool]$IncludeBinaries)

# Guardrail: NEVER wipe remote just because an empty/wrong local folder was passed.
if ($local.Count -eq 0) {
    throw "本地枚举到的可上传文件数为 0，已立即中止以防误删远端仓库全部内容！请检查 -SourceDir 是否传错目录或过滤规则过严。"
}

# ---------------------------------------------------------------------------
# 2. Read remote tree (read-only GET; allowed with or without token).
# ---------------------------------------------------------------------------
$encOwner = [Uri]::EscapeDataString($Owner)
$encRepo  = [Uri]::EscapeDataString($Repo)
$encBranch = [Uri]::EscapeDataString($Branch)

$headers = @{ 'User-Agent' = 'galgame-metadata-uploader'; Accept = 'application/vnd.github+json' }
if ($Token) { $headers['Authorization'] = "Bearer $Token" }
$api = "https://api.github.com/repos/$encOwner/$encRepo"

Write-Host "Reading remote tree of $Owner/$Repo@$Branch ..."
$ref = Invoke-RestMethod -Uri "$api/git/ref/heads/$encBranch" -Headers $headers -TimeoutSec 60
$baseCommitSha = $ref.object.sha
$baseCommit = Invoke-RestMethod -Uri "$api/git/commits/$baseCommitSha" -Headers $headers -TimeoutSec 60
$remoteTree = Invoke-RestMethod -Uri "$api/git/trees/$($baseCommitSha)?recursive=1" -Headers $headers -TimeoutSec 60

if ($remoteTree.truncated -eq $true) {
    throw "远端 Git Tree API 返回了截断（truncated=true）的文件树。为避免因远端列表不完整而误判删除，已中止同步。"
}

$remoteBlobs = @{}
foreach ($entry in ($remoteTree.tree | Where-Object { $_.type -eq 'blob' })) { $remoteBlobs[$entry.path] = $entry.sha }

$changed = @($local.Keys | Where-Object { -not $remoteBlobs.ContainsKey($_) -or $remoteBlobs[$_] -ne $local[$_] } | Sort-Object)
# Never delete the releases/ directory from the remote branch: those artifacts are distributed via GitHub
# Releases and must not be swept away just because the local checkout does not mirror them.
$removed = @($remoteBlobs.Keys | Where-Object { -not $local.ContainsKey($_) -and $_ -notmatch '^releases/' } | Sort-Object)

Write-Host ("local files: {0}, changed/new: {1}, to delete: {2}" -f $local.Count, $changed.Count, $removed.Count)
foreach ($path in $changed) { Write-Host "  update $path" }
foreach ($path in $removed) { Write-Host "  delete $path" -ForegroundColor Yellow }

# DryRun stops here: ZERO write API calls.
if ($DryRun) {
    Write-Host 'Dry run completed (-DryRun): no blobs, trees, commits or refs were created or modified.' -ForegroundColor Cyan
    return
}

if ($changed.Count -eq 0 -and $removed.Count -eq 0) { Write-Host 'Repository already up to date.'; return }

# ---------------------------------------------------------------------------
# 3. Safety confirmation before any write operation.
# ---------------------------------------------------------------------------
$remoteCount = $remoteBlobs.Count
$isMassDelete = ($removed.Count -gt 10)
if ($remoteCount -gt 0 -and ($removed.Count / [double]$remoteCount) -gt 0.5) { $isMassDelete = $true }

if (-not $Yes) {
    Write-Host ''
    Write-Host '================ UPLOAD / DELETE SUMMARY ================' -ForegroundColor Cyan
    Write-Host ("Target repository : {0}/{1} (branch: {2})" -f $Owner, $Repo, $Branch)
    Write-Host ("Files to add/update: {0}" -f $changed.Count)
    Write-Host ("Files to DELETE    : {0} (out of {1} remote files)" -f $removed.Count, $remoteCount)
    if ($removed.Count -gt 0) {
        $previewLimit = [Math]::Min($removed.Count, 50)
        Write-Host ("Deletion list (first {0} of {1}):" -f $previewLimit, $removed.Count) -ForegroundColor Yellow
        for ($i = 0; $i -lt $previewLimit; $i++) { Write-Host ("  - " + $removed[$i]) -ForegroundColor Yellow }
        if ($removed.Count -gt $previewLimit) { Write-Host ("  ... and {0} more files" -f ($removed.Count - $previewLimit)) -ForegroundColor Yellow }
    }
    Write-Host '========================================================'

    if ($isMassDelete) {
        Write-Host ("高危删除警告：将删除 {0} 个文件（超过 10 个或占远端文件数超过 50%）！" -f $removed.Count) -ForegroundColor Red
        $answer = Read-Host -Prompt ("确认继续请输入仓库全名 '{0}/{1}' 或大写 YES（其他任何输入都将中止）" -f $Owner, $Repo)
        if ($answer -cne 'YES' -and $answer -ne "$Owner/$Repo") {
            throw '高危删除未获确认（未输入仓库全名或 YES），已中止，远端未做任何修改。'
        }
    } elseif ($removed.Count -gt 0) {
        $answer = Read-Host -Prompt "执行删除前确认：请输入大写 YES 继续（其他输入中止）"
        if ($answer -cne 'YES') {
            throw '未输入 YES 确认删除，已中止，远端未做任何修改。'
        }
    } else {
        $answer = Read-Host -Prompt '本次没有删除文件，仅有新增/修改。请输入大写 YES 确认上传（其他输入中止）'
        if ($answer -cne 'YES') {
            throw '用户取消上传，远端未做任何修改。'
        }
    }
}

if (-not $Token) {
    $secure = Read-Host -Prompt '需要 GitHub Token 才能写入。请粘贴具有写权限的令牌（输入不显示），或设置环境变量 GH_TOKEN' -AsSecureString
    $Token = [System.Runtime.InteropServices.Marshal]::PtrToStringAuto([System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure))
}
if (-not $Token) { throw '未取得 GitHub Token，已中止。' }
$headers['Authorization'] = "Bearer $Token"

# ---------------------------------------------------------------------------
# 4. Perform Git Data API upload (blobs -> tree -> commit -> update ref).
# ---------------------------------------------------------------------------
$entries = New-Object System.Collections.ArrayList
foreach ($path in $changed) {
    $full = Join-Path $SourceDir ($path -replace '/', '\')
    $b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($full))
    $body = @{ content = $b64; encoding = 'base64' } | ConvertTo-Json -Compress
    $blob = Invoke-RestMethod -Uri "$api/git/blobs" -Method Post -Headers $headers -Body $body -ContentType 'application/json' -TimeoutSec 120
    [void]$entries.Add(@{ path = $path; mode = '100644'; type = 'blob'; sha = $blob.sha })
    Write-Host "  uploaded $path"
}
foreach ($path in $removed) {
    [void]$entries.Add(@{ path = $path; mode = '100644'; type = 'blob'; sha = $null })
}

$treeBody = @{ base_tree = $baseCommit.tree.sha; tree = $entries.ToArray() } | ConvertTo-Json -Depth 6 -Compress
$newTree = Invoke-RestMethod -Uri "$api/git/trees" -Method Post -Headers $headers -Body ([Text.Encoding]::UTF8.GetBytes($treeBody)) -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
$commitBody = @{ message = $Message; tree = $newTree.sha; parents = @($baseCommitSha) } | ConvertTo-Json -Depth 4 -Compress
$newCommit = Invoke-RestMethod -Uri "$api/git/commits" -Method Post -Headers $headers -Body ([Text.Encoding]::UTF8.GetBytes($commitBody)) -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
$refBody = @{ sha = $newCommit.sha; force = $false } | ConvertTo-Json -Compress
$updated = Invoke-RestMethod -Uri "$api/git/refs/heads/$encBranch" -Method Patch -Headers $headers -Body $refBody -ContentType 'application/json' -TimeoutSec 60
Write-Host ("Committed {0}: {1}" -f $updated.object.sha.Substring(0, 8), $Message) -ForegroundColor Green
