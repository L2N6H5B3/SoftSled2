@echo off
rem Builds TermsrvPatch.exe with the in-box .NET 4 compiler (no Visual Studio
rem needed). Produces a single, self-contained, re-applyable tool.
pushd "%~dp0"
"%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /platform:anycpu ^
    /win32manifest:app.manifest ^
    /reference:System.ServiceProcess.dll ^
    /out:TermsrvPatch.exe ^
    Program.cs TermsrvPatcher.cs TermsrvApply.cs HostFileAccess.cs ServiceControl.cs
popd
