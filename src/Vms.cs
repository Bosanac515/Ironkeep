using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Ironkeep;

/// <summary>A whole computer in files. File is what describes it: a .vmx for VMware, a .vbox for VirtualBox. Id is set when VirtualBox has it on its list.</summary>
public record Vm(string Name, string Maker, string File, long Size, DateTime? Used, string? Id = null)
{
    public string Folder { get; } = Path.GetDirectoryName(File)!;
}

/// <summary>A virtual disk that no machine Ironkeep found is using.</summary>
public record LooseDisk(string Path, long Size, string About);

/// <summary>Virtual machines from VMware and VirtualBox. The Linux you open in Terminal isn't one of these, see Linux.</summary>
public static class Vms
{
    static readonly string box = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Oracle\VirtualBox\VBoxManage.exe");
    /// <summary>Runs VirtualBox's own tool. Null when it isn't installed. Swapped out by tests.</summary>
    public static Func<string[], Task<Ran?>> BoxAsync { get; set; } = async args => File.Exists(box) ? await Tools.RunAsync(box, args, default) : null;

    /// <summary>What a search of whole drives turned up. shortcut: forgotten when Ironkeep closes, keep it in settings if searching again gets annoying.</summary>
    public static (IReadOnlyList<string> Files, IReadOnlyList<LooseDisk> Disks) Searched { get; set; } = ([], []);

    /// <summary>Everything VMware and VirtualBox have on their own lists, and what the last search found. Swapped out by tests.</summary>
    public static Func<List<Vm>> List { get; set; } = () => Read(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static List<Vm> Read(string roaming, string documents, string home)
    {
        var usual = Path.Combine(documents, "Virtual Machines");
        var ours = Path.Combine(home, ".VirtualBox");
        var known = Boxes(Text(Path.Combine(ours, "VirtualBox.xml")), ours);
        return [.. new[] { "inventory.vmls", "preferences.ini" }.SelectMany(f => Listed(Text(Path.Combine(roaming, "VMware", f))))
            .Concat(Directory.Exists(usual) ? Directory.EnumerateFiles(usual, "*.vmx", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true }) : [])
            .Concat(known.Keys).Concat(Searched.Files).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(f => Checks.Try(() => Look(f, known.GetValueOrDefault(f)))).OfType<Vm>().OrderByDescending(m => m.Size)];
    }

    /// <summary>The machines in one of VMware's own lists. It writes odd characters as | and two hex digits.</summary>
    public static IEnumerable<string> Listed(string text) => Regex.Matches(text, "\"([A-Za-z]:[^\"\r\n]+\\.vmx)\"", RegexOptions.IgnoreCase)
        .Select(m => Regex.Replace(m.Groups[1].Value, @"\|([0-9A-Fa-f]{2})", x => ((char)Convert.ToInt32(x.Groups[1].Value, 16)).ToString()));

