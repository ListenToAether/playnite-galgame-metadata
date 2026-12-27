#requires -Version 5.1
<#
.SYNOPSIS
    Builds tools\Harness.cs into Harness.exe (offline scraping console harness).
.DESCRIPTION
    Uses common-env.ps1 compiler/framework reference discovery (no hard-coded %TEMP%\galtool paths).
    Only compiles non-Playnite shared sources (Common.cs, MiniJson.cs, Sources.cs, Strings.cs),
    the five *Source.cs files, and Harness.cs so no Playnite.SDK or WPF references are needed.
#>
[CmdletBinding()]
param(
    [string]$OutputDir,
    [string]$CscPath,
    [string]$ReferenceDir
)

$ErrorActionPreference = 'Stop'

$base = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'common-env.ps1')

if (-not $OutputDir) { $OutputDir = Join-Path $base 'tools\harness' }
if (-not (Test-Path -LiteralPath $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null }
$outDir = (Resolve-Path -LiteralPath $OutputDir).ProviderPath

$compiler = Get-CSharpCompiler -CscPath $CscPath -ProjectRoot $base
$frameworkRefs = @(Get-FrameworkReferences -ReferenceDir $ReferenceDir)

Write-Host "Compiler ($($compiler.Kind)): $($compiler.ExePath) (/langversion:$($compiler.LangVersion))" -ForegroundColor Cyan
Write-Host "Output directory: $outDir" -ForegroundColor Cyan

$sources = @()
foreach ($name in @('Common.cs', 'MiniJson.cs', 'Sources.cs', 'Strings.cs')) {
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
$mainSource = Join-Path $base 'tools\Harness.cs'
if (-not (Test-Path -LiteralPath $mainSource -PathType Leaf)) { throw "Harness entry point not found: $mainSource" }
$sources += $mainSource

$out = Join-Path $outDir 'Harness.exe'
$arguments = @($compiler.ArgumentsPrefix) + @(
    '/nologo', '/target:exe', '/platform:anycpu', '/nostdlib+',
    "/langversion:$($compiler.LangVersion)", '/optimize+',
    '/utf8output', "/out:$out"
)
foreach ($reference in $frameworkRefs) { $arguments += "/r:$reference" }
$arguments += $sources

$result = Invoke-GalNative -FilePath $compiler.ExePath -Arguments $arguments -WorkingDirectory $base -TimeoutSec 300
if ($result.ExitCode -ne 0) {
    Write-Host $result.Output -ForegroundColor Red
    throw "Harness build failed (compiler exit code $($result.ExitCode))."
}
if ($result.Output) { Write-Host $result.Output -ForegroundColor DarkGray }
if (-not (Test-Path -LiteralPath $out -PathType Leaf)) { throw "Compiler reported success but output missing: $out" }

# Copy csc.exe.config as Harness.exe.config ONLY if target does not exist and source exists.
$cscDir = Split-Path -Parent $compiler.ExePath
$cscConfig = Join-Path $cscDir 'csc.exe.config'
$exeConfig = Join-Path $outDir 'Harness.exe.config'
if ((-not (Test-Path -LiteralPath $exeConfig -PathType Leaf)) -and (Test-Path -LiteralPath $cscConfig -PathType Leaf)) {
    Copy-Item -LiteralPath $cscConfig -Destination $exeConfig -Force
    Write-Host "Copied compiler config to $exeConfig" -ForegroundColor DarkGray
}

$verifyAsm = [Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($out))
Write-Host "Harness built and verified (loadable): $out  [$($verifyAsm.FullName)]" -ForegroundColor Green
