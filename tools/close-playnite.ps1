[CmdletBinding()]
param([switch]$ForceKill)

$ErrorActionPreference = 'Stop'
$names = @('Playnite.DesktopApp', 'Playnite.FullscreenApp')

$procs = @(Get-Process -Name $names -ErrorAction SilentlyContinue)
if ($procs.Count -eq 0) { exit 0 }

foreach ($p in $procs) {
    try { [void]$p.CloseMainWindow() } catch { }
}

$deadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $deadline) {
    $alive = @(Get-Process -Name $names -ErrorAction SilentlyContinue)
    if ($alive.Count -eq 0) { exit 0 }
    Start-Sleep -Milliseconds 500
}

if ($ForceKill) {
    foreach ($n in $names) { & taskkill.exe /IM "$n.exe" /F 2>$null | Out-Null }
    Start-Sleep -Seconds 1
    $alive = @(Get-Process -Name $names -ErrorAction SilentlyContinue)
    if ($alive.Count -eq 0) { exit 0 }
}

exit 1
