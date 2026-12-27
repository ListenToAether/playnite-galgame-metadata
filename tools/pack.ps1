#requires -Version 5.1
<#
.SYNOPSIS
    Packs the five built extensions into .pext packages inside <DistDir>\pext.
.DESCRIPTION
    - Verifies all five fixed plugin directories, extension.yaml, icon.png and Module DLL exist.
    - Optionally verifies extension.yaml Version matches -Version (pass -Version $null or '' to skip).
    - Removes old *.pext files first, then creates exactly five fresh .pext zip archives.
    - Archives contain ONLY extension.yaml, icon.png and <Module>.dll (never .pdb files).
#>
[CmdletBinding()]
param(
    [string]$DistDir,
    [string]$Version = '1.0'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'common-env.ps1')

if (-not $DistDir) { $DistDir = Join-Path $root 'dist' }

if (-not (Test-Path -LiteralPath $DistDir -PathType Container)) {
    throw "DistDir 不存在：$DistDir。请先运行 tools\build.ps1 生成产物。"
}

$checkVersion = ($null -ne $Version -and -not [string]::IsNullOrWhiteSpace($Version))
$plugins = @(Get-GalgamePluginDefinitions)
$problems = @()
$items = @()

foreach ($plugin in $plugins) {
    $dir = Join-Path $DistDir $plugin.Id
    if (-not (Test-Path -LiteralPath $dir -PathType Container)) {
        $problems += "缺少插件目录：$dir"
        continue
    }
    $yamlPath = Join-Path $dir 'extension.yaml'
    if (-not (Test-Path -LiteralPath $yamlPath -PathType Leaf)) {
        $problems += "缺少 extension.yaml：$yamlPath"
        continue
    }
    $manifest = Read-GalExtensionManifest $yamlPath
    $moduleName = $plugin.Module
    if ($manifest -and $manifest['Module']) { $moduleName = $manifest['Module'] }

    $dllPath  = Join-Path $dir $moduleName
    $iconPath = Join-Path $dir 'icon.png'

    if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf) -or (Get-Item -LiteralPath $dllPath).Length -eq 0) {
        $problems += "缺少插件模块 DLL（或文件为空）：$dllPath"
    }
    if (-not (Test-Path -LiteralPath $iconPath -PathType Leaf) -or (Get-Item -LiteralPath $iconPath).Length -eq 0) {
        $problems += "缺少图标文件（或文件为空）：$iconPath"
    }
    if ($checkVersion) {
        $actualVersion = $null
        if ($manifest -and $manifest.ContainsKey('Version')) { $actualVersion = $manifest['Version'].Trim('"').Trim("'") }
        if ($actualVersion -ne $Version.Trim()) {
            $problems += "版本不一致：$yamlPath 中 Version='$actualVersion'，期望 '$Version'。请用匹配的 -Version 打包或先重新构建。"
        }
    }

    $items += [PSCustomObject]@{
        Id         = $plugin.Id
        Dir        = $dir
        Module     = $moduleName
        Manifest   = $yamlPath
        Dll        = $dllPath
        Icon       = $iconPath
    }
}

if ($problems.Count -gt 0) {
    throw ("打包前置校验失败，已拒绝生成残缺的 .pext 包（共 {0} 个问题）：`n  - {1}" -f $problems.Count, ($problems -join "`n  - "))
}

$pextDir = Join-Path $DistDir 'pext'
if (-not (Test-Path -LiteralPath $pextDir)) {
    New-Item -ItemType Directory -Path $pextDir -Force | Out-Null
}

# Clean old .pext files only (leave unrelated files in pext\ alone).
$oldPexts = @(Get-ChildItem -LiteralPath $pextDir -Filter '*.pext' -File -ErrorAction SilentlyContinue)
foreach ($old in $oldPexts) {
    Remove-Item -LiteralPath $old.FullName -Force
}

# Create fresh archives containing exactly the three required files.
foreach ($item in $items) {
    $target = Join-Path $pextDir ($item.Id + '.pext')
    $zip = [System.IO.Compression.ZipFile]::Open($target, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $item.Manifest, 'extension.yaml', [System.IO.Compression.CompressionLevel]::Optimal)
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $item.Icon, 'icon.png', [System.IO.Compression.CompressionLevel]::Optimal)
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $item.Dll, $item.Module, [System.IO.Compression.CompressionLevel]::Optimal)
    }
    finally {
        $zip.Dispose()
    }
    Write-Host ("Packed " + $item.Id + '.pext') -ForegroundColor Green
}

# Post-pack verification: exactly 5 non-empty .pext files, each valid and free of .pdb.
$generated = @(Get-ChildItem -LiteralPath $pextDir -Filter '*.pext' -File | Sort-Object Name)
if ($generated.Count -ne $plugins.Count) {
    throw "打包数量不正确：期望 $($plugins.Count) 个 .pext，实际在 $pextDir 找到 $($generated.Count) 个。"
}

foreach ($item in $items) {
    $target = Join-Path $pextDir ($item.Id + '.pext')
    if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { throw "缺少生成的 .pext：$target" }
    if ((Get-Item -LiteralPath $target).Length -le 0) { throw "生成的 .pext 为空文件：$target" }

    $archive = [System.IO.Compression.ZipFile]::OpenRead($target)
    try {
        $names = @($archive.Entries | ForEach-Object { $_.FullName })
        foreach ($requiredEntry in @('extension.yaml', 'icon.png', $item.Module)) {
            if ($names -notcontains $requiredEntry) { throw "包 $target 内缺少条目：$requiredEntry" }
        }
        if (@($names | Where-Object { $_ -like '*.pdb' }).Count -gt 0) { throw "包 $target 内不应包含 .pdb 文件。" }
    }
    finally {
        $archive.Dispose()
    }
}

Write-Host ""
Write-Host ("Packed {0} add-on file(s) into {1}" -f $generated.Count, $pextDir)
Write-Host "In Playnite: Main menu > Add-ons > Install add-on from file (or drag the .pext onto the window)." -ForegroundColor Yellow
