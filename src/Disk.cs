using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ironkeep;

public class Folder(string name, Folder? parent)
{
    public string Name => name;
    public Folder? Parent => parent;
    public string Path => parent is null ? name : System.IO.Path.Combine(parent.Path, name); // a drive's own name wins over "This PC" above it
    public List<Folder> Folders { get; } = [];
    public long OwnSize { get; set; }
    public long Size { get; set; }
    public int Files { get; set; }
    /// <summary>When anything inside was last changed.</summary>
    public DateTime Changed { get; set; }
}

public readonly record struct FileRow(Folder In, string Name, long Size, DateTime Changed, bool InCloud, DateTime Opened = default)
{
    public string Path => System.IO.Path.Combine(In.Path, Name);
}

public class ScanResult(Folder root, List<FileRow> files, IReadOnlyList<string> hidden)
{
    readonly Dictionary<Folder, List<FileRow>> inside = files.GroupBy(f => f.In).ToDictionary(g => g.Key, g => g.ToList());
    HashSet<Folder>? parts;

    public Folder Root => root;
    /// <summary>Swapped for a new list when something goes, never edited, so a search in the background can keep reading the old one.</summary>
    public List<FileRow> Files { get; private set; } = files;
    /// <summary>Folders Windows wouldn't let Ironkeep look into.</summary>
    public IReadOnlyList<string> Hidden => hidden;
    /// <summary>More than one drive in one map.</summary>
    public bool Everything => root.Name == Disk.ThisPC;
    public IReadOnlyList<Folder> Drives => Everything ? root.Folders : [root];

    /// <summary>Whether a folder is part of a program, a game or a project. A copy in there is there for a reason.</summary>
    public bool IsPart(Folder f) => (parts ??= FindParts()).Contains(f);

    HashSet<Folder> FindParts()
    {
        var found = new HashSet<Folder>();
        var waiting = new Stack<(Folder Folder, bool Part)>([(root, false)]);
        while (waiting.TryPop(out var x))
        {
            var part = !Disk.IsMine(x.Folder.Path) && (x.Part || Disk.LooksLikePart(x.Folder, In(x.Folder)));
            if (part) found.Add(x.Folder);
            foreach (var d in x.Folder.Folders) waiting.Push((d, part));
        }
        return found;
    }

    public IReadOnlyList<FileRow> In(Folder f) => inside.GetValueOrDefault(f) ?? [];

    public IEnumerable<Folder> Folder(Func<Folder, bool> wanted)
    {
        var waiting = new Stack<Folder>([Root]);
        while (waiting.TryPop(out var f)) { if (wanted(f)) yield return f; foreach (var d in f.Folders) waiting.Push(d); }
    }

    /// <summary>Takes things off the map once they're gone, so the sizes stay right without reading everything again. One pass, however many there are.</summary>
    public void Forget(IEnumerable<FileRow> files, IEnumerable<Folder> folders)
    {
        var goneFolders = new HashSet<Folder>();
        var goneFiles = new HashSet<FileRow>();
        foreach (var f in folders)
        {
            if (goneFolders.Contains(f) || f.Parent is not { } parent || !parent.Folders.Remove(f)) continue;
            var waiting = new Stack<Folder>([f]);
            while (waiting.TryPop(out var x)) { goneFolders.Add(x); inside.Remove(x); foreach (var d in x.Folders) waiting.Push(d); }
            for (var d = parent; d is not null; d = d.Parent) { d.Size -= f.Size; d.Files -= f.Files; }
        }
        foreach (var g in files.GroupBy(f => f.In))
        {
            var going = g.ToHashSet();
            inside.GetValueOrDefault(g.Key)?.RemoveAll(f =>
            {
                if (!going.Contains(f) || !goneFiles.Add(f)) return false;
                if (!f.InCloud) f.In.OwnSize -= f.Size;
                for (var d = f.In; d is not null; d = d.Parent) { if (!f.InCloud) d.Size -= f.Size; d.Files--; }
                return true;
            });
        }
        Files = [.. Files.Where(f => !goneFolders.Contains(f.In) && !goneFiles.Contains(f))];
    }
}

public static partial class Disk
{
    // Set on OneDrive files that aren't really on this PC. Opening one downloads it, so they're never opened.
    const FileAttributes CloudOnly = (FileAttributes)0x400000 | (FileAttributes)0x40000 | FileAttributes.Offline;

    public static bool InCloud(string file) => (File.GetAttributes(file) & CloudOnly) != 0;

