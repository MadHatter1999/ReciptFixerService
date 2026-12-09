@echo off
rem Installs the Code 39 barcode font used by the fixed receipt form (Libre Barcode 39 Text, SIL Open Font License - see OFL.txt).
rem Run on EVERY machine that prints receipts (the server and CPWS02): the receipt is drawn where CounterPoint runs
rem and redrawn by Receipt Guardian on CPWS02.
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
if not exist "%WINDIR%\Fonts\LibreBarcode39Text-Regular.ttf" copy /y "LibreBarcode39Text-Regular.ttf" "%WINDIR%\Fonts\" >nul
reg add "HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts" /v "Libre Barcode 39 Text (TrueType)" /t REG_SZ /d "LibreBarcode39Text-Regular.ttf" /f >nul
echo Barcode font installed on %COMPUTERNAME%. Restart CounterPoint so it picks the font up.
timeout /t 6 >nul
