using System.Diagnostics;
using System.IO;

namespace Ironkeep;

/// <summary>A folder in AppData that no installed app seems to use.</summary>
public record Leftover(string Path, long Size, DateTime Changed);

/// <summary>
/// What an app leaves behind. Everything here is a guess from names, so nothing is ever ticked or removed for you,
/// and what you do remove goes to the Recycle Bin.
/// </summary>
public static class Leftovers
{
    static string At(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    /// <summary>The only folders whose contents can be offered. Swapped out by tests.</summary>
    public static string[] Places { get; set; } = [At(Environment.SpecialFolder.LocalApplicationData), At(Environment.SpecialFolder.ApplicationData)];

    // Shared by many apps, part of Windows, or too costly to get wrong.
    static readonly HashSet<string> never = new(["microsoft", "windows", "packages", "temp", "google", "mozilla", "nvidia", "nvidiacorporation", "amd", "intel", "apple", "applecomputer", "adobe", "programs", "history", "applicationdata", "temporaryinternetfiles",
        "connecteddevicesplatform", "comms", "d3dscache", "elevateddiagnostics", "peerdistrepub", "placeholdertilelogofolder", "publishers", "virtualstore", "crashdumps", "diagnostics", "isolatedstorage", "assembly", "speech", "squirreltemp", "iconcache",
        "ironkeep", "ironkeepbuild", "packagecache", "nuget", "npm", "npmcache", "nodegyp", "yarn", "pnpm", "pip", "pypoetry", "uv", "python", "cargo", "go", "gobuild", "java", "sun", "jetbrains", "vmware", "virtualbox", "docker", "wsl", "gnupg", "ssh", "git", "githubcli", "azure", "aws", "claude", "anthropic", "common"], StringComparer.Ordinal);
    // Wallets, vaults and keys can be worth far more than the space.
    static readonly string[] precious = ["wallet", "bitcoin", "ethereum", "electrum", "exodus", "monero", "litecoin", "ledger", "trezor", "keepass", "bitwarden", "1password", "authy", "vault", "putty", "filezilla", "winscp", "openvpn", "wireguard", "thunderbird", "backup", "save"];
    static readonly string[] keyFiles = [".kdbx", ".key", ".pem", ".ppk", ".pfx", ".p12", ".gpg", ".ovpn", ".wallet", ".pst", ".ost"];

    /// <summary>Letters and digits only, without version numbers or "(64-bit)", so "Foo Bar 2.1 (x64)" and "FooBar" are the same.</summary>
    public static string Plain(string name)
    {
        var words = name.Split('(')[0].Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries).TakeWhile((w, i) => i == 0 || !char.IsAsciiDigit(w[0]) && !w.StartsWith("v0", StringComparison.OrdinalIgnoreCase));
        return new([.. string.Concat(words).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
    }

    static string? Leaf(string? folder) => Trust.IsLocal(folder) && System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(folder!)) is { Length: > 0 } n ? n : null;

    /// <summary>Settings folders with exactly this app's name, skipping any another installed app shares.</summary>
    public static List<string> Of(InstalledApp app, IEnumerable<InstalledApp> others)
    {
        var mine = new[] { Plain(app.Name), Leaf(app.Folder) is { } leaf ? Plain(leaf) : "" }.Where(n => n.Length >= 3 && !never.Contains(n)).ToHashSet();
        foreach (var o in others.Where(o => o.Name != app.Name)) { mine.Remove(Plain(o.Name)); if (Leaf(o.Folder) is { } l) mine.Remove(Plain(l)); }
        var maker = app.Publisher is { } p ? Plain(p) : "";
        var found = new List<string>();
        foreach (var place in Places)
            foreach (var top in Inside(place))
            {
                var name = Plain(top.Name);
                if (mine.Contains(name)) found.Add(top.FullName);
                // Some keep it one level down, as Maker\App.
                else if (name.Length >= 3 && (maker.StartsWith(name, StringComparison.Ordinal) || name.StartsWith(maker, StringComparison.Ordinal) && maker.Length >= 3)) found.AddRange(Inside(top.FullName).Where(d => mine.Contains(Plain(d.Name))).Select(d => d.FullName));
            }
        return [.. found.Where(f => !Disk.Inside(AppContext.BaseDirectory, f)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    static IEnumerable<DirectoryInfo> Inside(string folder)
    {
        try { return Directory.Exists(folder) ? [.. new DirectoryInfo(folder).EnumerateDirectories("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System, IgnoreInaccessible = true })] : []; }
        catch (IOException) { return []; }
    }

    /// <summary>What Ironkeep can see from outside before the app's own uninstaller runs.</summary>
    public static List<(string What, string Tag)> Preview(InstalledApp app, IReadOnlyList<InstalledApp> others)
    {
        List<(string, string)> list = [];
        var folder = Trust.IsLocal(app.Folder) && Directory.Exists(app.Folder) ? app.Folder! : null;
        var size = folder is not null ? Size(folder) : app.Size;
        list.Add((folder is null ? $"The app{(size > 0 ? $", {Verdicts.Size(size)}" : "")}" : $"{folder}, {Verdicts.Size(size)}", "Removed"));
        // A few apps name a whole shared folder as theirs, and then everything would look like part of them.
        if (folder is not null && !others.Any(o => o.Name != app.Name && Trust.IsLocal(o.Folder) && Disk.Inside(o.Folder!, folder)))
        {
            foreach (var s in Startup.List().Where(s => Trust.IsLocal(s.Exe) && Disk.Inside(s.Exe!, folder))) list.Add(($"{s.Called} starts with Windows", s.Enabled ? "Stops" : "Already off"));
            foreach (var service in Checks.Try(() => Checks.Wmi(@"root\cimv2", "SELECT DisplayName, PathName FROM Win32_Service", o => (Name: Checks.Text(o, "DisplayName"), Exe: Checks.Get(o, "PathName") is string c ? Startup.Program(c) : null))) ?? [])
                if (Trust.IsLocal(service.Exe) && Disk.Inside(service.Exe!, folder)) list.Add(($"{service.Name} runs in the background", "Should go"));
            if (Boost.Running().Where(b => b.Path is { } p && Disk.Inside(p, folder)).Select(b => b.Name).ToList() is { Count: > 0 } open) list.Add(($"It's open now: {string.Join(", ", open.Take(3))}", "Close it first"));
        }
        foreach (var left in Of(app, others).Where(f => folder is null || !Disk.Inside(f, folder))) list.Add(($"Settings in {left}, {Verdicts.Size(Size(left))}", "Often stays"));
        return list;
    }

    /// <summary>Which of these settings folders are still there and belong only to apps that are really gone.</summary>
    public static List<(string Path, long Size)> Still(IEnumerable<string> settings, IEnumerable<InstalledApp> gone, IReadOnlyList<InstalledApp> now)
    {
        var free = gone.SelectMany(a => Of(a, now)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. settings.Where(s => free.Contains(s) && Directory.Exists(s)).Select(s => (s, Size(s)))];
    }

    public static long Size(string folder) => Disk.Scan(folder, null, default).Root.Size;

    /// <summary>Folders nothing has touched for half a year, whose names don't match anything that's installed, running or in Start.</summary>
    public static List<Leftover> Look(IEnumerable<string> known, DateTime now, CancellationToken stop)
    {
        var names = known.Select(Plain).Where(n => n.Length >= 3).ToHashSet();
        bool Claimed(string n) => names.Any(k => k == n || n.Length >= 4 && k.Contains(n, StringComparison.Ordinal) || k.Length >= 4 && n.Contains(k, StringComparison.Ordinal));
        var found = new List<Leftover>();
        foreach (var top in Places.SelectMany(Inside))
        {
            stop.ThrowIfCancellationRequested();
            var name = Plain(top.Name);
            if (name.Length < 3 || top.Name.StartsWith('.') || Guid.TryParse(top.Name, out _) || never.Contains(name) || precious.Any(p => name.Contains(p, StringComparison.Ordinal)) || Claimed(name)) continue;
            var inside = Disk.Scan(top.FullName, null, stop);
            if (inside.Files.Count == 0 || inside.Hidden.Count > 0) continue;
            var changed = inside.Files.Max(f => f.Changed);
            if (changed > now.AddDays(-180) || inside.Files.Any(f => keyFiles.Contains(System.IO.Path.GetExtension(f.Name).ToLowerInvariant()) || f.Name.Contains("wallet", StringComparison.OrdinalIgnoreCase))) continue;
            // One level down can name an app the outer folder doesn't.
            if (inside.Root.Folders.Any(f => Plain(f.Name) is { Length: >= 5 } n && names.Contains(n))) continue;
            found.Add(new(top.FullName, inside.Root.Size, changed));
        }
        return [.. found.OrderByDescending(f => f.Size)];
    }

    /// <summary>Every name something on this PC goes by.</summary>
    public static IEnumerable<string> Known()
    {
        foreach (var a in Installed.List()) { yield return a.Name; if (a.Publisher is { } p) yield return p; if (Leaf(a.Folder) is { } l) yield return l; }
        foreach (var s in Startup.List()) { yield return s.Name; if (s.Publisher is { } p) yield return p; if (s.Exe is { } e) yield return System.IO.Path.GetFileNameWithoutExtension(e); }
        foreach (var p in Process.GetProcesses()) using (p) yield return p.ProcessName;
        foreach (var f in new[] { At(Environment.SpecialFolder.ProgramFiles), At(Environment.SpecialFolder.ProgramFilesX86), At(Environment.SpecialFolder.CommonApplicationData), System.IO.Path.Combine(At(Environment.SpecialFolder.LocalApplicationData), "Programs") }) foreach (var d in Inside(f)) yield return d.Name;
        // Store apps look like Maker.App_code.
        foreach (var d in Inside(System.IO.Path.Combine(At(Environment.SpecialFolder.LocalApplicationData), "Packages"))) foreach (var part in d.Name.Split('_')[0].Split('.')) yield return part;
        foreach (var start in new[] { At(Environment.SpecialFolder.StartMenu), At(Environment.SpecialFolder.CommonStartMenu) }.Where(Directory.Exists))
            foreach (var link in Directory.EnumerateFiles(start, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })) yield return System.IO.Path.GetFileNameWithoutExtension(link);
    }

    /// <summary>Moves leftovers to the Recycle Bin, only ever from inside the places above.</summary>
    public static Outcome Remove(IReadOnlyList<(string Path, long Size)> folders, string what) =>
        Fixes.Recycle(folders, what, allowProtected: true, recheck: p => Places.Any(place => Disk.Inside(p, place) && !Disk.Inside(place, p)) && !Disk.Inside(AppContext.BaseDirectory, p) && Directory.Exists(p) ? null : "It isn't a leftover folder.");
}