    public const string ThisPC = "This PC";

    static readonly EnumerationOptions everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 64 * 1024 };

    public static ParallelOptions AtOnce(CancellationToken stop, int most = 16) => new() { CancellationToken = stop, MaxDegreeOfParallelism = Spins.Value ? 1 : Math.Clamp(Environment.ProcessorCount, 2, most) };
    // An old spinning hard drive gets slower when it has to jump between files, so it reads one at a time.
    // shortcut: one hard drive in the PC slows this down for its SSDs too, look per drive if anyone notices.
    public static Lazy<bool> Spins { get; set; } = new(() => Checks.Try(() => Checks.Wmi(@"root\Microsoft\Windows\Storage", "SELECT MediaType FROM MSFT_PhysicalDisk", o => Checks.Number(o, "MediaType")))?.Contains(3) == true);

    /// <summary>Walks a folder. Links are never followed, so nothing is counted twice and it can't loop or wander off.</summary>
    public static ScanResult Scan(string path, IProgress<(int Files, long Bytes)>? progress, CancellationToken stop) => Scan([path], progress, stop);

    /// <summary>Walks one place, or several drives as one map.</summary>
    public static ScanResult Scan(IReadOnlyList<string> places, IProgress<(int Files, long Bytes)>? progress, CancellationToken stop)
    {
        var root = new Folder(places.Count == 1 ? System.IO.Path.GetFullPath(places[0]) : ThisPC, null);
        var files = new List<FileRow>();
        var order = new List<Folder>();
        var hidden = new List<string>();
        List<Folder> level = [root];
        if (places.Count > 1)
        {
            order.Add(root);
            root.Folders.AddRange(places.Select(p => new Folder(System.IO.Path.GetFullPath(p), root)));
            level = [.. root.Folders];
        }
        int seen = 0;
        long bytes = 0;

        // Most of the time goes to waiting for the drive, so many folders are read at once: first the top ones, then everything one step deeper.
        while (level.Count > 0)
        {
            order.AddRange(level);
            var rows = new List<FileRow>[level.Count];
            Parallel.For(0, level.Count, AtOnce(stop), i => rows[i] = Read(level[i]));
            foreach (var r in rows) files.AddRange(r);
            level = [.. level.SelectMany(f => f.Folders)];
        }

        List<FileRow> Read(Folder folder)
        {
            var mine = new List<FileRow>();
            var (told, size0) = (0, 0L);
            void Tell()
            {
                stop.ThrowIfCancellationRequested();
                var (n, size) = (mine.Count - told, folder.OwnSize - size0);
                (told, size0) = (mine.Count, folder.OwnSize);
                var (all, total) = (Interlocked.Add(ref seen, n), Interlocked.Add(ref bytes, size));
                if (all / 5000 != (all - n) / 5000) progress?.Report((all, total));
            }
            try
            {
                var entries = new FileSystemEnumerable<(string Name, bool Dir, long Size, DateTime Changed, DateTime Opened, FileAttributes Kind)>(folder.Path,
                    (ref FileSystemEntry e) => (e.FileName.ToString(), e.IsDirectory, e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.UtcDateTime, e.LastAccessTimeUtc.UtcDateTime, e.Attributes), everything);
                foreach (var (name, dir, size, changed, opened, kind) in entries)
                {
                    if (dir)
                    {
                        if ((kind & FileAttributes.ReparsePoint) == 0) folder.Folders.Add(new(name, folder));
                        continue;
                    }
                    var cloud = (kind & CloudOnly) != 0;
                    mine.Add(new(folder, name, size, changed, cloud, opened));
                    folder.Files++;
                    if (changed > folder.Changed) folder.Changed = changed;
                    if (!cloud) folder.OwnSize += size;
                    if (mine.Count - told == 5000) Tell();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { lock (hidden) hidden.Add(folder.Path); }
            Tell();
            return mine;
        }

        // Children always come after their parent in this list, so going backwards adds everything up once.
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var f = order[i];
            f.Size += f.OwnSize;
            if (f.Parent is { } p) { p.Size += f.Size; p.Files += f.Files; if (f.Changed > p.Changed) p.Changed = f.Changed; }
            f.Folders.Sort((a, b) => b.Size.CompareTo(a.Size));
        }
        return new(root, files, hidden);
    }

    /// <summary>Groups of identical files, biggest waste first. Same size, then same first part, then the same full fingerprint. Names never matter.</summary>
    public static List<List<FileRow>> Duplicates(IEnumerable<FileRow> files, IProgress<(int Files, double Share)>? progress, CancellationToken stop)
    {
        var done = 0;
        long bytes = 0, passed = 0;
        var groups = new List<List<FileRow>>();
        var clock = Stopwatch.StartNew();
        var sizes = files.Where(f => !f.InCloud && (f.Size >= 1 << 20 || f.Size >= 50 << 10 && Savings.IsPhoto(f.Name)) && !IsProtected(f.Path)).GroupBy(f => f.Size).Where(g => g.Skip(1).Any()).ToList();
        var all = sizes.Sum(g => g.Key * g.Count());
        // Handed out one by one, so a few huge files can't leave the others waiting behind them.
        Parallel.ForEach(Partitioner.Create(sizes, EnumerablePartitionerOptions.NoBuffering), AtOnce(stop, 4), size =>
        {
            long read = 0;
            foreach (var start in size.GroupBy(f => Fingerprint(f.Path, 64 * 1024, stop)).Where(g => g.Key is not null && g.Skip(1).Any()))
                foreach (var same in start.GroupBy(f =>
                    {
                        var print = Fingerprint(f.Path, long.MaxValue, stop);
                        Interlocked.Add(ref bytes, f.Size);
                        read += f.Size;
                        lock (clock) progress?.Report((Interlocked.Increment(ref done), (double)Interlocked.Add(ref passed, f.Size) / all)); // together, so the bar never steps back
                        return print;
                    }).Where(g => g.Key is not null && g.Skip(1).Any()))
                    // Two names can lead to one file on the drive. Removing one of those frees nothing, so it isn't a copy.
                    if (same.OrderBy(f => f.Changed).DistinctBy(f => Identity(f.Path) ?? f.Path).ToList() is { Count: > 1 } copies) lock (groups) groups.Add(copies);
            Interlocked.Add(ref passed, size.Key * size.Count() - read); // the ones that didn't need reading
        });
        Log.Write("map", $"compared {done:N0} files, {Verdicts.Size(bytes)}, {clock.Elapsed.TotalSeconds:0.0} s");
        return [.. groups.OrderByDescending(g => g[0].Size * (g.Count - 1)).ThenBy(g => g[0].Path, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Windows' own number for a file on its drive. Two names with the same number are the same file.</summary>
    static string? Identity(string path)
    {
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(file, out var i) ? $"{i.Volume:X}:{i.IndexHigh:X8}{i.IndexLow:X8}" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct FileFacts { public uint Kind; public long Created, Opened, Written; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileFacts facts);

    public static string? Fingerprint(string path, long limit, CancellationToken stop)
    {
        try
        {
            using var opened = new Unopened(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 16];
            for (int n; limit > 0 && (n = file.Read(buffer, 0, (int)Math.Min(buffer.Length, limit))) > 0; limit -= n)
            {
                stop.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, n);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Puts a file's "last opened" date back after Ironkeep looked inside, so old files still count as old.</summary>
    public readonly struct Unopened : IDisposable
    {
        readonly string path;
        readonly DateTime when;
        public Unopened(string path) { this.path = path; when = File.GetLastAccessTimeUtc(path); }
        public void Dispose() { try { File.SetLastAccessTimeUtc(path, when); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Whether Windows still writes down when files were last opened. Many PCs have that switched off for speed.</summary>
    public static bool KeepsOpened { get; } = Reg.Get(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate") is int n && (n & 1) == 0;

    static readonly string[] offLimits = new[]
        {
            Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
        }.Select(Environment.GetFolderPath).Where(p => p.Length > 0).ToArray();

    // What Windows keeps straight on a drive. Everything else there is a normal folder, such as C:\Games.
    static readonly HashSet<string> windowsOwn = new(["Windows", "Windows.old", "Program Files", "Program Files (x86)", "ProgramData", "Recovery", "PerfLogs", "Boot", "EFI", "Config.Msi", "MSOCache", "Documents and Settings", "System Volume Information", "WindowsApps", "WpSystem"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Files that belong to Windows or an app. Ironkeep shows them but won't remove them.</summary>
    public static bool IsProtected(string path)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return true; }
        if (offLimits.Any(p => Inside(full, p))) return true;
        var parts = full.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[1].StartsWith('$') || windowsOwn.Contains(parts[1])) return true;
        if (parts.Length > 2 || !Inside(Environment.SystemDirectory, System.IO.Path.GetPathRoot(full)!)) return false;
        // Straight on the Windows drive, what's hidden is Windows' own, such as pagefile.sys.
        try { return (File.GetAttributes(full) & (FileAttributes.System | FileAttributes.Hidden)) != 0; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    static readonly string[] mine = new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos }
        .Select(Environment.GetFolderPath).Append(Environment.GetEnvironmentVariable("OneDrive") ?? "").Append(Guard.Downloads).Where(p => p.Length > 0).Select(System.IO.Path.TrimEndingDirectorySeparator).ToArray();

    /// <summary>One of your main folders itself, such as Downloads.</summary>
    public static bool IsMine(string path) => mine.Contains(System.IO.Path.TrimEndingDirectorySeparator(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Why a file or folder can't be ticked, or null when it can. A folder is also kept when something important lives inside it.</summary>
    public static string? WhyKeep(string path, bool folder)
    {
        if (Owners.Of(path) is { } app) return $"Part of {app}. Uninstall it instead, so nothing is left broken";
        if (IsProtected(path)) return System.IO.Path.GetPathRoot(path) == path ? "A whole drive. Open it to choose what's inside" : "Belongs to Windows or your apps";
        if (!folder) return null;
        if (mine.Any(m => Inside(m, path))) return "One of your main folders. Open it to choose what's inside";
        if (System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(path)) is { } above && Owners.Users.Equals(above, StringComparison.OrdinalIgnoreCase)) return "Somebody's account on this PC";
        if (Owners.Under(path) is { } lives) return $"{lives} is installed in here. Uninstall it instead, so nothing is left broken";
        return offLimits.Append(AppContext.BaseDirectory).Append(Store.Folder).Any(p => Inside(p, path)) ? "Windows or your apps live inside it" : null;
    }

    /// <summary>What the folders are that Windows won't open, in plain words, most first.</summary>
    public static List<(string What, int Count)> Explain(IReadOnlyList<string> hidden) => [.. hidden.GroupBy(p =>
    {
        bool Has(string words) => p.Contains(words, StringComparison.OrdinalIgnoreCase);
        return Has("System Volume Information") ? "Restore points and the drive's own index" : Has("Windows Defender") || Has("Security Health") ? "Defender's own files, including malware it locked up" : Has(@"\WindowsApps") ? "Apps from the Microsoft Store"
            : Has(@"\$Recycle.Bin") ? "Recycle Bins of other accounts" : Inside(p, Owners.Users) ? Inside(p, mine.FirstOrDefault() ?? Owners.Users) ? "Private data of your apps" : "Other accounts on this PC"
            : offLimits.Length > 0 && Inside(p, offLimits[0]) ? "Windows' own system files" : Has(@"\ProgramData") ? "Settings of Windows services and apps" : "Other protected folders";
    }).Select(g => (g.Key, g.Count())).OrderByDescending(x => x.Item2)];

    static readonly HashSet<string> partNames = new(["AppData", "node_modules", "steamapps", "site-packages", "__pycache__", "venv", "WindowsApps", "XboxGames", "SteamLibrary", "Epic Games", "Riot Games", "GOG Games"], StringComparer.OrdinalIgnoreCase),
        partEnds = new([".dll", ".sys", ".asar", ".pak", ".so", ".jar", ".sln", ".csproj", ".vcxproj", ".uproject", ".rpy", ".ocx"], StringComparer.OrdinalIgnoreCase),
        partFiles = new(["package.json", "Cargo.toml", "pom.xml", "pyproject.toml", "requirements.txt", "CMakeLists.txt", "Makefile", "build.gradle", "go.mod", "index.html", "CNAME", "unins000.exe", "docker-compose.yml", "manifest.json"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Signs that a folder is a program, a game, a website or a code project. Everything below it counts too.</summary>
    public static bool LooksLikePart(Folder f, IReadOnlyList<FileRow> files) => f.Name.StartsWith('.') || partNames.Contains(f.Name) || f.Folders.Any(d => d.Name == ".git") || Owners.Is(f.Path)
        || files.Any(x => partFiles.Contains(x.Name) || partEnds.Contains(System.IO.Path.GetExtension(x.Name)));

    public static bool Inside(string path, string folder)
    {
        var a = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        var b = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        return a.Equals(b, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(System.IO.Path.EndsInDirectorySeparator(b) ? b : b + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Turns "holiday", "*.jpg" or nothing at all, plus the folder it was in, into what Microsoft's recovery tool looks for.
    /// Null when the name can't be one.
    /// </summary>
    public static string? RecoverFilter(string folder, string name)
    {
        name = name.Trim();
        if (!Trust.IsLocal(folder) || name.IndexOfAny(['"', '<', '>', '|', ':', '/', '\\', '?']) >= 0 || name.Any(char.IsControl)) return null;
        if (name.StartsWith('.')) name = "*" + name;
        else if (name.Length > 0 && !name.Contains('*') && !System.IO.Path.HasExtension(name)) name = $"*{name}*";
        var inside = System.IO.Path.TrimEndingDirectorySeparator(folder)[2..].TrimEnd('\\');
        return inside.Length == 0 ? name.Length == 0 ? null : name : $@"{inside}\{name}";
    }

    /// <summary>Things directly in the Temp folder that nothing has touched for a week.</summary>
    public static List<(string Path, long Size)> OldTemp(string temp, DateTime now, CancellationToken stop)
    {
        var old = now.AddDays(-7);
        var found = new List<(string, long)>();
        if (!Directory.Exists(temp)) return found;
        foreach (var entry in new DirectoryInfo(temp).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }))
        {
            stop.ThrowIfCancellationRequested();
            if (entry is FileInfo f) { if (f.LastWriteTimeUtc < old) found.Add((f.FullName, f.Length)); continue; }
            var inside = Scan(entry.FullName, null, stop);
            // An unreadable folder may be in use, and an empty new one belongs to something running now.
            if (inside.Hidden.Count == 0 && entry.LastWriteTimeUtc < old && inside.Files.All(x => x.Changed < old)) found.Add((entry.FullName, inside.Root.Size));
        }
        return found;
    }

    /// <summary>Sends one file or folder to the Recycle Bin. Null means it worked, otherwise the reason it didn't.</summary>
    public static string? Recycle(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return "It's already gone.";
        // Two nulls end the list. NoConfirmation is safe because WantNukeWarning still asks if Windows can't use the Recycle Bin.
        var job = new FileOperation { Action = 3, From = path + "\0\0", Flags = 0x40 | 0x10 | 0x4000 | 0x400 | 0x4 };
        var code = SHFileOperation(ref job);
        if (job.Aborted) return "You kept it.";
        return code != 0 || File.Exists(path) || Directory.Exists(path) ? "Something is still using it, or Windows won't let you remove it." : null;
    }

    /// <summary>Moves files and folders with Windows' own progress window. Nothing is replaced: a clash gets a new name.</summary>
    public static string? Move(IReadOnlyList<string> paths, string to)
    {
        var job = new FileOperation { Action = 1, From = string.Join('\0', paths) + "\0\0", To = to + "\0\0", Flags = 0x40 | 0x8 | 0x200 };
        var code = SHFileOperation(ref job);
        return job.Aborted ? "You stopped it partway." : code != 0 ? "Something is still using one of them, or there isn't enough room." : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOperation
    {
        public IntPtr Window; public uint Action; public string From; public string? To; public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public IntPtr Names; public string? Title;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHFileOperation(ref FileOperation job);

    /// <summary>Lays out sizes as rectangles that fill a space, keeping each as close to square as it can.</summary>
    public static List<(double X, double Y, double W, double H)> Bricks(IReadOnlyList<double> sizes, double width, double height)
    {
        var bricks = new List<(double, double, double, double)>();
        double x = 0, y = 0, w = width, h = height, left = sizes.Sum();
        if (left <= 0 || w <= 0 || h <= 0) return bricks;
        for (var i = 0; i < sizes.Count;)
        {
            double side = Math.Min(w, h), scale = w * h / left, row = 0, best = double.MaxValue;
            var end = i;
            while (end < sizes.Count)
            {
                var sum = row + sizes[end];
                double thick = sum * scale / side, worst = Math.Max(thick / (sizes[end] * scale / thick), sizes[i] * scale / thick / thick);
                if (worst > best) break;
                (best, row) = (worst, sum);
                end++;
            }
            double t = row * scale / side, at = 0;
            for (; i < end; i++)
            {
                var length = sizes[i] * scale / t;
                bricks.Add(w >= h ? (x, y + at, t, length) : (x + at, y, length, t));
                at += length;
            }
            if (w >= h) { x += t; w -= t; } else { y += t; h -= t; }
            left -= row;
        }
        return bricks;
    }
}
