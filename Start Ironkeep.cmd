@echo off
rem Double-click to start Ironkeep. It rebuilds only what changed, then opens the app.
setlocal
title Starting Ironkeep
rem Only run programs from Windows' own list of places, never one dropped into this folder.
set "NoDefaultCurrentDirectoryInExePath=1"
cd /d "%~dp0"
set "SYS=%SystemRoot%\System32"
set "LOGS=%LOCALAPPDATA%\Ironkeep\logs"
set "EXE=%LOCALAPPDATA%\Ironkeep-build\bin\Ironkeep\release\Ironkeep.exe"
rem Not inside Ironkeep-build: .NET skips every source file it finds under its own output folder.
set "WORK=%LOCALAPPDATA%\Ironkeep-source"
if not exist "%LOGS%" mkdir "%LOGS%"

rem It has to close before it can be updated. If it's only watching in the background, it just stops. An open window is closed only after you agree.
call :running
if errorlevel 1 goto build
"%SYS%\tasklist.exe" /fi "imagename eq Ironkeep.exe" /fi "windowtitle eq BosaTek Ironkeep" 2>nul | "%SYS%\find.exe" /i "Ironkeep.exe" >nul
if not errorlevel 1 goto ask
call :quit
if errorlevel 1 goto build

:ask
echo Ironkeep is open, and that's still the old version. It has to close to update.
echo.
echo Let it finish anything it's doing, then press any key here to close it and update.
echo To leave it open, close this window instead.
pause >nul
"%SYS%\taskkill.exe" /im Ironkeep.exe >nul 2>&1
"%SYS%\timeout.exe" /t 3 /nobreak >nul
call :running
if errorlevel 1 goto build
call :quit
if errorlevel 1 goto build
echo.
echo Ironkeep is still open, so it wasn't updated. Close its window, then run this again.
pause
exit /b 1

:build
call :sdk
if not errorlevel 1 goto ready
echo Ironkeep builds itself on this PC, and that takes Microsoft's free .NET 10 SDK. It isn't installed yet.
echo.
echo Press any key to get it from Windows' own app catalog. It's a big download, and Windows asks for your permission.
echo If you don't want it, close this window instead.
pause >nul
echo.
"%LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe" install -e --id Microsoft.DotNet.SDK.10 --source winget
echo.
call :sdk
if not errorlevel 1 goto ready
echo .NET wasn't installed. Get "SDK, x64" from Microsoft's page, then run this again:
echo.
echo   https://dotnet.microsoft.com/download/dotnet/10.0
echo.
pause
exit /b 1

:ready
echo Getting Ironkeep ready. The first time takes about half a minute.
rem Building writes small files beside the source, and ransomware protection stops that in Documents. So it builds a copy in AppData.
if exist "%WORK%" rmdir /s /q "%WORK%"
if exist "%LOCALAPPDATA%\Ironkeep-build\source" rmdir /s /q "%LOCALAPPDATA%\Ironkeep-build\source"
"%SYS%\xcopy.exe" "%~dp0src" "%WORK%\src" /e /i /q /y > "%LOGS%\build.log" 2>&1
if errorlevel 1 goto failed
copy /y "%~dp0Directory.Build.props" "%WORK%\" >> "%LOGS%\build.log" 2>&1
if errorlevel 1 goto failed
rem The AI reads the same manual you do.
copy /y "%~dp0README.md" "%WORK%\" >> "%LOGS%\build.log" 2>&1
if errorlevel 1 goto failed
"%NET%" build "%WORK%\src" -c Release --nologo -v minimal > "%LOGS%\build.log" 2>&1
rem A crash gives a number below zero, and "if errorlevel 1" would call that a success.
if not "%errorlevel%"=="0" goto failed

if not exist "%EXE%" (
  echo The build finished, but Ironkeep.exe is missing. Your antivirus may have removed it.
  echo It should be here: "%EXE%"
  pause
  exit /b 1
)

rem Smart App Control blocks every unsigned program, and one you build yourself is always unsigned.
"%SYS%\reg.exe" query "HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy" /v VerifiedAndReputablePolicyState 2>nul | "%SYS%\find.exe" "0x1" >nul
if not errorlevel 1 (
  echo.
  echo Smart App Control is on, so Windows will probably block Ironkeep. It can't make exceptions.
  echo To turn it off: Windows Security, App and browser control, Smart App Control settings, Off.
  echo Then open Ironkeep and turn on "Block unfamiliar apps" on its Security page, which can make exceptions.
  echo.
  pause
)
rem So searching for Ironkeep in Start finds it.
if not exist "%APPDATA%\Microsoft\Windows\Start Menu\Programs\Ironkeep.lnk" "%SYS%\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "$s = (New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Programs') + '\Ironkeep.lnk'); $s.TargetPath = $env:EXE; $s.Save()"
echo Opening Ironkeep.
start "" "%EXE%"
"%SYS%\timeout.exe" /t 6 /nobreak >nul
call :running
if not errorlevel 1 exit /b 0
echo.
echo Ironkeep closed right after it started. The newest file in this folder says why:
echo   %LOGS%
echo.
pause
exit /b 1

:failed
echo.
echo Ironkeep couldn't be built. This is what went wrong:
echo.
type "%LOGS%\build.log"
echo.
pause
exit /b 1

:sdk
rem Looked for by its full path. A pipe that starts with a missing program ends the whole script without a word, and a fresh install isn't on this window's path yet.
set "NET=%ProgramFiles%\dotnet\dotnet.exe"
if not exist "%NET%" for %%D in (dotnet.exe) do set "NET=%%~$PATH:D"
if not exist "%NET%" exit /b 1
"%NET%" --list-sdks 2>nul | "%SYS%\findstr.exe" /b "10." >nul
exit /b %errorlevel%

:quit
if exist "%EXE%" start "" "%EXE%" --quit
"%SYS%\timeout.exe" /t 4 /nobreak >nul
:running
"%SYS%\tasklist.exe" /fi "imagename eq Ironkeep.exe" 2>nul | "%SYS%\find.exe" /i "Ironkeep.exe" >nul
exit /b %errorlevel%
