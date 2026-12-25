using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Ironkeep;

public record Threat(long Id, string Name, int Severity, int Category, bool Active, bool Ran, int State, DateTime? When, IReadOnlyList<string> Files)
{
    public string Level => Severity switch { 5 => "Severe", 3 or 4 => "High", 2 => "Medium", 1 => "Low", _ => "Unrated" };
    // Microsoft's own numbers for what happened to a threat.
    public string Now => Active ? "Still on this PC" : State switch { 2 => "Cleaned", 3 => "Locked in quarantine", 4 => "Removed", 5 => "You allowed it", 6 => "Blocked", 102 or 103 or 104 or 105 or 107 => "Couldn't be finished", _ => "Dealt with" };
    public bool Allowed => State == 5;
    /// <summary>Security tools and unwanted apps are flagged for what they can do, not for harming you.</summary>
    public bool Tool => Name.StartsWith("HackTool", StringComparison.OrdinalIgnoreCase) || Name.StartsWith("VirTool", StringComparison.OrdinalIgnoreCase) || Name.StartsWith("PUA", StringComparison.OrdinalIgnoreCase) || Name.StartsWith("Tool:", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One Defender option: its name in Windows' own command, and the values Ironkeep may set.</summary>
public record DefenderSwitch(string Id, string Title, string Detail, string Setting, string OnValue, string OffValue, Func<int, bool> IsOn)
{
    /// <summary>Microsoft's ID when this is one of Defender's attack surface reduction rules, which are set differently.</summary>
    public string? Rule { get; init; }
    /// <summary>For an option that takes more than one setting to judge. Returns what IsOn gets.</summary>
    public Func<object, int>? Look { get; init; }
}

public static class Defense
{
    public static readonly DefenderSwitch[] Switches =
    [
        new("pua", "Block unwanted apps", "Stops adware, fake cleaners and bundled extras that aren't quite malware.", "PUAProtection", "Enabled", "Disabled", n => n == 1),
        new("network", "Block dangerous sites in every app", "Extends Edge's warnings about scam and malware sites to all your apps and browsers.", "EnableNetworkProtection", "Enabled", "Disabled", n => n == 1),
        new("ransomware", "Ransomware protection", "Only apps Windows trusts can change files in Documents, Pictures and Desktop. You choose which of your own apps to allow first. If you write code in those folders, leave this off: it can stop tools like dotnet, Python and Node from saving files, so builds fail. It never turns OneDrive on, even if Windows suggests it.", "EnableControlledFolderAccess", "Enabled", "Disabled", n => n is 1 or 3),
        new("cloud", "Check new files online", "Defender asks Microsoft about files it has never seen, so new malware is caught sooner.", "MAPSReporting", "Advanced", "Disabled", n => n > 0),
        // Several settings, but one switch. Without the last one, Defender skips the scan for good when the PC is off at that hour.
        new("daily", "Quick scan every day", "Defender plans a daily scan for 2 AM and skips it if your PC is off. This moves it to about noon and catches up after two missed days. It waits until you're not using the PC.",
            "ScanScheduleDay", $"Everyday -ScanParameters QuickScan -ScanScheduleTime 12:00:00 -ScanScheduleQuickScanTime 12:00:00 -DisableCatchupQuickScan $false", $"Everyday -ScanScheduleTime 02:00:00 -ScanScheduleQuickScanTime 00:00:00 -DisableCatchupQuickScan $true", n => n == 1)
            { Look = o => Checks.Get(o, "DisableCatchupQuickScan") is false && Checks.Number(o, "ScanScheduleDay") == 0 && Checks.Number(o, "ScanParameters") != 2 ? 1 : 0 },
        new(Unfamiliar, "Block unfamiliar apps", "Stops programs that few people have and nobody vouches for. It does a similar job to Smart App Control, but you can allow the ones you know. It may stop small tools at first.", "AttackSurfaceReductionRules_Ids", "Enabled", "Disabled", n => n is 1 or 6) { Rule = "01443614-cd74-433a-b99e-2ecdc07bfc25" },
    ];
    public const string Unfamiliar = "unfamiliar";

    /// <summary>The two files Ironkeep itself is made of. Exact files, not their folder, so nothing dropped beside them gets a free pass.</summary>
    public static string[] Own => [Path.Combine(AppContext.BaseDirectory, "Ironkeep.exe"), Path.Combine(AppContext.BaseDirectory, "Ironkeep.dll")];

    /// <summary>Swapped out by tests. Null when Defender isn't answering, usually because another antivirus is in charge.</summary>
    public static Func<Dictionary<string, int>?> Read { get; set; } = () =>
        Checks.Try(() => Checks.Wmi(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpPreference", o => Switches.ToDictionary(s => s.Id, s => s.Look?.Invoke(o) ?? (s.Rule is null ? Checks.Number(o, s.Setting) : RuleState(o, s.Rule)))).FirstOrDefault());

    static int RuleState(object o, string rule)
    {
        var ids = (Checks.Get(o, "AttackSurfaceReductionRules_Ids") as Array)?.Cast<object>().ToList() ?? [];
        var states = (Checks.Get(o, "AttackSurfaceReductionRules_Actions") as Array)?.Cast<object>().ToList() ?? [];
        var at = ids.FindIndex(i => rule.Equals(i as string, StringComparison.OrdinalIgnoreCase));
        if (at >= 0 && at < states.Count) return Convert.ToInt32(states[at], CultureInfo.InvariantCulture);
        // Defender hides some settings from apps without admin rights. The registry holds the same answer.
        return int.TryParse(Reg.Get(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows Defender\Windows Defender Exploit Guard\ASR\Rules", rule)?.ToString(), out var n) ? n : 0;
    }

    /// <summary>Programs that were stopped, newest first. Saving means ransomware protection stopped it from changing files. Swapped out by tests.</summary>
    public static Func<List<(string Path, DateTime When, bool Saving)>> Stopped { get; set; } = () =>
    {
        var found = new List<(string Path, DateTime When, bool Saving)>();
        try
        {
            using var log = new EventLogReader(new EventLogQuery("Microsoft-Windows-Windows Defender/Operational", PathType.LogName, "*[System[(EventID=1121 or EventID=1123)]]") { ReverseDirection = true });
            for (var i = 0; i < 200 && log.ReadEvent() is { } e; i++)
                using (e)
                    if (StoppedPath(e.ToXml()) is { } s) found.Add((s.Path, e.TimeCreated ?? DateTime.MinValue, s.Saving));
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException or PlatformNotSupportedException or IOException) { Log.Error("check", e); }
        return [.. found.DistinctBy(f => (f.Path.ToUpperInvariant(), f.Saving))];
    };

    /// <summary>Your apps that a new protection could stop: ones nobody signed, and for ransomware protection also games, which often save in Documents. Swapped out by tests.</summary>
    public static Func<bool, List<(string Path, string? Signer)>> MayStop { get; set; } = saving =>
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var games = Checks.Try(Games.List) ?? [];
        var all = Boost.Running().Select(b => b.Path).Concat(Startup.List().Select(a => a.Exe)).Concat(games.Select(g => g.Exe)).Concat(Installed.List().Select(a => a.Icon?.Split(',')[0].Trim('"', ' ')));
        return [.. all.OfType<string>().Where(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Trust.IsLocal(p) && !Disk.Inside(p, windows) && !Own.Contains(p, StringComparer.OrdinalIgnoreCase) && WhyNotAllow(p) is null).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => (Path: p, Signer: Trust.Signer(p))).Where(x => x.Signer is null || saving && games.Any(g => x.Path.Equals(g.Exe, StringComparison.OrdinalIgnoreCase))).Take(60)];
    };

    /// <summary>The program named in one of Defender's log entries, if one of these two protections stopped it.</summary>
    public static (string Path, bool Saving)? StoppedPath(string xml)
    {
        try
        {
            var entry = XDocument.Parse(xml);
            var data = entry.Descendants().Where(x => x.Name.LocalName == "Data").ToList();
            string? Say(string name) => data.FirstOrDefault(d => (string?)d.Attribute("Name") == name)?.Value.Trim();
            if (entry.Descendants().FirstOrDefault(x => x.Name.LocalName == "EventID")?.Value == "1123") return Trust.IsLocal(Say("Process Name")) ? (Say("Process Name")!, true) : null;
            return Say("ID")?.Trim('{', '}').Equals(Switches.First(s => s.Id == Unfamiliar).Rule, StringComparison.OrdinalIgnoreCase) == true && Trust.IsLocal(Say("Path")) ? (Say("Path")!, false) : null;
        }
        catch (XmlException) { return null; }
    }

    /// <summary>Why one program can't be let past the rule, or null when it can.</summary>
    public static string? WhyNotAllow(string program)
    {
        if (!Trust.IsLocal(program) || program.IndexOfAny(['*', '?', '%', '"', '|', '<', '>']) >= 0) return "Only one exact program on this PC can be allowed.";
        if (Disk.Inside(program, Path.Combine(Home, "Downloads")) || Disk.Inside(program, Path.GetTempPath())) return "New files land in that folder, so another program could take its name and get in. Move it to a folder of its own first.";
        return File.Exists(program) ? null : "That program isn't there any more.";
    }


    public static Func<List<Threat>> Threats { get; set; } = ReadThreats;

    static List<Threat> ReadThreats()
    {
        const string scope = @"root\Microsoft\Windows\Defender";
        var seen = (Checks.Try(() => Checks.Wmi(scope, "SELECT * FROM MSFT_MpThreatDetection", o => (Id: Checks.Long(o, "ThreatID"), State: Checks.Number(o, "ThreatStatusID"), When: WmiTime(Checks.Get(o, "InitialDetectionTime") as string)))) ?? [])
            .GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.When).First());
        return [.. (Checks.Try(() => Checks.Wmi(scope, "SELECT * FROM MSFT_MpThreat", o =>
        {
            var id = Checks.Long(o, "ThreatID");
            var last = seen.GetValueOrDefault(id);
            return new Threat(id, Checks.Text(o, "ThreatName"), Checks.Number(o, "SeverityID"), Checks.Number(o, "CategoryID"), Checks.Flag(o, "IsActive"), Checks.Flag(o, "DidThreatExecute"), last.State, last.When,
                [.. (Checks.Get(o, "Resources") as object[] ?? []).OfType<string>().Select(Where)]);
        })) ?? []).OrderByDescending(t => t.Active).ThenByDescending(t => t.When)];
    }

    /// <summary>Defender writes places as "file:_C:\x" or "containerfile:_C:\x".</summary>
    public static string Where(string resource) => resource.IndexOf(":_", StringComparison.Ordinal) is > 0 and var at ? resource[(at + 2)..] : resource;

    public static DateTime? WmiTime(string? text) =>
        text is { Length: >= 14 } && DateTime.TryParseExact(text[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

    /// <summary>What Windows has switched on underneath everything else. Reads only.</summary>
    public static List<(string Title, string Detail, bool? On, string Page)> Locks()
    {
        static bool? Is(string key, string name) => Reg.Get(@"HKEY_LOCAL_MACHINE\" + key, name) is int n ? n != 0 : null;
        return
        [
            ("Memory integrity", "Keeps bad drivers out of the heart of Windows. Some guides tell gamers to turn this off. The speed you'd gain is small, and the risk isn't.", Is(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled"), "windowsdefender://coreisolation"),
            ("Secure Boot", "Stops malware from loading before Windows does. It's changed in your PC's startup menu, not here.", Is(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled"), "windowsdefender://devicesecurity"),
            ("Permission prompts", "Windows asks before an app can change the whole PC.", Is(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA"), "windowsdefender://account"),
        ];
    }

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// Whether a folder is narrow enough for Defender to skip. Malware looks for skipped folders to hide in,
    /// so the places everything lands in are never allowed. Returns the reason, or null when it's fine.
    /// </summary>
    public static string? WhyNotTrust(string folder)
    {
        if (!Trust.IsLocal(folder)) return "Only folders on this PC's own drives can be trusted.";
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)); } catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return "Windows doesn't understand that path."; }
        if (full.IndexOfAny(['*', '?', '%', '"', '|', '<', '>']) >= 0) return "That name has characters Defender reads as a pattern, so it could skip more than you meant.";
        if (Path.GetPathRoot(full) is not { } root || full.Length <= root.TrimEnd('\\').Length + 1) return "That's a whole drive. Choose the folder your project is in.";
        string At(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var wide = new[] { Home, At(Environment.SpecialFolder.MyDocuments), At(Environment.SpecialFolder.DesktopDirectory), At(Environment.SpecialFolder.MyPictures), At(Environment.SpecialFolder.MyVideos), At(Environment.SpecialFolder.MyMusic), Path.GetDirectoryName(Home) ?? "", Environment.GetEnvironmentVariable("OneDrive") ?? "" };
        if (wide.Any(w => w.Length > 0 && Disk.Inside(w, full))) return "That folder is too broad. Everything you save there would go unchecked. Choose the project's own folder inside it.";
        var landing = new[] { Path.Combine(Home, "Downloads"), Path.GetTempPath(), Path.Combine(Home, "AppData") };
        if (landing.Any(l => l.Length > 0 && Disk.Inside(full, l))) return "New files from the internet and other apps land there, so it has to stay checked. Move your project somewhere else first.";
        if (Disk.IsProtected(Path.Combine(full, "x"))) return "That folder belongs to Windows or your installed apps.";
        return Directory.Exists(full) ? null : "That folder isn't there.";
    }
}

public record FirewallRule(string Name, string Program, string Networks, string? Ports, bool On, bool Odd);

/// <summary>Reads Windows Firewall's list of rules.</summary>
public static class Network
{
    public const string BlockPrefix = "Ironkeep block ", PortPrefix = "Ironkeep port ";

    /// <summary>Swapped out by tests.</summary>
    public static Func<List<(string Name, string? Program, int Direction, int Action, bool On, int Profiles, string? Ports)>> Rules { get; set; } = () =>
        Checks.Each(Checks.Get(Checks.Create("HNetCfg.FwPolicy2"), "Rules")!, r => (Checks.Text(r, "Name"), Checks.Get(r, "ApplicationName") as string, Checks.Number(r, "Direction"), Checks.Number(r, "Action"), Checks.Flag(r, "Enabled"), Checks.Number(r, "Profiles"), Checks.Get(r, "LocalPorts") as string));

    /// <summary>Apps other devices may connect to. Windows' own parts are left out.</summary>
    public static List<FirewallRule> Visitors()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return [.. Rules().Where(r => r is { Direction: 1, Action: 1 } && r.Program is { Length: > 0 } p && !p.Equals("System", StringComparison.OrdinalIgnoreCase) && !Disk.Inside(Environment.ExpandEnvironmentVariables(p), windows))
            .Select(r => { var p = Environment.ExpandEnvironmentVariables(r.Program!); return new FirewallRule(r.Name, p, Describe(r.Profiles), r.Ports is "*" or "" ? null : r.Ports, r.On, Strange(p)); })
            .DistinctBy(r => (r.Name, r.Program.ToUpperInvariant())).OrderByDescending(r => r.Odd).ThenByDescending(r => r.On).ThenBy(r => Path.GetFileName(r.Program), StringComparer.OrdinalIgnoreCase)];
    }

    public static List<(string Name, string Program)> Blocked() => [.. Rules().Where(r => r.Name.StartsWith(BlockPrefix, StringComparison.Ordinal)).Select(r => (r.Name, r.Program ?? ""))];

    /// <summary>Apps with an open connection to somewhere else right now. A null program is one Windows won't let Ironkeep look at. Swapped out by tests.</summary>
    public static Func<List<(string Name, string? Program, int Connections, int Places)>> Online { get; set; } = () =>
        [.. Connections(2).Concat(Connections(23)).GroupBy(c => c.Pid).Select(g =>
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(g.Key);
                string? path = null;
                try { path = p.MainModule?.FileName; } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                return (Name: p.ProcessName, Program: path, Remotes: g.Select(c => c.Remote).ToList());
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return (Name: "", Program: null, Remotes: []); } // it just closed
        }).Where(x => x.Name.Length > 0).GroupBy(x => (x.Name, x.Program)).Select(g => (g.Key.Name, g.Key.Program, g.Sum(x => x.Remotes.Count), g.SelectMany(x => x.Remotes).Distinct().Count())).OrderByDescending(x => x.Item3)];

    static List<(int Pid, IPAddress Remote)> Connections(int family)
    {
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 4, 0);
        var table = Marshal.AllocHGlobal(size += 4096); // room for connections opened in between
        try
        {
            if (GetExtendedTcpTable(table, ref size, false, family, 4, 0) != 0) return [];
            var bytes = new byte[size];
            Marshal.Copy(table, bytes, 0, size);
            return Read(bytes, family == 23);
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    /// <summary>Picks the open connections to other computers out of Windows' table.</summary>
    public static List<(int Pid, IPAddress Remote)> Read(byte[] table, bool six)
    {
        var found = new List<(int, IPAddress)>();
        var (row, state, remote, pid, length) = six ? (56, 48, 24, 52, 16) : (24, 0, 12, 20, 4);
        for (int i = 0, at = 4; i < BitConverter.ToInt32(table) && at + row <= table.Length; i++, at += row)
        {
            var address = new IPAddress(table.AsSpan(at + remote, length));
            if (BitConverter.ToInt32(table, at + state) == 5 && !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)) found.Add((BitConverter.ToInt32(table, at + pid), address));
        }
        return found;
    }

    [DllImport("iphlpapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sorted, int family, int kind, uint reserved);

    static bool Strange(string program) => Trust.IsLocal(program) && (!File.Exists(program) || program.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase) || program.Contains(@"\Downloads\", StringComparison.OrdinalIgnoreCase));

    public static string Describe(int profiles)
    {
        if ((profiles & 7) == 7) return "every network";
        var on = new[] { (4, "public"), (2, "private"), (1, "work") }.Where(p => (profiles & p.Item1) != 0).Select(p => p.Item2).ToList();
        return on.Count == 0 ? "no network" : $"{string.Join(" and ", on)} networks";
    }
}

/// <summary>Windows' restore points: whether they're on, and how much room they get.</summary>
public static class Restore
{
    /// <summary>Whether System Protection is on for the Windows drive. Swapped out by tests.</summary>
    public static Func<bool> IsOn { get; set; } = () => Judge(
        () => Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SPP\Clients", "{09F7EDC5-294E-4180-AF6A-FB0E6A0E9513}", null),
        () => Reg.Get(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "RPSessionInterval"));

    /// <summary>Some Windows versions only show admins which drives are covered. Then the one setting for the whole PC has to do. Unknown counts as off, because turning it on twice does no harm.</summary>
    public static bool Judge(Func<object?> covered, Func<object?> wholePc)
    {
        object? found;
        try { found = covered(); } catch (SecurityException) { return wholePc() is > 0; }
        return found is string[] drives && drives.Any(d => d.Contains($"({Letter}%3A)", StringComparison.OrdinalIgnoreCase) || d.Contains($"({Letter}:)", StringComparison.OrdinalIgnoreCase));
    }
    static char Letter => Environment.SystemDirectory[0];

    /// <summary>A sensible limit in GB: about 3% of the drive, between 5 and 20, and never more than a quarter of what's free.</summary>
    public static int Suggest(long total, long free) => (int)Math.Max(2, Math.Min(Math.Clamp(Math.Round(total * 0.03 / (1L << 30)), 5, 20), Math.Floor(free / 4.0 / (1L << 30))));

    /// <summary>
    /// Windows only tells admins how much room restore points use. The admin window hands three small numbers back as its
    /// exit code, so no file has to pass between admin and the rest of your PC. Null when the code isn't one of ours.
    /// </summary>
    public static (double UsedGb, double? LimitGb, int Points)? Unpack(int code) => (code & 0x40000000) == 0 || code < 0 ? null
        : ((code >> 18 & 0xFFF) / 10.0, (code >> 6 & 0xFFF) is var limit && limit == 0xFFF ? null : limit / 10.0, code & 0x3F);
}

/// <summary>One app that used the camera or microphone. Null means it's using it right now.</summary>
public record SensorUse(string Sensor, string App, string? Program, DateTime? Stopped);

public static class Sensors
{
    const string Consent = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";

    /// <summary>Windows' own record of who used the camera and microphone, newest first. Swapped out by tests.</summary>
    public static Func<List<SensorUse>> Recent { get; set; } = () => Read(Registry.CurrentUser, Consent);

    public static List<SensorUse> Read(RegistryKey hive, string at)
    {
        var found = new List<SensorUse>();
        foreach (var (key, sensor) in new[] { ("webcam", "Camera"), ("microphone", "Microphone") })
        {
            using var store = hive.OpenSubKey(at + key);
            foreach (var name in store?.GetSubKeyNames() ?? []) if (name != "NonPackaged") Add(store!, name, sensor, false);
            using var desktop = store?.OpenSubKey("NonPackaged");
            foreach (var name in desktop?.GetSubKeyNames() ?? []) Add(desktop!, name, sensor, true);
        }
        return [.. found.OrderByDescending(f => f.Stopped ?? DateTime.MaxValue)];

        void Add(RegistryKey parent, string name, string sensor, bool isDesktop)
        {
            using var app = parent.OpenSubKey(name);
            if (app?.GetValue("LastUsedTimeStart") is not long start || start <= 0) return;
            var stop = app.GetValue("LastUsedTimeStop") is long s ? s : 0;
            // Desktop apps are kept as C:#Folder#app.exe, Store apps as Maker.App_code.
            var program = isDesktop ? name.Replace('#', '\\') : null;
            DateTime? ended;
            try { ended = stop <= 0 ? null : DateTime.FromFileTime(stop); } catch (ArgumentOutOfRangeException) { return; }
            found.Add(new(sensor, program is not null ? Trust.NameOf(program) : name.Split('_')[0].Split('.')[^1], program, ended));
        }
    }
}

public record Distro(string Name, string Folder, int Version, string Disk);

/// <summary>Linux systems installed through Windows Subsystem for Linux.</summary>
public static class Linux
{
    /// <summary>Swapped out by tests.</summary>
    public static Func<List<Distro>> List { get; set; } = () =>
    {
        var found = new List<Distro>();
        using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
        foreach (var id in root?.GetSubKeyNames() ?? [])
        {
            using var key = root!.OpenSubKey(id);
            if (key?.GetValue("DistributionName") is not string name || key.GetValue("BasePath") is not string folder) continue;
            if (folder.StartsWith(@"\\?\", StringComparison.Ordinal)) folder = folder[4..];
            found.Add(new(name, folder, key.GetValue("Version") as int? ?? 1, Path.Combine(folder, key.GetValue("VhdFileName") as string ?? "ext4.vhdx")));
        }
        return found;
    };

    public static string Wsl { get; } = Path.Combine(Environment.SystemDirectory, "wsl.exe");

    /// <summary>
    /// Room Linux can do without. Find prints what would go, one path after another, and the same list is what gets measured and deleted.
    /// Safe ones come back by themselves when needed. Installers from the last hour stay, because apt may be using them right now.
    /// </summary>
    public static readonly (string Id, string Name, string Detail, bool Safe, string Find)[] Spare =
    [
        ("apt", "Downloaded installers", "What apt already installed. It downloads one again if it needs it.", true, "find /var/cache/apt/archives -type f -name '*.deb' -mmin +60 -print0"),
        ("logs", "Old system logs", "Older than two weeks, from Linux itself. Your own notes and scan results aren't in there.", true, "find /var/log -type f -mtime +14 '(' -name '*.gz' -o -name '*.[0-9]' -o -name '*.old' -o -name '*@*.journal' ')' -print0"),
        ("caches", "Copies kept by pip, uv, npm, Yarn and Go", "They make the next install or build faster, and download again when needed.", true, "find /root/.cache /home/*/.cache /root/.npm /home/*/.npm -type f '(' -path '*/.cache/pip/*' -o -path '*/.cache/uv/*' -o -path '*/.cache/yarn/*' -o -path '*/.cache/go-build/*' -o -path '*/.npm/_cacache/*' ')' -print0"),
        ("trash", "Linux's trash", "Files you deleted in a Linux file manager. After this they're gone for good.", false, "find /root/.local/share/Trash /home/*/.local/share/Trash -type f -print0"),
    ];

    /// <summary>How many bytes each of those holds. Du counts a file with two names once.</summary>
    public static string Measure { get; } = "echo used $(df -B1 --output=used / | tail -n1)\n" + string.Join("\n", Spare.Select(s => $"echo {s.Id} $({s.Find} 2>/dev/null | du -c -B1 --files0-from=- 2>/dev/null | tail -n1 | cut -f1)"));
    public static string Clear(IEnumerable<string> ids) => string.Join("\n", Spare.Where(s => ids.Contains(s.Id)).Select(s => $"{s.Find} 2>/dev/null | xargs -0 -r rm -f --")) + "\n" + Measure;

    public static Dictionary<string, long> ReadSizes(string said) => said.Split('\n').Select(l => l.Trim().Split(' ')).Where(p => p.Length == 2 && p[0].Length > 0 && p[0].All(char.IsAsciiLetterLower) && long.TryParse(p[1], out _)).ToDictionary(p => p[0], p => long.Parse(p[1], CultureInfo.InvariantCulture));

    public static Task<Dictionary<string, long>?> MeasureAsync(Distro d) => AskAsync(d, Measure);
    public static Task<Dictionary<string, long>?> ClearAsync(Distro d, IReadOnlyList<string> ids) => AskAsync(d, Clear(ids));

    /// <summary>Runs one of the fixed scripts above as Linux's root. Swapped out by tests.</summary>
    public static Func<Distro, string, Task<Dictionary<string, long>?>> AskAsync { get; set; } = async (d, script) =>
        // Sent as base64, so nothing on the way can trip over its quotes and dollar signs.
        await Tools.RunAsync(Wsl, ["-d", d.Name, "-u", "root", "--exec", "sh", "-c", $"echo {Convert.ToBase64String(Encoding.UTF8.GetBytes(script))} | base64 -d | sh"], default) is { Code: 0 } ran ? ReadSizes(ran.Output) : null;

    /// <summary>WSL can shrink its own disks since 3.0.1. DiskPart can too, but it has left some of them unreadable, so it's never used.</summary>
    public static bool CanShrink(string version) => Regex.Match(version, @"\d+\.\d+\.\d+") is { Success: true } m && Version.Parse(m.Value) >= new Version(3, 0, 1);
    static readonly Dictionary<string, string> plain = new() { ["WSL_UTF8"] = "1" };
    /// <summary>Runs one of WSL's own commands. Swapped out by tests.</summary>
    public static Func<string[], Task<Ran>> RunAsync { get; set; } = args => Tools.RunAsync(Wsl, args, default, plain);

    /// <summary>
    /// Reads the name and details of every file, writes a test file all the way to the disk and removes it, then asks Linux whether any of that turned up damage.
    /// Writing matters: a damaged disk can look fine until something writes to it. False too when Linux doesn't start at all.
    /// </summary>
    public static async Task<bool> IsHealthyAsync(Distro d) =>
        await AskAsync(d, Health) is { } said && new[] { "unwritten", "errors", "locked" }.All(k => said.GetValueOrDefault(k, 1) == 0);
    public const string Health = "find / -xdev -ls >/dev/null 2>&1; t=/var/tmp/ironkeep-check; dd if=/dev/zero of=$t bs=1M count=64 conv=fsync 2>/dev/null; echo unwritten $?; rm -f $t; sync; "
        + "echo errors $(dmesg 2>/dev/null | grep -c 'EXT4-fs error'); echo locked $(grep -c ' / ext4 ro' /proc/mounts)";

    /// <summary>Some programs keep their own Linux here. Deleting it behind their back breaks them.</summary>
    public static string? OwnerOf(Distro d) => d.Name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase) ? "Docker Desktop" : d.Name.StartsWith("rancher-desktop", StringComparison.OrdinalIgnoreCase) ? "Rancher Desktop" : d.Name.StartsWith("podman-", StringComparison.OrdinalIgnoreCase) ? "Podman" : null;

    /// <summary>Erases a Linux and its disk with WSL's own command. False when it's still there afterwards.</summary>
    public static async Task<bool> DeleteAsync(Distro d)
    {
        await RunAsync(["--unregister", d.Name]);
        return !(await Task.Run(List)).Any(x => x.Name == d.Name);
    }

    public static string CopyOf(Distro d) => d.Disk + ".before-shrinking";

    /// <summary>
    /// Copies a file and proves the copy is right by reading it back. It only gets its real name after that, so a half copy can never pass for a good one.
    /// The original is opened for reading only, and it can't be opened at all while Linux is still using it.
    /// </summary>
    public static async Task CopyAsync(string from, string to, IProgress<double>? progress, CancellationToken stop)
    {
        var part = to + ".part";
        try
        {
            byte[] was;
            await using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous))
            {
                await using var copy = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous);
                was = await ReadAsync(source, copy, 0);
                await Task.Run(() => copy.Flush(flushToDisk: true)); // off the window's thread: a slow drive takes minutes
            }
            // Straight from the drive. Otherwise Windows answers from memory, and a bad write goes unnoticed.
            const FileOptions uncached = (FileOptions)0x20000000;
            await using (var again = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 0, uncached | FileOptions.Asynchronous))
                if (!(await ReadAsync(again, null, 0.5)).SequenceEqual(was)) throw new IOException("The copy came out different from the original.");
            File.Move(part, to);
        }
        catch { File.Delete(part); throw; }

        async Task<byte[]> ReadAsync(FileStream source, FileStream? copy, double done)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            // Reading straight from the drive only works into memory that starts on a 4096-byte line.
            var room = GC.AllocateUninitializedArray<byte>((4 << 20) + 4096, pinned: true);
            var buffer = room.AsMemory((int)(-Marshal.UnsafeAddrOfPinnedArrayElement(room, 0) & 4095), 4 << 20);
            long read = 0;
            for (int n; read < source.Length && (n = await source.ReadAsync(buffer, stop)) > 0; progress?.Report(done + (read += n) / 2.0 / source.Length))
            {
                hash.AppendData(buffer.Span[..n]);
                if (copy is not null) await copy.WriteAsync(buffer[..n], stop);
            }
            return hash.GetHashAndReset();
        }
    }

    /// <summary>Shuts Linux down and waits until Windows has really let go of its disk. False when something keeps it busy.</summary>
    public static async Task<bool> StopAsync(Distro d, int seconds = 60)
    {
        await RunAsync(["--shutdown"]);
        for (var i = 0; ; i++)
            try { using var free = new FileStream(d.Disk, FileMode.Open, FileAccess.Read, FileShare.None); return true; }
            catch (IOException) when (i < seconds) { await Task.Delay(1000); }
            catch (IOException) { return false; }
    }

    /// <summary>Exactly what Defender is told to skip for one Linux: its disk file, and its files as Windows sees them.</summary>
    public static List<string> Places(Distro d) => d.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        ? [d.Version == 2 ? d.Disk : Path.Combine(d.Folder, "rootfs"), $@"\\wsl.localhost\{d.Name}", $@"\\wsl$\{d.Name}"] : [];

    /// <summary>True when Linux shares this PC's network address, which is what lets other devices reach it.</summary>
    public static bool Mirrored()
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig");
        try { return File.Exists(file) && File.ReadLines(file).Any(l => l.Replace(" ", "", StringComparison.Ordinal).Equals("networkingMode=mirrored", StringComparison.OrdinalIgnoreCase)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

public record Driver(string Name, string Class, string Version, string? Maker, DateTime? Date);

public static class Drivers
{
    /// <summary>Swapped out by tests.</summary>
    public static Func<List<Driver>> List { get; set; } = () =>
        [.. Checks.Wmi(@"root\cimv2", "SELECT DeviceName, DeviceClass, DriverVersion, DriverDate, DriverProviderName FROM Win32_PnPSignedDriver", o => new Driver(Checks.Text(o, "DeviceName"), Checks.Get(o, "DeviceClass") as string ?? "", Checks.Get(o, "DriverVersion") as string ?? "", Checks.Get(o, "DriverProviderName") as string, Defense.WmiTime(Checks.Get(o, "DriverDate") as string)))
            // Microsoft's built-in drivers update with Windows, so they'd only be noise here.
            .Where(d => d.Name != "Unnamed" && Drawing(d.Class) is not null && d.Maker is not null && !d.Maker.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(d => (d.Name, d.Version)).OrderBy(d => Order(d.Class)).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];

    static int Order(string kind) => Array.IndexOf(["DISPLAY", "NET", "BLUETOOTH", "MEDIA", "CAMERA", "IMAGE"], kind.ToUpperInvariant()) is >= 0 and var i ? i : 99;

    /// <summary>The pixel drawing for a kind of device, or null for parts nobody needs to see.</summary>
    public static string? Drawing(string kind) => kind.ToUpperInvariant() switch
    {
        "DISPLAY" => "graphics",
        "CAMERA" or "IMAGE" => "camera",
        "MEDIA" or "AUDIOENDPOINT" => "sound",
        "NET" => "wifi",
        "BLUETOOTH" => "bluetooth",
        "PRINTER" or "PRINTQUEUE" => "printer",
        "KEYBOARD" => "keyboard",
        "MOUSE" or "HIDCLASS" => "mouse",
        "MONITOR" => "monitor",
        "DISKDRIVE" or "SCSIADAPTER" or "HDC" => "disk",
        "BIOMETRIC" => "finger",
        "BATTERY" => "battery",
        "USB" => "usb",
        "FIRMWARE" => "chip",
        "XNACOMPOSITE" => "game",
        _ => null
    };

    /// <summary>Whether an update is for this device, going by its name, or by its kind and maker together.</summary>
    public static bool IsFor(PendingUpdate u, Driver d) => u.Driver && ((u.Model is { Length: > 0 } model && d.Name.StartsWith(model, StringComparison.OrdinalIgnoreCase))
        || (u.Kind is { } kind && kind.Equals(d.Class, StringComparison.OrdinalIgnoreCase) && d.Maker?.Split(' ', ',')[0] is { Length: > 2 } maker && u.Title.Contains(maker, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Updates for the PC's own chips. A flat battery halfway through one can break a laptop, so Windows Update handles them.</summary>
    public static bool IsFirmware(PendingUpdate u) => u.Driver && (u.Kind?.Equals("Firmware", StringComparison.OrdinalIgnoreCase) == true || u.Title.Contains("firmware", StringComparison.OrdinalIgnoreCase) || u.Title.Contains("BIOS", StringComparison.OrdinalIgnoreCase));

    /// <summary>Guesses the kind of device from an update's name when Windows doesn't say.</summary>
    public static string DrawingFor(PendingUpdate u)
    {
        if (!u.Driver) return "windows";
        if (u.Kind is { } kind && Drawing(kind) is { } known) return known;
        bool Has(params string[] words) => words.Any(w => u.Title.Contains(w, StringComparison.OrdinalIgnoreCase));
        return Has("camera", "webcam", "image") ? "camera" : Has("bluetooth") ? "bluetooth" : Has("display", "graphics", "geforce", "radeon") ? "graphics" : Has("audio", "media", "sound", "realtek semiconductor") ? "sound"
            : Has(" net ", "- net", "wi-fi", "wireless", "ethernet") ? "wifi" : Has("printer") ? "printer" : Has("mouse", "touchpad") ? "mouse" : Has("keyboard") ? "keyboard" : Has("firmware", "bios") ? "chip" : "chip";
    }

    public static string Age(DateTime? date, DateTime now) => date is not { } d ? "" : (now - d).TotalDays switch { < 60 => "New", < 365 => $"{(int)((now - d).TotalDays / 30)} months old", < 730 => "1 year old", _ => $"{(int)((now - d).TotalDays / 365)} years old" };
}
