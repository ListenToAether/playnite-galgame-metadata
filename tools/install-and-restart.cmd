@echo off
setlocal EnableDelayedExpansion

REM Pure ASCII batch wrapper. Delegates every PowerShell step to a script file so no inline
REM multi-line command can be mangled by cmd.exe escaping.
REM Usage: install-and-restart.cmd [install.ps1 options] [-ForceKill]

set "FORCE_KILL=0"
set "INSTALL_ARGS="
call :parse_args %*

echo.
echo === Galgame Metadata Plugins: Atomic Install and Restart ===
echo.

echo [1/4] Checking source packages before touching Playnite...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -CheckOnly !INSTALL_ARGS!
if errorlevel 1 (
    echo.
    echo ERROR: Source package check failed. Playnite was NOT closed and nothing was installed.
    echo Run tools\build.ps1 first to produce all five plugin folders, or pass -SourceDir.
    exit /b 1
)

echo [2/4] Closing Playnite gracefully (waiting up to 15 seconds)...
if "%FORCE_KILL%"=="1" (
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0close-playnite.ps1" -ForceKill
) else (
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0close-playnite.ps1"
)
if errorlevel 1 (
    echo.
    echo ERROR: Playnite did not exit within 15 seconds.
    echo Plugins were NOT installed. Please save your work, close Playnite manually and run this script again.
    echo Only pass -ForceKill if you accept force-terminating Playnite and losing unsaved data.
    exit /b 1
)

echo [3/4] Installing extensions atomically...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Force !INSTALL_ARGS!
if errorlevel 1 (
    echo.
    echo ERROR: Extension installation failed. Atomic rollback was attempted to restore previous folders.
    echo Please check the error messages above. Playnite was left closed for your inspection.
    exit /b 1
)

echo [4/4] Starting Playnite...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-playnite.ps1"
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