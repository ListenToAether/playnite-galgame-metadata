[CmdletBinding()]
param(
    [switch]$Online,
    [string]$OutputDir = '',
    [string]$PlayniteSdk = '',
    [string]$CscPath = '',
    [switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent (Split-Path -Parent $here)
. (Join-Path $root 'tools\common-env.ps1')

$customOut = -not [string]::IsNullOrWhiteSpace($OutputDir)
if (-not $customOut) {
    $OutputDir = Join-Path $env:TEMP ('galgame-regression-' + [guid]::NewGuid().ToString('N'))
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

try {
    $sdk = Get-PlayniteSdkPath -PlayniteSdk $PlayniteSdk -ProjectRoot $root
    $compiler = Get-CSharpCompiler -CscPath $CscPath -ProjectRoot $root
    $refs = Get-FrameworkReferences

    $srcShared = Get-ChildItem (Join-Path $root 'src\Shared') -Filter *.cs | ForEach-Object { $_.FullName }
    $siteDirs = @('Ymgal', 'Kungal', 'Hikarinagi', 'Shionlib', 'Touchgal')
    $srcSites = @()
    foreach ($d in $siteDirs) {
        $srcSites += (Join-Path $root ("src\" + $d + "\" + $d + "Source.cs"))
    }
    $testFile = Join-Path $here 'RegressionTests.cs'

    $exe = Join-Path $OutputDir 'RegressionTests.exe'
    $cscArgs = @(
        '/nologo', '/target:exe', '/platform:anycpu', '/optimize+',
        ('/langversion:' + $compiler.LangVersion), '/utf8output',
        ('/out:' + $exe)
    )
    foreach ($r in $refs) { $cscArgs += ('/r:' + $r) }
    $cscArgs += ('/r:' + $sdk)
    $cscArgs += $srcShared
    $cscArgs += $srcSites
    $cscArgs += $testFile
    if ($compiler.ArgumentsPrefix -and $compiler.ArgumentsPrefix.Count -gt 0) {
        $cscArgs = @($compiler.ArgumentsPrefix) + $cscArgs
    }

    Write-Host "Compiling regression tests with $($compiler.Kind) (langversion $($compiler.LangVersion))..." -ForegroundColor Cyan
    $build = Invoke-GalNative -FilePath $compiler.ExePath -Arguments $cscArgs -TimeoutSec 120
    if ($build.ExitCode -ne 0) {
        Write-Host $build.Output
        throw "RegressionTests compilation failed with exit code $($build.ExitCode)."
    }

    # Copy SDK next to the test executable so the CLR resolves it at runtime.
    $sdkDest = Join-Path $OutputDir 'Playnite.SDK.dll'
    if ([System.IO.Path]::GetFullPath($sdk) -ne [System.IO.Path]::GetFullPath($sdkDest)) {
        Copy-Item $sdk $sdkDest -Force
    }

    $runArgs = @()
    if ($Online) { $runArgs += '--online' }
    $run = Invoke-GalNative -FilePath $exe -Arguments $runArgs -WorkingDirectory $OutputDir -TimeoutSec 600
    if ($run.StdOut) { Write-Host $run.StdOut }
    if ($run.StdErr) { Write-Host $run.StdErr -ForegroundColor Yellow }
    if ($run.ExitCode -ne 0) {
        throw "Regression tests failed with exit code $($run.ExitCode)."
    }
    Write-Host 'All regression tests passed.' -ForegroundColor Green
}
finally {
    if (-not $customOut -and -not $KeepArtifacts -and (Test-Path $OutputDir)) {
        $resolved = (Resolve-Path $OutputDir).Path
        $tempRoot = (Resolve-Path $env:TEMP).Path.TrimEnd('\') + '\galgame-regression-'
        if ($resolved.StartsWith($tempRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item $resolved -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
