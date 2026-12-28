#requires -Version 5.1
<#
.SYNOPSIS
    Safely previews or cleans stray files in the GitHub repository root.
.DESCRIPTION
    Safe by default:
      - Default (no flags): ONLY REPORTS unexpected root files and returns without deleting anything.
      - -DryRun: previews explicit -Paths or -PruneRootFiles deletion list without deleting.
      - Real deletion requires -Paths @('...') or -PruneRootFiles AND interactive 'YES' confirmation
        (unless -Yes is explicitly passed for non-interactive automation).
      - Never silently deletes unknown root files or whitelisted files.
#>
[CmdletBinding()]
param(
    [string]$Owner = 'ListenToAether',
    [string]$Repo  = 'playnite-galgame-metadata',
    [string]$Branch = 'main',
    [string[]]$Paths,
    [switch]$PruneRootFiles,
    [switch]$DryRun,
    [switch]$Yes
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# GitHub token comes from the environment only (never a plaintext command-line parameter);
# when absent and a write operation is needed, it is prompted as a SecureString below.
$Token = $env:GH_TOKEN

$encOwner  = [Uri]::EscapeDataString($Owner)
$encRepo   = [Uri]::EscapeDataString($Repo)
$encBranch = [Uri]::EscapeDataString($Branch)
$api = "https://api.github.com/repos/$encOwner/$encRepo"

$headers = @{
    'User-Agent' = 'galgame-metadata-cleanup'
    'Accept'     = 'application/vnd.github+json'
}
if ($Token) { $headers['Authorization'] = "Bearer $Token" }

# Expanded whitelist: documentation, licenses, repo metadata and common root config files.
$exactWhitelist = @(
    '.gitignore', '.gitattributes', '.editorconfig', '.gitmodules',
    'LICENSE', 'LICENSE.md', 'LICENSE.txt',
    'README.md', 'README.en.md', 'CHANGELOG.md', 'CONTRIBUTING.md',
    'CODE_OF_CONDUCT.md', 'SECURITY.md', 'SUPPORT.md',
    'package.json', 'package-lock.json', 'Directory.Build.props', 'Directory.Build.targets'
)
$patternWhitelist = @('*.yml', '*.yaml')

function Test-IsWhitelistedRootFile([string]$name) {
    if ($exactWhitelist -contains $name) { return $true }
    foreach ($pat in $patternWhitelist) {
        if ($name -like $pat) { return $true }
    }
    return $false
}

Write-Host '正在读取远端仓库文件列表（只读操作）...' -ForegroundColor Cyan
$tree = Invoke-RestMethod -Uri "$api/git/trees/$encBranch`?recursive=1" -Headers $headers -TimeoutSec 60
if ($tree.truncated -eq $true) {
    throw '远端文件树返回被截断（truncated=true），为避免误报已中止。'
}

$rootFiles = @($tree.tree | Where-Object { $_.type -eq 'blob' -and $_.path -notmatch '/' })
$allBlobs  = @{}
foreach ($entry in ($tree.tree | Where-Object { $_.type -eq 'blob' })) { $allBlobs[$entry.path] = $true }

$stray = @($rootFiles | Where-Object { -not (Test-IsWhitelistedRootFile $_.path) } | Select-Object -ExpandProperty path | Sort-Object)
Write-Host ("仓库根目录共有 {0} 个文件，其中 {1} 个不在常见白名单内。" -f $rootFiles.Count, $stray.Count) -ForegroundColor Yellow
if ($stray.Count -gt 0) {
    Write-Host '根目录非白名单文件（仅报告，默认不删除）：'
    foreach ($p in $stray) { Write-Host "  $p" }
}

$targetSet = @{}
if ($Paths -and $Paths.Count -gt 0) {
    foreach ($rawPath in $Paths) {
        if ([string]::IsNullOrWhiteSpace($rawPath)) { continue }
        $norm = $rawPath.Trim().Replace('\', '/').TrimStart('/')
        if ($norm.Contains('..') -or $norm.EndsWith('/')) {
            throw "非法的清理路径（不允许 '..' 或目录路径）：$rawPath"
        }
        if (-not $allBlobs.ContainsKey($norm)) {
            Write-Host ("跳过（远端不存在该文件）：{0}" -f $norm) -ForegroundColor DarkGray
            continue
        }
        if (Test-IsWhitelistedRootFile $norm -and $norm -notmatch '/') {
            Write-Host ("注意：'{0}' 属于白名单根文件，因通过 -Paths 显式指定而列入候选（仍需确认）。" -f $norm) -ForegroundColor DarkYellow
        }
        $targetSet[$norm] = $true
    }
}

if ($PruneRootFiles) {
    foreach ($p in $stray) { $targetSet[$p] = $true }
}

$targets = @($targetSet.Keys | Sort-Object)

if (-not $Paths -and -not $PruneRootFiles) {
    Write-Host ''
    Write-Host '当前为默认安全报告模式：没有删除任何文件。' -ForegroundColor Green
    Write-Host '如需真正清理，请显式指定删除范围：' -ForegroundColor Cyan
    Write-Host "  powershell -ExecutionPolicy Bypass -File .\tools\clean-repo.ps1 -Paths @('path/to/file')"
    Write-Host "  powershell -ExecutionPolicy Bypass -File .\tools\clean-repo.ps1 -PruneRootFiles -DryRun   # 预览根目录清理"
    Write-Host "  powershell -ExecutionPolicy Bypass -File .\tools\clean-repo.ps1 -PruneRootFiles           # 交互输入 YES 后执行"
    return
}

Write-Host ''
Write-Host ("计划删除的远端路径共 {0} 个：" -f $targets.Count) -ForegroundColor Yellow
foreach ($path in $targets) { Write-Host "  - $path" -ForegroundColor Yellow }

if ($targets.Count -eq 0) {
    Write-Host '没有匹配到需要删除的远端文件。' -ForegroundColor Green
    return
}

if ($DryRun) {
    Write-Host ("DryRun 预览模式：未删除任何文件。去掉 -DryRun 并输入 YES（或加 -Yes）才会真正删除以上 {0} 个文件。" -f $targets.Count) -ForegroundColor Cyan
    return
}

if (-not $Yes) {
    Write-Host ''
    $answer = Read-Host -Prompt ("确认从仓库 {0}/{1} 分支 {2} 删除以上 {3} 个文件？请输入大写 YES 执行删除，其他任意输入中止" -f $Owner, $Repo, $Branch, $targets.Count)
    if ($answer -cne 'YES') {
        throw "未输入大写 YES 确认，已中止，远端未删除任何文件（原计划删除 $($targets.Count) 个文件）。"
    }
}

if (-not $Token) {
    $secure = Read-Host -Prompt '请粘贴具有 Contents 写权限的 GitHub 令牌，然后按回车（输入不显示）' -AsSecureString
    $Token = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure))
}
if (-not $Token) { throw '没有拿到令牌，已退出。' }
$headers['Authorization'] = "Bearer $Token"

