@echo off
rem Receipt Guardian - laboratory test run. Uses no paper: every test job is held in the queue, read back and deleted.
rem Results are written to the "results" folder next to this script.
setlocal
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
set "OUT=%~dp0results"
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%OUT%"
set "LOG=%OUT%\run.txt"
set "EPSON="
for /f "usebackq delims=" %%P in (`powershell -NoProfile -Command "(Get-Printer | Where-Object { ($_.DriverName -match 'EPSON TM|TM-T' -or $_.Name -match 'TM-T') -and $_.Name -notmatch 'Drawer|Receipt Guardian' } | Select-Object -First 1).Name"`) do set "EPSON=%%P"
if "%EPSON%"=="" (
    echo No Epson TM receipt printer is installed on %COMPUTERNAME%. > "%OUT%\run.txt"
    echo No Epson TM receipt printer is installed on this PC - install the Epson APD driver first.
    echo done > "%OUT%\done.txt"
    pause
    exit /b 1
)

echo Receipt Guardian lab test  %DATE% %TIME%  on %COMPUTERNAME% as %USERNAME%  - Epson queue: %EPSON% > "%LOG%"
echo Running tests - please wait (about a minute)...

echo. >> "%LOG%"
echo === Printers >> "%LOG%"
powershell -NoProfile -Command "Get-Printer | Select-Object Name,DriverName,PortName,Datatype,PrintProcessor,PrinterStatus | Format-Table -AutoSize | Out-String -Width 250; Get-CimInstance Win32_Printer | Select-Object Name,Default,RawOnly,EnableBIDI | Format-Table -AutoSize | Out-String -Width 250" >> "%LOG%" 2>&1

echo. >> "%LOG%"
echo === 1. Built-in correction self-test >> "%LOG%"
ReceiptGuardian.exe --selftest "%OUT%\selftest" >nul 2>&1
echo selftest exit code %ERRORLEVEL% >> "%LOG%"

echo. >> "%LOG%"
echo === 2. Spool round trip on the existing Epson queue (held, read back, deleted) >> "%LOG%"
ReceiptGuardian.exe --spooltest "%EPSON%" "%OUT%\spool-epson" >> "%LOG%" 2>&1
echo spooltest epson exit code %ERRORLEVEL% >> "%LOG%"

echo. >> "%LOG%"
echo === 3. Create interception queue "Receipt Guardian" (EMF spooling, paused) >> "%LOG%"
ReceiptGuardian.exe --create-queue "%EPSON%" "Receipt Guardian" >> "%LOG%" 2>&1
echo create-queue exit code %ERRORLEVEL% >> "%LOG%"
if exist "%ProgramData%\ReceiptGuardian\last-setup.txt" type "%ProgramData%\ReceiptGuardian\last-setup.txt" >> "%LOG%"

echo. >> "%LOG%"
echo === 4. Spool round trip on "Receipt Guardian" (expects EMF) >> "%LOG%"
ReceiptGuardian.exe --spooltest "Receipt Guardian" "%OUT%\spool-guardian" >> "%LOG%" 2>&1
echo spooltest guardian exit code %ERRORLEVEL% >> "%LOG%"

echo. >> "%LOG%"
echo === Leftover jobs (should be none) >> "%LOG%"
powershell -NoProfile -Command "Get-Printer | ForEach-Object { Get-PrintJob -PrinterName $_.Name } | Select-Object PrinterName,Id,DocumentName,JobStatus | Format-Table -AutoSize | Out-String -Width 250" >> "%LOG%" 2>&1
if exist "%ProgramData%\ReceiptGuardian\logs" copy /y "%ProgramData%\ReceiptGuardian\logs\*.log" "%OUT%\" >nul

echo done > "%OUT%\done.txt"
echo.
echo Finished. Results are in "%OUT%". You can close this window.
pause