    /// <summary>VirtualBox's own list: each machine's file and its id.</summary>
    public static Dictionary<string, string> Boxes(string xml, string folder)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Xml(xml)?.Descendants().Where(e => e.Name.LocalName == "MachineEntry") ?? [])
            if (e.Attribute("src")?.Value is { Length: > 0 } src && Guid.TryParse(e.Attribute("uuid")?.Value, out var id)) found[Path.GetFullPath(src, folder)] = id.ToString();
        return found;
    }

    static XElement? Xml(string text)
    {
        // XmlReader refuses document types by default, so a planted file can't make this read or load anything else.
        try { using var reader = XmlReader.Create(new StringReader(text)); return XElement.Load(reader); } catch (XmlException) { return null; }
    }

    static Vm? Look(string file, string? id)
    {
        if (!File.Exists(file)) return null;
        var isBox = Path.GetExtension(file).Equals(".vbox", StringComparison.OrdinalIgnoreCase);
        var text = Text(file);
        var name = isBox ? Xml(text)?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Machine")?.Attribute("name")?.Value : Regex.Match(text, "^\\s*displayName\\s*=\\s*\"([^\"\r\n]+)\"", RegexOptions.IgnoreCase | RegexOptions.Multiline).Groups[1].Value;
        var folder = Path.GetDirectoryName(file)!;
        // Straight in Documents or on a drive, the folder holds far more than this machine.
        var inside = Disk.WhyKeep(folder, true) is null ? Disk.Scan(folder, null, default) : null;
        return new(string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(file) : name, isBox ? "VirtualBox" : "VMware", file, inside?.Root.Size ?? 0, inside?.Root.Changed.ToLocalTime(), id);
    }

    /// <summary>The start of a file, or nothing when it can't be read. A file that's only in the cloud isn't opened, because that would download it.</summary>
    static string Text(string file, int most = 4 << 20)
    {
        try
        {
            if (!File.Exists(file) || Disk.InCloud(file)) return "";
            using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[Math.Min(from.Length, most)];
            return Encoding.UTF8.GetString(bytes, 0, from.ReadAtLeast(bytes, bytes.Length, false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    static readonly HashSet<string> parts = new([".vmx", ".vmxf", ".vmsd", ".vmsn", ".vmem", ".vmss", ".nvram", ".vmdk", ".vmpl", ".lck", ".scoreboard", ".log", ".plist", ".vbox", ".vbox-prev", ".vbox-tmp", ".sav", ".vdi", ".vhd", ".vhdx", ".hdd"], StringComparer.OrdinalIgnoreCase),
        disks = new([".vmdk", ".vdi", ".vhd", ".vhdx", ".qcow2", ".hdd"], StringComparer.OrdinalIgnoreCase);
    static bool Describes(string name) => Path.GetExtension(name).ToLowerInvariant() is ".vmx" or ".vbox";

    /// <summary>Why a machine can't be deleted right now, in plain words, or null when it can. Its whole folder goes, so nothing else may be in there.</summary>
    public static string? WhyNot(Vm m, IEnumerable<Vm> others)
    {
        if (!File.Exists(m.File)) return "Its files moved or were deleted since this list was made.";
        if (Disk.WhyKeep(m.Folder, true) is { } keep) return $"Ironkeep leaves {m.Folder} alone. {keep.Split(". ")[0]}. Delete the machine in {m.Maker} instead.";
        var inside = Disk.Scan(m.Folder, null, default);
        if (inside.Hidden.Count > 0) return "Windows won't let Ironkeep see everything in its folder, so it can't tell what would go.";
        if (inside.Files.Count(f => Describes(f.Name)) != 1) return $"Another virtual machine lives in the same folder. Delete this one in {m.Maker} instead.";
        var yours = inside.Files.Where(f => !parts.Contains(Path.GetExtension(f.Name)) && !f.Path.Contains(@"\caches\GuestAppsCache\", StringComparison.OrdinalIgnoreCase)).Select(f => f.Name).ToList();
        if (yours.Count > 0) return $"Its folder also holds {string.Join(", ", yours.Take(3))}{(yours.Count > 3 ? $" and {yours.Count - 3} more" : "")}. Move {(yours.Count == 1 ? "that" : "those")} somewhere else or delete {(yours.Count == 1 ? "it" : "them")} first, so nothing you want goes with it.";
        if (others.FirstOrDefault(o => !o.File.Equals(m.File, StringComparison.OrdinalIgnoreCase) && (Lends(m, o) || Needs(o, m.Folder) && !Lends(o, m))) is { } copy) return $"{copy.Name} uses this machine's disk, so it would stop working. Delete {copy.Name} first.";
        if (inside.Files.Any(IsOpen)) return $"Something still has it open. Shut it down, close it in {m.Maker}, and try again.{(InOneDrive(m.Folder) ? " If OneDrive is still uploading it, pause OneDrive first." : "")}";
        return null;
    }

    /// <summary>A linked copy only holds what changed, and points at the disk it came from.</summary>
    static bool Needs(Vm m, string folder) => new[] { Text(m.File) }
        .Concat(Directory.Exists(m.Folder) && Disk.WhyKeep(m.Folder, true) is null ? Directory.EnumerateFiles(m.Folder, "*.vmdk", SearchOption.AllDirectories).Select(f => Text(f, 64 << 10)) : [])
        .SelectMany(t => Regex.Matches(t, "\"([^\"\r\n]+\\.(?:vmdk|vdi|vhdx?|hdd))\"", RegexOptions.IgnoreCase))
        .Any(x => { try { return Disk.Inside(Path.GetFullPath(x.Groups[1].Value, m.Folder), folder); } catch (ArgumentException) { return false; } });

    /// <summary>VirtualBox does it the other way around: the first machine's file lists the disks of its linked copies, even though it doesn't need them.</summary>
    static bool Lends(Vm m, Vm copy)
    {
        IEnumerable<string> Ids(Vm x, string tag) => Regex.Matches(Text(x.File), $"<{tag} uuid=\"([^\"]+)\"").Select(f => f.Groups[1].Value);
        return Ids(m, "HardDisk").Intersect(Ids(copy, "Image"), StringComparer.OrdinalIgnoreCase).Any();
    }

    static bool IsOpen(FileRow f)
    {
        if (f.InCloud) return false;
        try { using var free = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.None); return false; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    public static bool InOneDrive(string path) => Environment.GetEnvironmentVariable("OneDrive") is { Length: > 0 } cloud && Disk.Inside(path, cloud);

    /// <summary>Takes it off VirtualBox's list, then moves its folder to the Recycle Bin. Everything is checked again first, because you may have taken a while to answer.</summary>
    public static async Task<Outcome> DeleteAsync(Vm m, IReadOnlyList<Vm> others)
    {
        if (await Task.Run(() => WhyNot(m, others)) is { } no) return new(false, no);
        var forgot = m.Id is { } id ? await BoxAsync(["unregistervm", id]) : null;
        if (forgot is { Code: not 0 }) return new(false, "VirtualBox wouldn't let go of it. Shut the machine down, close VirtualBox, and try again.");
        var done = await Task.Run(() => Fixes.Recycle([(m.Folder, m.Size)], m.Name));
        return done.Worked || forgot is null ? done : done with { Say = $"{done.Say} VirtualBox already took it off its list. Open {m.File} to add it back." };
    }

    /// <summary>Picks the machines out of a search of whole drives, and the big virtual disks that don't belong to any of them.</summary>
    public static (List<string> Files, List<LooseDisk> Disks) Sort(ScanResult scan, IReadOnlyList<Distro> linux)
    {
        var real = scan.Files.Where(f => !f.Path[3..].StartsWith('$')).ToList(); // not what's already in the Recycle Bin
        var files = real.Where(f => Describes(f.Name)).ToList();
        var homes = files.Where(f => Disk.WhyKeep(f.In.Path, true) is null).Select(f => f.In.Path).Distinct().ToList();
        return ([.. files.Select(f => f.Path)], [.. real.Where(f => f.Size >= 100 << 20 && !f.InCloud && disks.Contains(Path.GetExtension(f.Name))).Select(f => (f.Path, f.Size))
            .Where(f => !homes.Any(h => Disk.Inside(f.Path, h)) && !linux.Any(d => d.Disk.Equals(f.Path, StringComparison.OrdinalIgnoreCase)) && Whose(f.Path) is not "")
            .OrderByDescending(f => f.Size).Select(f => new LooseDisk(f.Path, f.Size, Whose(f.Path)))]);
    }

    /// <summary>What a virtual disk probably belongs to, going by where it is. Empty for Windows' own.</summary>
    static string Whose(string path)
    {
        bool Has(string words) => path.Contains(words, StringComparison.OrdinalIgnoreCase);
        return Has("Hyper-V") || Has("Virtual Hard Disks") ? "Probably a Hyper-V machine. Delete it in Hyper-V Manager, from the Start menu."
            : Has("BlueStacks") ? "Part of BlueStacks, which plays Android games. Uninstall BlueStacks to remove it."
            : Has(@"\.android\") ? "An Android Studio test phone. Delete it in Android Studio's Device Manager."
            : Has(@"\Docker\") ? "Part of Docker Desktop. Clean it up in Docker, or uninstall Docker."
            : Has(@":\Windows\") || Has(@"\ProgramData\Microsoft\") || Has(@"\WindowsApps\") ? ""
            : "No machine Ironkeep found uses it. It may be a backup, so look before you delete it.";
    }
}
