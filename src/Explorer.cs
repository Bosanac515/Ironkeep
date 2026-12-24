using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ironkeep;

/// <summary>One file or folder in the file browser.</summary>
public class Entry(string name, string path, long size, DateTime used, Folder? inside, FileRow? file) : Observable
{
    static readonly SemaphoreSlim few = new(3); // pictures load a few at a time, so scrolling stays smooth
    bool picked;
    object? picture;

    public string Name => name;
    public string Path => path;
    public long Size => size;
    public DateTime Used => used;
    public Folder? Inside => inside;
    public FileRow? File => file;
    public bool IsFolder => inside is not null;
    public string SizeText => Verdicts.Size(size);
    public string Drawing => IsFolder ? "folder" : Savings.Kind(name).Drawing;
    public string? Note { get; init; }                     // why it's in this list, such as "Copy of beach.mp4"
    /// <summary>Compared with the biggest thing in the list, for the bar.</summary>
    public double Share { get; init; }
    public string Where { get; init; } = "";
    public string? Locked { get; } = file is { InCloud: true } ? "Only in the cloud, so it takes no space here" : Disk.WhyKeep(path, inside is not null);
    public string Detail => string.Join("   ", new[] { Locked, Note, IsFolder ? $"{inside!.Files:N0} {(inside.Files == 1 ? "file" : "files")}" : null, used == default ? null : $"{used.ToLocalTime():MMM yyyy}", Where }.Where(s => !string.IsNullOrEmpty(s)));
    public bool CanPick => Locked is null;
    /// <summary>Checked again right before it goes. Returns why it has to stay, or null.</summary>
    public Func<string, string?>? Last { get; init; }

    public Action<Entry>? OnPick { get; init; }
    public bool Picked { get => picked; set { if (picked == value || !CanPick) return; Set(ref picked, value); OnPick?.Invoke(this); } }
    public void ShowPicked(bool on) { picked = on; Changed(nameof(Picked)); }

    /// <summary>Ticks it. A locked folder opens instead, and a locked file says why. A click anywhere on the line does this.</summary>
    public Press Toggle => toggle ??= new("Tick", () => { if (Locked is null) Picked = !Picked; else if (IsFolder) Open.Execute(null); else Host.Notify($"{name}: {Locked}"); });
    Press? toggle;
    /// <summary>One more button for this list, such as Compare.</summary>
    public Press? Also { get; init; }

    public Press Open { get; init; } = null!;
    public Press Reveal { get; init; } = null!;

    /// <summary>A photo's own picture or a program's own icon, once somebody looks at this line.</summary>
    public object Picture
    {
        get
        {
            if (picture is null) { picture = new Art(Drawing); if (file is { InCloud: false } && (Savings.IsPhoto(name) || System.IO.Path.GetExtension(name).Equals(".exe", StringComparison.OrdinalIgnoreCase))) _ = LoadAsync(); }
            return picture;
        }
    }
    async Task LoadAsync()
    {
        await few.WaitAsync();
        try { if (await Task.Run(() => Savings.IsPhoto(name) ? Thumbnail(path) : Icons.For(path)) is { } real) { picture = real; Changed(nameof(Picture)); } }
        finally { few.Release(); }
    }
    public static ImageSource? Thumbnail(string path, int high = 72)
    {
        try
        {
            using var opened = new Disk.Unopened(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var small = new BitmapImage();
            small.BeginInit();
            (small.StreamSource, small.CacheOption, small.CreateOptions, small.DecodePixelHeight) = (stream, BitmapCacheOption.OnLoad, BitmapCreateOptions.IgnoreColorProfile, high);
            small.EndInit();
            small.Freeze();
            return small;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException) { return null; }
    }
}

/// <summary>One of several files with the same contents, with everything you'd want to see before letting it go.</summary>
public record Side(string Name, string Folder, string Facts, bool Stays, ImageSource? Photo, string? Words, Art? Drawing, Press Reveal);

/// <summary>Copies of one file next to each other. The one that stays comes first.</summary>
public record Sides(IReadOnlyList<Side> All)
{
    /// <summary>Reads what's needed for each copy, up to three. Every byte was just compared again, so "same" is a fact here.</summary>
    public static Sides Of(FileRow keep, IEnumerable<FileRow> others, bool opened) => new([.. others.Take(2).Prepend(keep).Select((f, i) =>
    {
        var photo = Savings.IsPhoto(f.Name) ? Entry.Thumbnail(f.Path, 320) : null;
        var words = photo is null ? Peek(f.Path) : null;
        var facts = $"{Verdicts.Size(f.Size)}, {Savings.Kind(f.Name).Word}\nChanged {f.Changed.ToLocalTime():d MMM yyyy, h:mm tt}{(opened && f.Opened != default ? $"\nLast opened {f.Opened.ToLocalTime():d MMM yyyy}" : "")}";
        return new Side(f.Name, f.In.Path, facts, i == 0, photo, words, photo is null && words is null ? new(Savings.Kind(f.Name).Drawing) : null, new("Show in Windows", () => Observable.Host.ShowFile(f.Path)));
    })]);

