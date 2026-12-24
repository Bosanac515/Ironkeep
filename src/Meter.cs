using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Ironkeep;

/// <summary>How busy the PC is at one moment. Null means Windows didn't say.</summary>
public record Reading(double Processor, long MemoryUsed, long MemoryTotal, double? Graphics, double? Drive, double Down, double Up, int Programs)
{
    public double Memory => MemoryTotal == 0 ? 0 : MemoryUsed / (double)MemoryTotal;
}

/// <summary>One app's share of the PC, added up over all its parts.</summary>
public record Load(string Name, double Processor, long Memory, double Drive);

/// <summary>One live number with its last minute.</summary>
public class Gauge(string name) : Observable
{
    string value = "", detail = "";
    IReadOnlyList<double> points = [];
    public string Name => name;
    public string Value { get => value; set => Set(ref this.value, value); }
    public string Detail { get => detail; set => Set(ref detail, value); }
    public IReadOnlyList<double> Points { get => points; private set => Set(ref points, value); }
    /// <summary>Adds one point, from 0 to 1.</summary>
    public void Add(double share) => Points = [.. points.Skip(Math.Max(0, points.Count + 1 - Meter.Kept)), double.IsFinite(share) ? Math.Clamp(share, 0, 1) : 0];
}
public class Gauges(params Gauge[] all) { public IReadOnlyList<Gauge> All => all; }

/// <summary>Reads the same numbers Task Manager shows. Each reading compares with the one before it. Reads only.</summary>
public sealed class Meter : IDisposable
{
    public const int Kept = 60;
    readonly Stopwatch clock = Stopwatch.StartNew();
    (long Idle, long All) cpu;
    (long Down, long Up, double At) net;
    Dictionary<int, (TimeSpan Cpu, ulong Io)> parts = [];
    double partsAt;
    IntPtr query, graphics, drive;

