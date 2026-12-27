@echo off
rem Collects everything the WMC host needs into dist\SoftSledFeatures\ (sources +
rem scripts; the add-in is compiled ON the host by install.cmd, against that
rem host's own Media Center). Copy that folder to the HTPC and run install.cmd
rem from an elevated prompt.
setlocal
pushd "%~dp0"
set OUT=dist\SoftSledFeatures
if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%OUT%"
for %%F in (AppsAddIn.cs AppsPage.cs AppCatalog.cs SyncAddIn.cs AllApps.mcml build.cmd install.cmd install.ps1 diagnose.ps1 diagnose.cmd uninstall.cmd SoftSled.WmcAddIn.snk SoftSledApps.png) do copy /y "%%F" "%OUT%\" >nul
copy /y ..\SsldCmdTest\SsldClient.cs "%OUT%\" >nul
copy /y ..\..\SoftSledWPF\Components\VirtualChannel\SsldProtocol.cs "%OUT%\" >nul
echo Packaged to %CD%\%OUT%
popd
