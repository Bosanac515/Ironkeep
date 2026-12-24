using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Ironkeep;

public record Game(string Name, string Store, string Folder, long Size, string? Exe)
{
    public string? Remover { get; init; }
    /// <summary>When the launcher says you last played. DateTime.MinValue means never, null means it doesn't say.</summary>
    public DateTime? Played { get; init; }
}

/// <summary>Finds installed games from the files their launchers keep. Reads only.</summary>
public static partial class Games
{
    /// <summary>Swapped out by tests.</summary>
    public static Func<List<Game>> List { get; set; } = Read;

    static List<Game> Read()
    {
        var games = new List<Game>();
        void Try(string where, Action read) { try { read(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException) { Log.Error(where, e); } }
        Try("steam", () => { if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string steam) games.AddRange(FromSteam(steam)); });
        Try("epic", () => games.AddRange(FromEpic(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests"))));
        // Each launcher keeps one registry folder per game. Only an administrator can write here.
        void Each(string where, string path, Func<string, RegistryKey, Game?> read) => Try(where, () =>
        {
            using var root = Reg.Open(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\" + path);
            foreach (var id in root?.GetSubKeyNames() ?? [])
            {
                using var key = Reg.Open(root!, id);
                if (key is not null && read(id, key) is { } g && Trust.IsLocal(g.Folder) && Directory.Exists(g.Folder)) games.Add(g);
            }
        });
        static string? Say(RegistryKey key, params string[] names) => names.Select(n => key.GetValue(n) as string).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim().Replace('/', '\\');
        Each("gog", @"GOG.com\Games", (_, k) => Say(k, "gameName") is { } name && Say(k, "path") is { } path ? new(name, "GOG", path, 0, Say(k, "exe")) { Remover = Say(k, "uninstallCommand") ?? (File.Exists(Path.Combine(path, "unins000.exe")) ? $"\"{Path.Combine(path, "unins000.exe")}\"" : null) } : null);
        Each("ubisoft", @"Ubisoft\Launcher\Installs", (_, k) => Say(k, "InstallDir") is { } path ? new(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), "Ubisoft Connect", path, 0, null) : null);
        Each("ea", "EA Games", (id, k) => Say(k, "Install Dir", "InstallDir") is { } path ? new(Say(k, "DisplayName") ?? id, "EA app", path, 0, null) : null);
        Each("rockstar", "Rockstar Games", (id, k) => Say(k, "InstallFolder") is { } path && !id.Contains("Launcher", StringComparison.OrdinalIgnoreCase) && !id.Contains("Social Club", StringComparison.OrdinalIgnoreCase) ? new(id, "Rockstar", path, 0, null) : null);
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)) Try("xbox", () => games.AddRange(FromXbox(d.Name)));
        return [.. games.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    [GeneratedRegex("\"(?<key>[^\"]+)\"\\s+\"(?<value>(?:[^\"\\\\]|\\\\.)*)\"")] private static partial Regex Pair();
    static Dictionary<string, string> Values(string text)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Pair().Matches(text)) found.TryAdd(m.Groups["key"].Value, m.Groups["value"].Value.Replace(@"\\", @"\", StringComparison.Ordinal));
        return found;
    }

    public static List<Game> FromSteam(string steam)
    {
        steam = steam.Replace('/', Path.DirectorySeparatorChar);
        var list = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        var libraries = new List<string> { steam };
        if (File.Exists(list)) libraries.AddRange(Pair().Matches(File.ReadAllText(list)).Where(m => m.Groups["key"].Value == "path").Select(m => m.Groups["value"].Value.Replace(@"\\", @"\", StringComparison.Ordinal)));
        var games = new List<Game>();
        foreach (var apps in libraries.Select(l => Path.Combine(l, "steamapps")).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists))
            foreach (var file in Directory.GetFiles(apps, "appmanifest_*.acf"))
            {
                var v = Values(File.ReadAllText(file));
                if (!v.TryGetValue("name", out var name) || !v.TryGetValue("installdir", out var dir) || name.StartsWith("Steamworks", StringComparison.Ordinal) || name.StartsWith("Proton", StringComparison.Ordinal)) continue;
                // installdir is one folder name. Anything else, such as ..\..\Windows, isn't from Steam.
                if (dir.Length == 0 || dir.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || dir is "." or "..") continue;
                var folder = Path.Combine(apps, "common", dir);
                if (Directory.Exists(folder)) games.Add(new(name, "Steam", folder, long.TryParse(v.GetValueOrDefault("SizeOnDisk"), out var size) ? size : 0, MainExe(folder))
                {
                    Remover = uint.TryParse(v.GetValueOrDefault("appid"), out var app) ? $"\"{Path.Combine(steam, "steam.exe")}\" steam://uninstall/{app}" : null,
                    Played = long.TryParse(v.GetValueOrDefault("LastPlayed"), out var when) && when is >= 0 and < 32503680000 ? when == 0 ? DateTime.MinValue : DateTimeOffset.FromUnixTimeSeconds(when).UtcDateTime : null
                });
            }
        return games;
    }

    public static List<Game> FromEpic(string manifests)
    {
        var games = new List<Game>();
        if (!Directory.Exists(manifests)) return games;
        foreach (var file in Directory.GetFiles(manifests, "*.item"))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            string? Say(string name) => json.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (Say("DisplayName") is not { } title || Say("InstallLocation") is not { } folder || !Trust.IsLocal(folder) || !Directory.Exists(folder)) continue;
            var exe = Say("LaunchExecutable") is { Length: > 0 } launch ? Path.GetFullPath(Path.Combine(folder, launch)) : null;
            games.Add(new(title, "Epic", folder, json.RootElement.TryGetProperty("InstallSize", out var s) && s.TryGetInt64(out var size) ? size : 0, exe is not null && Disk.Inside(exe, folder) && File.Exists(exe) ? exe : MainExe(folder)) { Remover = Installed.EpicLibrary });
        }
        return games;
    }

    /// <summary>The Xbox app writes down its games folder in a small file on each drive: four letters, a number, then the folder's name.</summary>
    public static List<Game> FromXbox(string drive)
    {
        var note = Path.Combine(drive, ".GamingRoot");
        var names = new List<string> { "XboxGames" };
        if (File.Exists(note) && new FileInfo(note).Length < 4096 && File.ReadAllBytes(note) is { Length: > 8 } b && b.AsSpan(0, 4).SequenceEqual("RGBX"u8))
            names.AddRange(System.Text.Encoding.Unicode.GetString(b, 8, b.Length - 8).Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(n => n.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) < 0 && !n.Contains("..", StringComparison.Ordinal)));
        return [.. names.Select(n => Path.Combine(drive, n.TrimStart('\\'))).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => Disk.Inside(f, drive) && Directory.Exists(f))
            .SelectMany(Directory.GetDirectories).Where(g => Directory.Exists(Path.Combine(g, "Content")) && !Path.GetFileName(g).Equals("GameSave", StringComparison.OrdinalIgnoreCase)).Select(g => new Game(Path.GetFileName(g), "Xbox", g, 0, null))];
    }

    static readonly (string Shop, string[] Signs)[] shops =
    [
        ("Steam", ["steam://"]), ("Riot", ["RiotClientServices"]), ("Battle.net", ["Blizzard Uninstaller", "Blizzard Entertainment"]), ("Ubisoft Connect", ["uplay://"]), ("EA app", ["EAInstaller", @"\EA Games\", "Electronic Arts"]),
        ("Rockstar", ["Rockstar Games"]), ("GOG", ["GOG.com"]), ("Amazon Games", ["Amazon Game Remover", "Amazon Games"]), ("Epic", ["com.epicgames"]), ("Wargaming", ["Wargaming.net"]),
    ];
    static readonly string[] loose = ["roblox player", "minecraft", "lunar client", "badlion", "feather client", "osu!", "league of legends", "valorant", "fortnite"], launchers = ["launcher", "riot client", "ubisoft connect", "ea app", "battle.net", "gog galaxy", "steam", "origin", "amazon games", "game center"];

    /// <summary>Which launcher an app came through, going by its uninstaller and maker. Null for ordinary apps and the launchers themselves.</summary>
    public static string? ShopOf(InstalledApp a) => launchers.Any(l => a.Name.Equals(l, StringComparison.OrdinalIgnoreCase)) || a.Name.Contains("Launcher", StringComparison.OrdinalIgnoreCase) && !a.Name.Contains("Minecraft", StringComparison.OrdinalIgnoreCase) ? null
        : shops.FirstOrDefault(s => s.Signs.Any(x => a.Remover?.Contains(x, StringComparison.OrdinalIgnoreCase) == true || a.Publisher?.Contains(x, StringComparison.OrdinalIgnoreCase) == true)).Shop;
    public static bool IsLoose(string name) => loose.Any(l => name.Contains(l, StringComparison.OrdinalIgnoreCase));

    /// <summary>The biggest program near the top of a game's folder, leaving out installers and crash reporters.</summary>
    static string? MainExe(string folder)
    {
        var near = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return new DirectoryInfo(folder).EnumerateFiles("*.exe", near)
            .Where(f => !new[] { "unins", "crash", "redist", "setup", "install", "dotnet", "directx", "easyanticheat", "battleye", "launcher" }.Any(w => f.FullName[folder.Length..].Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(f => f.Length).FirstOrDefault()?.FullName;
    }

    // Windows' own "which graphics card" list for each app.
    const string Graphics = @"HKEY_CURRENT_USER\Software\Microsoft\DirectX\UserGpuPreferences";
    public const string Fast = "GpuPreference=2;";
    public static string? GraphicsFor(string exe) => Registry.GetValue(Graphics, exe, null) as string;
    public static void SetGraphics(string exe, string? choice)
    {
        if (choice is not null) { Registry.SetValue(Graphics, exe, choice); return; }
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", writable: true);
        key?.DeleteValue(exe, false);
    }

    /// <summary>Windows switches that help games, done the same way as the privacy ones.</summary>
    public static readonly PrivacySwitch[] Switches =
    [
        new("game-mode", "Game Mode", "Windows gives your game priority and holds back updates and restart notices while you play.", true, new RegValue(@"HKEY_CURRENT_USER\Software\Microsoft\GameBar", "AutoGameModeEnabled", 1, 0)),
        new("game-recording", "Background recording", "Keeps recording your last minutes of play, which costs some speed. You can still record when you want to.", false, new RegValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\GameDVR", "HistoricalCaptureEnabled", 1, 0)),
    ];
    /// <summary>Whether a switch is better on or off for games.</summary>
    public static bool Best(PrivacySwitch s) => s.Id == "game-mode";
}

public record Busy(string Name, long Memory, string? Path, bool Suggested, int Count = 1);

/// <summary>
/// Gives your game more of the PC while it runs: full power, and chosen apps moved to Windows' own low-power mode.
/// Nothing is closed, and everything goes back when the boost ends.
/// </summary>
public static class Boost
{
    static readonly string[] heavy = ["chrome", "msedge", "firefox", "brave", "opera", "steamwebhelper", "epicgameslauncher", "onedrive", "dropbox", "googledrivefs", "docker desktop", "com.docker.backend", "ollama", "creative cloud", "adobecollabsync", "code", "slack", "ms-teams", "searchindexer"];
    static readonly string[] never = ["ironkeep", "explorer", "dwm", "csrss", "winlogon", "sihost", "ctfmon", "audiodg", "msmpeng", "securityhealthsystray", "vmmem", "vmmemwsl", "vmwp", "obs64", "textinputhost", "shellexperiencehost", "startmenuexperiencehost", "applicationframehost", "taskmgr", "keepassxc"];

    public static bool On { get; private set; }

    /// <summary>Apps of yours that use the most memory right now.</summary>
    public static List<Busy> Candidates() => [.. Running().Where(b => b.Memory > 80L << 20 || b.Suggested).Take(12)];

    /// <summary>Every app of yours that's running, biggest first. Swapped out by tests.</summary>
    public static Func<List<Busy>> Running { get; set; } = () =>
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var me = Process.GetCurrentProcess().SessionId;
        var found = new List<(string Name, long Memory, string? Path)>();
        foreach (var p in Process.GetProcesses())
            using (p)
                try
                {
                    if (p.SessionId != me || never.Contains(p.ProcessName.ToLowerInvariant())) continue;
                    var path = p.MainModule?.FileName;
                    if (path is null || Disk.Inside(path, windows)) continue;
                    found.Add((p.ProcessName, p.WorkingSet64, path));
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { } // it closed, or it isn't yours to look at
        return [.. found.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(g => new Busy(g.Key, g.Sum(x => x.Memory), g.First().Path, heavy.Contains(g.Key.ToLowerInvariant()), g.Count())).OrderByDescending(b => b.Memory)];
    };

    static readonly HashSet<string> calm = new(StringComparer.OrdinalIgnoreCase), boosted = new(StringComparer.OrdinalIgnoreCase);
    public static bool IsCalm(string name) => calm.Contains(name);

    /// <summary>Slows one app down until you set it back, it restarts, or Ironkeep closes.</summary>
    public static bool Calm(string name, bool slow)
    {
        if (never.Contains(name.ToLowerInvariant()) || Slow(name, slow) == 0) return false;
        if (slow) calm.Add(name); else calm.Remove(name);
        return true;
    }

    public static void ReleaseAll() { foreach (var n in calm.ToList()) Calm(n, false); calm.Clear(); }

    /// <summary>Asks an app to close, the way its X button does, or ends it when forced. Returns how many of its processes are still running.</summary>
    public static async Task<int> CloseAsync(Busy app, bool force)
    {
        if (never.Contains(app.Name.ToLowerInvariant())) return app.Count;
        // Matched by its full path too, so another program with the same name is left alone.
        List<Process> Mine() => [.. Process.GetProcessesByName(app.Name).Where(p => { try { if (p.MainModule?.FileName.Equals(app.Path, StringComparison.OrdinalIgnoreCase) == true) return true; } catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { } p.Dispose(); return false; })];
        foreach (var p in Mine())
            using (p)
                try { if (force) p.Kill(); else p.CloseMainWindow(); } catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { }
        for (var i = 0; ; i++)
        {
            var left = Mine();
            foreach (var p in left) p.Dispose();
            if (left.Count == 0 || i == 10) return left.Count;
            await Task.Delay(500);
        }
    }

    public static (bool Power, int Slowed) Start(IReadOnlyCollection<string> quiet)
    {
        var power = false;
        try
        {
            if (PowerGetEffectiveOverlayScheme(out var before) == 0)
            {
                // Saved first, so a crash can't leave the PC on full power.
                Store.Settings.PowerBeforeBoost ??= before.ToString();
                Store.Save();
                power = PowerSetActiveOverlayScheme(best) == 0;
            }
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { Log.Error("boost", e); }
        // Unticked since the last boost, so back to normal.
        foreach (var n in boosted.Except(quiet, StringComparer.OrdinalIgnoreCase).Where(n => !IsCalm(n)).ToList()) Slow(n, false);
        boosted.Clear();
        boosted.UnionWith(quiet.Where(n => !never.Contains(n.ToLowerInvariant())));
        var slowed = boosted.Sum(n => Slow(n, true));
        On = true;
        Log.Write("boost", $"started, power={power}, slowed {slowed} processes");
        return (power, slowed);
    }

    /// <summary>Puts everything back. Also runs at start-up, in case the last boost never got to end.</summary>
    public static void End()
    {
        if (Store.Settings.PowerBeforeBoost is not { } saved && !On) return;
        try { if (Store.Settings.PowerBeforeBoost is { } text && Guid.TryParse(text, out var before)) _ = PowerSetActiveOverlayScheme(before); }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { Log.Error("boost", e); }
        foreach (var n in Store.Settings.Quiet.Union(boosted, StringComparer.OrdinalIgnoreCase).Where(n => !IsCalm(n)).ToList()) Slow(n, false);
        boosted.Clear();
        Store.Settings.PowerBeforeBoost = null;
        Store.Save();
        On = false;
        Log.Write("boost", "ended");
    }

    static int Slow(string name, bool slow)
    {
        var done = 0;
        foreach (var p in Process.GetProcessesByName(name))
            using (p)
                try
                {
                    var state = new PowerThrottling { Version = 1, Control = slow ? 1u : 0u, State = slow ? 1u : 0u };
                    _ = SetProcessInformation(p.Handle, 4, ref state, Marshal.SizeOf<PowerThrottling>());
                    p.PriorityClass = slow ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
                    done++;
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { }
        return done;
    }

    /// <summary>Whether Windows is in its best performance power mode.</summary>
    public static bool BestPower { get { try { return PowerGetEffectiveOverlayScheme(out var now) == 0 && now == best; } catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { return true; } } } // can't be changed here, so don't suggest it

    /// <summary>Switches between best performance and Windows' usual balance. False when this PC doesn't offer it.</summary>
    public static bool SetPower(bool full)
    {
        try { return PowerSetActiveOverlayScheme(full ? best : Guid.Empty) == 0; }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { Log.Error("boost", e); return false; }
    }

    static readonly Guid best = new("ded574b5-45a0-4f42-8737-46345c09c238"); // "Best performance" in Settings, System, Power

    [StructLayout(LayoutKind.Sequential)] struct PowerThrottling { public uint Version, Control, State; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool SetProcessInformation(IntPtr process, int kind, ref PowerThrottling state, int size);

    [DllImport("powrprof.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint PowerGetEffectiveOverlayScheme(out Guid scheme);

    [DllImport("powrprof.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint PowerSetActiveOverlayScheme(Guid scheme);
}
