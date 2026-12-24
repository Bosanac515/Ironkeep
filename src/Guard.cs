using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Ironkeep;

/// <summary>Something new on this PC, and what the checks said about it.</summary>
public class Arrival
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime When { get; set; } = DateTime.Now;
    public string Kind { get; set; } = "download"; // download, app or startup
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string? From { get; set; }              // the website it came from
    public string? Signer { get; set; }
    public long Size { get; set; }
    public DateTime Changed { get; set; }          // to notice when another file takes its place
    public Status Look { get; set; } = Status.Unknown;
    public string Why { get; set; } = "";
    public bool Kept { get; set; }                 // you said it's fine
    public string? Fate { get; set; }              // locked, deleted or blocked
    /// <summary>Still waiting for you to decide.</summary>
    public bool Open => Look >= Status.Attention && !Kept && Fate is null;
}

public class GuardBook
{
    public DateTime? LastLook { get; set; }
    public List<string>? Apps { get; set; }        // null until the first look, so what you already had isn't called new
    public List<string>? Startup { get; set; }
    public List<Arrival> Items { get; set; } = [];
}

/// <summary>
/// Checks what's new on this PC: files in Downloads, installed apps and startup entries. Microsoft Defender does the malware check.
/// Ironkeep adds who signed it, where it came from, a history, and somewhere to lock files away.
/// </summary>
public static partial class Guard
{
    static readonly object gate = new();
    static readonly Channel<string> queue = Channel.CreateUnbounded<string>();
    static FileSystemWatcher? watcher;
    static GuardBook? book;
    static CancellationTokenSource? running;

    /// <summary>Raised off the window's thread whenever the list changes. The arrival is null when nothing needs saying.</summary>
    public static event Action<Arrival?>? Changed;
    public static bool Watching => running is not null;

    static GuardBook Book => book ??= Store.Load<GuardBook>("arrivals.json");
    public static List<Arrival> Items { get { lock (gate) return [.. Book.Items]; } }
    public static void Forget() { lock (gate) { Book.Items.RemoveAll(a => a.Fate != "locked"); Save(); } Changed?.Invoke(null); }
    public static void Reload() { lock (gate) book = null; }
    static void Save() => Store.Write("arrivals.json", Book);

    /// <summary>Swapped out by tests.</summary>
    public static string Downloads { get; set; } = KnownDownloads() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    static string LockedFolder => Path.Combine(Store.Folder, "locked");

    // Judging

