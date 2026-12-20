@echo off
rem Run on the WMC host from an elevated prompt WHILE the extender is connected.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0diagnose.ps1"
