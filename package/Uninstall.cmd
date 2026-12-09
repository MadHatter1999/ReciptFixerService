@echo off
rem Receipt Guardian - stops and removes the service and releases the interception queue (receipts then print uncorrected).
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
if exist "%ProgramFiles%\ReceiptGuardian\ReceiptGuardian.exe" (
    "%ProgramFiles%\ReceiptGuardian\ReceiptGuardian.exe" --uninstall
) else (
    ReceiptGuardian.exe --uninstall
)
echo Receipt Guardian removed. The "Receipt Guardian" printer was left in place and resumed;
echo delete it in Settings ^> Printers if CounterPoint no longer uses it.
pause
