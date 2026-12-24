$path = $env:Path
$env:Path = ($path -split ';' | Where-Object { $_ -notmatch 'dotnet' }) -join ';'
Write-Host "where: $(where.exe dotnet 2>&1)"
(Get-Content 'Start Ironkeep.cmd') -replace '^@echo off', 'echo on' | Set-Content "$env:RUNNER_TEMP\s.cmd"
Copy-Item 'Start Ironkeep.cmd' "$env:RUNNER_TEMP\plain.cmd"
@'
@echo off
dotnet --list-sdks 2>nul | "%SystemRoot%\System32\findstr.exe" /b "10." >nul
echo after pipe %errorlevel%
if errorlevel 1 (
  echo in block
  pause
  exit /b 1
)
echo past block
'@ | Set-Content "$env:RUNNER_TEMP\mini.cmd"
foreach ($n in 's', 'plain', 'mini') {
  $o = "$env:RUNNER_TEMP\$n.txt"; $c = [Diagnostics.Stopwatch]::StartNew()
  $p = Start-Process cmd.exe -ArgumentList "/c `"`"$env:RUNNER_TEMP\$n.cmd`" > `"$o`" 2>&1`"" -PassThru; $null = $p.Handle
  $e = $p.WaitForExit(12000); Write-Host "=== $n ended=$e code=$(if ($e) { $p.ExitCode }) after $($c.Elapsed.TotalSeconds)"
  if (-not $e) { taskkill /t /f /pid $p.Id | Out-Null; Start-Sleep 1 }
  Get-Content $o
}
exit 1