Write-Host '正在提交删除（一次提交）...' -ForegroundColor Cyan
$ref = Invoke-RestMethod -Uri "$api/git/ref/heads/$encBranch" -Headers $headers -TimeoutSec 60
$headSha = $ref.object.sha
$headCommit = Invoke-RestMethod -Uri "$api/git/commits/$headSha" -Headers $headers -TimeoutSec 60
$baseTree = $headCommit.tree.sha

$entries = @()
foreach ($path in $targets) {
    $entries += @{ path = $path; mode = '100644'; type = 'blob'; sha = $null }
}
$treeBody = @{ base_tree = $baseTree; tree = $entries } | ConvertTo-Json -Depth 6 -Compress
$newTree = Invoke-RestMethod -Uri "$api/git/trees" -Method Post -Headers $headers -Body ([Text.Encoding]::UTF8.GetBytes($treeBody)) -ContentType 'application/json; charset=utf-8' -TimeoutSec 60

$commitBody = @{
    message = ('chore: remove {0} specified stray file(s) from repository' -f $targets.Count)
    tree    = $newTree.sha
    parents = @($headSha)
} | ConvertTo-Json -Depth 6 -Compress
$newCommit = Invoke-RestMethod -Uri "$api/git/commits" -Method Post -Headers $headers -Body ([Text.Encoding]::UTF8.GetBytes($commitBody)) -ContentType 'application/json; charset=utf-8' -TimeoutSec 60

$refBody = @{ sha = $newCommit.sha; force = $false } | ConvertTo-Json -Compress
Invoke-RestMethod -Uri "$api/git/refs/heads/$encBranch" -Method Patch -Headers $headers -Body $refBody -ContentType 'application/json' -TimeoutSec 60 | Out-Null

Write-Host ''
Write-Host ("清理完成：一次提交删除了 {0} 个明确指定的文件。" -f $targets.Count) -ForegroundColor Green
Write-Host ("提交号：{0}" -f $newCommit.sha)
