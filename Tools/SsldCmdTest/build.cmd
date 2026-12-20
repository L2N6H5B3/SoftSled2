@echo off
rem Builds SsldCmdTest.exe with the in-box .NET 4 compiler (no VS needed).
rem SsldProtocol.cs is shared with SoftSled so both sides use identical framing.
pushd "%~dp0"
"%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /platform:anycpu /out:SsldCmdTest.exe ^
    SsldCmdTest.cs SsldClient.cs ..\..\SoftSledWPF\Components\VirtualChannel\SsldProtocol.cs
popd