    public Meter()
    {
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out query) == 0)
            {
                _ = PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out graphics);
                _ = PdhAddEnglishCounter(query, @"\PhysicalDisk(_Total)\% Idle Time", IntPtr.Zero, out drive);
                _ = PdhCollectQueryData(query);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { Log.Error("meter", e); }
        cpu = Times();
        net = Traffic();
    }

    static (long Idle, long All) Times() => GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : default; // kernel time already includes idle time

    (long Down, long Up, double At) Traffic()
    {
        long down = 0, up = 0;
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2
                && !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase))) // traffic through a virtual card is already counted on the real one
                if (n.GetIPStatistics() is { } s) { down += s.BytesReceived; up += s.BytesSent; }
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or NotImplementedException) { }
        return (down, up, clock.Elapsed.TotalSeconds);
    }

    public static (long Used, long Total) Memory()
    {
        var m = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref m) ? ((long)(m.Total - m.Free), (long)m.Total) : default;
    }

    public Reading Read()
    {
        var now = Times();
        var busy = now.All > cpu.All ? 1 - (now.Idle - cpu.Idle) / (double)(now.All - cpu.All) : 0;
        cpu = now;
        var flow = Traffic();
        var seconds = Math.Max(0.1, flow.At - net.At);
        // A network that dropped out starts counting from zero again.
        var (down, up) = (Math.Max(0, flow.Down - net.Down) / seconds, Math.Max(0, flow.Up - net.Up) / seconds);
        net = flow;
        double? gpu = null, disk = null;
        if (query != IntPtr.Zero && PdhCollectQueryData(query) == 0)
        {
            gpu = Busiest(Values(graphics));
            if (Values(drive) is [var idle, ..]) disk = Math.Clamp(1 - idle.Value / 100, 0, 1);
        }
        var (used, total) = Memory();
        var all = Process.GetProcesses();
        foreach (var p in all) p.Dispose();
        return new(Math.Clamp(busy, 0, 1), used, total, gpu, disk, down, up, all.Length);
    }

    /// <summary>The graphics card is as busy as its busiest part, the way Task Manager counts it. Each part adds up what every app asks of it.</summary>
    public static double? Busiest(IReadOnlyList<(string Name, double Value)> engines) => engines.Count == 0 ? null
        : Math.Clamp(engines.GroupBy(e => e.Name.IndexOf("_luid_", StringComparison.Ordinal) is >= 0 and var at ? e.Name[at..] : e.Name).Max(g => g.Sum(x => x.Value)) / 100, 0, 1);

    static List<(string Name, double Value)> Values(IntPtr counter)
    {
        if (counter == IntPtr.Zero) return [];
        uint size = 0, count = 0;
        const uint asDouble = 0x200;
        _ = PdhGetFormattedCounterArray(counter, asDouble, ref size, ref count, IntPtr.Zero);
        if (size == 0) return [];
        var room = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, asDouble, ref size, ref count, room) != 0) return [];
            var found = new List<(string, double)>();
            for (var i = 0; i < count; i++)
            {
                var v = Marshal.PtrToStructure<CounterValue>(room + i * Marshal.SizeOf<CounterValue>());
                if (v.Status is 0 or 1) found.Add((Marshal.PtrToStringUni(v.Name) ?? "", v.Value));
            }
            return found;
        }
        finally { Marshal.FreeHGlobal(room); }
    }

    /// <summary>What each of your apps uses, compared with the last time this was asked.</summary>
    public Dictionary<string, Load> Apps()
    {
        var now = clock.Elapsed.TotalSeconds;
        var seconds = Math.Max(0.1, now - partsAt);
        var fresh = new Dictionary<int, (TimeSpan, ulong)>();
        var found = new List<Load>();
        var me = Process.GetCurrentProcess().SessionId;
        foreach (var p in Process.GetProcesses())
            using (p)
                try
                {
                    if (p.SessionId != me) continue;
                    var time = p.TotalProcessorTime;
                    var io = GetProcessIoCounters(p.Handle, out var c) ? c.Read + c.Written : 0;
                    fresh[p.Id] = (time, io);
                    var before = parts.TryGetValue(p.Id, out var b) && time >= b.Cpu ? b : (Cpu: time, Io: io);
                    found.Add(new(p.ProcessName, (time - before.Cpu).TotalSeconds / seconds / Environment.ProcessorCount, p.WorkingSet64, io >= before.Io ? (io - before.Io) / seconds : 0));
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { } // it closed, or it isn't yours
        (parts, partsAt) = (fresh, now);
        return found.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => new Load(g.Key, Math.Clamp(g.Sum(x => x.Processor), 0, 1), g.Sum(x => x.Memory), g.Sum(x => x.Drive)), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>An average over a few seconds, for a fair before and after.</summary>
    public static async Task<Reading> SettleAsync()
    {
        using var meter = new Meter();
        var all = new List<Reading>();
        for (var i = 0; i < 4; i++) { await Task.Delay(700); all.Add(await Task.Run(meter.Read)); }
        return all[^1] with { Processor = all.Average(r => r.Processor), MemoryUsed = (long)all.Average(r => r.MemoryUsed) };
    }

    public void Dispose() { if (query != IntPtr.Zero) _ = PdhCloseQuery(query); query = IntPtr.Zero; }

    [StructLayout(LayoutKind.Sequential)] struct MemoryStatus { public uint Size, Load; public ulong Total, Free, PageTotal, PageFree, VirtualTotal, VirtualFree, Extended; }
    [StructLayout(LayoutKind.Sequential)] struct IoCounters { public ulong Reads, Writes, Others, Read, Written, Other; }
    [StructLayout(LayoutKind.Sequential)] struct CounterValue { public IntPtr Name; public uint Status; public double Value; }

    [DllImport("kernel32.dll", SetLastError = true)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll", SetLastError = true)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhOpenQueryW")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PdhOpenQuery(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddEnglishCounterW")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhGetFormattedCounterArrayW")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, ref uint count, IntPtr values);
    [DllImport("pdh.dll")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint PdhCloseQuery(IntPtr query);
}

/// <summary>What decides how fast a PC feels.</summary>
public record Shape(TimeSpan Up, double Memory, long MemoryTotal, int StartsWithWindows, double FreeSpace, bool BestPower, bool OnBattery, bool Transparency)
{
    /// <summary>Apps that start with Windows but open just as well later.</summary>
    public IReadOnlyList<string> Later { get; init; } = [];
    /// <summary>Helpers running behind your back that take a lot of memory.</summary>
    public IReadOnlyList<Busy> Helpers { get; init; } = [];
    public long Junk { get; init; }
    public bool Recording { get; init; }
    public int Drivers { get; init; }
    public bool RestartWaiting { get; init; }
}

/// <summary>One thing that slows this PC down. Does is what "Speed it up" would do about it, or null when only you can.</summary>
public record Factor(string Id, string Title, string Why, string Drawing, string? Does = null, bool Ticked = false);

public static class Speed
{
    /// <summary>See-through windows cost a little graphics work all the time.</summary>
    public static readonly PrivacySwitch Transparency = new("transparency", "See-through effects", "Makes the taskbar and some windows partly see-through. Turning it off saves a little graphics work.", true, new RegValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1, 0));

    public static Shape Now()
    {
        var (used, total) = Meter.Memory();
        var system = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        var starts = Startup.List();
        return new(TimeSpan.FromMilliseconds(Environment.TickCount64), total == 0 ? 0 : used / (double)total, total, starts.Count(a => a.Enabled), system.IsReady ? system.AvailableFreeSpace / (double)system.TotalSize : 1,
            Boost.BestPower, GetSystemPowerStatus(out var power) && power.Line == 0, Transparency.Sharing == true)
        {
            Later = [.. starts.Where(CanWait).Select(a => a.Called)], Helpers = [.. (Checks.Try(Boost.Running) ?? []).Where(b => IsHelper(b) && !Boost.IsCalm(b.Name))],
            Junk = Checks.Try(() => (object)Cleanup.Measure(Cleanup.All[0], default)) is long junk ? junk : 0, Recording = Games.Switches[1].Sharing == true,
            Drivers = (Checks.Try(Checks.Pending) ?? []).Count(u => u.Driver), RestartWaiting = Checks.Try(() => (object)Checks.RestartWaiting()) is true
        };
    }

    // Chat, music, game launchers and updaters. Nothing that syncs, protects or runs your hardware.
    static readonly string[] later = ["spotify", "discord", "steam", "epicgames", "teams", "skype", "zoom", "slack", "creative cloud", "adobe", "itunes", "opera", "edgeautolaunch", "chromeautolaunch", "battle.net", "ubisoft", "uplay", "eadesktop", "ea app", "riotclient", "gog galaxy", "ccleaner",
        "utorrent", "bittorrent", "jusched", "java update", "telegram", "whatsapp", "messenger", "lunar", "overwolf", "medal", "canva", "notion", "figma", "ollama", "docker desktop", "copilot", "roblox", "minecraft", "twitch", "curseforge"];
    public static bool CanWait(StartupApp a) => a is { Enabled: true, CanChange: true } && later.Any(l => a.Name.Contains(l, StringComparison.OrdinalIgnoreCase) || a.Called.Contains(l, StringComparison.OrdinalIgnoreCase));

    static readonly HashSet<string> helpers = new(["steamwebhelper", "epicgameslauncher", "docker desktop", "com.docker.backend", "ollama", "creative cloud", "adobecollabsync", "ms-teams", "slack", "battle.net", "eadesktop", "upc", "galaxyclient", "overwolf", "medal"], StringComparer.OrdinalIgnoreCase);
    public static bool IsHelper(Busy b) => helpers.Contains(b.Name) && b.Memory > 100L << 20;

    /// <summary>What slows this PC down, biggest effect first. Only safe things with a way back are ticked for you.</summary>
    public static List<Factor> Factors(Shape s)
    {
        List<Factor> found = [];
        static string Names(IEnumerable<string> all) => all.ToList() is var list && list.Count > 4 ? $"{string.Join(", ", list.Take(4))} and {list.Count - 4} more" : string.Join(", ", list);
        if (s.RestartWaiting || s.Up.TotalDays >= 7) found.Add(new("restart", s.RestartWaiting ? "Windows is waiting for a restart" : $"Your PC has been on for {(int)s.Up.TotalDays} days", "A restart clears out what apps left in memory and finishes updates. Use Restart, because Shut down keeps part of Windows running on many PCs.", "windows"));
        if (s.FreeSpace < 0.1) found.Add(new("space", $"Only {s.FreeSpace:P0} of your Windows drive is free", "Windows and SSDs both slow down when a drive is almost full. Aim for 15% free.", "disk"));
        if (s.Memory > 0.8) found.Add(new("memory", $"Memory is {s.Memory:P0} full", $"When it runs out, Windows uses the drive instead, which is much slower.{(s.MemoryTotal < 9L << 30 ? " With 8 GB or less, more memory would help the most." : "")} Tick apps you aren't using below, and end them.", "chip"));
        if (s.Later.Count > 0) found.Add(new("later", $"{s.Later.Count} {(s.Later.Count == 1 ? "app starts" : "apps start")} with Windows for no good reason", $"{Names(s.Later)}. {(s.Later.Count == 1 ? "It opens" : "They open")} just as well when you need {(s.Later.Count == 1 ? "it" : "them")}.", "flag", "Turning off", true));
        if (s.Helpers.Count > 0) found.Add(new("helpers", $"{s.Helpers.Count} background {(s.Helpers.Count == 1 ? "helper uses" : "helpers use")} {Verdicts.Size(s.Helpers.Sum(h => h.Memory))} of memory", $"{Names(s.Helpers.Select(h => h.Name))}. Slowing them down leaves them running, on Windows' low-power mode, until they restart.", "app", "Slow down", true));
        if (!s.BestPower && !s.OnBattery) found.Add(new("power", "Windows is holding your processor back", "You're plugged in, so it can run at full speed. That uses more power and makes more heat.", "battery", "Best performance", true));
        if (s.Recording) found.Add(new("recording", "Windows keeps recording your games", "Background recording costs some speed the whole time you play. You can still record when you want to.", "film", "Turning off", true));
        if (s.StartsWithWindows - s.Later.Count > 8) found.Add(new("startup", $"{s.StartsWithWindows - s.Later.Count} other apps start with Windows", "Each one slows down signing in and keeps using memory afterwards.", "flag"));
        if (s.Drivers > 0) found.Add(new("drivers", $"{s.Drivers} newer {(s.Drivers == 1 ? "driver is" : "drivers are")} ready", "They come from Windows Update, where Microsoft has checked them.", "chip"));
        if (s.Junk > 300L << 20) found.Add(new("junk", $"{Verdicts.Size(s.Junk)} of old temporary files", "Nothing has touched them for a week. They only slow you down when the drive gets full.", "broom", "Recycle Bin", s.FreeSpace < 0.2));
        if (s.Transparency) found.Add(new("transparency", "See-through effects are on", "A small gain, mostly on laptops without a separate graphics card. Windows looks a bit plainer.", "graphics", "Turning off"));
        return found;
    }

    /// <summary>The difference something made, in words.</summary>
    public static List<(string What, string Before, string After, bool Better)> Compare(Reading before, Reading after) =>
    [
        ("Memory in use", $"{Verdicts.Size(before.MemoryUsed)} ({before.Memory:P0})", $"{Verdicts.Size(after.MemoryUsed)} ({after.Memory:P0})", after.MemoryUsed < before.MemoryUsed - (50L << 20)),
        ("Processor", $"{before.Processor:P0}", $"{after.Processor:P0}", after.Processor < before.Processor - 0.005),
        ("Programs running", $"{before.Programs:N0}", $"{after.Programs:N0}", after.Programs < before.Programs),
    ];

    [StructLayout(LayoutKind.Sequential)] struct PowerStatus { public byte Line, Battery, Percent, Saver; public int Left, Full; }
    [DllImport("kernel32.dll")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool GetSystemPowerStatus(out PowerStatus status);
}