    static readonly HashSet<string> programs = new([".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".scr", ".com", ".pif", ".cpl", ".dll", ".sys"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> scripts = new([".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".reg", ".lnk", ".url", ".jar", ".msc", ".inf", ".application", ".settingcontent-ms"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> macros = new([".docm", ".dotm", ".xlsm", ".xltm", ".xlam", ".pptm", ".ppam"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> unfinished = new([".crdownload", ".part", ".partial", ".tmp", ".download", ".opdownload", ".!ut", ".aria2"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> disguises = new([".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".jpg", ".jpeg", ".png", ".gif", ".mp3", ".mp4", ".txt", ".zip", ".csv"], StringComparer.OrdinalIgnoreCase);

    static bool Hidden(char c) => c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' || char.IsControl(c);
    /// <summary>A name as it really is. Characters that flip or hide text are shown as a box, so they can't fool you in here either.</summary>
    public static string Plainly(string text) => new([.. text.Select(c => Hidden(c) ? '\u25A1' : c)]);

    public static bool Runs(string name) => programs.Contains(Path.GetExtension(name)) || scripts.Contains(Path.GetExtension(name));

    /// <summary>What to say about a file. It never says "safe", only that nothing was found.</summary>
    public static (Status Look, string Why) Judge(string name, string? signer, Scan scan)
    {
        if (scan.Threat is { } threat) return (Status.Problem, $"Defender says this is {threat}. Don't open it.");
        var end = Path.GetExtension(name);
        // U+202E and its relatives flip text, so "exe.pdf" can really be "fdp.exe".
        if (name.Any(Hidden)) return (Status.Attention, "Its name has hidden characters that make it look like another kind of file. That's a common trick.");
        if (Runs(name) && disguises.Contains(Path.GetExtension(Path.GetFileNameWithoutExtension(name).TrimEnd()))) return (Status.Attention, $"It pretends to be a {Path.GetExtension(Path.GetFileNameWithoutExtension(name).TrimEnd()).TrimStart('.').ToUpperInvariant()} file, but it's a program. That's a common trick.");
        var clean = scan.Clean ? "Defender found nothing." : scan.Problem ?? "Defender couldn't check it.";
        if (programs.Contains(end) && signer is null) return (Status.Attention, $"{clean} Nobody signed it, so Windows can't confirm who made it. Fine if you know where it came from.");
        if (scripts.Contains(end)) return (Status.Attention, $"{clean} It runs commands when you open it. Only use it if you know what it does.");
        if (macros.Contains(end)) return (Status.Attention, $"{clean} It's a document that can run small programs. Don't press \"Enable content\" unless you trust the sender.");
        return scan.Clean ? (Status.Good, $"{clean}{(signer is null ? "" : $" Signed by {signer}.")}") : (Status.Unknown, clean);
    }

    public record Scan(bool Clean, string? Threat = null, string? Problem = null);

    /// <summary>Asks Defender about one file or folder. It only looks. Swapped out by tests.</summary>
    public static Func<string, CancellationToken, Task<Scan>> ScanAsync { get; set; } = async (path, stop) =>
    {
        var tool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(tool) || Checks.Defender() is not { RealTime: true }) return new(false, Problem: "Defender isn't your antivirus right now, so only its signature and name were checked.");
        try
        {
            var ran = await Tools.RunAsync(tool, ["-Scan", "-ScanType", "3", "-File", path, "-DisableRemediation"], stop);
            return Understand(ran.Code, ran.Output);
        }
        catch (Win32Exception e) { Log.Error("guard", e); return new(false); }
    };

    /// <summary>Defender ends with 2 both for "found something" and "couldn't scan", so only a named threat counts as one.</summary>
    public static Scan Understand(int code, string output) =>
        ThreatName().Match(output) is { Success: true } m ? new(false, m.Groups[1].Value.Trim()) : code == 0 ? new(true) : new(false);
    [GeneratedRegex(@"^\s*Threat\s*:\s*(\S.*)$", RegexOptions.Multiline)] private static partial Regex ThreatName();

    /// <summary>The website in the note Windows attaches to downloads. Only its name is kept, never the full address.</summary>
    public static string? Origin(string note)
    {
        foreach (var key in new[] { "ReferrerUrl=", "HostUrl=" })
            if (note.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(key, StringComparison.OrdinalIgnoreCase)) is { } line && Uri.TryCreate(line[key.Length..], UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host.Length > 0) return u.IdnHost;
        return null;
    }

    // Watching

    /// <summary>Starts looking. Safe to call twice.</summary>
    public static void Start()
    {
        if (running is not null) return;
        running = new();
        var stop = running.Token;
        try
        {
            if (Directory.Exists(Downloads))
            {
                watcher = new(Downloads) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName, InternalBufferSize = 64 * 1024 };
                watcher.Created += (_, e) => queue.Writer.TryWrite(e.FullPath);
                watcher.Renamed += (_, e) => queue.Writer.TryWrite(e.FullPath); // browsers rename a file when it's complete
                watcher.Error += (_, e) => { Log.Error("guard", e.GetException()); queue.Writer.TryWrite(""); }; // missed some, so look at the folder again
                watcher.EnableRaisingEvents = true;
            }
        }
        catch (Exception e) when (e is IOException or ArgumentException or PlatformNotSupportedException) { Log.Error("guard", e); }
        queue.Writer.TryWrite("");
        _ = Task.Run(() => WorkAsync(stop), CancellationToken.None);
        _ = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { await Task.Delay(TimeSpan.FromMinutes(5), stop); queue.Writer.TryWrite(""); } catch (OperationCanceledException) { } } }, CancellationToken.None);
    }

    public static void Stop() { watcher?.Dispose(); watcher = null; running?.Cancel(); running = null; }

    static async Task WorkAsync(CancellationToken stop)
    {
        try
        {
            await foreach (var path in queue.Reader.ReadAllAsync(stop))
                try { if (path.Length == 0) await CatchUpAsync(stop); else await FileAsync(path, stop); }
                catch (Exception e) when (e is not OperationCanceledException) { Log.Error("guard", e); } // one odd file can't end the watch
        }
        catch (OperationCanceledException) { }
    }

    // During the very first look, only a real threat is worth interrupting you for. The rest waits on the page.
    static bool settling;

    /// <summary>Everything that arrived while nobody was looking.</summary>
    public static async Task CatchUpAsync(CancellationToken stop)
    {
        var now = DateTime.UtcNow;
        DateTime since;
        lock (gate) (since, settling) = (Book.LastLook ?? now.AddDays(-7), Book.LastLook is null);
        if (Directory.Exists(Downloads))
            foreach (var file in new DirectoryInfo(Downloads).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4, AttributesToSkip = FileAttributes.ReparsePoint })
                .Where(f => f.CreationTimeUtc > since && Wanted(f.FullName)).OrderByDescending(f => f.CreationTimeUtc).Take(100).Reverse().ToList())
                await FileAsync(file.FullName, stop);
        await AppsAsync(stop);
        Startups();
        settling = false;
        lock (gate) { Book.LastLook = now; Save(); }
        Changed?.Invoke(null);
    }

    /// <summary>All files directly in Downloads. Deeper down, only things that can run, so unpacking a big archive doesn't flood the list.</summary>
    public static bool Wanted(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Length == 0 || name.StartsWith("~$", StringComparison.Ordinal) || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || unfinished.Contains(Path.GetExtension(name))) return false;
        return Runs(name) || string.Equals(Path.GetDirectoryName(path), Path.TrimEndingDirectorySeparator(Downloads), StringComparison.OrdinalIgnoreCase);
    }

