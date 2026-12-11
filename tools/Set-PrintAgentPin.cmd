@echo off
rem Owner, 2026-12-09. Double-click on the PC whose printers are stopped (call center, or the server).
rem Asks for the print user's PIN (hidden), checks it ONCE on the server, saves it for the print agents here and starts them.
setlocal
echo.
echo ================= Set the print PIN on this PC =================
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Set-PrintAgentPin.ps1"
echo.
pause
