# Does what someone new does: unpacks the download, starts it without and with .NET, copies it for another PC and installs that.
# Only for GitHub's throwaway machines, because it really installs things.
if ($env:GITHUB_ACTIONS -ne 'true') { throw "This installs things, so it only runs on GitHub's throwaway machines." }
$ErrorActionPreference = 'Stop'
$script:bad = 0
$shots = New-Item -ItemType Directory -Force "$env:RUNNER_TEMP\shots"
Add-Type -AssemblyName System.Drawing, System.Windows.Forms

function Is($what, $good, $said = '') {
    if (-not $good) { $script:bad++ }
    Write-Host ("{0} {1} {2}" -f $(if ($good) { 'ok  ' } else { 'FAIL' }), $what, $said)
}
# In a window of its own, like a double-click. A script that waits for a key is stopped after the time is up.
function Run($file, $seconds, $keys) {
    $out = "$env:RUNNER_TEMP\out$([guid]::NewGuid()).txt" # Ironkeep keeps the last one open while it runs
    $typed = if ($keys) { '< "' + $keys + '"' }
    $p = Start-Process cmd.exe -ArgumentList "/c `"`"$file`" $typed > `"$out`" 2>&1`"" -PassThru
    $null = $p.Handle
    $ended = $p.WaitForExit($seconds * 1000)
    if (-not $ended) { taskkill /t /f /pid $p.Id | Out-Null; Start-Sleep 1 }
    [pscustomobject]@{ Ended = $ended; Code = $(if ($ended) { $p.ExitCode }); Said = (Get-Content $out -Raw) }
}
function Open { @(Get-Process Ironkeep -ErrorAction SilentlyContinue) }
function Shot($name) {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $pic = New-Object System.Drawing.Bitmap $b.Width, $b.Height
    [System.Drawing.Graphics]::FromImage($pic).CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $pic.Save("$shots\$name.png")
}
function Close { taskkill /im Ironkeep.exe 2>&1 | Out-Null; Start-Sleep 4 }

git archive --format=zip -o "$env:RUNNER_TEMP\Ironkeep-main.zip" HEAD
$folder = "$env:USERPROFILE\Downloads\Ironkeep-main"
Expand-Archive "$env:RUNNER_TEMP\Ironkeep-main.zip" $folder -Force

# A PC without .NET: moved out of the way, and off the path.
$path = $env:Path
Rename-Item "$env:ProgramFiles\dotnet" 'dotnet-away'
$env:Path = ($path -split ';' | Where-Object { $_ -notmatch 'dotnet' }) -join ';'
$r = Run "$folder\Start Ironkeep.cmd" 15
Is 'without .NET it stays open and asks first' (-not $r.Ended -and $r.Said -match 'Press any key' -and -not (Test-Path "$env:ProgramFiles\dotnet")) "ended $($r.Ended)`n$($r.Said)"
if (Test-Path "$env:LOCALAPPDATA\Microsoft\WindowsApps\winget.exe") {
    Set-Content "$env:RUNNER_TEMP\keys.txt" "x`r`nY`r`nY`r`n"
    $r = Run "$folder\Start Ironkeep.cmd" 600 "$env:RUNNER_TEMP\keys.txt"
    $tail = ($r.Said -split "`n" | Where-Object { $_ -match '[A-Za-z]{4}' }) -join "`n"
    Is 'after a key it installs .NET and carries on by itself' ($r.Said -match 'Successfully installed' -and $r.Said -match 'Getting Ironkeep ready') "`n$tail"
    # Windows still counts the hidden .NET as installed, so this new one comes without its runtime and can't build. A good test of a broken one.
    Is 'and says why when .NET is broken' ($r.Said -match "couldn't be built" -and $r.Said -match 'framework' -and $r.Said -notmatch 'antivirus')
} else { Write-Host 'skip installing .NET: no winget here' }
if (Test-Path "$env:ProgramFiles\dotnet") { Remove-Item "$env:ProgramFiles\dotnet" -Recurse -Force }
Rename-Item "$env:ProgramFiles\dotnet-away" 'dotnet'
$env:Path = $path

$r = Run "$folder\Start Ironkeep.cmd" 240
Is 'with .NET it builds and opens' ($r.Ended -and $r.Code -eq 0 -and (Open).Count -eq 1) "code $($r.Code), open $((Open).Count)`n$($r.Said)"
Start-Sleep 25; Shot 'health'
Is 'it stays open' ((Open).Count -eq 1)
Is 'and is in the Start menu' (Test-Path "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Ironkeep.lnk")

$r = Run "$folder\Copy to another PC.cmd" 20
$usb = "$folder\Ironkeep for another PC"
Is 'copy for another PC' ((Test-Path "$usb\app\Ironkeep.exe") -and (Test-Path "$usb\Install Ironkeep.cmd")) "`n$($r.Said)"

$r = Run "$usb\Install Ironkeep.cmd" 120
$there = "$env:ProgramFiles\BosaTek Ironkeep\Ironkeep.exe"
Is 'install, over one that is open' ($r.Ended -and $r.Code -eq 0 -and (Test-Path $there)) "code $($r.Code)`n$($r.Said)"
Start-Sleep 8
Is 'the installed one is what opened' ((Open).Count -eq 1 -and (Open)[0].Path -eq $there) "$((Open).Path)"
Close
Is 'it closes when asked' ((Open).Count -eq 0)

$data = "$env:LOCALAPPDATA\Ironkeep"
@{ GuideSeen = $true; RemindBackup = $true; BackupTo = 'E:\Backup'; LastBackup = (Get-Date).AddDays(-9).ToString('s') } | ConvertTo-Json | Set-Content "$data\settings.json"
Start-Process $there '--remind'; Start-Sleep 12; Shot 'reminder'
Is 'the backup note waits' ((Open).Count -eq 1)
Close; Get-Process Ironkeep -ErrorAction SilentlyContinue | Stop-Process -Force

Write-Host '--- log'
Get-Content "$data\logs\*.log" | Where-Object { $_ -match '\[(app|start|crash|task|error)\]|Exception' } | Select-Object -First 60
Is 'no crashes in the log' (-not (Select-String -Path "$data\logs\*.log" -Pattern '\[crash\]' -Quiet))
if ($script:bad) { Write-Host "New user: $script:bad failed."; exit 1 }
Write-Host 'New user: all good.'
