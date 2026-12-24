using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Ironkeep;

public record Ran(int Code, string Output, string Errors);

public static class Tools
{
    /// <summary>Runs a program without a window and collects what it says. Arguments are passed as a list, so nothing in them can become a command.</summary>
    public static async Task<Ran> RunAsync(string exe, IEnumerable<string> args, CancellationToken stop, IReadOnlyDictionary<string, string>? secrets = null, Action<string>? onLine = null, Stream? raw = null)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in args) start.ArgumentList.Add(a);
        foreach (var (k, v) in secrets ?? new Dictionary<string, string>()) start.Environment[k] = v; // never logged
        var name = Path.GetFileName(exe);
        Log.Write("run", $"{name} {string.Join(' ', start.ArgumentList)}");
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{name} didn't start.");
        using var kill = stop.Register(() => { try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { } });
        process.StandardInput.Close(); // a program that asks a question gets "no answer" instead of hanging
        var output = new StringBuilder();
        async Task ReadOutput()
        {
            if (raw is not null) { await process.StandardOutput.BaseStream.CopyToAsync(raw, CancellationToken.None); return; }
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line) { output.AppendLine(line); onLine?.Invoke(line); }
        }
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await Task.WhenAll(ReadOutput(), errors);
        await process.WaitForExitAsync(CancellationToken.None);
        stop.ThrowIfCancellationRequested();
        var said = await errors;
        Log.Write("run", $"{name} finished with {process.ExitCode}{(said.Length > 0 ? $": {said.Trim()[..Math.Min(said.Trim().Length, 500)]}" : "")}");
        return new(process.ExitCode, output.ToString(), said);
    }

    /// <summary>Tests look at what would run instead of running it.</summary>
    public static Func<string, string[], bool, int?>? ShowInstead { get; set; }

    /// <summary>Runs a program in its own window so you can see it work and answer its questions. Null means it was never started.</summary>
    public static async Task<int?> ShowAsync(string exe, IEnumerable<string> args, bool admin = false)
    {
        if (ShowInstead is { } pretend) return pretend(exe, [.. args], admin);
        var start = new ProcessStartInfo(exe) { UseShellExecute = true };
        if (admin) start.Verb = "runas";
        foreach (var a in args) start.ArgumentList.Add(a);
        Log.Write("run", $"{(admin ? "as admin: " : "")}{Path.GetFileName(exe)} {string.Join(' ', start.ArgumentList)}");
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            await process.WaitForExitAsync();
            Log.Write("run", $"{Path.GetFileName(exe)} finished with {process.ExitCode}");
            return process.ExitCode;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { Log.Write("run", "you said no to the Windows prompt"); return null; }
    }

    static string Programs(params string[] parts) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), .. parts]);
    static string Local(params string[] parts) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), .. parts]);
    static string? Existing(string path) => File.Exists(path) ? path : null;

    public static string? KeePassXC => Existing(Programs("KeePassXC", "KeePassXC.exe"));
    public static string? WireGuard => Existing(Programs("WireGuard", "wireguard.exe"));
    public static string? Restic
    {
        get
        {
            var packages = Local("Microsoft", "WinGet", "Packages");
            return Existing(Local("Microsoft", "WinGet", "Links", "restic.exe")) ?? (Directory.Exists(packages)
                ? Directory.GetDirectories(packages, "restic.restic_*").SelectMany(d => Directory.GetFiles(d, "restic*.exe", SearchOption.AllDirectories)).OrderDescending().FirstOrDefault()
                : null);
        }
    }

    public static Version? VersionOf(string exe)
    {
        var v = FileVersionInfo.GetVersionInfo(exe);
        return v.FileMajorPart + v.FileMinorPart == 0 ? null : new(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart);
    }
}

public record AppUpdate(string Name, string Id, string Installed, string Available);

