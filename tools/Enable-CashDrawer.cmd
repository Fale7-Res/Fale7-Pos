@echo off
rem Owner, 2026-12-11. Double-click on the PC the receipt printer and the cash drawer are plugged into (the server PC).
rem Sends a test pulse, asks whether the drawer opened, and switches the drawer on for that printer.
rem "Enable-CashDrawer.cmd off" switches it off again.
setlocal
echo.
echo ================= Cash drawer on this PC =================
if /I "%~1"=="off" (
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Enable-CashDrawer.ps1" -Off
) else (
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Enable-CashDrawer.ps1"
)
echo.
pause
