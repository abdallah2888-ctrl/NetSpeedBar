@echo off
chcp 65001 >nul
title Build NetSpeedBar
set CSC=%windir%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%windir%\Microsoft.NET\Framework\v4.0.30319\csc.exe
set ICON=
if exist app.ico set ICON=/win32icon:app.ico
echo Building NetSpeedBar ...
"%CSC%" /nologo /codepage:65001 /target:winexe %ICON% /out:NetSpeedBar.exe /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll NetSpeedBar.cs
if errorlevel 1 (
  echo.
  echo BUILD FAILED - send me the error lines above.
) else (
  echo.
  echo DONE: NetSpeedBar.exe created in this folder.
)
pause
