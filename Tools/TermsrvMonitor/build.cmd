@echo off
rem Builds SoftSledTermsrvMonitor.exe with the in-box .NET 4 compiler (no Visual
rem Studio needed). It's a tiny tray app that watches termsrv.dll and offers to
rem reapply the extender-session patch after a Windows update reverts it. The
rem patch logic is shared, byte-for-byte, with ..\TermsrvPatch (one source of
rem truth for the patch signature). Host Setup embeds these same sources and
rem compiles the monitor on the host at install time.
pushd "%~dp0"
"%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /target:winexe /platform:anycpu ^
    /win32manifest:app.manifest ^
    /reference:System.dll ^
    /reference:System.Core.dll ^
    /reference:System.Drawing.dll ^
    /reference:System.Windows.Forms.dll ^
    /reference:System.ServiceProcess.dll ^
    /out:SoftSledTermsrvMonitor.exe ^
    TrayProgram.cs ^
    ..\TermsrvPatch\TermsrvApply.cs ^
    ..\TermsrvPatch\TermsrvPatcher.cs ^
    ..\TermsrvPatch\ServiceControl.cs ^
    ..\TermsrvPatch\HostFileAccess.cs
popd
