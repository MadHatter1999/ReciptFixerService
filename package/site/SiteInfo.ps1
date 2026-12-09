$o = "$env:USERPROFILE\Desktop\RG-$env:COMPUTERNAME.txt"; & {
'=== Machine'; $cs = Get-CimInstance Win32_ComputerSystem; $os = Get-CimInstance Win32_OperatingSystem
"$env:COMPUTERNAME  user=$env:USERDOMAIN\$env:USERNAME  domain=$($cs.Domain) partOfDomain=$($cs.PartOfDomain)  OS=$($os.Caption) $($os.Version) $($os.OSArchitecture)"
'.NET 4.x release: ' + (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -EA SilentlyContinue).Release
'Admin: ' + ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')
'Terminal server (RDS session host): ' + ((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' -EA SilentlyContinue).TSAppCompat -eq 1) + '   logged-on sessions:'; quser 2>$null
'=== IP addresses'; Get-NetIPAddress -AddressFamily IPv4 | ? IPAddress -notlike '127.*' | ft IPAddress,PrefixLength,InterfaceAlias -AutoSize | Out-String -Width 200
'=== Default printer'; (Get-CimInstance Win32_Printer | ? Default).Name
'=== Printers'; Get-CimInstance Win32_Printer | ft Name,DriverName,PortName,Shared,ShareName,Local,Network,WorkOffline,PrinterStatus -AutoSize | Out-String -Width 300
'=== Queue settings'; Get-Printer | ft Name,Type,Datatype,PrintProcessor,RenderingMode,Shared,ShareName,PrinterStatus,JobCount -AutoSize | Out-String -Width 300
'=== Machine-wide printer connections'; Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Control\Print\Connections' -EA SilentlyContinue | % { $_.GetValue('Printer') + '  (server ' + $_.GetValue('Server') + ')' }
'=== This user''s printer connections'; Get-ChildItem 'HKCU:\Printers\Connections' -EA SilentlyContinue | % PSChildName
'=== Ports'; Get-PrinterPort | ft Name,Description,PortMonitor -AutoSize | Out-String -Width 200
'=== Epson / USB devices'; Get-PnpDevice -PresentOnly -EA SilentlyContinue | ? { $_.FriendlyName -match 'EPSON|TM-|USB Print' } | ft Status,Class,FriendlyName -AutoSize | Out-String -Width 200
'=== Epson drivers'; Get-PrinterDriver | ? Name -match 'EPSON|TM-' | ft Name,MajorVersion,DriverVersion,PrinterEnvironment -AutoSize | Out-String -Width 200
'=== Print policies (point and print / rendering)'; foreach ($k in 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Printers','HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Printers\PointAndPrint') { if (Test-Path $k) { $k; Get-ItemProperty $k | Select * -Exclude PS* | fl | Out-String -Width 200 } }
'=== Barcode font installed: ' + [bool]((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts').PSObject.Properties.Name -match 'Libre Barcode')
'=== Receipt Guardian'; Get-Service ReceiptGuardian -EA SilentlyContinue | ft Name,Status,StartType -AutoSize | Out-String
'=== CounterPoint'; Get-Service | ? { $_.DisplayName -match 'CounterPoint|Radiant|SQL Server \(' } | ft Status,Name,DisplayName -AutoSize | Out-String -Width 200
$cp = Get-ChildItem 'C:\Program Files (x86)\Radiant Systems\CounterPoint','C:\Program Files\Radiant Systems\CounterPoint' -Directory -EA SilentlyContinue | % FullName; "CounterPoint folders: $cp"
Get-ChildItem $cp -Recurse -Filter 'Receipt1TM-T88.rpt*' -EA SilentlyContinue | ft FullName,Length,LastWriteTime -AutoSize | Out-String -Width 300
Get-ChildItem $cp -Filter 'CounterPoint*.log' -Recurse -EA SilentlyContinue | sort LastWriteTime -Desc | select -First 1 | % { "Recent printer lines from $($_.FullName):"; Select-String -Path $_.FullName -Pattern 'printer name|not defined on this workstation|Select the Windows default printer' | select -Last 8 | % { $_.Line.Substring(0,[Math]::Min(220,$_.Line.Length)) } }
'=== CounterPoint form printers (SQL)'; if (Get-Command sqlcmd -EA SilentlyContinue) {
  $dbs = sqlcmd -S . -E -h -1 -W -Q "SET NOCOUNT ON; SELECT name FROM sys.databases WHERE database_id > 4 AND state = 0" 2>$null
  foreach ($d in $dbs) { if ($d -and (sqlcmd -S . -E -d $d -h -1 -W -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM sys.tables WHERE name='PS_FRM_GRP_FRM'" 2>$null) -eq '1') {
    "-- database $d"; sqlcmd -S . -E -d $d -W -s ' | ' -Q "SET NOCOUNT ON; SELECT PRTR_NAM, COUNT(*) forms FROM PS_FRM_GRP_FRM GROUP BY PRTR_NAM; SELECT STR_ID, STA_ID, DESCR FROM PS_STA" 2>&1 } } } else { 'sqlcmd not found on this machine' }
} *>&1 | Out-String -Width 300 | Tee-Object -FilePath $o | Out-Null; Get-Content $o | Set-Clipboard; "Saved to $o and copied to the clipboard - paste it here."
