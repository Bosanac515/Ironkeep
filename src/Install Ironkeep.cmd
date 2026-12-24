@echo off
rem Puts Ironkeep in Program Files, where only an admin can change it. Run it again to update.
rem The only thing that runs as admin is robocopy, Microsoft's own copy tool.
setlocal
title Install Ironkeep
set "NoDefaultCurrentDirectoryInExePath=1"
cd /d "%~dp0"
set "SYS=%SystemRoot%\System32"
set "PS=%SYS%\WindowsPowerShell\v1.0\powershell.exe"
set "FROM=%~dp0app"
set "TO=%ProgramFiles%\BosaTek Ironkeep"
set "EXE=%TO%\Ironkeep.exe"
set "NET=%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\10.*"
if not exist "%FROM%\Ironkeep.exe" goto missing

if exist "%NET%" goto copy
echo Ironkeep needs Microsoft's .NET 10 Desktop Runtime. Getting it from Windows' own app catalog.
echo Windows asks for your permission.
echo.
"%LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe" install -e --id Microsoft.DotNet.DesktopRuntime.10 --source winget
if not exist "%NET%" goto nonet

:copy
rem An open Ironkeep keeps its files busy. This asks it to close, first its window, then the part that watches in the background.
call :running
if errorlevel 1 goto place
"%SYS%\taskkill.exe" /im Ironkeep.exe >nul 2>&1
"%SYS%\timeout.exe" /t 3 /nobreak >nul
call :running
if errorlevel 1 goto place
if exist "%EXE%" start "" "%EXE%" --quit
"%SYS%\timeout.exe" /t 4 /nobreak >nul

:place
echo.
echo Copying Ironkeep to Program Files. Windows asks for your permission.
"%PS%" -NoProfile -Command "$q = [char]34; try { $p = Start-Process ($env:SYS + '\robocopy.exe') -ArgumentList ($q + $env:FROM + $q), ($q + $env:TO + $q), '/MIR', '/R:8', '/W:2' -Verb RunAs -Wait -PassThru -WindowStyle Hidden; exit $p.ExitCode } catch { exit 99 }"
rem Robocopy ends with less than 8 when everything was copied.
if errorlevel 8 goto failed
if not exist "%EXE%" goto failed

rem Smart App Control blocks every unsigned program and can't make exceptions.
"%SYS%\reg.exe" query "HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy" /v VerifiedAndReputablePolicyState 2>nul | "%SYS%\find.exe" "0x1" >nul
if errorlevel 1 goto open
echo.
echo Smart App Control is on, so Windows will probably block Ironkeep. It's good protection, so think before you turn it off.
echo It's under Windows Security, App and browser control, Smart App Control settings.
echo.
pause

:open
"%PS%" -NoProfile -Command "$s = (New-Object -ComObject WScript.Shell).CreateShortcut([Environment]::GetFolderPath('Programs') + '\Ironkeep.lnk'); $s.TargetPath = $env:EXE; $s.Save()"
echo.
echo Ironkeep is installed. Next time, open it from the Start menu.
start "" "%EXE%"
"%SYS%\timeout.exe" /t 6 /nobreak >nul
exit /b 0

:missing
echo The app folder is missing. Copy the whole Ironkeep folder, not only this file.
echo.
pause
exit /b 1

:nonet
echo.
echo .NET wasn't installed. Get "Desktop Runtime, x64" from Microsoft's page, then run this again:
echo.
echo   https://dotnet.microsoft.com/download/dotnet/10.0
echo.
pause
exit /b 1

:failed
echo.
echo Ironkeep wasn't installed. Either Windows didn't get your permission, or Ironkeep was still open. Close it and try again.
echo.
pause
exit /b 1

:running
"%SYS%\tasklist.exe" /fi "imagename eq Ironkeep.exe" 2>nul | "%SYS%\find.exe" /i "Ironkeep.exe" >nul
exit /b %errorlevel%
