@echo off
rem Receipt Guardian - installs (or upgrades) the background service, the tray icon and the Start-menu shortcut.
rem   Service  : starts with Windows at boot, no logon needed, restarts itself on failure.
rem   Tray icon: starts at every user logon, shows whether receipts are being corrected.
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
ReceiptGuardian.exe --install
if errorlevel 1 (
    echo Installation failed - see %ProgramData%\ReceiptGuardian\logs
    pause
    exit /b 1
)
echo Receipt Guardian installed: service running, tray icon started.
echo First install only: open Receipt Guardian from the tray, choose the destination printer
echo and click "Create / repair interception printer", then point CounterPoint at "Receipt Guardian".
timeout /t 8 >nul
