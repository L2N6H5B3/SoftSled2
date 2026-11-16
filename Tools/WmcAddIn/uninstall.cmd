@echo off
rem Run on the WMC host from an elevated prompt.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Uninstall
