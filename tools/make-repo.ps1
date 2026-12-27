#requires -Version 5.1
# Builds the repository source archive (default: dist\repo\playnite-galgame-metadata.zip).
# Supports custom -OutputPath and -StageDir so tests can run entirely in $env:TEMP.
[CmdletBinding()]
param(
    [string]$OutputPath,
    [string]$StageDir
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path -Parent $PSScriptRoot
$workspace = Split-Path -Parent $root

# Documentation sources live in the optional workspace research folder.
$research = Join-Path $workspace 'research'

if (-not $OutputPath) { $OutputPath = Join-Path $root 'dist\repo\playnite-galgame-metadata.zip' }

$useTempStage = $false
if (-not $StageDir) {
    $StageDir = Join-Path $env:TEMP ('galrepo-' + [guid]::NewGuid().ToString('N') + '\playnite-galgame-metadata')
    $useTempStage = $true
}
$stageParent = Split-Path -Parent $StageDir
$stage = Join-Path $stageParent 'playnite-galgame-metadata'

try {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    New-Item -ItemType Directory -Path $stage -Force | Out-Null

    Copy-Item -LiteralPath (Join-Path $root 'src') -Destination (Join-Path $stage 'src') -Recurse -Force
    foreach ($docName in @('README.md', 'README.en.md', 'LICENSE', '.gitignore')) {
        $docPath = Join-Path $root $docName
        if (Test-Path -LiteralPath $docPath -PathType Leaf) { Copy-Item -LiteralPath $docPath -Destination $stage -Force }
    }

    $tools = Join-Path $stage 'tools'
    New-Item -ItemType Directory -Path $tools -Force | Out-Null
    $toolFiles = @(
        'common-env.ps1', 'build.ps1', 'install.ps1', 'install-and-restart.cmd', 'pack.ps1',
        'build-harness.ps1', 'build-probe.ps1', 'build-ui.ps1',
        'test-i18n.ps1', 'test-settings-view.ps1',
        'Harness.cs', 'Probe.cs', 'UiSmoke.cs',
        'make-repo.ps1', 'make-release.ps1', 'make-icons.ps1',
        'upload-repo.ps1', 'clean-repo.ps1', 'clean-repo.cmd'
    )
    foreach ($name in $toolFiles) {
        $source = Join-Path $root ('tools\' + $name)
        if (Test-Path -LiteralPath $source -PathType Leaf) { Copy-Item -LiteralPath $source -Destination $tools -Force }
    }
    $testsSource = Join-Path $root 'tools\tests'
    if (Test-Path -LiteralPath $testsSource -PathType Container) {
        Copy-Item -LiteralPath $testsSource -Destination (Join-Path $tools 'tests') -Recurse -Force
    }

    $docs = Join-Path $stage 'docs'
    New-Item -ItemType Directory -Path $docs -Force | Out-Null
    $localDocs = Join-Path $root 'docs'
    if (Test-Path -LiteralPath $localDocs -PathType Container) {
        Get-ChildItem -LiteralPath $localDocs -File | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $docs -Force }
    }
    foreach ($name in @('shionlib.md', 'touchgal.md')) {
        $source = Join-Path $research $name
        if ((Test-Path -LiteralPath $source -PathType Leaf) -and -not (Test-Path -LiteralPath (Join-Path $docs $name))) {
            Copy-Item -LiteralPath $source -Destination $docs -Force
        }
    }
    foreach ($shotName in @('picker-dark.png', 'picker-dark-hikarinagi.png', 'picker-dark-kungal.png')) {
        $fromTools = Join-Path $root ('tools\ui\' + $shotName)
        if ((Test-Path -LiteralPath $fromTools -PathType Leaf) -and -not (Test-Path -LiteralPath (Join-Path $docs $shotName))) {
            Copy-Item -LiteralPath $fromTools -Destination $docs -Force
        }
    }

    $releases = Join-Path $stage 'releases'
    New-Item -ItemType Directory -Path $releases -Force | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $root 'dist\pext') -Filter '*.pext' -File -ErrorAction SilentlyContinue |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $releases -Force }

    # Official addon database manifests (addons/metadata) and installer manifests (manifests).
    foreach ($dirName in @('addons', 'manifests')) {
        $src = Join-Path $root $dirName
        if (Test-Path -LiteralPath $src -PathType Container) {
            Copy-Item -LiteralPath $src -Destination (Join-Path $stage $dirName) -Recurse -Force
        }
    }

    # Site icons used by build.ps1.
    $iconsSource = Join-Path $root 'assets\icons'
    if (Test-Path -LiteralPath $iconsSource -PathType Container) {
        $iconsTarget = Join-Path $stage 'assets\icons'
        New-Item -ItemType Directory -Path $iconsTarget -Force | Out-Null
        Get-ChildItem -LiteralPath $iconsSource -Filter '*.png' -File | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $iconsTarget -Force }
    }

    $targetDir = Split-Path -Parent $OutputPath
    if ($targetDir -and -not (Test-Path -LiteralPath $targetDir)) {
        New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    }
    if (Test-Path -LiteralPath $OutputPath) { Remove-Item -LiteralPath $OutputPath -Force }

    # Write entries explicitly with forward-slash '/' relative paths so the archive extracts into
    # a proper folder tree on Linux and macOS as well as Windows (ZipFile.CreateFromDirectory on
    # .NET Framework writes backslashes which break non-Windows extractors).
    Add-Type -AssemblyName System.IO.Compression
    $archiveStream = [System.IO.File]::Open($OutputPath, [System.IO.FileMode]::Create)
    try {
        $archive = New-Object System.IO.Compression.ZipArchive($archiveStream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            $stageRootFull = (Resolve-Path -LiteralPath $stage).Path.TrimEnd('\') + '\'
            $files = Get-ChildItem -LiteralPath $stage -Recurse -File | Sort-Object FullName
            foreach ($file in $files) {
                $rel = $file.FullName.Substring($stageRootFull.Length).Replace('\', '/')
                $entryName = 'playnite-galgame-metadata/' + $rel
                $entry = $archive.CreateEntry($entryName, [System.IO.Compression.CompressionLevel]::Optimal)
                $inStream = [System.IO.File]::OpenRead($file.FullName)
                try {
                    $outStream = $entry.Open()
                    try { $inStream.CopyTo($outStream) } finally { $outStream.Dispose() }
                }
                finally {
                    $inStream.Dispose()
                }
            }
        }
        finally {
            $archive.Dispose()
        }
    }
    finally {
        $archiveStream.Dispose()
    }

    $zip = [System.IO.Compression.ZipFile]::OpenRead($OutputPath)
    try {
        Write-Host ('zipped {0} entries -> {1} ({2:N0} bytes)' -f $zip.Entries.Count, $OutputPath, (Get-Item -LiteralPath $OutputPath).Length) -ForegroundColor Green
    }
    finally {
        $zip.Dispose()
    }
}
finally {
    if (Test-Path -LiteralPath $stageParent -ErrorAction SilentlyContinue) {
        $leaf = Split-Path -Leaf $stageParent
        if ($leaf -like 'galrepo-*') {
            Remove-Item -LiteralPath $stageParent -Recurse -Force -ErrorAction SilentlyContinue
        } elseif ($useTempStage) {
            Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
