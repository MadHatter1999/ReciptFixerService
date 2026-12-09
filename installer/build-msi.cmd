@echo off
rem Builds the app (Release) and dist\ReceiptGuardian-<version>.msi.
rem Needs the .NET SDK and WiX 5:  dotnet tool install --global wix --version 5.0.2
rem                                wix extension add -g WixToolset.Util.wixext/5.0.2 WixToolset.UI.wixext/5.0.2
setlocal
cd /d "%~dp0.."
set VERSION=1.2.2
dotnet build src\ReceiptGuardian -c Release -nologo -v q || exit /b 1
copy /y src\ReceiptGuardian\bin\Release\net48\ReceiptGuardian.exe package\ >nul || exit /b 1
if not exist dist mkdir dist
wix build installer\ReceiptGuardian.wxs installer\SetupUI.wxs -arch x64 -ext WixToolset.Util.wixext -ext WixToolset.UI.wixext -d Version=%VERSION% -o dist\ReceiptGuardian-%VERSION%.msi || exit /b 1
del /q dist\ReceiptGuardian-%VERSION%.wixpdb 2>nul
echo Built dist\ReceiptGuardian-%VERSION%.msi
