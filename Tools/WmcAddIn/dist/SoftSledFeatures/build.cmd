@echo off
rem Builds SoftSled.WmcAddIn.dll ON THE WMC HOST against the host's own
rem Microsoft.MediaCenter(.UI).dll (Win7 = 6.1, Win8.1 = 6.3 - not interchangeable).
rem Prefers the .NET 3.5 compiler (CLR 2, what Win7's ehExtHost runs); falls
rem back to .NET 4 (Win8.1's ehExtHost runs CLR 4).
setlocal
pushd "%~dp0"

set CSC=%WINDIR%\Microsoft.NET\Framework\v3.5\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" ( echo No C# compiler found ^(.NET 3.5 or 4^). & goto :fail )

set MCDIR=%WINDIR%\ehome
if not exist "%MCDIR%\Microsoft.MediaCenter.dll" ( echo %MCDIR%\Microsoft.MediaCenter.dll not found - is Media Center installed? & goto :fail )

rem Sources: next to this script (package layout) or in the repo layout.
set PROTO=SsldProtocol.cs
if not exist "%PROTO%" set PROTO=..\..\SoftSledWPF\Components\VirtualChannel\SsldProtocol.cs
set CLIENT=SsldClient.cs
if not exist "%CLIENT%" set CLIENT=..\SsldCmdTest\SsldClient.cs

rem MCML pages live in SoftSled.WmcAddIn.Resources.resources (resx:// URLs).
rem Written by this machine's PowerShell so the format matches its CLR.
set RES=SoftSled.WmcAddIn.Resources.resources
if exist "%RES%" del "%RES%"
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command ^
  "$w = New-Object System.Resources.ResourceWriter((Join-Path (Get-Location) '%RES%'));" ^
  "$w.AddResource('AllApps', [IO.File]::ReadAllBytes((Join-Path (Get-Location) 'AllApps.mcml')));" ^
  "$w.Generate(); $w.Close()"
if not exist "%RES%" ( echo Failed to build %RES% & goto :fail )

echo Compiler: %CSC%
"%CSC%" /nologo /target:library /platform:anycpu /optimize+ ^
    /out:SoftSled.WmcAddIn.dll /keyfile:SoftSled.WmcAddIn.snk ^
    /r:"%MCDIR%\Microsoft.MediaCenter.dll" /r:"%MCDIR%\Microsoft.MediaCenter.UI.dll" ^
    /resource:%RES% ^
    AppsAddIn.cs AppsPage.cs AppCatalog.cs SyncAddIn.cs "%CLIENT%" "%PROTO%"
if errorlevel 1 goto :fail
echo Built SoftSled.WmcAddIn.dll
popd
exit /b 0

:fail
popd
exit /b 1
