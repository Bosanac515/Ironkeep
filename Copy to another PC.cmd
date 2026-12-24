@echo off
rem Makes a small folder for a USB stick. The other PC doesn't need the .NET developer kit.
setlocal
title Copy Ironkeep to another PC
set "NoDefaultCurrentDirectoryInExePath=1"
cd /d "%~dp0"
set "SYS=%SystemRoot%\System32"
set "APP=%LOCALAPPDATA%\Ironkeep-build\bin\Ironkeep\release"
set "OUT=%~dp0Ironkeep for another PC"
if not exist "%APP%\Ironkeep.exe" goto first
"%SYS%\xcopy.exe" "%APP%" "%OUT%\app" /e /i /q /y >nul
if errorlevel 1 goto failed
copy /y "%~dp0src\Install Ironkeep.cmd" "%OUT%\" >nul
if errorlevel 1 goto failed
echo Done. Copy this whole folder to a USB stick:
echo.
echo   "%OUT%"
echo.
echo On the other PC, copy it from the stick to the desktop and double-click Install Ironkeep.
echo.
pause
exit /b 0

:first
echo Run Start Ironkeep once first. It builds the app that this copies.
echo.
pause
exit /b 1

:failed
echo The folder couldn't be written. If ransomware protection is on, it may have stopped this.
echo.
pause
exit /b 1
