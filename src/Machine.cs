using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Ironkeep;

/// <summary>What this PC is made of, in words. Never a serial number, a user name or an address, so it's fine to share.</summary>
public static partial class Machine
{
    /// <summary>Swapped out by tests.</summary>
    public static Func<IReadOnlyList<(string What, string Value)>> Read { get; set; } = () =>
    {
        const string cim = @"root\cimv2";
        static List<T> Ask<T>(string scope, string query, Func<object, T> map) => Checks.Try(() => Checks.Wmi(scope, query, map)) ?? [];
        static string? Word(object o, string name) => Tidy(Checks.Get(o, name)?.ToString());
        static long Big(object o, string name) => long.TryParse(Checks.Get(o, name)?.ToString(), out var n) ? n : 0; // Windows hands big numbers over as text
        static string? Join(string between, params string?[] parts) => string.Join(between, parts.OfType<string>().Where(p => p.Length > 0)) is { Length: > 0 } all ? all : null;

        var board = Ask(cim, "SELECT Manufacturer, Product FROM Win32_BaseBoard", o => Join(" ", Word(o, "Manufacturer"), Word(o, "Product"))).FirstOrDefault();
        var model = Ask(cim, "SELECT Manufacturer, Model, PCSystemType FROM Win32_ComputerSystem", o => Join(", ", Join(" ", Word(o, "Manufacturer"), Word(o, "Model")), Checks.Number(o, "PCSystemType") == 2 ? "laptop" : null)).FirstOrDefault();
        var sticks = Ask(cim, "SELECT Capacity, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory", o => (Size: Big(o, "Capacity"), Speed: (int)Big(o, "ConfiguredClockSpeed"), Kind: (int)Big(o, "SMBIOSMemoryType")));
        var slots = Ask(cim, "SELECT MemoryDevices FROM Win32_PhysicalMemoryArray", o => (int)Big(o, "MemoryDevices")).Sum();
        var found = new List<(string, string?)>
        {
            ("Make and model", model ?? board),
            ("Processor", string.Join(" and ", Ask(cim, "SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor", o => $"{Word(o, "Name")}, {Big(o, "NumberOfCores")} cores, {Big(o, "NumberOfLogicalProcessors")} threads"))),
            ("Memory", Memory(sticks, slots)),
            ("Graphics", string.Join(" and ", Ask(cim, "SELECT Name FROM Win32_VideoController", o => Word(o, "Name")).OfType<string>().Distinct().Select(n => Room(n) is > 0 and var room ? $"{n}, {Verdicts.Size(room)}" : n))),
            ("Drives", string.Join("\n", Ask(@"root\Microsoft\Windows\Storage", "SELECT FriendlyName, MediaType, BusType, Size FROM MSFT_PhysicalDisk",
                o => $"{Word(o, "FriendlyName")}, {Verdicts.Size(Big(o, "Size"))} {((int)Big(o, "BusType"), (int)Big(o, "MediaType")) switch { (17, _) => "NVMe SSD", (7, _) => "USB drive", (_, 4) => "SSD", (_, 3) => "hard drive", _ => "drive" }}"))),
            ("Motherboard", board),
            ("BIOS", Ask(cim, "SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS", o => Join(", ", Word(o, "SMBIOSBIOSVersion"), Defense.WmiTime(Checks.Get(o, "ReleaseDate") as string) is { } when ? $"from {when:MMMM yyyy}" : null)).FirstOrDefault()),
            ("Windows", Join(", ", Ask(cim, "SELECT Caption FROM Win32_OperatingSystem", o => Word(o, "Caption")).FirstOrDefault(), Reg.Get(Now, "DisplayVersion") as string, $"build {Environment.OSVersion.Version.Build}{(Reg.Get(Now, "UBR") is int fix ? $".{fix}" : "")}")),
        };
        return [.. found.Where(f => !string.IsNullOrWhiteSpace(f.Item2)).Select(f => (f.Item1, f.Item2!))];
    };

    const string Now = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", Cards = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public static string Describe() => string.Join("\n", Read().Select(l => $"- {l.What}: {l.Value.Replace("\n", "; ", StringComparison.Ordinal)}"));

    /// <summary>Drops trademark signs, and the filler makers leave in when they never filled in a name.</summary>
    public static string? Tidy(string? text)
    {
        if (text is null) return null;
        text = Spaces().Replace(Marks().Replace(text, " "), " ").Trim();
        return text.Length == 0 || Filler().IsMatch(text) ? null : text;
    }

    public static string? Memory(IReadOnlyList<(long Size, int Speed, int Kind)> sticks, int slots)
    {
        if (sticks.Count == 0) return null;
        var kind = sticks[0].Kind switch { 24 => " DDR3", 26 => " DDR4", 30 => " LPDDR4", 34 => " DDR5", 35 => " LPDDR5", _ => "" };
        var alike = sticks.Select(s => s.Size).Distinct().Count() == 1;
        return $"{Verdicts.Size(sticks.Sum(s => s.Size))}{kind}, {(alike ? $"{sticks.Count} x {Verdicts.Size(sticks[0].Size)}" : string.Join(" + ", sticks.Select(s => Verdicts.Size(s.Size))))}{(sticks[0].Speed > 0 ? $" at {sticks[0].Speed} MT/s" : "")}{(slots >= sticks.Count ? $", {sticks.Count} of {slots} slots used" : "")}";
    }

    // Windows' own number for this stops at 4 GB, and the driver's doesn't.
    static long Room(string card)
    {
        using var all = Reg.Open(Registry.LocalMachine, Cards);
        foreach (var id in (all?.GetSubKeyNames() ?? []).Where(n => n.All(char.IsAsciiDigit)))
        {
            using var one = Reg.Open(all!, id);
            if (Tidy(one?.GetValue("DriverDesc") as string) == card && one!.GetValue("HardwareInformation.qwMemorySize") is long room) return room;
        }
        return 0;
    }

    [GeneratedRegex(@"\((R|TM|C)\)|CPU @.*$|^Microsoft (?=Windows)", RegexOptions.IgnoreCase)] private static partial Regex Marks();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex("O\\.E\\.M|^(system (manufacturer|product name|version)|default string|not applicable|none|unknown)$", RegexOptions.IgnoreCase)] private static partial Regex Filler();
}
