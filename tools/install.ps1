#requires -Version 5.1
<#
.SYNOPSIS
    Atomically installs the five Galgame metadata extensions into Playnite's Extensions folder.
.DESCRIPTION
    - -CheckOnly: validates that the 5 plugin folders with extension.yaml and Module DLL exist, then exits (0 on success, non-zero on failure).
    - Refuses to touch running Playnite unless -Force is explicitly passed (never kills Playnite).
    - Atomic update per plugin: copy to .staging-<Id>-<rand>, verify, rename old dir to .backup-<Id>-<ts>,
      rename staging to target; on any failure rolls back .backup and cleans staging.
    - Only installs the 5 known plugin Ids unless -IncludeOtherFolders is specified.
#>
[CmdletBinding()]
param(
    [string]$SourceDir,
    [string]$ExtensionsDir,
    [switch]$Force,
    [switch]$IncludeOtherFolders,
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'common-env.ps1')

if (-not $SourceDir) { $SourceDir = Join-Path $root 'dist' }
$explicitExtensionsDir = -not [string]::IsNullOrWhiteSpace($ExtensionsDir)
if (-not $ExtensionsDir) {
    if (-not $env:APPDATA) { throw '环境变量 APPDATA 未设置，请通过 -ExtensionsDir 显式指定 Playnite Extensions 目录。' }
    $ExtensionsDir = Join-Path $env:APPDATA 'Playnite\Extensions'
}

# ---------------------------------------------------------------------------
# 1. Source validation (runs BEFORE touching Playnite processes or Extensions).
# ---------------------------------------------------------------------------
if (-not (Test-Path -LiteralPath $SourceDir -PathType Container)) {
    throw "Nothing to install: source folder '$SourceDir' does not exist. Run tools\build.ps1 first."
}

$plugins = @(Get-GalgamePluginDefinitions)
$knownIds = @($plugins | ForEach-Object { $_.Id })
$installItems = @()
$problems = @()

function Read-SourcePluginItem([string]$FolderPath, [string]$ExpectedId, [string]$FallbackModule, [bool]$IsKnown) {
    if (-not (Test-Path -LiteralPath $FolderPath -PathType Container)) {
        $script:problems += "缺少插件目录：$FolderPath"
        return $null
    }
    $yamlPath = Join-Path $FolderPath 'extension.yaml'
    if (-not (Test-Path -LiteralPath $yamlPath -PathType Leaf) -or (Get-Item -LiteralPath $yamlPath).Length -eq 0) {
        $script:problems += "缺少或存在空文件 extension.yaml：$yamlPath"
        return $null
    }
    $manifest = Read-GalExtensionManifest $yamlPath
    $moduleName = $FallbackModule
    if ($manifest -and $manifest['Module']) { $moduleName = $manifest['Module'].Trim('"').Trim("'") }
    if ($moduleName -like '*\*' -or $moduleName -like '*/*' -or [string]::IsNullOrWhiteSpace($moduleName)) {
        $script:problems += "extension.yaml 中 Module 字段无效：$yamlPath ('$moduleName')"
        return $null
    }
    $dllPath = Join-Path $FolderPath $moduleName
    if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf) -or (Get-Item -LiteralPath $dllPath).Length -eq 0) {
        $script:problems += "缺少插件模块 DLL（或文件为空）：$dllPath"
        return $null
    }
    return [PSCustomObject]@{
        Id     = (Split-Path -Leaf $FolderPath)
        Dir    = $FolderPath
        Module = $moduleName
    }
}

foreach ($plugin in $plugins) {
    $dir = Join-Path $SourceDir $plugin.Id
    $item = Read-SourcePluginItem $dir $plugin.Id $plugin.Module $true
    if ($item) { $installItems += $item }
}

if ($IncludeOtherFolders) {
    foreach ($sub in (Get-ChildItem -LiteralPath $SourceDir -Directory -Force -ErrorAction Stop)) {
        if ($knownIds -contains $sub.Name) { continue }
        if ($sub.Name -in @('pext', 'repo')) { continue }
        if ($sub.Name -like '.build-tmp-*' -or $sub.Name -like '.staging-*' -or $sub.Name -like '.backup-*') { continue }
        $yamlPath = Join-Path $sub.FullName 'extension.yaml'
        if (-not (Test-Path -LiteralPath $yamlPath -PathType Leaf)) {
            Write-Host ("Skipping non-plugin folder (no extension.yaml): {0}" -f $sub.Name) -ForegroundColor DarkGray
            continue
        }
        $manifest = Read-GalExtensionManifest $yamlPath
        $fallbackModule = $sub.Name + '.dll'
        $item = Read-SourcePluginItem $sub.FullName $sub.Name $fallbackModule $false
        if ($item) { $installItems += $item }
    }
}

