using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Ironkeep;

/// <summary>Something that's safe to clear. Folders are the only places it may touch.</summary>
public record Spot(string Id, string Name, string Detail, string Drawing, string Tag, Func<List<string>> Folders, string[]? Busy = null);

public record Browser(string Id, string Name, string Program, Func<List<string>> Caches);

public static class Cleanup
{
    static string Local(params string[] parts) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), .. parts]);

    static List<string> Chromium(params string[] at)
    {
        var data = Local(at);
        if (!Directory.Exists(data)) return [];
        // Opera keeps its first profile in the data folder itself.
        return [.. Directory.GetDirectories(data).Where(d => Path.GetFileName(d) is "Default" || Path.GetFileName(d).StartsWith("Profile ", StringComparison.Ordinal)).Prepend(data)
            .SelectMany(d => new[] { Path.Combine(d, "Cache"), Path.Combine(d, "Code Cache"), Path.Combine(d, "GPUCache") }).Where(Directory.Exists)];
    }

    static List<string> Mozilla(params string[] at) => Directory.Exists(Local(at)) ? There([.. Directory.GetDirectories(Local(at)).Select(d => Path.Combine(d, "cache2"))]) : [];

    static List<string> There(params string[] folders) => [.. folders.Where(Directory.Exists)];

    // shortcut: browsers are listed by hand, so a brand-new one isn't cleaned until it's added here.
    public static readonly Browser[] Browsers =
    [
        new("edge", "Edge", "msedge", () => Chromium("Microsoft", "Edge", "User Data")),
        new("chrome", "Chrome", "chrome", () => Chromium("Google", "Chrome", "User Data")),
        new("firefox", "Firefox", "firefox", () => Mozilla("Mozilla", "Firefox", "Profiles")),
        new("brave", "Brave", "brave", () => Chromium("BraveSoftware", "Brave-Browser", "User Data")),
        new("opera", "Opera", "opera", () => Chromium("Opera Software", "Opera Stable")),
        new("operagx", "Opera GX", "opera", () => Chromium("Opera Software", "Opera GX Stable")),
        new("vivaldi", "Vivaldi", "vivaldi", () => Chromium("Vivaldi", "User Data")),
        new("arc", "Arc", "Arc", () => Chromium("Packages", "TheBrowserCompany.Arc_ttt1ap7aakyb4", "LocalCache", "Local", "Arc", "User Data")),
        new("chromium", "Chromium", "chrome", () => Chromium("Chromium", "User Data")),
        new("zen", "Zen", "zen", () => Mozilla("zen", "Profiles")),
        new("librewolf", "LibreWolf", "librewolf", () => Mozilla("librewolf", "Profiles")),
        new("waterfox", "Waterfox", "waterfox", () => Mozilla("Waterfox", "Profiles")),
        new("floorp", "Floorp", "floorp", () => Mozilla("Floorp", "Profiles")),
    ];

    public static readonly Spot[] All =
    [
        new("temp", "Old temporary files", "Leftovers in your Temp folder that nothing has touched for a week.", "broom", "Recycle Bin", () => []),
        .. Browsers.Select(b => new Spot(b.Id, $"{b.Name} cache", "Copies of pages you've visited. Passwords, cookies and history stay.", "globe", "Rebuilds itself", b.Caches, [b.Program])),
        new("shaders", "Graphics cache", "Saved graphics work from games. Clearing it can fix glitches. Games may stutter the first time you play again.", "graphics", "Rebuilds itself", () => There(Local("NVIDIA", "DXCache"), Local("NVIDIA", "GLCache"), Local("D3DSCache"), Local("AMD", "DxCache"), Local("AMD", "DxcCache"))),
        new("crashes", "Crash reports", "Snapshots apps left behind when they crashed.", "ghost", "Gone for good", () => There(Local("CrashDumps"))),
        new("bin", "Recycle Bin", "Files you've already deleted. After this they can't be restored.", "bin", "Gone for good", () => []),
    ];

    /// <summary>Where Windows says a browser is installed, or null.</summary>
    public static string? BrowserExe(Browser b) => new[] { "HKEY_LOCAL_MACHINE", "HKEY_CURRENT_USER" }
        .Select(hive => Reg.Get($@"{hive}\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{b.Program}.exe", "") as string).Select(p => p?.Trim('"'))
        .FirstOrDefault(p => Trust.IsLocal(p) && File.Exists(p));

    static readonly EnumerationOptions everything = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

    public static long Measure(Spot s, CancellationToken stop) => s.Id switch
    {
        "temp" => Disk.OldTemp(Path.GetTempPath(), DateTime.UtcNow, stop).Sum(o => o.Size),
        "bin" => Checks.BinSize() ?? 0,
        _ => s.Folders().Sum(f => { long total = 0; foreach (var file in new DirectoryInfo(f).EnumerateFiles("*", everything)) { stop.ThrowIfCancellationRequested(); total += file.Length; } return total; })
    };

    /// <summary>The app that has to be closed first, or null.</summary>
    public static string? OpenApp(Spot s) => s.Busy?.FirstOrDefault(n => { var found = Process.GetProcessesByName(n); foreach (var p in found) p.Dispose(); return found.Length > 0; });

    /// <summary>Ends a browser that keeps going after you close it. Asks first, the way its X does, so it can save your tabs. True when it's gone.</summary>
    public static async Task<bool> EndAsync(Spot s)
    {
        var me = Environment.ProcessId;
        List<Process> Left() => [.. (s.Busy ?? []).SelectMany(Process.GetProcessesByName).Where(p => p.Id != me)];
        for (var i = 0; i < 16; i++)
        {
            var left = Left();
            if (left.Count == 0) return true;
            foreach (var p in left)
                using (p)
                    try { if (i == 0) p.CloseMainWindow(); else if (i >= 6) p.Kill(); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            await Task.Delay(500);
        }
        return OpenApp(s) is null;
    }

    public static Outcome Clear(Spot s)
    {
        if (OpenApp(s) is not null) return new(false, "The browser started again right away. End it in Performance, then clear this once more.");
        if (s.Id == "temp") return Disk.OldTemp(Path.GetTempPath(), DateTime.UtcNow, default) is { Count: > 0 } old ? Fixes.Recycle(old, "old temporary files", allowProtected: true) : new(true, "No old temporary files");
        if (s.Id == "bin")
        {
            var size = Checks.BinSize() ?? 0;
            if (size == 0) return new(true, "The Recycle Bin is empty");
            var code = SHEmptyRecycleBin(IntPtr.Zero, null, 7); // no questions, no progress window, no sound: you already confirmed here
            return code == 0 ? Noted($"Emptied the Recycle Bin, {Verdicts.Size(size)}") : new(false, $"Windows couldn't empty it (code 0x{code:X}).");
        }
        long freed = 0;
        foreach (var f in s.Folders()) freed += Empty(f, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        return Noted($"Cleared {s.Name}, {Verdicts.Size(freed)}");
        static Outcome Noted(string what) => new(true, what, Store.Remember(new() { Title = what, Kind = "note" }));
    }

    /// <summary>Deletes what's inside a folder, but never follows a link out of it. Files in use are left alone.</summary>
    public static long Empty(string folder, string mustBeIn)
    {
        var top = new DirectoryInfo(folder);
        if (!Disk.Inside(folder, mustBeIn) || Disk.Inside(mustBeIn, folder)) throw new ArgumentException("That folder isn't one Ironkeep clears.", nameof(folder));
        if (!top.Exists || top.Attributes.HasFlag(FileAttributes.ReparsePoint)) return 0;
        long freed = 0;
        foreach (var file in top.EnumerateFiles("*", everything))
            try { var size = file.Length; file.Delete(); freed += size; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var dir in top.EnumerateDirectories("*", everything).OrderByDescending(d => d.FullName.Length))
            try { dir.Delete(false); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return freed;
    }

    /// <summary>Overwrites a file with random data, then deletes it.</summary>
    public static async Task<Outcome> ShredAsync(string path, IProgress<double>? progress, CancellationToken stop)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return new(false, "It's already gone.");
        if (Disk.IsProtected(path)) return new(false, "It belongs to Windows or an app.");
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return new(false, "It's a link or a file that's only in the cloud, so there's nothing here to overwrite.");
        var length = file.Length;
        var noise = new byte[1 << 20];
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough))
            for (long at = 0; at < length;)
            {
                RandomNumberGenerator.Fill(noise);
                var part = (int)Math.Min(noise.Length, length - at);
                await stream.WriteAsync(noise.AsMemory(0, part), stop);
                at += part;
                progress?.Report(at / (double)length);
            }
        var blank = Path.Combine(file.DirectoryName!, Guid.NewGuid().ToString("N"));
        File.Move(path, blank);
        File.Delete(blank);
        return new(true, $"{file.Name} is overwritten and deleted", Store.Remember(new() { Title = "Shredded a file", Kind = "note" })); // its name is left out on purpose
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHEmptyRecycleBinW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHEmptyRecycleBin(IntPtr window, string? root, uint flags);
}
