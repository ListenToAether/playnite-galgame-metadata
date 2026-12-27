@echo off
setlocal EnableDelayedExpansion

REM Pure ASCII batch wrapper around install.ps1.
REM Order of operations (strictly enforced):
REM   1. Validate source packages (-CheckOnly). Never touch Playnite if invalid.
REM   2. Gracefully close Playnite via CloseMainWindow and wait up to 15 seconds.
REM      Never force-kill unless -ForceKill is explicitly passed.
REM   3. Run install.ps1 atomic install (with -Force because Playnite is closed).
REM   4. Launch Playnite.DesktopApp.exe via common-env.ps1 (or PLAYNITE_EXE env override).
REM Usage: install-and-restart.cmd [install.ps1 options] [-ForceKill]

set "FORCE_KILL=0"
set "GAL_INSTALL_FORCE_KILL=0"
set "INSTALL_ARGS="
call :parse_args %*

echo.
echo === Galgame Metadata Plugins: Atomic Install and Restart ===
echo.

REM Step 1: validate source packages first. Do NOT close Playnite if this fails.
echo [1/4] Checking source packages before touching Playnite...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -CheckOnly !INSTALL_ARGS!
if errorlevel 1 (
    echo.
    echo ERROR: Source package check failed. Playnite was NOT closed and nothing was installed.
    echo Run tools\build.ps1 first to produce all five plugin folders, or pass -SourceDir.
    exit /b 1
)

REM Step 2: close Playnite gracefully (CloseMainWindow, wait up to 15 seconds).
echo [2/4] Closing Playnite gracefully (waiting up to 15 seconds)...
if "%FORCE_KILL%"=="1" set "GAL_INSTALL_FORCE_KILL=1"
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "$procs = @(Get-Process -Name 'Playnite.DesktopApp','Playnite.FullscreenApp' -ErrorAction SilentlyContinue); if ($procs.Count -eq 0) { exit 0 }; foreach ($p in $procs) { try { [void]$p.CloseMainWindow() } catch {} }; $deadline = (Get-Date).AddSeconds(15); while ((Get-Date) -lt $deadline) { $alive = @(Get-Process -Name 'Playnite.DesktopApp','Playnite.FullscreenApp' -ErrorAction SilentlyContinue); if ($alive.Count -eq 0) { exit 0 }; Start-Sleep -Milliseconds 500 }; if ($env:GAL_INSTALL_FORCE_KILL -eq '1') { & taskkill.exe /IM Playnite.DesktopApp.exe /F 2>$null | Out-Null; & taskkill.exe /IM Playnite.FullscreenApp.exe /F 2>$null | Out-Null; Start-Sleep -Seconds 1; $alive = @(Get-Process -Name 'Playnite.DesktopApp','Playnite.FullscreenApp' -ErrorAction SilentlyContinue); if ($alive.Count -eq 0) { exit 0 } }; exit 1"
if errorlevel 1 (
    echo.
    echo ERROR: Playnite did not exit within 15 seconds (it may have an unsaved-changes dialog open).
    echo Plugins were NOT installed. Please save your work, close Playnite manually and run this script again.
    echo Only pass -ForceKill if you explicitly accept force-terminating Playnite and losing unsaved data.
    exit /b 1
)

REM Step 3: atomic installation.
echo [3/4] Installing extensions atomically...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Force !INSTALL_ARGS!
if errorlevel 1 (
    echo.
    echo ERROR: Extension installation failed. Atomic rollback was attempted to restore previous folders.
    echo Please check the error messages above. Playnite was left closed for your inspection.
    exit /b 1
)

REM Step 4: start Playnite using common-env.ps1 detection (PLAYNITE_EXE overrides).
echo [4/4] Starting Playnite...
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& { . '%~dp0common-env.ps1'; $exe = $env:PLAYNITE_EXE; if ([string]::IsNullOrWhiteSpace($exe) -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) { $info = Get-PlayniteInstallInfo; if ($info -and $info.Found -and $info.DesktopExe -and (Test-Path -LiteralPath $info.DesktopExe -PathType Leaf)) { $exe = $info.DesktopExe } }; if ([string]::IsNullOrWhiteSpace($exe) -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) { Write-Host 'Plugins were installed, but Playnite.DesktopApp.exe could not be located automatically. Please start Playnite manually, or set the PLAYNITE_EXE environment variable to its full path.' -ForegroundColor Yellow; exit 2 }; try { Start-Process -FilePath $exe -ErrorAction Stop } catch { Write-Host ('Plugins were installed, but starting Playnite failed: ' + $_.Exception.Message) -ForegroundColor Red; exit 3 }; $deadline = (Get-Date).AddSeconds(15); while ((Get-Date) -lt $deadline) { $p = @(Get-Process -Name 'Playnite.DesktopApp' -ErrorAction SilentlyContinue); if ($p.Count -gt 0) { Write-Host ('Playnite started successfully (PID ' + $p[0].Id + ') from ' + $exe) -ForegroundColor Green; exit 0 }; Start-Sleep -Milliseconds 500 }; Write-Host ('Plugins were installed and Playnite was launched (' + $exe + '), but its process was not detected within 15 seconds. Please open Playnite manually to verify.') -ForegroundColor Yellow; exit 4 }"
if errorlevel 1 (
    set "EXITCODE=!ERRORLEVEL!"
    echo.
    echo Plugins were installed, but Playnite could not be confirmed running automatically (exit code !EXITCODE!^).
    echo Please launch Playnite manually.
    exit /b !EXITCODE!
)

echo.
echo Done. All five metadata providers were installed and Playnite is running again.
exit /b 0

REM ---------------------------------------------------------------------------
:parse_args
if "%~1"=="" goto :eof
if /i "%~1"=="-ForceKill" (
    set "FORCE_KILL=1"
) else (
    if "!INSTALL_ARGS!"=="" (
        set "INSTALL_ARGS="%~1""
    ) else (
        set "INSTALL_ARGS=!INSTALL_ARGS! "%~1""
    )
)
shift
goto :parse_args