if ($problems.Count -gt 0) {
    throw ("Source validation failed ({0} problem(s)) under '{1}'. Nothing was modified and Playnite was not touched:`n  - {2}" -f `
        $problems.Count, $SourceDir, ($problems -join "`n  - "))
}

if ($CheckOnly) {
    Write-Host ("Source check passed: {0} plugin folder(s) verified with extension.yaml and Module DLL under {1}" -f $installItems.Count, $SourceDir) -ForegroundColor Green
    return
}

# ---------------------------------------------------------------------------
# 2. Process safety check (refuse when Playnite is running unless -Force).
# ---------------------------------------------------------------------------
$playniteProcs = @(Get-Process -Name 'Playnite.DesktopApp', 'Playnite.FullscreenApp' -ErrorAction SilentlyContinue)
if ($playniteProcs.Count -gt 0 -and -not $Force) {
    $pids = ($playniteProcs | ForEach-Object { "$($_.ProcessName)(PID $($_.Id))" }) -join ', '
    throw ("检测到 Playnite 正在运行：{0}。`n为避免 DLL 占用导致安装损坏或丢数据，本次未做任何修改，也不会强杀 Playnite。`n请先正常关闭 Playnite 后重试，或在确认允许覆盖运行时文件时显式加 -Force 参数（推荐使用 install-and-restart.cmd 自动优雅重启）。" -f $pids)
}

# ---------------------------------------------------------------------------
# 3. Target Extensions directory check / creation.
# ---------------------------------------------------------------------------
if (-not (Test-Path -LiteralPath $ExtensionsDir -PathType Container)) {
    if ($explicitExtensionsDir) {
        New-Item -ItemType Directory -Path $ExtensionsDir -Force | Out-Null
    } else {
        throw "Playnite extensions folder not found: $ExtensionsDir. 请确认 Playnite 已运行过，或通过 -ExtensionsDir 指定正确目录。"
    }
}
$ExtensionsDir = (Resolve-Path -LiteralPath $ExtensionsDir).ProviderPath

# ---------------------------------------------------------------------------
# 4. Atomic per-plugin installation with rollback.
# ---------------------------------------------------------------------------
$installedCount = 0
foreach ($item in $installItems) {
    $target  = Join-Path $ExtensionsDir $item.Id
    $staging = Join-Path $ExtensionsDir ('.staging-' + $item.Id + '-' + [guid]::NewGuid().ToString('N'))
    $stamp   = Get-Date -Format 'yyyyMMddHHmmss'
    $backup  = Join-Path $ExtensionsDir ('.backup-' + $item.Id + '-' + $stamp + '-' + ([guid]::NewGuid().ToString('N').Substring(0, 6)))
    $hadOld  = $false

    try {
        New-Item -ItemType Directory -Path $staging -Force | Out-Null
        Get-ChildItem -LiteralPath $item.Dir -Force | Copy-Item -Destination $staging -Recurse -Force

        $stagedYaml = Join-Path $staging 'extension.yaml'
        $stagedDll  = Join-Path $staging $item.Module
        if (-not (Test-Path -LiteralPath $stagedYaml -PathType Leaf) -or (Get-Item -LiteralPath $stagedYaml).Length -eq 0 -or
            -not (Test-Path -LiteralPath $stagedDll -PathType Leaf) -or (Get-Item -LiteralPath $stagedDll).Length -eq 0) {
            throw "Staging 校验失败：复制后 $staging 中 extension.yaml 或 $($item.Module) 缺失/为空。"
        }

        if (Test-Path -LiteralPath $target) {
            # Atomic rename of old directory (throws if target files are locked by another process).
            Move-Item -LiteralPath $target -Destination $backup -Force
            $hadOld = $true
        }

        Move-Item -LiteralPath $staging -Destination $target -Force

        if ($hadOld -and (Test-Path -LiteralPath $backup)) {
            Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
        }

        Write-Host ("Installed " + $item.Id) -ForegroundColor Green
        $installedCount++
    }
    catch {
        $originalMessage = $_.Exception.Message
        try {
            if ($hadOld -and (Test-Path -LiteralPath $backup -PathType Container)) {
                # Ground truth: the original folder still exists intact at $backup.
                # Whether or not the new staging was already renamed to $target, move any $target aside first.
                if (Test-Path -LiteralPath $target) {
                    $failedDir = Join-Path $ExtensionsDir ('.failed-' + $item.Id + '-' + [guid]::NewGuid().ToString('N'))
                    Move-Item -LiteralPath $target -Destination $failedDir -Force -ErrorAction Stop
                    Remove-Item -LiteralPath $failedDir -Recurse -Force -ErrorAction SilentlyContinue
                }
                Move-Item -LiteralPath $backup -Destination $target -Force -ErrorAction Stop
            } else {
                # Fresh install with no prior folder: remove any partial target that we placed there.
                if (-not $hadOld -and (Test-Path -LiteralPath $target -PathType Container)) {
                    Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction SilentlyContinue
                }
            }
        } catch {
            Write-Host ("回滚警告（{0}）：{1}。旧目录备份仍保留在：{2}（请手动将其改回原名）" -f $item.Id, $_.Exception.Message, $backup) -ForegroundColor Red
        }
        if (Test-Path -LiteralPath $staging) {
            Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
        }
        throw ("Atomic install failed for {0}: {1}. 旧插件目录已保持原样或已恢复，安装目录不会处于残缺状态。" -f $item.Id, $originalMessage)
    }
}

Write-Host ""
Write-Host ("Installed {0} extension(s) into {1}" -f $installedCount, $ExtensionsDir)
Write-Host "Restart Playnite so the new extensions are loaded." -ForegroundColor Yellow
