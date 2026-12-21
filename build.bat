@echo off
setlocal
cd /d "%~dp0"

set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo ERROR: csc.exe v4.0.30319 not found. Install/enable .NET Framework 4.x.
  pause
  exit /b 1
)

echo Building LanFailover.exe ...
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /out:LanFailover.exe ^
  /win32manifest:app.manifest /win32icon:app.ico ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  LanFailover.cs

if errorlevel 1 (
  echo.
  echo BUILD FAILED.
  pause
  exit /b 1
)

echo.
echo BUILD OK  ->  %~dp0LanFailover.exe
echo Run it (it will ask for Administrator rights; needed to change interface metrics).
pause
