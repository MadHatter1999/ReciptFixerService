@echo off
rem Fixes the barcode and total lines in every Receipt1TM-T88.rpt on this machine (company and System copies).
rem Run on the server AND on CPWS02 (a CounterPoint Station has its own copy of the forms).
rem Close CounterPoint first. Install the barcode font on this machine first (InstallBarcodeFont.cmd).
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
"%WINDIR%\SysWOW64\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0FixReceiptForm.ps1" %*
pause
