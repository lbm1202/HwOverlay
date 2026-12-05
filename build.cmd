@echo off
rem Builds HwOverlay.exe with the C# compiler that ships with .NET Framework 4.x (no SDK needed).
rem A running copy is closed first so the exe can be replaced; start it again afterwards.
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if exist "%~dp0HwOverlay.exe" "%~dp0HwOverlay.exe" --quit
ping -n 2 127.0.0.1 >nul
"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /out:"%~dp0HwOverlay.exe" ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  "%~dp0HwOverlay.cs"
exit /b %ERRORLEVEL%