    static async Task FileAsync(string path, CancellationToken stop)
    {
        if (!Wanted(path) || Directory.Exists(path)) return;
        var file = new FileInfo(path);
        // A download can still be growing. Wait until its size holds still and nobody is writing to it.
        for (var (i, last) = (0, -1L); ; i++)
        {
            file.Refresh();
            if (!file.Exists) { Vanished(path); return; }
            if (file.Length == last && !Writing(path)) break;
            if (i == 20) { Later(path, stop); return; } // don't hold up the others
            last = file.Length;
            await Task.Delay(500, stop);
        }
        waits.Remove(path);
        if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x400000)) != 0) return; // only in the cloud
        lock (gate) if (Book.Items.Any(a => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && a.Size == file.Length && a.Changed == file.LastWriteTimeUtc && a.Fate is null)) return;
        var a = new Arrival { When = file.CreationTime, Name = Plainly(file.Name), Path = path, Size = file.Length, Changed = file.LastWriteTimeUtc };
        await CheckAsync(a, stop);
        Add(a);
    }

    static readonly Dictionary<string, int> waits = [];
    static void Later(string path, CancellationToken stop)
    {
        // Every half minute for two hours, which covers a slow download but not a file some app never lets go of.
        if ((waits[path] = waits.GetValueOrDefault(path) + 1) > 240) return;
        _ = Task.Delay(TimeSpan.FromSeconds(30), stop).ContinueWith(_ => queue.Writer.TryWrite(path), stop, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    static bool Writing(string path)
    {
        try { using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Gone before it could be checked. If Defender took it, that's worth knowing.</summary>
    static void Vanished(string path)
    {
        if (Defense.Threats().FirstOrDefault(t => t.Files.Any(f => f.Equals(path, StringComparison.OrdinalIgnoreCase))) is { } t)
            Add(new() { Name = Plainly(Path.GetFileName(path)), Path = path, Look = Status.Problem, Fate = "blocked", Why = $"Defender already stopped it: {t.Name}." });
    }

    static async Task CheckAsync(Arrival a, CancellationToken stop)
    {
        var scan = await ScanAsync(a.Path, stop);
        a.Signer = programs.Contains(Path.GetExtension(a.Name)) ? Trust.Signer(a.Path) : null;
        try { if (File.Exists(a.Path + ":Zone.Identifier")) a.From = Origin(await File.ReadAllTextAsync(a.Path + ":Zone.Identifier", stop)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
        (a.Look, a.Why) = Judge(Path.GetFileName(a.Path), a.Signer, scan);
    }

    static async Task AppsAsync(CancellationToken stop)
    {
        var apps = Installed.List();
        if (apps.Count == 0) return; // Windows didn't answer. Remembering "none" would make every app look new next time.
        List<InstalledApp> fresh;
        lock (gate)
        {
            fresh = Book.Apps is { } known ? [.. apps.Where(a => !known.Contains(a.Name))] : [];
            Book.Apps = [.. apps.Select(a => a.Name).Distinct()];
            Save();
        }
        foreach (var app in fresh.Take(20))
        {
            var folder = Trust.IsLocal(app.Folder) && Directory.Exists(app.Folder) && !Disk.Inside(Environment.GetFolderPath(Environment.SpecialFolder.Windows), app.Folder!) && Path.GetFullPath(app.Folder!).Split('\\', StringSplitOptions.RemoveEmptyEntries).Length > 2 ? app.Folder! : null;
            var scan = folder is null ? new Scan(false, Problem: "It didn't say which folder it's in, so Defender wasn't asked.") : await ScanAsync(folder, stop);
            Add(new()
            {
                Kind = "app", Name = app.Name, Path = folder ?? "", Size = app.Size, Signer = null,
                Look = scan.Threat is not null ? Status.Problem : app.Warning is not null ? Status.Attention : scan.Clean ? Status.Good : Status.Unknown,
                Why = scan.Threat is { } t ? $"Defender found {t} in its folder. Uninstall it, then run a full scan." : app.Warning is { } w ? $"{app.About} {w}" : $"{app.About ?? (app.Publisher is { } p ? $"Says it's by {p}." : "It doesn't say who made it.")} {(scan.Clean ? "Defender found nothing in its folder." : scan.Problem ?? "Defender couldn't check its folder.")}"
            });
        }
    }

    static void Startups()
    {
        var apps = Startup.List();
        static string Key(StartupApp a) => $"{a.SwitchKey}|{a.Name}";
        List<StartupApp> fresh;
        lock (gate)
        {
            fresh = Book.Startup is { } known ? [.. apps.Where(a => !known.Contains(Key(a)) && a.Name != Background.Name)] : [];
            Book.Startup = [.. apps.Select(Key)];
            Save();
        }
        foreach (var a in fresh.Take(20))
            Add(new() { Kind = "startup", Name = a.Called, Path = Trust.IsLocal(a.Exe) ? a.Exe! : "", Signer = a.Signer, Look = Status.Attention, Why = $"It now starts with Windows. {a.About} {a.Warning}".Trim() + " If you didn't expect that, turn it off on the Startup page." });
    }

    static void Add(Arrival a)
    {
        lock (gate)
        {
            // The same file checked again replaces its old line.
            Book.Items.RemoveAll(x => x.Kind == a.Kind && x.Name == a.Name && x.Path.Equals(a.Path, StringComparison.OrdinalIgnoreCase) && x.Fate is null);
            Book.Items.Insert(0, a);
            // Files that are locked away always stay listed, or you could never get them back.
            foreach (var old in Book.Items.Where(x => x.Fate != "locked").Skip(500).ToList()) Book.Items.Remove(old);
            Save();
        }
        Log.Write("guard", $"{a.Kind}: {a.Look}");
        Changed?.Invoke(settling && a.Look != Status.Problem ? null : a);
    }

    // Acting

    static string? Moved(Arrival a) => new FileInfo(a.Path) is { Exists: true } f ? f.Length != a.Size || f.LastWriteTimeUtc != a.Changed ? "The file changed since it was checked. Check it again first." : null : "The file isn't there any more.";
    static void Update(Arrival a, Action change) { lock (gate) { change(); Save(); } Changed?.Invoke(null); }

    public static void Keep(Arrival a, bool fine) => Update(a, () => a.Kept = fine);
    public static async Task AgainAsync(Arrival a, CancellationToken stop)
    {
        var f = new FileInfo(a.Path);
        if (!f.Exists) { Update(a, () => a.Fate ??= "deleted"); return; }
        (a.Size, a.Changed, a.Kept) = (f.Length, f.LastWriteTimeUtc, false);
        await CheckAsync(a, stop);
        Update(a, () => { });
    }

    const byte Mask = 0xA5;

    /// <summary>Copies a file with every byte flipped, so nothing can run it and no other app trips over it.</summary>
    static void Flip(string from, string to)
    {
        using var read = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var write = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[1 << 16];
        for (int n; (n = read.Read(buffer)) > 0;) { for (var i = 0; i < n; i++) buffer[i] ^= Mask; write.Write(buffer, 0, n); }
        write.Flush(true);
    }

    /// <summary>Moves a file into Ironkeep's own folder in a form that can't run. The original goes only once the copy is complete.</summary>
    public static Outcome LockAway(Arrival a)
    {
        if (!IdShape().IsMatch(a.Id)) return new(false, "The saved history for this file is damaged. Check the file again.");
        if (Moved(a) is { } why) return new(false, why);
        Directory.CreateDirectory(LockedFolder);
        var to = Path.Combine(LockedFolder, a.Id);
        try
        {
            File.Delete(to);
            Flip(a.Path, to);
            if (new FileInfo(to).Length != a.Size) throw new IOException("The copy came out a different size.");
            File.Delete(a.Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error("guard", e);
            if (File.Exists(a.Path)) File.Delete(to);
            return new(false, "Something is using the file, or Defender has already locked it. Close any app that has it open. If it's a threat, remove it on the Security page.");
        }
        Update(a, () => a.Fate = "locked");
        return new(true, $"{a.Name} is locked away and can't run", Store.Remember(new() { Title = $"Locked away {a.Name}", Kind = "note" }));
    }

    public static Outcome Release(Arrival a)
    {
        var held = Path.Combine(LockedFolder, a.Id);
        if (a.Fate != "locked" || !IdShape().IsMatch(a.Id) || !File.Exists(held)) return new(false, "The locked file is gone.");
        if (!Trust.IsLocal(a.Path)) return new(false, "The saved place for this file is damaged.");
        var to = a.Path;
        for (var i = 1; File.Exists(to); i++) to = Path.Combine(Path.GetDirectoryName(a.Path)!, $"{Path.GetFileNameWithoutExtension(a.Path)} ({i}){Path.GetExtension(a.Path)}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            Flip(held, to);
            // Marked as downloaded again, so Windows still warns before it runs.
            try { File.WriteAllText(to + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch (Exception e) when (e is IOException or NotSupportedException) { Log.Error("guard", e); }
            File.Delete(held);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("guard", e); return new(false, "Windows or Defender wouldn't let it back. It's still locked away."); }
        var f = new FileInfo(to);
        Update(a, () => (a.Fate, a.Path, a.Name, a.Changed, a.Kept) = (null, to, Plainly(f.Name), f.LastWriteTimeUtc, true));
        return new(true, $"{f.Name} is back where it was", Store.Remember(new() { Title = $"Put back {f.Name}", Kind = "note" }));
    }

    public static Outcome Delete(Arrival a)
    {
        if (a.Fate == "locked" ? !IdShape().IsMatch(a.Id) : a.Fate is not null) return new(false, "It's already gone.");
        if (a.Fate is null && Moved(a) is { } why) return new(false, why);
        try { File.Delete(a.Fate == "locked" ? Path.Combine(LockedFolder, a.Id) : a.Path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("guard", e); return new(false, "Something is using the file, or Defender has already locked it."); }
        Update(a, () => a.Fate = "deleted");
        return new(true, $"{a.Name} is deleted", Store.Remember(new() { Title = $"Deleted {a.Name}", Kind = "note" }));
    }
    [GeneratedRegex("^[0-9a-f]{32}$")] private static partial Regex IdShape();

    /// <summary>The file's fingerprint, for looking it up without sending the file anywhere.</summary>
    public static string? Fingerprint(Arrival a) => Moved(a) is null ? Disk.Fingerprint(a.Path, long.MaxValue, default)?.ToLowerInvariant() : null;

    static string? KnownDownloads() => KnownFolder(new("374DE290-123F-4565-9164-39C4925E467B"));
    /// <summary>Where Windows says one of its standard folders is.</summary>
    public static string? KnownFolder(Guid id)
    {
        try { if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var p) != 0) return null; var path = Marshal.PtrToStringUni(p); Marshal.FreeCoTaskMem(p); return path; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
    [DllImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr user, out IntPtr path);
}

/// <summary>Keeps Ironkeep's watch going after its window closes. Off until you turn it on.</summary>
public static class Background
{
    public const string Name = "BosaTek Ironkeep";
    const string Run = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool On => Store.Settings.WatchAlways;

    public static Outcome Set(bool on)
    {
        var exe = Defense.Own[0];
        if (on && !File.Exists(exe)) return new(false, "Ironkeep couldn't find its own program file, so Windows wouldn't know what to start.");
        if (on) Microsoft.Win32.Registry.SetValue(Run, Name, $"\"{exe}\" --watch");
        else using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Run[(Run.IndexOf('\\') + 1)..], writable: true)) key?.DeleteValue(Name, false);
        Store.Settings.WatchAlways = on;
        Store.Save();
        return new(true, on ? "Ironkeep keeps watching after you close it" : "Ironkeep only watches while it's open", Store.Remember(new() { Title = on ? "Turned on background watching" : "Turned off background watching", Kind = "note" }));
    }
}
