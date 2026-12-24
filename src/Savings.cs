using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ironkeep;

/// <summary>One way to save space: what it is, why it's probably fine, and exactly which files or folders.</summary>
public record Idea(string Id, string Title, string Why, string Drawing, IReadOnlyList<FileRow> Files, IReadOnlyList<Folder> Folders)
{
    public long Size { get; } = Files.Sum(f => f.Size) + Folders.Sum(f => f.Size);
    public int Count => Files.Count + Folders.Count;
}

/// <summary>Finds things you probably don't need any more. It only points. You tick, and everything goes to the Recycle Bin.</summary>
public static class Savings
{
    static readonly HashSet<string> photos = new([".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".heic", ".webp", ".gif", ".dng", ".cr2", ".nef", ".arw"], StringComparer.OrdinalIgnoreCase),
        videos = new([".mp4", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".m4v", ".flv", ".ts"], StringComparer.OrdinalIgnoreCase), music = new([".mp3", ".flac", ".wav", ".m4a", ".ogg", ".aac", ".wma"], StringComparer.OrdinalIgnoreCase),
        archives = new([".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".bz2"], StringComparer.OrdinalIgnoreCase), installers = new([".exe", ".msi", ".msix", ".msixbundle", ".appx", ".iso", ".img", ".dmg"], StringComparer.OrdinalIgnoreCase),
        papers = new([".doc", ".docx", ".pdf", ".txt", ".md", ".xls", ".xlsx", ".csv", ".ppt", ".pptx", ".rtf", ".odt"], StringComparer.OrdinalIgnoreCase);

    static string End(string name) => Path.GetExtension(name);
    /// <summary>What the file browser can show on its own. The ID is the word from <see cref="Kind"/>.</summary>
    public static readonly (string Id, string Text)[] Kinds = [("video", "Videos"), ("photo", "Photos"), ("music", "Music"), ("document", "Documents"), ("installer or program", "Programs"), ("archive", "Zips"), ("virtual disk", "Virtual disks"), ("other file", "Other")];
    public static bool IsPhoto(string name) => photos.Contains(End(name));

    /// <summary>The kind of file, in a word, and its drawing.</summary>
    public static (string Word, string Drawing) Kind(string name) => End(name) switch
    {
        var e when photos.Contains(e) => ("photo", "photo"), var e when videos.Contains(e) => ("video", "film"), var e when music.Contains(e) => ("music", "sound"), var e when archives.Contains(e) => ("archive", "box"),
        var e when installers.Contains(e) => ("installer or program", "app"), var e when papers.Contains(e) => ("document", "paper"), ".vhdx" or ".vhd" or ".vmdk" or ".vdi" => ("virtual disk", "disk"), _ => ("other file", "paper")
    };

    public static DateTime LastUsed(FileRow f, bool opened) => opened && f.Opened > f.Changed ? f.Opened : f.Changed;

    static readonly EnumerationOptions one = new() { IgnoreInaccessible = true };

    /// <summary>Everything that can be told from the map alone, biggest saving first.</summary>
    public static List<Idea> Find(ScanResult scan, string downloads, DateTime now, bool opened)
    {
        var ideas = new List<Idea>();
        void Add(string id, string title, string why, string drawing, IEnumerable<FileRow> files, IEnumerable<Folder>? folders = null)
        {
            var idea = new Idea(id, title, why, drawing, [.. files.OrderByDescending(f => f.Size).Take(500)], [.. folders ?? []]);
            if (idea.Count > 0) ideas.Add(idea);
        }
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<FileRow> Take(IEnumerable<FileRow> found) => [.. found.Where(f => used.Add(f.Path))]; // a file is only ever in one idea, so sizes don't count twice

        var big = scan.Files.Where(f => !f.InCloud && f.Size >= 5 << 20 && !scan.IsPart(f.In)).Where(f => !Disk.IsProtected(f.Path)).ToList();
        var builds = scan.Folder(f => f.Name is "node_modules" or "target" or ".gradle" or ".next" or ".venv" && Rebuilds(scan, f, now)).ToList();
        bool InBuild(FileRow f) { for (Folder? d = f.In; d is not null; d = d.Parent) if (builds.Contains(d)) return true; return false; }
        big.RemoveAll(InBuild);

        Add("installers", "Installers you've probably used", "Setup files in Downloads that are over a month old. You can download them again.", "app", Take(big.Where(f => installers.Contains(End(f.Name)) && f.Changed < now.AddDays(-30) && LastUsed(f, opened) < now.AddDays(-14) && Disk.Inside(f.Path, downloads))));
        Add("unpacked", "Zip files you've already unpacked", "There's a folder with the same name right beside each one.", "box", Take(big.Where(f => archives.Contains(End(f.Name)) && f.In.Folders.Any(d => d.Size > 0 && d.Name.Equals(Path.GetFileNameWithoutExtension(f.Name), StringComparison.OrdinalIgnoreCase)))));
        Add("builds", "Leftovers from old code projects", "Folders like node_modules in projects you haven't touched for two months. Your own code stays, and the next build makes them again.", "chip", [], builds.OrderByDescending(f => f.Size));
        Add("downloads", "Forgotten downloads", "Still sitting in Downloads after half a year.", "folder", Take(big.Where(f => LastUsed(f, opened) < now.AddDays(-180) && Disk.Inside(f.Path, downloads))));
        Add("old", opened ? "Big files you haven't opened in a year" : "Big files you haven't changed in a year", opened ? "Over 50 MB each. Move them to another drive if you want to keep them." : "Over 50 MB each. Windows doesn't keep track of when files were opened on this PC, so you may still use some. Move them to another drive if you want to keep them.", "film",
            Take(big.Where(f => f.Size >= 50 << 20 && LastUsed(f, opened) < now.AddDays(-365))));
        return [.. ideas.OrderByDescending(i => i.Size)];
    }

    /// <summary>A folder a build tool makes again, going by the project file beside it, in a project nobody has touched lately.</summary>
    static bool Rebuilds(ScanResult scan, Folder f, DateTime now)
    {
        if (f.Size < 5 << 20 || f.Parent is not { } project || Disk.IsProtected(f.Path)) return false;
        for (var up = project; up is not null; up = up.Parent) if (up.Name is "node_modules" or "target") return false; // the outer one covers it
        string[] proof = f.Name switch { "node_modules" or ".next" => ["package.json"], "target" => ["Cargo.toml", "pom.xml"], ".venv" => ["requirements.txt", "pyproject.toml"], _ => ["build.gradle", "build.gradle.kts", "settings.gradle"] };
        var beside = scan.In(project);
        return beside.Any(x => proof.Contains(x.Name)) && beside.Concat(project.Folders.Where(d => d != f && !d.Name.StartsWith('.') && d.Name is not ("node_modules" or "target")).SelectMany(scan.In)).All(x => x.Changed < now.AddDays(-60));
    }

    /// <summary>Which copy to keep: one an app or project uses, not one named like a copy, not one in Downloads, then the oldest.</summary>
    public static FileRow Keeper(IReadOnlyList<FileRow> same, string downloads, Func<FileRow, bool>? part = null) => same.OrderByDescending(f => part?.Invoke(f) == true).ThenBy(f => LooksCopied(f.Name)).ThenBy(f => Disk.Inside(f.Path, downloads)).ThenBy(f => f.Changed).ThenBy(f => f.Path.Length).First();
    static bool LooksCopied(string name)
    {
        var n = Path.GetFileNameWithoutExtension(name);
        return n.Contains("copy", StringComparison.OrdinalIgnoreCase) || n.EndsWith(')') && n.LastIndexOf('(') is > 0 and var at && n[(at + 1)..^1].All(char.IsAsciiDigit);
    }

    // Photos that look alike

    /// <summary>A small fingerprint of what a photo looks like. Null when it can't be read or is too plain to compare.</summary>
    public static ulong? Look(string path)
    {
        try
        {
            using var opened = new Disk.Unopened(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var small = new BitmapImage();
            small.BeginInit();
            (small.StreamSource, small.CacheOption, small.CreateOptions, small.DecodePixelWidth, small.DecodePixelHeight) = (file, BitmapCacheOption.OnLoad, BitmapCreateOptions.IgnoreColorProfile, 9, 8);
            small.EndInit();
            var gray = new FormatConvertedBitmap(small, PixelFormats.Gray8, null, 0);
            var dots = new byte[72];
            gray.CopyPixels(dots, 9, 0);
            return Print(dots);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException) { return null; }
    }

    /// <summary>One bit for each pair of neighbors: is the left one brighter? That survives resizing and saving again.</summary>
    public static ulong? Print(byte[] dots)
    {
        if (dots.Max() - dots.Min() < 24) return null; // nearly one color, and those all look the same
        ulong bits = 0;
        for (var y = 0; y < 8; y++) for (var x = 0; x < 8; x++) bits = bits << 1 | (dots[y * 9 + x] > dots[y * 9 + x + 1] ? 1UL : 0);
        return BitOperations.PopCount(bits) is < 6 or > 58 ? null : bits;
    }

    /// <summary>Groups photos that look the same. The first in each group is the one to keep: the biggest file, so the best quality.</summary>
    public static List<List<FileRow>> Alike(IReadOnlyList<(FileRow File, ulong Print)> photos)
    {
        var groups = new List<(ulong Print, List<FileRow> Files)>();
        foreach (var (file, print) in photos.OrderByDescending(p => p.File.Size))
            if (groups.FirstOrDefault(g => BitOperations.PopCount(g.Print ^ print) <= 4) is { Files: { } near }) near.Add(file);
            else groups.Add((print, [file]));
        return [.. groups.Where(g => g.Files.Count > 1).Select(g => g.Files).OrderByDescending(g => g.Skip(1).Sum(f => f.Size))];
    }

    /// <summary>What the AI gets to see: kinds, sizes and ages. Never names, never folders beyond "Downloads" or "Videos".</summary>
    public static string Describe(FileRow f, string? idea, string downloads, DateTime now, bool opened)
    {
        string At(Environment.SpecialFolder s) => Environment.GetFolderPath(s);
        var place = Disk.Inside(f.Path, downloads) ? "Downloads" : new[] { (At(Environment.SpecialFolder.MyVideos), "Videos"), (At(Environment.SpecialFolder.MyPictures), "Pictures"), (At(Environment.SpecialFolder.MyMusic), "Music"), (At(Environment.SpecialFolder.DesktopDirectory), "Desktop"), (At(Environment.SpecialFolder.MyDocuments), "Documents") }
            .FirstOrDefault(p => p.Item1.Length > 0 && Disk.Inside(f.Path, p.Item1)).Item2 ?? "another folder";
        var months = (int)((now - LastUsed(f, opened)).TotalDays / 30);
        return $"{Kind(f.Name).Word}, {Verdicts.Size(f.Size)}, in {place}, {(opened ? "last opened" : "last changed")} {(months < 1 ? "this month" : $"{months} months ago")}{(idea is null ? "" : $", found under \"{idea}\"")}";
    }
}
