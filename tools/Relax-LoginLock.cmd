@echo off
rem Owner, 2026-12-10. Double-click on the SERVER PC. Raises the "too many wrong PINs" limits so a PC is practically never stopped.
rem Restarts the server service (about 30 seconds). To go back to the defaults run:  Relax-LoginLock.cmd undo
setlocal
echo.
echo ================= Stop the wrong-PIN lock =================
if /i "%~1"=="undo" (
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Relax-LoginLock.ps1" -Undo
) else (
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Relax-LoginLock.ps1"
)
echo.
pause
