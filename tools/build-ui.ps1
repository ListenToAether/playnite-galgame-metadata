#requires -Version 5.1
<#
.SYNOPSIS
    Builds a small STA smoke test for the code-only WPF windows (settings view + manual picker).
#>
[CmdletBinding()]
param(
    [string]$OutputDir,
    [string]$CscPath,
    [string]$ReferenceDir,
    [string]$PlayniteDir,
    [string]$PlayniteSdk
)

$ErrorActionPreference = 'Stop'

$base = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'common-env.ps1')

if (-not $OutputDir) { $OutputDir = Join-Path $base 'tools\ui' }
if (-not (Test-Path -LiteralPath $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null }
$outDir = (Resolve-Path -LiteralPath $OutputDir).ProviderPath

$compiler = Get-CSharpCompiler -CscPath $CscPath -ProjectRoot $base
$sdkPath = Get-PlayniteSdkPath -PlayniteSdk $PlayniteSdk -PlayniteDir $PlayniteDir -ProjectRoot $base
$frameworkRefs = @(Get-FrameworkReferences -ReferenceDir $ReferenceDir)

Write-Host "Compiler ($($compiler.Kind)): $($compiler.ExePath) (/langversion:$($compiler.LangVersion))" -ForegroundColor Cyan
Write-Host "Playnite.SDK.dll: $sdkPath" -ForegroundColor Cyan
Write-Host "Output directory: $outDir" -ForegroundColor Cyan

$sources = @()
foreach ($name in @('Common.cs', 'MiniJson.cs', 'Sources.cs', 'PlayniteSupport.cs', 'Picker.cs', 'Strings.cs')) {
    $p = Join-Path $base ('src\Shared\' + $name)
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "Required shared source not found: $p" }
    $sources += $p
}
foreach ($site in @('Ymgal', 'Kungal', 'Hikarinagi', 'Shionlib', 'Touchgal')) {
    $siteDir = Join-Path $base "src\$site"
    $siteSources = @(Get-ChildItem -LiteralPath $siteDir -Filter '*Source.cs' -File -ErrorAction Stop | Select-Object -ExpandProperty FullName)
    if ($siteSources.Count -eq 0) { throw "No *Source.cs found in $siteDir" }
    $sources += $siteSources
}
$mainSource = Join-Path $base 'tools\UiSmoke.cs'
if (-not (Test-Path -LiteralPath $mainSource -PathType Leaf)) { throw "UiSmoke entry point not found: $mainSource" }
$sources += $mainSource

$out = Join-Path $outDir 'UiSmoke.exe'
$arguments = @($compiler.ArgumentsPrefix) + @(
    '/nologo', '/target:exe', '/platform:anycpu', '/nostdlib+',
    "/langversion:$($compiler.LangVersion)", '/optimize+',
    '/utf8output', "/out:$out"
)
foreach ($reference in $frameworkRefs) { $arguments += "/r:$reference" }
$arguments += "/r:$sdkPath"
$arguments += $sources

$result = Invoke-GalNative -FilePath $compiler.ExePath -Arguments $arguments -WorkingDirectory $base -TimeoutSec 300
if ($result.ExitCode -ne 0) {
    Write-Host $result.Output -ForegroundColor Red
    throw "UI smoke build failed (compiler exit code $($result.ExitCode))."
}
if ($result.Output) { Write-Host $result.Output -ForegroundColor DarkGray }
if (-not (Test-Path -LiteralPath $out -PathType Leaf)) { throw "Compiler reported success but output missing: $out" }

$destSdk = Join-Path $outDir 'Playnite.SDK.dll'
$sdkFull = (Resolve-Path -LiteralPath $sdkPath).ProviderPath
$destFull = [System.IO.Path]::GetFullPath($destSdk)
if ($sdkFull -ne $destFull) {
    Copy-Item -LiteralPath $sdkFull -Destination $destFull -Force
}

# Verify assembly can be loaded from bytes without locking output files.
$verifyAsm = [Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($out))
Write-Host "UI smoke built and verified (loadable): $out  [$($verifyAsm.FullName)]" -ForegroundColor Green
