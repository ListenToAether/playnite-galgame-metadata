#requires -Version 5.1
<#
.SYNOPSIS
    Builds the five Playnite metadata extensions atomically into -OutputRoot (default: .\dist).
.DESCRIPTION
    - Auto-detects C# compiler (Roslyn -> .NET SDK Roslyn -> inbox .NET Framework C# 5 csc.exe).
    - Auto-detects Playnite.SDK.dll and .NET Framework reference assemblies via common-env.ps1.
    - Compiles into a staging directory first; only when all five plugins compile successfully
      are they moved into -OutputRoot\<ExtensionId>. Never leaves half-built plugin folders.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$PlayniteDir,
    [string]$PlayniteSdk,
    [string]$CscPath,
    [string]$OutputRoot,
    [string]$Version = '1.1'
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'common-env.ps1')

if (-not $OutputRoot) { $OutputRoot = Join-Path $root 'dist' }
$src = Join-Path $root 'src'

$fullVersion = ConvertTo-GalAssemblyVersion $Version
Write-Host "Version: $Version (assembly version $fullVersion)" -ForegroundColor Cyan

$compiler = Get-CSharpCompiler -CscPath $CscPath -ProjectRoot $root
$sdkPath = Get-PlayniteSdkPath -PlayniteSdk $PlayniteSdk -PlayniteDir $PlayniteDir -ProjectRoot $root
$frameworkRefs = @(Get-FrameworkReferences)

Write-Host "Compiler ($($compiler.Kind)): $($compiler.ExePath)" -ForegroundColor Cyan
Write-Host "LangVersion: /langversion:$($compiler.LangVersion)" -ForegroundColor Cyan
Write-Host "Playnite.SDK.dll: $sdkPath" -ForegroundColor Cyan
Write-Host "Framework references: $($frameworkRefs.Count) assemblies" -ForegroundColor Cyan

# Ensure reference assemblies and source directories exist before touching output.
foreach ($ref in $frameworkRefs) {
    if (-not (Test-Path -LiteralPath $ref -PathType Leaf)) { throw "Missing framework reference: $ref" }
}
if (-not (Test-Path -LiteralPath (Join-Path $src 'Shared') -PathType Container)) {
    throw "Shared source directory not found: $(Join-Path $src 'Shared')"
}

$optimizeArg = '/optimize+'
if ($Configuration -eq 'Debug') { $optimizeArg = '/optimize-' }

function New-Icon([string]$path, [string]$color, [string]$letters)
{
    Add-Type -AssemblyName System.Drawing
    $bmp = New-Object System.Drawing.Bitmap 128, 128
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.Clear([System.Drawing.Color]::FromArgb(255, 30, 30, 36))
        $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($color))
        try { $g.FillEllipse($brush, 6, 6, 116, 116) } finally { $brush.Dispose() }
        $font = New-Object System.Drawing.Font('Segoe UI', 42, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
        try {
            $fmt = New-Object System.Drawing.StringFormat
            $fmt.Alignment = [System.Drawing.StringAlignment]::Center
            $fmt.LineAlignment = [System.Drawing.StringAlignment]::Center
            $rect = New-Object System.Drawing.RectangleF 0, 0, 128, 128
            $g.DrawString($letters, $font, [System.Drawing.Brushes]::White, $rect, $fmt)
        } finally { $font.Dispose() }
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $g.Dispose()
        $bmp.Dispose()
    }
}

if (-not (Test-Path -LiteralPath $OutputRoot)) {
    New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null
}
$OutputRoot = (Resolve-Path -LiteralPath $OutputRoot).ProviderPath

