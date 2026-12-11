@echo off
rem Owner, 2026-12-09. Double-click on the SERVER PC. Shows how many old kitchen papers (Charcoal / Grill) were never
rem printed, and removes them only if you type YES. Needs a backup made in the last 12 hours (Backup screen).
setlocal
set "PS=%~dp0Clear-OldKitchenPapers.ps1"
echo.
echo ================= Old kitchen papers (Charcoal and Grill) =================
powershell -NoProfile -ExecutionPolicy Bypass -File "%PS%"
if errorlevel 1 goto :failed
echo.
echo Nothing has been changed yet.
echo To REMOVE the old papers listed above, type YES and press Enter.
echo To stop, just close this window.
set /p ANSWER=Type YES:
if /i not "%ANSWER%"=="YES" goto :cancelled
powershell -NoProfile -ExecutionPolicy Bypass -File "%PS%" -Apply
if errorlevel 1 goto :failed
echo.
pause
exit /b 0
:cancelled
echo Cancelled. Nothing was changed.
pause
exit /b 0
:failed
echo.
echo STOPPED. Nothing was changed. Take a photo of this window and send it.
pause
exit /b 1
