@echo off
rem Owner, 2026-12-09. Double-click on the SERVER PC. Releases a machine the server stopped for too many wrong PINs.
rem Needs the owner's PIN (typed hidden). Fix the print agents' PIN on that machine first, or it gets stopped again.
setlocal
echo.
echo ================= Release a stopped machine =================
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Release-LockedMachine.ps1"
if errorlevel 1 (
  echo.
  echo STOPPED. Nothing was changed. Take a photo of this window and send it.
)
echo.
pause