# Same-volume staging directory guarantees atomic Move-Item renames.
$workRoot = Join-Path $OutputRoot ('.build-tmp-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workRoot -Force | Out-Null

$plugins = @(Get-GalgamePluginDefinitions)
$sharedSources = @(Get-ChildItem -LiteralPath (Join-Path $src 'Shared') -Filter '*.cs' -File | Select-Object -ExpandProperty FullName)

$failed = @()
$succeeded = @()

try {
    foreach ($plugin in $plugins)
    {
        $stageDir = Join-Path $workRoot $plugin.Id
        $objDir   = Join-Path $workRoot ("obj-" + $plugin.Assembly)
        New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
        New-Item -ItemType Directory -Path $objDir -Force | Out-Null

        $dll = Join-Path $stageDir $plugin.Module

        $siteDir = Join-Path $src $plugin.Folder
        if (-not (Test-Path -LiteralPath $siteDir -PathType Container)) {
            $failed += "$($plugin.Assembly): missing source directory $siteDir"
            continue
        }
        $siteSources = @(Get-ChildItem -LiteralPath $siteDir -Filter '*.cs' -File | Select-Object -ExpandProperty FullName)
        if ($siteSources.Count -eq 0) {
            $failed += "$($plugin.Assembly): no .cs files found in $siteDir"
            continue
        }

        # Generate version metadata in a temporary input folder (never inside src\).
        $asmInfoPath = Join-Path $objDir 'AssemblyInfo.cs'
        $hasVersionAttrs = @($sharedSources + $siteSources | Where-Object { (Split-Path -Leaf $_) -eq 'AssemblyInfo.cs' }).Count -gt 0
        if (-not $hasVersionAttrs) {
            $asmInfoText = @"
using System.Reflection;
[assembly: AssemblyVersion("$fullVersion")]
[assembly: AssemblyFileVersion("$fullVersion")]

"@
            [System.IO.File]::WriteAllText($asmInfoPath, $asmInfoText, (New-Object System.Text.UTF8Encoding($false)))
        }

        # Put ArgumentsPrefix right after exe path, before csc flags.
        $allArgs = @()
        $allArgs += @($compiler.ArgumentsPrefix)
        $allArgs += @(
            '/nologo',
            '/target:library',
            '/platform:anycpu',
            '/nostdlib+',
            "/langversion:$($compiler.LangVersion)",
            $optimizeArg,
            '/utf8output',
            "/out:$dll"
        )
        foreach ($reference in $frameworkRefs) { $allArgs += "/r:$reference" }
        $allArgs += "/r:$sdkPath"
        $allArgs += $sharedSources
        $allArgs += $siteSources
        if (-not $hasVersionAttrs) { $allArgs += $asmInfoPath }

        Write-Host "Building $($plugin.Module) -> $($plugin.Id) ..." -ForegroundColor Cyan
        try {
            $result = Invoke-GalNative -FilePath $compiler.ExePath -Arguments $allArgs -WorkingDirectory $root -TimeoutSec 300
            if ($result.ExitCode -ne 0) {
                $failed += "$($plugin.Assembly)`n$($result.Output)"
                Write-Host ($result.Output) -ForegroundColor Red
                continue
            }
            if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
                $failed += "$($plugin.Assembly): compiler exited 0 but DLL was not produced: $dll"
                continue
            }
        } catch {
            $failed += "$($plugin.Assembly): $($_.Exception.Message)"
            Write-Host "Compile invocation failed for $($plugin.Assembly): $($_.Exception.Message)" -ForegroundColor Red
            continue
        }

        if ($result.Output) { Write-Host $result.Output -ForegroundColor DarkGray }

        # Only after successful compilation: copy icon and write extension.yaml.
        $siteIcon = Join-Path (Join-Path $root 'assets\icons') "$($plugin.Folder).png"
        $iconOut  = Join-Path $stageDir 'icon.png'
        if (Test-Path -LiteralPath $siteIcon -PathType Leaf) {
            Copy-Item -LiteralPath $siteIcon -Destination $iconOut -Force
        } else {
            New-Icon $iconOut $plugin.Color $plugin.Letters
        }

        $yamlLines = @(
            "Id: $($plugin.Id)",
            "Name: $($plugin.Name)",
            "Author: $($plugin.Author)",
            "Version: $Version",
            "Module: $($plugin.Module)",
            "Type: $($plugin.Type)",
            "Icon: $($plugin.Icon)",
            'Links:',
            '  - Name: Data source',
            "    Url: $($plugin.Url)"
        )
        $yaml = ($yamlLines -join "`r`n") + "`r`n"
        [System.IO.File]::WriteAllText((Join-Path $stageDir 'extension.yaml'), $yaml, (New-Object System.Text.UTF8Encoding($false)))

        $succeeded += $plugin
    }

    if ($failed.Count -gt 0) {
        throw ("Build failed for {0} of {1} plugin(s). Existing folders in '{2}' were left untouched.`n`n{3}" -f `
            $failed.Count, $plugins.Count, $OutputRoot, ($failed -join "`n`n"))
    }

    # Atomically publish staged plugin folders into $OutputRoot\<Id>.
    foreach ($plugin in $succeeded) {
        $stageDir = Join-Path $workRoot $plugin.Id
        $finalDir = Join-Path $OutputRoot $plugin.Id
        $oldDir   = Join-Path $workRoot ('previous-' + $plugin.Id)
        $movedOld = $false
        try {
            if (Test-Path -LiteralPath $finalDir) {
                Move-Item -LiteralPath $finalDir -Destination $oldDir -Force
                $movedOld = $true
            }
            Move-Item -LiteralPath $stageDir -Destination $finalDir -Force
        } catch {
            if ($movedOld -and (Test-Path -LiteralPath $oldDir) -and -not (Test-Path -LiteralPath $finalDir)) {
                Move-Item -LiteralPath $oldDir -Destination $finalDir -Force -ErrorAction SilentlyContinue
            }
            throw "Failed to publish $($plugin.Id) to ${OutputRoot}: $($_.Exception.Message)"
        }
    }

    Write-Host ''
    Write-Host "All $($plugins.Count) extensions built successfully into: $OutputRoot" -ForegroundColor Green
    foreach ($plugin in $succeeded) {
        $dllPath = Join-Path $OutputRoot (Join-Path $plugin.Id $plugin.Module)
        $asmName = [System.Reflection.AssemblyName]::GetAssemblyName($dllPath)
        $fvi     = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dllPath)
        Write-Host ("  {0}  |  AssemblyVersion={1}  FileVersion={2}  ({3:N0} bytes)" -f $dllPath, $asmName.Version, $fvi.FileVersion, (Get-Item -LiteralPath $dllPath).Length)
    }
}
finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
