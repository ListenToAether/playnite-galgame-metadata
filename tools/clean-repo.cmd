@echo off
setlocal
cd /d "%~dp0"

echo ==================================================
echo   GitHub repository stray-file cleanup helper
echo ==================================================
echo.

if "%~1"=="" (
    echo Default mode: DRY-RUN preview only. Nothing will be deleted.
    echo.
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0clean-repo.ps1" -DryRun
) else (
    echo Running clean-repo.ps1 with your arguments: %*
    echo Note: without -DryRun, clean-repo.ps1 asks you to type YES before deleting.
    echo.
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0clean-repo.ps1" %*
)

set "EXITCODE=%ERRORLEVEL%"
echo.
if "%EXITCODE%"=="0" (
    echo clean-repo.ps1 finished successfully (exit code 0^).
) else (
    echo clean-repo.ps1 exited with error code %EXITCODE%. Check messages above.
)

echo.
echo Examples for real cleanup:
echo   clean-repo.cmd -PruneRootFiles -DryRun
echo   clean-repo.cmd -Paths "docs/picker-dark.png"
echo   clean-repo.cmd -PruneRootFiles -Yes
echo.

exit /b %EXITCODE%