    /// <summary>The first lines of a text file. Null when it isn't text.</summary>
    public static string? Peek(string path)
    {
        try
        {
            using var opened = new Disk.Unopened(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = new byte[1200];
            var n = file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            if (n == 0 || start.AsSpan(0, n).ContainsAnyInRange((byte)0, (byte)8)) return null;
            return string.Join('\n', System.Text.Encoding.UTF8.GetString(start, 0, n).ReplaceLineEndings("\n").Split('\n').Take(10));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>
/// A small file browser over the map: walk through folders, sort, search, filter, look at a list of suggestions, and tick
/// things from anywhere. Ticks stay while you move around. Shown as a list or as blocks.
/// </summary>
public class Explorer : Observable
{
    const int Most = 1000;
    const string All = "Everything", Folders = "Folders";
    readonly ScanResult scan;
    readonly bool opened;
    readonly Dictionary<string, Entry> picks = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<Folder> off = []; // drives you left out
    Folder here;
    (string Title, IReadOnlyList<Entry> Rows)? list;
    string sort = "Size", find = "", kind = All, age = "Any";
    bool blocks, turned, looking, canTick;

    public Explorer(ScanResult scan, bool opened)
    {
        (this.scan, this.opened, here) = (scan, opened, scan.Root);
        AsList = new("List", () => { blocks = false; Refresh(); });
        AsBlocks = new("Blocks", () => { blocks = true; Refresh(); });
        TickAll = new("Tick all shown", () =>
        {
            var can = Rows.Where(r => r.CanPick).ToList();
            if (can.Count == 0) { Host.Notify("Nothing here can be removed safely. Open a folder, or see what each line says"); return; }
            var on = !can.All(r => r.Picked);
            Tick(can, on);
        });
        Sorts = new("Sort by", Sort, ("Size", "Size"), ("Name", "Name"), ("Used", "Date"), ("Kind", "Type"));
        Kinds = new("Show", k => { kind = k; blocks &= k == All; Refresh(); }, [(All, All), (Folders, Folders), .. Savings.Kinds.Select(k => (k.Id, k.Text))]);
        Ages = new("Last used", a => { age = a; blocks &= a == "Any"; Refresh(); }, ("Any", "Any time"), ("180", "Over 6 months ago"), ("365", "Over a year ago"));
        DrivesShown = new("Drives", ToggleDrive, [.. scan.Drives.Select(d => (d.Name, d.Name.TrimEnd('\\')))]);
        Refresh();
    }

    public event Action? Ticked;
    /// <summary>A drive was turned on or off.</summary>
    public event Action? Filtered;
    public ScanResult Scan => scan;
    public Folder Here => here;
    public Press AsList { get; }
    public Press AsBlocks { get; }
    public Press TickAll { get; }
    public Choices Sorts { get; }
    public Choices Kinds { get; }
    public Choices Ages { get; }
    public Choices DrivesShown { get; }
    public bool ManyDrives => scan.Everything;
    public bool Blocks => blocks;
    /// <summary>A search through everything below, not one folder's contents.</summary>
    public bool Looking { get => looking; private set => Set(ref looking, value); }
    /// <summary>False when nothing in this list may be ticked.</summary>
    public bool CanTick => canTick;
    public IReadOnlyList<Entry> Rows { get; private set; } = [];
    public IReadOnlyList<Press> Crumbs { get; private set; } = [];
    public string Summary { get; private set; } = "";
    /// <summary>Goes up each time a list is opened from elsewhere on the page, so the page can scroll to it.</summary>
    public int Jumps { get; private set; }
    /// <summary>Searches everything below the folder you're in.</summary>
    public string Find { get => find; set { find = value; Refresh(); } }

    void Sort(string by) { turned = by == sort && !turned; sort = by; Refresh(); } // pressing the same one again turns the list around
    void ToggleDrive(string name)
    {
        var drive = scan.Drives.First(d => d.Name == name);
        if (!off.Remove(drive)) { if (off.Count == scan.Drives.Count - 1) { Host.Notify("Keep at least one drive on"); return; } off.Add(drive); }
        if (off.Any(o => Under(here, o))) here = scan.Root;
        Filtered?.Invoke();
        Refresh();
    }
    /// <summary>Whether a file or folder is on a drive you're looking at.</summary>
    public bool IsOn(Folder f) => off.Count == 0 || !off.Any(o => Under(f, o));

    public void Go(Folder to) { (here, list, find, kind, age) = (to, null, "", All, "Any"); Refresh(); }
    public void Up() { if (list is not null || kind != All || age != "Any") Go(here); else if (here.Parent is { } p) Go(p); }

    /// <summary>Shows a list of its own, such as the extra copies of duplicates.</summary>
    public void Show(string title, IEnumerable<(FileRow? File, Folder? Folder, string? Note, Func<string, string?>? Last)> things, Func<FileRow, Press?>? also = null)
    {
        var all = things.Take(Most).ToList();
        var top = Math.Max(1, all.Select(t => t.File?.Size ?? t.Folder!.Size).DefaultIfEmpty(1).Max());
        (list, find, kind, age) = ((title, [.. all.Select(t => t.File is { } f ? Row(f, top, true, t.Note, t.Last, also?.Invoke(f)) : Row(t.Folder!, top, true, t.Note))]), "", All, "Any");
        blocks = false;
        Jumps++;
        Refresh();
    }

    string Around(string path) => Path.GetDirectoryName(path) is { } d ? d.StartsWith(scan.Root.Path, StringComparison.OrdinalIgnoreCase) && d.Length > scan.Root.Path.Length ? d[scan.Root.Path.Length..].TrimStart('\\', '/') : d : "";

    Entry Row(Folder f, long top, bool where, string? note = null, Press? open = null) => Known(new(f.Name, f.Path, f.Size, f.Changed, f, null)
        { Share = f.Size / (double)top, Where = where ? Around(f.Path) : "", Note = note, OnPick = Pick, Open = open ??= new("Open", () => Go(f)), Also = open, Reveal = new("Show in Windows", () => Host.ShowFile(f.Path)) });

    Entry Row(FileRow f, long top, bool where, string? note = null, Func<string, string?>? last = null, Press? also = null)
    {
        Entry e = null!;
        return e = Known(new(f.Name, f.Path, f.InCloud ? 0 : f.Size, Savings.LastUsed(f, opened), null, f)
            { Share = f.InCloud ? 0 : f.Size / (double)top, Where = where ? Around(f.Path) : "", Note = note, Last = last, OnPick = Pick, Also = also, Open = new("Tick", () => e.Toggle.Execute(null)), Reveal = new("Show in Windows", () => Host.ShowFile(f.Path)) });
    }

    // Something ticked in one list is ticked in every other list it shows up in.
    Entry Known(Entry e) { if (picks.ContainsKey(e.Path)) e.ShowPicked(true); return e; }

    bool many; // one update at the end, instead of one for every line
    void Pick(Entry e)
    {
        if (e.Picked) picks[e.Path] = e; else picks.Remove(e.Path);
        if (!many) Ticked?.Invoke();
    }

    static bool Under(Folder f, Folder of) { for (Folder? d = f; d is not null; d = d.Parent) if (d == of) return true; return false; }

    // Biggest, A to Z, oldest and by type come first, until you turn the list around.
    IEnumerable<T> InOrder<T>(IEnumerable<T> rows, Func<T, long> size, Func<T, string> name, Func<T, DateTime> used, Func<T, bool> folder) => (sort, turned) switch
    {
        ("Name", false) => rows.OrderByDescending(folder).ThenBy(name, StringComparer.CurrentCultureIgnoreCase), ("Name", true) => rows.OrderByDescending(folder).ThenByDescending(name, StringComparer.CurrentCultureIgnoreCase),
        ("Used", false) => rows.OrderBy(r => used(r) == default).ThenBy(used), ("Used", true) => rows.OrderByDescending(used),
        ("Kind", false) => rows.OrderByDescending(folder).ThenBy(r => folder(r) ? "" : Savings.Kind(name(r)).Word, StringComparer.Ordinal).ThenByDescending(size), ("Kind", true) => rows.OrderBy(folder).ThenByDescending(r => folder(r) ? "" : Savings.Kind(name(r)).Word, StringComparer.Ordinal).ThenByDescending(size),
        (_, true) => rows.OrderBy(size), _ => rows.OrderByDescending(size)
    };

    (List<FileRow> Files, int Cut) Search(Folder from, string words, CancellationToken stop)
    {
        var before = age == "Any" ? DateTime.MaxValue : DateTime.UtcNow.AddDays(-int.Parse(age, System.Globalization.CultureInfo.InvariantCulture));
        var inside = new Dictionary<Folder, bool>();
        bool Here(Folder f) => inside.TryGetValue(f, out var known) ? known : inside[f] = Under(f, from) && IsOn(f);
        var hits = new List<FileRow>();
        foreach (var f in scan.Files)
        {
            if (hits.Count % 4096 == 0) stop.ThrowIfCancellationRequested();
            if ((words.Length < 2 || f.Name.Contains(words, StringComparison.OrdinalIgnoreCase)) && (kind == All || Savings.Kind(f.Name).Word == kind) && (age == "Any" || Savings.LastUsed(f, opened) < before) && Here(f.In)) hits.Add(f);
        }
        stop.ThrowIfCancellationRequested();
        return ([.. InOrder(hits, f => f.InCloud ? 0 : f.Size, f => f.Name, f => Savings.LastUsed(f, opened), _ => false).Take(Most)], Math.Max(0, hits.Count - Most));
    }

    CancellationTokenSource? searching;

    void Refresh()
    {
        searching?.Cancel();
        searching = null;
        var words = find.Trim();
        var flat = list is null && (words.Length >= 2 || kind is not (All or Folders) || age != "Any" && kind != Folders);
        if (!flat) { Looking = false; Contents(words); return; }
        if (scan.Files.Count < 50_000) { var (found, cut) = Search(here, words, default); Found(found, cut); return; }
        _ = LaterAsync(words);
    }

    // Going through a million files takes a moment, so it happens in the background and only the newest search counts.
    async Task LaterAsync(string words)
    {
        using var stop = new CancellationTokenSource();
        searching = stop;
        Looking = true;
        Mark();
        try
        {
            var from = here;
            var (found, cut) = await Task.Run(() => Search(from, words, stop.Token));
            if (searching != stop) return;
            Looking = false;
            Found(found, cut);
        }
        catch (OperationCanceledException) { }
        finally { if (searching == stop) searching = null; }
    }

    void Found(List<FileRow> files, int cut)
    {
        var top = Math.Max(1, files.Select(f => f.InCloud ? 0 : f.Size).DefaultIfEmpty(1).Max());
        Fill([.. files.Select(f => Row(f, top, true))], cut);
    }

    void Contents(string words)
    {
        if (list is { } own) { Fill([.. InOrder(own.Rows.Where(r => (words.Length < 2 || r.Name.Contains(words, StringComparison.OrdinalIgnoreCase)) && IsOn(r.Inside ?? r.File!.Value.In)), r => r.Size, r => r.Name, r => r.Used, r => r.IsFolder)], 0); return; }
        var before = age == "Any" ? DateTime.MaxValue : DateTime.UtcNow.AddDays(-int.Parse(age, System.Globalization.CultureInfo.InvariantCulture));
        // Sorted before anything is drawn, so what's cut off is really the end of the list.
        var all = here.Folders.Where(d => IsOn(d) && d.Changed < before).Select(d => (Folder: (Folder?)d, File: default(FileRow))).Concat(kind == Folders ? [] : scan.In(here).Select(f => (Folder: (Folder?)null, File: f))).ToList();
        long Size((Folder? Folder, FileRow File) x) => x.Folder?.Size ?? (x.File.InCloud ? 0 : x.File.Size);
        var top = Math.Max(1, all.Select(Size).DefaultIfEmpty(1).Max());
        var shown = InOrder(all, Size, x => x.Folder?.Name ?? x.File.Name, x => x.Folder?.Changed ?? Savings.LastUsed(x.File, opened), x => x.Folder is not null).Take(Most);
        Fill([.. shown.Select(x => x.Folder is { } d ? Row(d, top, false) : Row(x.File, top, false))], Math.Max(0, all.Count - Most));
    }

    void Fill(List<Entry> rows, int cut)
    {
        Rows = rows;
        canTick = rows.Any(r => r.CanPick);
        var locked = scan.Everything && here == scan.Root && list is null ? 0 : rows.Count(r => !r.CanPick);
        Summary = $"{rows.Count:N0} shown, {Verdicts.Size(rows.Sum(r => r.Size))}{(cut > 0 ? $". {cut:N0} more aren't shown" : "")}{(locked > 0 ? $". {locked:N0} with a lock {(locked == 1 ? "belongs" : "belong")} to Windows or an app" : "")}";
        var path = new List<Press>();
        for (var f = here; f is not null; f = f.Parent) { var to = f; path.Insert(0, new(f.Name, () => Go(to))); }
        if (list is { } l) path = [path[0], new(l.Title, () => { })];
        Crumbs = path;
        Mark();
    }

    void Mark()
    {
        foreach (var c in Sorts.All) c.Text = (c.Id, c.Id == sort, turned) switch
        {
            ("Size", true, false) => "Biggest first", ("Size", true, true) => "Smallest first", ("Name", true, false) => "A to Z", ("Name", true, true) => "Z to A",
            ("Used", true, false) => "Oldest first", ("Used", true, true) => "Newest first", ("Kind", true, false) => "Type, A to Z", ("Kind", true, true) => "Type, Z to A", ("Used", _, _) => "Date", ("Kind", _, _) => "Type", _ => c.Id
        };
        Sorts.Mark(sort); Kinds.Mark(kind); Ages.Mark(age); DrivesShown.Mark([.. scan.Drives.Where(d => !off.Contains(d)).Select(d => d.Name)]);
        Changed(null);
    }

    /// <summary>What's ticked, leaving out anything that already goes along with a ticked folder.</summary>
    public List<Entry> Chosen()
    {
        var folders = picks.Values.Where(p => p.IsFolder).Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Covered(string path) { for (var p = Path.GetDirectoryName(path); p is not null; p = Path.GetDirectoryName(p)) if (folders.Contains(p)) return true; return false; }
        return [.. picks.Values.Where(p => folders.Count == 0 || !Covered(p.Path)).OrderByDescending(p => p.Size)];
    }
    public int Count => picks.Count;
    public void Tick(IEnumerable<Entry> entries, bool on)
    {
        many = true;
        try { foreach (var e in entries) e.Picked = on; } finally { many = false; }
        Ticked?.Invoke();
    }
    public void Clear() { Tick([.. picks.Values], false); foreach (var r in Rows) r.ShowPicked(false); picks.Clear(); Ticked?.Invoke(); }

    /// <summary>Takes away what's gone from the disk, wherever it was listed.</summary>
    public void Gone(IEnumerable<Entry> entries)
    {
        var gone = entries.Where(e => !System.IO.File.Exists(e.Path) && !Directory.Exists(e.Path)).ToList();
        var folders = gone.Select(e => e.Inside).OfType<Folder>().ToList();
        foreach (var d in folders) if (Under(here, d)) here = d.Parent ?? scan.Root;
        scan.Forget(gone.Select(e => e.File).OfType<FileRow>(), folders);
        var paths = gone.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in picks.Keys.Where(Lost).ToList()) picks.Remove(key);
        if (list is { } l) list = (l.Title, [.. l.Rows.Where(r => !Lost(r.Path))]);
        bool Lost(string path) { for (var p = path; p is not null; p = System.IO.Path.GetDirectoryName(p)) if (paths.Contains(p)) return true; return false; }
        Refresh();
        Ticked?.Invoke();
    }
}
