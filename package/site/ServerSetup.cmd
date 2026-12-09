@echo off
rem Receipt Guardian - the SERVER side. Run the MSI on CPWS02 first (it creates and shares the printer and,
rem with the SQL login given in its wizard, already points CounterPoint's forms at it).
rem   1. installs the Code 39 barcode font           (the fixed receipt form draws its barcode with it)
rem   2. fixes Receipt1TM-T88.rpt on this server      (barcode + total lines; each changed form backed up)
rem   3. adds the \\CPWS02 printer connection for all users
rem   4. OPTIONAL - only if the MSI could not reach the database: backs up the company database and points the
rem      receipt / pay-in/out / void forms at the printer (old names saved in dbo.RG_BAK_PS_FRM_GRP_FRM)
rem Undo 4 with RevertCounterPointPrinters.sql; undo 2 by copying the .before-receipt-guardian form back.
rem Unattended: ServerSetup.cmd "<printer name>" [<database>] [<sql instance>] /y [/db]
setlocal
cd /d "%~dp0"
net session >nul 2>&1
if errorlevel 1 (
    rem Not elevated: start again as administrator, with the same arguments if there are any.
    set "RG_ARGS=%*"
    set "RG_SELF=%~f0"
    powershell -NoProfile -Command "if ($env:RG_ARGS) { Start-Process -FilePath $env:RG_SELF -ArgumentList $env:RG_ARGS -Verb RunAs } else { Start-Process -FilePath $env:RG_SELF -Verb RunAs }"
    exit /b
)
set "PRN=%~1"
set "DB=%~2"
set "SQL=%~3"
if /i "%PRN:~0,1%"=="/" set "PRN="
if /i "%DB:~0,1%"=="/" set "DB="
if /i "%SQL:~0,1%"=="/" set "SQL="
if "%PRN%"=="" set "PRN=\\192.168.2.10\Receipt Guardian"
if "%DB%"=="" set "DB=DartBookEx"
if "%SQL%"=="" set "SQL=."
set "QUIET="
set "DODB="
echo %* | find /i "/y" >nul && set "QUIET=1"
echo %* | find /i "/db" >nul && set "DODB=1"
if not defined QUIET (
    set /p "PRN=Printer CounterPoint prints to [%PRN%]: "
    echo.
    echo The MSI on CPWS02 normally updates the CounterPoint database already.
    set /p "ANS=Update the database from this server as well? Only if the MSI could not [y/N]: "
    echo.
    echo Close CounterPoint on this server ^(all sessions^) before continuing.
    pause
)
if /i "%ANS%"=="y" set "DODB=1"
if defined DODB if not defined QUIET (
    set /p "DB=Company database [%DB%]: "
    set /p "SQL=SQL Server instance [%SQL%]: "
)

echo.
echo [1/3] Barcode font
if not exist "%WINDIR%\Fonts\LibreBarcode39Text-Regular.ttf" copy /y "LibreBarcode39Text-Regular.ttf" "%WINDIR%\Fonts\" >nul
reg add "HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts" /v "Libre Barcode 39 Text (TrueType)" /t REG_SZ /d "LibreBarcode39Text-Regular.ttf" /f >nul
echo       installed

echo [2/3] Receipt form
"%WINDIR%\SysWOW64\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0FixReceiptForm.ps1"
if errorlevel 1 echo       WARNING: form not fixed - is CounterPoint still open? Run FixReceiptForm.cmd later.

echo [3/3] Printer connection %PRN% for all users
if not "%PRN:~0,2%"=="\\" (
    echo       not a network printer - nothing to connect
) else (
    rundll32 printui.dll,PrintUIEntry /ga /q /n"%PRN%"
    powershell -NoProfile -Command "try { Add-Printer -ConnectionName $env:PRN -ErrorAction Stop; '      added (users already logged on get it at their next logon)' } catch { if ((Get-Printer -Name $env:PRN -ErrorAction SilentlyContinue)) { '      already present' } else { '      WARNING: ' + $_.Exception.Message + ' - is the MSI installed on CPWS02 with sharing ticked?' } }"
)

if not defined DODB goto :end
echo [+] Database backup of %DB%
sqlcmd -S "%SQL%" -E -b -Q "BACKUP DATABASE [%DB%] TO DISK = N'%DB%-before-ReceiptGuardian.bak' WITH COPY_ONLY, INIT" >nul
if errorlevel 1 (
    echo       FAILED - nothing was changed in the database. Check the database name / instance and run again.
    goto :end
)
echo       saved as %DB%-before-ReceiptGuardian.bak in SQL Server's backup folder
echo [+] CounterPoint receipt, pay-in/out and void forms -^> %PRN%
sqlcmd -S "%SQL%" -E -b -d "%DB%" -W -Q "SET NOCOUNT ON; IF OBJECT_ID('dbo.RG_BAK_PS_FRM_GRP_FRM') IS NULL SELECT FRM_GRP_ID, SEQ_NO, PRTR_NAM, GETDATE() AS BACKED_UP INTO dbo.RG_BAK_PS_FRM_GRP_FRM FROM PS_FRM_GRP_FRM ELSE INSERT INTO dbo.RG_BAK_PS_FRM_GRP_FRM (FRM_GRP_ID, SEQ_NO, PRTR_NAM, BACKED_UP) SELECT f.FRM_GRP_ID, f.SEQ_NO, f.PRTR_NAM, GETDATE() FROM PS_FRM_GRP_FRM f WHERE NOT EXISTS (SELECT 1 FROM dbo.RG_BAK_PS_FRM_GRP_FRM b WHERE b.FRM_GRP_ID = f.FRM_GRP_ID AND b.SEQ_NO = f.SEQ_NO); UPDATE PS_FRM_GRP_FRM SET PRTR_NAM = N'%PRN%' WHERE PRTR_NAM <> N'%PRN%' AND (PRTR_NAM LIKE '%%EPSON TM-T88%%Receipt%%' OR PRTR_NAM = N'Receipt Guardian' OR PRTR_NAM LIKE N'%%\Receipt Guardian'); PRINT CONCAT(@@ROWCOUNT, ' form(s) now print to %PRN%'); SELECT PRTR_NAM AS printer, COUNT(*) AS forms FROM PS_FRM_GRP_FRM GROUP BY PRTR_NAM"
if errorlevel 1 echo       FAILED - see the message above.

:end
echo.
echo Done. Print a receipt in CounterPoint on this server and on CPWS02.
if not defined QUIET pause
