[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $here 'common-env.ps1')

$exe = $env:PLAYNITE_EXE
if ([string]::IsNullOrWhiteSpace($exe) -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    $info = Get-PlayniteInstallInfo
    if ($info -and $info.Found -and $info.DesktopExe -and (Test-Path -LiteralPath $info.DesktopExe -PathType Leaf)) {
        $exe = $info.DesktopExe
    }
}

if ([string]::IsNullOrWhiteSpace($exe) -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) {
    Write-Host 'Plugins were installed, but Playnite.DesktopApp.exe could not be located automatically. Please start Playnite manually, or set PLAYNITE_EXE to its full path.' -ForegroundColor Yellow
    exit 2
}

try {
    Start-Process -FilePath $exe -ErrorAction Stop
}
catch {
    Write-Host ('Plugins were installed, but starting Playnite failed: ' + $_.Exception.Message) -ForegroundColor Red
    exit 3
}

$deadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $deadline) {
    $p = @(Get-Process -Name 'Playnite.DesktopApp' -ErrorAction SilentlyContinue)
    if ($p.Count -gt 0) {
        Write-Host ('Playnite started successfully (PID ' + $p[0].Id + ') from ' + $exe) -ForegroundColor Green
        exit 0
    }
    Start-Sleep -Milliseconds 500
}

Write-Host ('Plugins were installed and Playnite was launched (' + $exe + '), but its process was not detected within 15 seconds. Please open Playnite manually.') -ForegroundColor Yellow
exit 4