/// <summary>App updates through Windows' own package manager.</summary>
public static partial class Winget
{
    public static string? Exe { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe") is var p && File.Exists(p) ? p : null;

    public static async Task<List<AppUpdate>> UpdatesAsync(CancellationToken stop)
    {
        var ran = await Tools.RunAsync(Exe!, ["upgrade", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"], stop);
        return Parse(ran.Output);
    }

    /// <summary>winget has no machine-readable list, so this reads its table from the right, where columns have no spaces. Works in any language.</summary>
    public static List<AppUpdate> Parse(string output)
    {
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).Select(l => l[(l.LastIndexOf('\r') + 1)..].TrimEnd()).ToList();
        var updates = new List<AppUpdate>();
        var inTable = false;
        foreach (var line in lines)
        {
            if (line.Length > 10 && line.All(c => c == '-')) { inTable = true; continue; }
            if (inTable && Row().Match(line) is { Success: true } m && !updates.Any(u => u.Id == m.Groups["id"].Value))
                updates.Add(new(m.Groups["name"].Value.Trim(), m.Groups["id"].Value, m.Groups["old"].Value.Trim(), m.Groups["new"].Value));
        }
        return updates;
    }

    [GeneratedRegex(@"^(?<name>.+?)\s+(?<id>[^\s.]+(?:\.[^\s.]+)+)\s+(?<old>(?:[<>]\s)?\S+)\s+(?<new>\S+)(?:\s+winget)?$")]
    private static partial Regex Row();

    /// <summary>A shortened or odd-looking ID can't be passed on safely.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.+_\-]*$")]
    private static partial Regex GoodId();
    public static bool CanInstall(string id) => GoodId().IsMatch(id);

    public static Task<int?> UpdateAsync(string id) => CanInstall(id) ? Tools.ShowAsync(Exe!, ["upgrade", "--id", id, "-e", "--source", "winget"]) : throw new ArgumentException("Not a package ID.", nameof(id));
    public static Task<int?> InstallAsync(string id, string source = "winget") => CanInstall(id) ? Tools.ShowAsync(Exe!, ["install", "--id", id, "-e", "--source", source]) : throw new ArgumentException("Not a package ID.", nameof(id));
}

/// <summary>
/// The only things Ironkeep does with admin rights. Each one runs a program that Microsoft signed, from its own folder,
/// after the Windows prompt. Ironkeep's own code never runs as admin. Anything that isn't fixed text is checked or quoted here.
/// </summary>
public static partial class Admin
{
    static string System32(params string[] parts) => Path.Combine([Environment.SystemDirectory, .. parts]);
    static readonly string[] networks = ["public", "private", "domain"];

    // PowerShell normally looks for its commands in your Documents folder first, where malware could leave a fake one
    // for the admin window to run. This limits it to the ones that came with Windows.
    const string Safely = "$env:PSModulePath = \"$PSHOME\\Modules\"; $ErrorActionPreference = 'Stop'; ";
    static Task<int?> PowerShellAsync(string command) =>
        Tools.ShowAsync(System32("WindowsPowerShell", "v1.0", "powershell.exe"), ["-NoProfile", "-NonInteractive", "-Command", Safely + command], admin: true);

    static Task<int?> DefenderAsync(params string[] args) =>
        Tools.ShowAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe"), args, admin: true);

    static Task<int?> FirewallToolAsync(params string[] args) => Tools.ShowAsync(System32("netsh.exe"), ["advfirewall", .. args], admin: true);

    /// <summary>Turns any text into one PowerShell string that can't end early. PowerShell also accepts curly quotes as quotes.</summary>
    public static string Quote(string text)
    {
        if (text.Any(char.IsControl) || text.Contains('"')) throw new ArgumentException("That name has characters Windows doesn't allow.", nameof(text));
        return $"'{Quotes().Replace(text, "$0$0")}'";
    }
    [GeneratedRegex("['\u2018\u2019\u201A\u201B]")] private static partial Regex Quotes();

    public static Task<int?> FirewallAsync(IEnumerable<string> profiles, bool on)
    {
        var chosen = profiles.Select(p => p == "work" ? "domain" : p).Where(networks.Contains).Distinct().ToList();
        if (chosen.Count == 0) throw new ArgumentException("No known network type.", nameof(profiles));
        var target = chosen.Count == networks.Length ? "allprofiles" : chosen.Count == 1 ? chosen[0] + "profile" : null;
        return target is not null
            ? FirewallToolAsync("set", target, "state", on ? "on" : "off")
            // Two of three: one prompt instead of two.
            : PowerShellAsync($"Set-NetFirewallProfile -Name {string.Join(',', chosen)} -Enabled {(on ? "True" : "False")}");
    }

    static string Program(string path) => Trust.IsLocal(path) && !path.Contains('"') ? $"program={path}" : throw new ArgumentException("Not a program on this PC.", nameof(path));
    static string Name(string name) => name.Contains('"') || name.Any(char.IsControl) ? throw new ArgumentException("That rule can't be changed from here.", nameof(name)) : $"name={name}";

    /// <summary>Stops one program from going online.</summary>
    public static Task<int?> BlockAsync(string rule, string program) => FirewallToolAsync("firewall", "add", "rule", Name(rule), "dir=out", Program(program), "action=block", "enable=yes");

    /// <summary>Only removes rules Ironkeep made.</summary>
    public static Task<int?> RemoveRuleAsync(string rule) => rule.StartsWith(Network.BlockPrefix, StringComparison.Ordinal)
        ? FirewallToolAsync("firewall", "delete", "rule", Name(rule), "dir=out") : throw new ArgumentException("Not one of Ironkeep's rules.", nameof(rule));

    public static Task<int?> SwitchRuleAsync(string rule, string program, bool on) => FirewallToolAsync("firewall", "set", "rule", Name(rule), "dir=in", Program(program), "new", $"enable={(on ? "yes" : "no")}");

    const string LinuxId = "{40E0AC32-46A5-438A-A0B2-2B479E8F2E90}"; // Microsoft's fixed ID for WSL

    /// <summary>Lets devices on private networks reach one port, in Windows and in Linux.</summary>
    public static Task<int?> PortAsync(int port, bool open)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var name = $"{Network.PortPrefix}{port.ToString(CultureInfo.InvariantCulture)}";
        var close = $"Remove-NetFirewallRule -Name '{name}' -ErrorAction SilentlyContinue; if (Get-Command Remove-NetFirewallHyperVRule -ErrorAction SilentlyContinue) {{ Remove-NetFirewallHyperVRule -Name '{name}' -ErrorAction SilentlyContinue }}";
        // The Linux half is only added where Windows can limit it to private networks. If either half fails, neither stays.
        return PowerShellAsync(open
            ? $"try {{ New-NetFirewallRule -Name '{name}' -DisplayName '{name}' -Direction Inbound -Protocol TCP -LocalPort {port} -Profile Private -Action Allow | Out-Null; $linux = Get-Command New-NetFirewallHyperVRule -ErrorAction SilentlyContinue; if ($linux -and $linux.Parameters.ContainsKey('Profiles')) {{ New-NetFirewallHyperVRule -Name '{name}' -DisplayName '{name}' -Direction Inbound -VMCreatorId '{LinuxId}' -Protocol TCP -LocalPorts {port} -Profiles Private -Action Allow | Out-Null }} }} catch {{ {close}; exit 1 }}"
            : close);
    }

    public static Task<int?> DiagnosticsAsync(int? level)
    {
        const string key = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection";
        return Tools.ShowAsync(System32("reg.exe"), level is null
            ? ["delete", key, "/v", "AllowTelemetry", "/f"]
            : ["add", key, "/v", "AllowTelemetry", "/t", "REG_DWORD", "/d", PrivacySwitch.Text(Math.Clamp(level.Value, 0, 3))!, "/f"], admin: true);
    }

    /// <summary>0 worked, 2 means Windows already made one in the last day.</summary>
    public static Task<int?> RestorePointAsync() => PowerShellAsync("try { Checkpoint-Computer -Description 'Ironkeep' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop -WarningVariable w; if ($w) { exit 2 } } catch { exit 1 }");

    static string Drive => Letter(Environment.SystemDirectory[..2].ToUpperInvariant());
    static string Resize(int gb) => $"& \"$s\\vssadmin.exe\" resize shadowstorage /for={Drive} /on={Drive} /maxsize={Math.Clamp(gb, 1, 400)}GB";

    /// <summary>
    /// Turns System Protection on for the Windows drive, sets how much room it may use, and makes the first restore point.
    /// 0 worked, 1 couldn't make a point, 2 already had one from today, 4 couldn't be turned on, 5 worked without the limit.
    /// </summary>
    public static Task<int?> RestoreSetUpAsync(int gb) => PowerShellAsync(
        $"$s = [Environment]::SystemDirectory; try {{ Enable-ComputerRestore -Drive '{Drive}\\' }} catch {{ exit 4 }}; {Resize(gb)}; $sized = $LASTEXITCODE; "
        + "try { Checkpoint-Computer -Description 'Ironkeep' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop -WarningVariable w; if ($w) { exit 2 } } catch { exit 1 }; "
        + $"if ($sized) {{ {Resize(gb)}; if ($LASTEXITCODE) {{ exit 5 }} }}; exit 0"); // Windows may only accept a limit once there's a first point
    public static Task<int?> RestoreLimitAsync(int gb) => PowerShellAsync($"$s = [Environment]::SystemDirectory; {Resize(gb)}; exit $LASTEXITCODE");

    /// <summary>Reads how much room restore points use and how many there are. See <see cref="Restore.Unpack"/>.</summary>
    public static Task<int?> RestoreStateAsync() => PowerShellAsync(
        $"$d = (Get-CimInstance Win32_Volume -Filter 'DriveLetter=\"{Drive}\"').DeviceID; $v = Get-CimInstance Win32_ShadowStorage | Where-Object {{ $_.Volume.DeviceID -eq $d }} | Select-Object -First 1; "
        + "$n = @(Get-ComputerRestorePoint -ErrorAction SilentlyContinue).Count; $u = 0; $m = 0; if ($v) { $u = [int][math]::Min(4094, [math]::Round($v.UsedSpace / 107374182.4)); $m = [int][math]::Min(4095, [math]::Round($v.MaxSpace / 107374182.4)) }; "
        + "exit (1073741824 + $u * 262144 + $m * 64 + [math]::Min(63, $n))");

    /// <summary>Halves the file Windows saves memory into. Fast startup still works, but Hibernate goes away until it's set back.</summary>
    public static Task<int?> HibernateAsync(bool small) => Tools.ShowAsync(System32("powercfg.exe"), ["/hibernate", "/type", small ? "reduced" : "full"], admin: true);

    /// <summary>Several firewall changes with one Windows prompt. Ends with how many Windows refused.</summary>
    public static Task<int?> FirewallRulesAsync(IReadOnlyList<(string Name, string Program, string Do)> changes)
    {
        if (changes.Count == 0) throw new ArgumentException("Nothing to change.", nameof(changes));
        string[] Words((string Name, string Program, string Do) c) => c.Do switch
        {
            "block" => ["add", "rule", Name(c.Name), "dir=out", Program(c.Program), "action=block", "enable=yes"],
            "unblock" when c.Name.StartsWith(Network.BlockPrefix, StringComparison.Ordinal) => ["delete", "rule", Name(c.Name), "dir=out"],
            "on" or "off" => ["set", "rule", Name(c.Name), "dir=in", Program(c.Program), "new", $"enable={(c.Do == "on" ? "yes" : "no")}"],
            _ => throw new ArgumentException("Not one of Ironkeep's changes.", nameof(changes))
        };
        var all = changes.Select(Words).ToList();
        return all.Count == 1 ? FirewallToolAsync(["firewall", .. all[0]])
            : PowerShellAsync($"$s = [Environment]::SystemDirectory; $no = 0; {string.Join("; ", all.Select(a => $"& \"$s\\netsh.exe\" 'advfirewall' 'firewall' {string.Join(' ', a.Select(Quote))}; if ($LASTEXITCODE) {{ $no++ }}"))}; exit $no");
    }

    public static Task<int?> ScanAsync(bool full) => DefenderAsync("-Scan", "-ScanType", full ? "2" : "1");
    public static Task<int?> ScanAsync(string path) => Trust.IsLocal(path) ? DefenderAsync("-Scan", "-ScanType", "3", "-File", path) : throw new ArgumentException("Not a place on this PC.", nameof(path));
    public static Task<int?> UpdateDefenderAsync() => DefenderAsync("-SignatureUpdate");

    /// <summary>Restarts the PC.</summary>
    public static Task<int?> OfflineScanAsync() => PowerShellAsync("Start-MpWDOScan");

    public static Task<int?> RemoveThreatsAsync() => PowerShellAsync("Remove-MpThreat");
    public static Task<int?> AllowThreatAsync(long id, bool allow) => PowerShellAsync(allow
        ? $"Add-MpPreference -ThreatIDDefaultAction_Ids {id.ToString(CultureInfo.InvariantCulture)} -ThreatIDDefaultAction_Actions Allow"
        : $"Remove-MpPreference -ThreatIDDefaultAction_Ids {id.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>All chosen options in one go, so Windows asks once.</summary>
    public static Task<int?> DefenderOptionsAsync(IReadOnlyList<(DefenderSwitch Switch, bool On)> options, IReadOnlyList<string>? letIn = null) => options.Count == 0 || options.Any(o => !Defense.Switches.Contains(o.Switch)) || letIn?.Any(p => Defense.WhyNotAllow(p) is not null) == true
        ? throw new ArgumentException("Not a known option.", nameof(options))
        : PowerShellAsync(string.Join("; ", OptionSteps(options, letIn ?? [])));

    static IEnumerable<string> OptionSteps(IReadOnlyList<(DefenderSwitch Switch, bool On)> options, IReadOnlyList<string> letIn)
    {
        // Allowed apps always go first, so nothing you picked is ever locked out. Ironkeep needs it too, or it couldn't recycle files in Documents.
        if (options.Any(o => o is { Switch.Id: "ransomware", On: true })) yield return $"Add-MpPreference -ControlledFolderAccessAllowedApplications {string.Join(',', letIn.Prepend(Defense.Own[0]).Select(Quote))}";
        if (options.Where(o => o.Switch.Rule is null).ToList() is { Count: > 0 } plain)
            yield return $"Set-MpPreference {string.Join(' ', plain.Select(o => $"-{o.Switch.Setting} {(o.On ? o.Switch.OnValue : o.Switch.OffValue)}"))}";
        foreach (var (s, on) in options.Where(o => o.Switch.Rule is not null))
        {
            var own = $"-AttackSurfaceReductionOnlyExclusions {string.Join(',', Defense.Own.Select(Quote))}";
            // Ironkeep is let in before the rule goes on. If that step fails, the rule stays off, so it can't lock itself out.
            if (on) yield return $"Add-MpPreference -AttackSurfaceReductionOnlyExclusions {string.Join(',', Defense.Own.Concat(letIn).Select(Quote))}";
            yield return $"Add-MpPreference -AttackSurfaceReductionRules_Ids {s.Rule} -AttackSurfaceReductionRules_Actions {(on ? s.OnValue : s.OffValue)}";
            if (!on) yield return $"Remove-MpPreference {own} -ErrorAction SilentlyContinue";
        }
    }

    /// <summary>Lets one program past the unfamiliar apps rule, or lets it save into protected folders. Defender still scans it for malware.</summary>
    public static Task<int?> AllowAppAsync(string program, bool allow, bool saving) => !Trust.IsLocal(program) || (allow && Defense.WhyNotAllow(program) is not null)
        ? throw new ArgumentException("Not a program that can be allowed.", nameof(program))
        : PowerShellAsync($"{(allow ? "Add" : "Remove")}-MpPreference -{(saving ? "ControlledFolderAccessAllowedApplications" : "AttackSurfaceReductionOnlyExclusions")} {Quote(program)}");

    public static Task<int?> TrustAsync(IReadOnlyList<string> places, bool skip) =>
        PowerShellAsync($"{(skip ? "Add" : "Remove")}-MpPreference -ExclusionPath {string.Join(',', places.Select(Quote))}");

    /// <summary>
    /// Runs Microsoft's Windows File Recovery. Its shortcut sits in a folder any app of yours can write to, so an admin window
    /// asks Windows where the real one is installed and starts that. 3 means it isn't installed.
    /// </summary>
    public static Task<int?> RecoverAsync(string drive, string filter, string to, bool thorough) => PowerShellAsync(
        "$app = Get-AppxPackage -AllUsers -Name 'Microsoft.WindowsFileRecovery' | Where-Object { $_.PublisherId -eq '8wekyb3d8bbwe' -and $_.SignatureKind -eq 'Store' } | Select-Object -Last 1; if (-not $app) { exit 3 }; "
        + "$tool = Get-ChildItem -LiteralPath $app.InstallLocation -Filter 'winfr.exe' -Recurse | Select-Object -First 1; if (-not $tool) { exit 3 }; "
        + $"& $tool.FullName {Quote(Letter(drive))} {Quote(ForTool(to))} {(thorough ? "'/extensive'" : "'/regular'")} '/n' {Quote(ForTool(filter))} '/a' '/o:b'; exit $LASTEXITCODE");

    // Windows PowerShell puts quotes around text with spaces, and a lone backslash before the last quote would swallow it.
    static string ForTool(string text) => text.Contains(' ') && text.EndsWith('\\') ? text + '\\' : text;

    static string Letter(string drive) => drive is [>= 'A' and <= 'Z', ':'] ? drive : throw new ArgumentException("Not a drive.", nameof(drive));
    /// <summary>Lets Windows pick the right treatment: trim for an SSD, defragment for a hard drive.</summary>
    public static Task<int?> OptimizeAsync(string drive) => Tools.ShowAsync(System32("defrag.exe"), [Letter(drive), "/O", "/U"], admin: true);
    /// <summary>Looks for errors while Windows keeps running. 0 means none.</summary>
    public static Task<int?> CheckDriveAsync(string drive) => Tools.ShowAsync(System32("chkdsk.exe"), [Letter(drive), "/scan"], admin: true);
    /// <summary>Repairs Windows' own files from Microsoft's originals.</summary>
    public static Task<int?> RepairAsync() => PowerShellAsync("$s = [Environment]::SystemDirectory; & \"$s\\Dism.exe\" /Online /Cleanup-Image /RestoreHealth; & \"$s\\sfc.exe\" /scannow; exit $LASTEXITCODE");
    /// <summary>Lets Windows remove update files it has already replaced. It decides what's safe, and it can take a while.</summary>
    public static Task<int?> ClearOldUpdatesAsync() => Tools.ShowAsync(System32("Dism.exe"), ["/Online", "/Cleanup-Image", "/StartComponentCleanup"], admin: true);

    /// <summary>
    /// Installs chosen updates that Windows Update already found for this PC. With a restore point first, if asked.
    /// 0 worked, 3 worked and needs a restart, 4 they aren't offered any more, 1 something failed.
    /// </summary>
    public static Task<int?> InstallUpdatesAsync(IReadOnlyList<string> ids, bool restorePoint)
    {
        if (ids.Count == 0 || ids.Any(i => !Guid.TryParseExact(i, "D", out _))) throw new ArgumentException("Not an update ID.", nameof(ids));
        return PowerShellAsync(
            (restorePoint ? "try { Checkpoint-Computer -Description 'Ironkeep, before updates' -RestorePointType DEVICE_DRIVER_INSTALL -WarningAction SilentlyContinue } catch { }; " : "")
            + "$session = New-Object -ComObject Microsoft.Update.Session; $list = New-Object -ComObject Microsoft.Update.UpdateColl; "
            + $"foreach ($u in $session.CreateUpdateSearcher().Search('IsInstalled=0 and IsHidden=0').Updates) {{ if ({string.Join(',', ids.Select(i => $"'{i}'"))} -contains $u.Identity.UpdateID) {{ if (-not $u.EulaAccepted) {{ $u.AcceptEula() }}; Write-Host $u.Title; [void]$list.Add($u) }} }}; "
            + "if ($list.Count -eq 0) { exit 4 }; Write-Host 'Downloading'; $get = $session.CreateUpdateDownloader(); $get.Updates = $list; [void]$get.Download(); "
            + "Write-Host 'Installing. Your screen may flicker, and that is normal.'; $put = $session.CreateUpdateInstaller(); $put.Updates = $list; $done = $put.Install(); "
            + "if ($done.ResultCode -ne 2) { exit 1 }; if ($done.RebootRequired) { exit 3 }; exit 0");
    }

    /// <summary>
    /// Reads Windows' own log of file changes and sends back only the lines about deleting. The answer comes through a pipe that
    /// Ironkeep opened, so the admin window never writes a file, and Ironkeep can't borrow its rights through it.
    /// </summary>
    public static Task<int?> DeletedNamesAsync(string drive, string pipe) => !Guid.TryParseExact(pipe, "N", out _) ? throw new ArgumentException("Not a pipe of Ironkeep's.", nameof(pipe)) : PowerShellAsync(
        "[Console]::OutputEncoding = [Text.Encoding]::UTF8; $s = [Environment]::SystemDirectory; "
        + $"$p = New-Object IO.Pipes.NamedPipeClientStream('.', 'ironkeep-{pipe}', [IO.Pipes.PipeDirection]::Out, [IO.Pipes.PipeOptions]::None, [Security.Principal.TokenImpersonationLevel]::Anonymous); $p.Connect(5000); $w = New-Object IO.StreamWriter($p, (New-Object Text.UTF8Encoding($false))); "
        + $"Write-Host 'Reading the names of deleted files. This can take a minute.'; $first = $true; $keep = New-Object 'Collections.Generic.Queue[string]'; & \"$s\\fsutil.exe\" usn readjournal {Letter(drive)} csv | ForEach-Object {{ if ($first -and $_ -match '^\\d+,') {{ $w.WriteLine('first ' + $_); $first = $false }}; if ($_.Contains('0x80000200')) {{ $keep.Enqueue($_); if ($keep.Count -gt 60000) {{ [void]$keep.Dequeue() }} }} }}; "
        + "$code = $LASTEXITCODE; foreach ($line in $keep) { $w.WriteLine($line) }; $w.Flush(); $w.Dispose(); exit $code");

    public static Task<int?> ClearDeliveryAsync() => PowerShellAsync("Delete-DeliveryOptimizationCache -Force");
}
