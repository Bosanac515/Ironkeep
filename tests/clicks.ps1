# Clicks through every page like a person, and measures how long the window can't answer. Twice, because the second click should be instant.
# Only for GitHub's throwaway machines, because it starts with settings of its own.
if ($env:GITHUB_ACTIONS -ne 'true') { throw "This replaces Ironkeep's settings, so it only runs on GitHub's throwaway machines." }
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @'
using System; using System.Diagnostics; using System.Runtime.InteropServices; using System.Threading;
public static class Window {
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr w, uint m, IntPtr a, IntPtr b, uint how, uint wait, out IntPtr r);
    // Asks the window "are you there?" over and over. A window that's busy drawing or waiting answers late.
    public static string Tool; public static int Pid; public static string Caught = "";
    static void Look() { var p = Process.Start(new ProcessStartInfo(Tool, "report -p " + Pid) { RedirectStandardOutput = true, UseShellExecute = false }); Caught += p.StandardOutput.ReadToEnd(); }
    public static int[] Watch(IntPtr window, int forMs) {
        var all = Stopwatch.StartNew(); long worst = 0, stuck = 0;
        while (all.ElapsedMilliseconds < forMs) {
            var one = Stopwatch.StartNew(); IntPtr r;
            if (Tool != null && SendMessageTimeout(window, 0, IntPtr.Zero, IntPtr.Zero, 0, 700, out r) == IntPtr.Zero && Caught.Length < 60000) Look();
            SendMessageTimeout(window, 0, IntPtr.Zero, IntPtr.Zero, 0, 30000, out r);
            var took = one.ElapsedMilliseconds; if (took > worst) worst = took; if (took > 50) stuck += took;
            Thread.Sleep(4);
        }
        return new[] { (int)worst, (int)stuck };
    }
}
'@
$data = "$env:LOCALAPPDATA\Ironkeep"
Get-Process Ironkeep -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory $data | Out-Null
'{"GuideSeen":true,"ClosedGroups":[]}' | Set-Content "$data\settings.json"
dotnet build src -c Release -v q --nologo | Out-Null
$app = Start-Process "$env:LOCALAPPDATA\Ironkeep-build\bin\Ironkeep\release\Ironkeep.exe" -PassThru
foreach ($i in 1..60) { Start-Sleep 1; $app.Refresh(); if ($app.MainWindowHandle -ne 0) { break } }
Start-Sleep ([int]($env:LOOK_FIRST ?? 25)) # someone reads the Health page first
$ui = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
$button = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::ControlTypeProperty), ([System.Windows.Automation.ControlType]::Button)
$nav = @{}; foreach ($b in $ui.FindAll('Descendants', $button)) { $n = ($b.Current.Name -split ',')[0]; if (-not $nav[$n]) { $nav[$n] = $b } }
$pages = 'Security', 'Arrivals', 'Firewall', 'Privacy', 'Passwords', 'VPN', 'Backup', 'Storage', 'Startup', 'Performance', 'Updates', 'Apps', 'Gaming', 'Advisor', 'Add-ons', 'Developer', 'History', 'Settings', 'Health'
$slow = 0
dotnet tool install --tool-path "$env:RUNNER_TEMP\tools" dotnet-stack | Out-Null
[Window]::Tool = "$env:RUNNER_TEMP\tools\dotnet-stack.exe"; [Window]::Pid = $app.Id
foreach ($round in 1, 2) {
    foreach ($p in $pages) {
        $nav[$p].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $worst, $stuck = [Window]::Watch($app.MainWindowHandle, 2500)
        if ($worst -gt $slow) { $slow = $worst }
        Write-Host ("click {0} {1,-12} longest freeze {2,5} ms, frozen in all {3,5} ms" -f $round, $p, $worst, $stuck)
    }
}
Start-Sleep 20
Write-Host '--- stacks'; Write-Host ([Window]::Caught); Write-Host '--- log'
Get-Content "$data\logs\*.log" | Where-Object { $_ -match '\[page\]|\[crash\]|\[window\]|Exception' }
Stop-Process $app -Force
if ($env:MAX_FREEZE -and $slow -gt [int]$env:MAX_FREEZE) { Write-Host "Clicks: the window froze for $slow ms."; exit 1 }
Write-Host "Clicks: longest freeze $slow ms."
