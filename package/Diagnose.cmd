@echo off
rem Receipt Guardian - read-only printing diagnostics. Changes nothing. Results go to the "diagnostics" folder next to this script.
setlocal
cd /d "%~dp0"
set "OUT=%~dp0diagnostics"
if not exist "%OUT%" mkdir "%OUT%"
set "F=%OUT%\%COMPUTERNAME%-printing.txt"
echo Collecting printer diagnostics...
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
 "$ErrorActionPreference='Continue';" ^
 "'Computer: ' + $env:COMPUTERNAME + '   User: ' + $env:USERNAME + '   ' + (Get-Date);" ^
 "'';'=== Default printer'; (Get-CimInstance Win32_Printer | Where-Object Default).Name;" ^
 "'';'=== Printers'; Get-CimInstance Win32_Printer | Select-Object Name,DriverName,PortName,PrinterStatus,WorkOffline,Default,RawOnly | Format-Table -AutoSize | Out-String -Width 300;" ^
 "'=== Queues (spooler view)'; Get-Printer | Select-Object Name,PrinterStatus,JobCount,Datatype,Shared | Format-Table -AutoSize | Out-String -Width 300;" ^
 "'=== Jobs waiting in any queue'; Get-Printer | ForEach-Object { Get-PrintJob -PrinterName $_.Name -ErrorAction SilentlyContinue } | Select-Object PrinterName,Id,DocumentName,UserName,JobStatus,SubmittedTime,TotalPages | Format-Table -AutoSize | Out-String -Width 300;" ^
 "'=== Ports'; Get-PrinterPort | Select-Object Name,Description,PortMonitor | Format-Table -AutoSize | Out-String -Width 300;" ^
 "'=== Printer / USB devices'; Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object { $_.Class -in 'Printer','PrintQueue','USB' -or $_.FriendlyName -match 'EPSON|TM-|Receipt|USB Printing' } | Select-Object Status,Class,FriendlyName | Format-Table -AutoSize | Out-String -Width 300;" ^
 "'=== Epson APD services'; Get-Service | Where-Object { $_.DisplayName -match 'EPSON|APD|Status API|OPOS' } | Select-Object Status,Name,DisplayName | Format-Table -AutoSize | Out-String -Width 300;" ^
 "'=== Last 40 print-related events'; Get-WinEvent -LogName 'Microsoft-Windows-PrintService/Admin','Microsoft-Windows-PrintService/Operational' -MaxEvents 40 -ErrorAction SilentlyContinue | Select-Object TimeCreated,Id,LevelDisplayName,Message | Format-List | Out-String -Width 300;" ^
 "'=== Spooler / app errors (24h)'; Get-WinEvent -FilterHashtable @{LogName='System','Application'; StartTime=(Get-Date).AddDays(-1); Level=1,2,3} -MaxEvents 200 -ErrorAction SilentlyContinue | Where-Object { $_.ProviderName -match 'Spool|Print|EPSON|CounterPoint|Radiant|Crystal' } | Select-Object TimeCreated,ProviderName,Id,Message | Format-List | Out-String -Width 300;" ^
 "'=== CounterPoint client logs on this PC'; Get-ChildItem -Path $env:LOCALAPPDATA,$env:APPDATA,'C:\ProgramData' -Recurse -Filter '*.log' -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match 'CounterPoint|Radiant|NCR' -and $_.LastWriteTime -gt (Get-Date).AddDays(-2) } | Select-Object FullName,Length,LastWriteTime | Format-Table -AutoSize | Out-String -Width 300" ^
 > "%F%" 2>&1
echo done > "%OUT%\done.txt"
echo Finished. Results: "%F%"
timeout /t 5 >nul
