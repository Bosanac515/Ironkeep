using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Ironkeep;

public record InstalledApp(string Name, string? Publisher, string? Version, long Size, string? Icon, string? Folder, string? Remover, string? About, string? Warning)
{
    /// <summary>The launcher it came through, such as Steam, or "Microsoft Store".</summary>
    public string? Shop { get; init; }
    public bool Game { get; init; }
    /// <summary>When you last opened it. Null when nothing on this PC says.</summary>
    public DateTime? Used { get; init; }
    public DateTime? Added { get; init; }
    /// <summary>Windows' full name for a Store app.</summary>
    public string? Package { get; init; }
}

/// <summary>Which app a folder belongs to, so nobody deletes half a program by hand.</summary>
public static class Owners
{
    static Dictionary<string, string> apps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder that holds everyone's accounts, usually C:\Users.</summary>
    public static string Users { get; } = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))) ?? @"C:\Users";

    public static void Know(IEnumerable<InstalledApp> installed)
    {
        var now = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var all = installed.ToList();
        foreach (var a in all.Where(a => Installed.CanMeasure(a, all))) now.TryAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a.Folder!)), a.Name);
        apps = now;
    }

    public static bool Is(string folder) => apps.ContainsKey(folder);

    /// <summary>The app this path is part of, or null.</summary>
    public static string? Of(string path)
    {
        if (apps.Count == 0) return null;
        for (var p = Path.TrimEndingDirectorySeparator(path); p is not null; p = Path.GetDirectoryName(p)) if (apps.TryGetValue(p, out var name)) return name;
        return null;
    }

    /// <summary>An app that lives somewhere below this folder, or null.</summary>
    public static string? Under(string folder) => apps.FirstOrDefault(a => a.Key.Length > folder.Length && Disk.Inside(a.Key, folder)).Value;
}

/// <summary>Desktop apps Windows knows how to uninstall. Store apps have their own page in Windows' Settings.</summary>
public static class Installed
{
    const string Uninstall = @"Microsoft\Windows\CurrentVersion\Uninstall";
    static readonly (RegistryKey Hive, string Path)[] places = [(Registry.LocalMachine, @"SOFTWARE\" + Uninstall), (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\" + Uninstall), (Registry.CurrentUser, @"SOFTWARE\" + Uninstall)];

    /// <summary>Swapped out by tests.</summary>
    public static Func<List<InstalledApp>> List { get; set; } = Read;

    static List<InstalledApp> Read()
    {
        var apps = new List<InstalledApp>();
        foreach (var (hive, path) in places)
        {
            using var root = Reg.Open(hive, path);
            foreach (var id in root?.GetSubKeyNames() ?? [])
            {
                using var key = Reg.Open(root!, id);
                string? Say(string value) => key?.GetValue(value) as string is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
                int Number(string value) => key?.GetValue(value) is int n ? n : 0;
                // Skips parts of other apps and updates, the same way Windows' own list does.
                if (Say("DisplayName") is not { } name || Number("SystemComponent") == 1 || Say("ParentKeyName") is not null || Say("ReleaseType") is not null) continue;
                var remover = Number("WindowsInstaller") == 1 && Guid.TryParse(id, out var product) ? $"MsiExec.exe /X{product:B}" : Say("UninstallString");
                if (Number("NoRemove") == 1) remover = null;
                if (apps.Any(a => a.Name == name && a.Version == Say("DisplayVersion"))) continue;
                var known = Trust.Known(name, null);
                apps.Add(new(name, Say("Publisher"), Say("DisplayVersion"), (uint)Number("EstimatedSize") * 1024L, Say("DisplayIcon"), Say("InstallLocation")?.Trim('"'), remover, known?.About, known?.Unwanted) { Added = DateTime.TryParseExact(Say("InstallDate"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var added) ? added : null });
            }
        }
        return [.. apps.OrderByDescending(a => a.Warning is not null).ThenByDescending(a => a.Size).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>Epic has no way to uninstall one game from outside, so its launcher opens instead.</summary>
    public const string EpicLibrary = "com.epicgames.launcher://store/library";

    /// <summary>Apps plus games from every launcher, with the shop each came from and when you last used it.</summary>
    public static List<InstalledApp> Everything() => Dated(Merge(List(), Checks.Try(Games.List) ?? []), Checks.Try(Usage.Read) ?? [], [.. (Checks.Try(Boost.Running) ?? []).Select(b => b.Path).OfType<string>(), .. (Checks.Try(Startup.List) ?? []).Where(s => s.Enabled).Select(s => s.Exe).OfType<string>()], DateTime.UtcNow);

    static string? Same(string? folder) => Trust.IsLocal(folder) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder!)).ToUpperInvariant() : null;

    /// <summary>Puts a launcher's games beside Windows' own list, without showing any of them twice.</summary>
    public static List<InstalledApp> Merge(IReadOnlyList<InstalledApp> apps, IReadOnlyList<Game> games)
    {
        var all = apps.Select(a => Games.ShopOf(a) is { } shop ? a with { Shop = shop, Game = true } : Games.IsLoose(a.Name) ? a with { Game = true } : a).ToList();
        foreach (var g in games)
        {
            var at = all.FindIndex(a => Same(a.Folder) is { } f && f == Same(g.Folder) || a.Name.Equals(g.Name, StringComparison.OrdinalIgnoreCase));
            if (at < 0) all.Add(new(g.Name, null, null, g.Size, g.Exe, g.Folder, g.Remover, null, null) { Shop = g.Store, Game = true, Used = g.Played });
            else all[at] = all[at] with { Shop = g.Store, Game = true, Size = g.Size > 0 ? g.Size : all[at].Size, Folder = all[at].Folder ?? g.Folder, Icon = all[at].Icon ?? g.Exe, Remover = all[at].Remover ?? g.Remover, Used = g.Played };
        }
        return all;
    }

    /// <summary>Adds when each app was last opened. What's running or starts with Windows counts as in use.</summary>
    public static List<InstalledApp> Dated(IReadOnlyList<InstalledApp> apps, IReadOnlyDictionary<string, DateTime> opened, IReadOnlyList<string> inUse, DateTime now) => [.. apps.Select(a =>
    {
        var folder = CanMeasure(a, apps) ? Same(a.Folder) + "\\" : null;
        var icon = a.Icon is { } i ? i.Split(',')[0].Trim().Trim('"') : null;
        var name = Leftovers.Plain(a.Name);
        bool Its(string path) => folder is not null && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || icon is not null && path.Equals(icon, StringComparison.OrdinalIgnoreCase);
        if (inUse.Any(Its)) return a with { Used = now };
        // A key without a folder is the name of a Start menu entry.
        var last = opened.Where(o => o.Key.Contains('\\') ? Its(o.Key) : name.Length >= 3 && Leftovers.Plain(o.Key) == name).Select(o => o.Value).DefaultIfEmpty().Max();
        return last > (a.Used ?? default) ? a with { Used = last } : a;
    })];

    // Other programs need these, or they run your hardware. "Unused" means nothing for them.
    static readonly string[] needed = ["redistributable", "runtime", "driver", " sdk", ".net", "webview", "update", "visual c++", "directx", "physx", "framework", "java", "python", "node.js", "git", "subsystem for linux", "powershell", "vulkan", "antivirus", "security", "firewall", "vpn", "wireguard", "keepassxc", "restic", "ironkeep", "codec", "control panel", "control center"],
        makers = ["nvidia", "intel", "advanced micro devices", "amd", "realtek", "micro-star", "msi", "microsoft", "qualcomm", "synaptics", "logitech", "razer", "corsair"];

    public static bool IsNeeded(InstalledApp a) => !a.Game && (needed.Any(n => a.Name.Contains(n, StringComparison.OrdinalIgnoreCase)) || a.Publisher is { } p && makers.Any(m => p.StartsWith(m, StringComparison.OrdinalIgnoreCase)));

    /// <summary>One app in words for the AI. A missing date is called that, so it can't be mistaken for "never used".</summary>
    public static string Describe(InstalledApp a, DateTime now) => string.Join(", ", new[]
    {
        a.Name, a.Publisher is { } by ? $"by {by}" : null, a.Game ? "game" : "app", a.Shop is { } shop ? $"from {shop}" : null, a.Size > 0 ? Verdicts.Size(a.Size) : null,
        a.Used switch { null => "no record of when it was used", { } u when u == DateTime.MinValue => "never played", { } u when u > now.AddDays(-2) => "in use now", { } u => $"last used {Math.Max(1, (int)((now - u).TotalDays / 30))} months ago" },
        StoreApps.Extra(a.Package) is { } x ? x.Skip ? "came with Windows" : "came with Windows and useful" : null
    }.OfType<string>());

    /// <summary>Why you may not need an app any more, or null. Only when there's a real sign, never a guess from its name alone.</summary>
    public static string? Suggest(InstalledApp a, DateTime now)
    {
        if (a.Warning is { } bad) return bad;
        if (IsNeeded(a)) return null;
        if (a.Used is not { } used) return null;
        if (used == DateTime.MinValue) return a.Size >= 1L << 30 ? $"{a.Shop} says you haven't played it yet." : null;
        return used < now.AddDays(-90) && a.Size >= 200L << 20 ? $"You last {(a.Game ? "played" : "opened")} it in {used.ToLocalTime():MMMM yyyy}." : null;
    }

    /// <summary>Whether an app's folder is really its own, so measuring it says something about the app.</summary>
    public static bool CanMeasure(InstalledApp a, IEnumerable<InstalledApp> all) => Trust.IsLocal(a.Folder) && Directory.Exists(a.Folder) && Path.GetFullPath(a.Folder!).Split('\\', StringSplitOptions.RemoveEmptyEntries).Length > 2
        && !Disk.Inside(Environment.GetFolderPath(Environment.SpecialFolder.Windows), a.Folder!) && !Disk.Inside(a.Folder!, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) && !all.Any(o => o.Name != a.Name && Trust.IsLocal(o.Folder) && Disk.Inside(o.Folder!, a.Folder!));

    /// <summary>Splits an uninstall command into its program and the rest. Null when it isn't clear which program would run.</summary>
    public static (string Exe, string Arguments)? Split(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var text = Environment.ExpandEnvironmentVariables(command).Trim();
        if (text.StartsWith("MsiExec", StringComparison.OrdinalIgnoreCase))
            return (Path.Combine(Environment.SystemDirectory, "msiexec.exe"), text[(text.IndexOf(' ') is > 0 and var gap ? gap : text.Length)..].Trim());
        if (Startup.Program(text) is not { } exe || !Trust.IsLocal(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = text.StartsWith('"') ? text[(text.IndexOf('"', 1) + 1)..] : text[exe.Length..];
        return (exe, rest.Trim());
    }

    /// <summary>Whether there's a proper way to remove it from here.</summary>
    public static bool CanRemove(InstalledApp a) => a.Package is not null || Split(a.Remover) is not null;

    /// <summary>A launcher starts its own uninstaller and closes right away, so it takes a while before the game is gone.</summary>
    public static bool HandsOver(InstalledApp a) => a.Remover is { } r && new[] { "steam://", "uplay://", "RiotClientServices", "Blizzard Uninstaller", "Amazon Game" }.Any(x => r.Contains(x, StringComparison.OrdinalIgnoreCase));

    /// <summary>Starts the app's own uninstaller and waits for it. False when there's nothing safe to start.</summary>
    public static async Task<bool> RemoveAsync(InstalledApp app)
    {
        if (app.Package is { } package) return (await Tools.RunAsync(StoreApps.PowerShell, ["-NoProfile", "-NonInteractive", "-Command", StoreApps.Remove(package)], default)).Code == 0;
        if (Split(app.Remover) is not var (exe, arguments) || !File.Exists(exe)) return false;
        Log.Write("run", $"uninstaller for {app.Name}: {exe} {arguments}");
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true });
            if (process is not null) await process.WaitForExitAsync();
            return true;
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223) { return true; }
    }

    /// <summary>Whether it's really gone: out of Windows' list, and its folder too when that's all there is to go by.</summary>
    public static bool IsGone(InstalledApp a, IReadOnlyList<InstalledApp> registered, bool wasRegistered) => wasRegistered ? !registered.Any(x => x.Name == a.Name && x.Version == a.Version) : !Directory.Exists(a.Folder);
}

/// <summary>When you last opened programs, from the list Windows keeps for the Start menu.</summary>
public static class Usage
{
    /// <summary>Swapped out by tests. Keys are full paths, or the name of a Start menu entry.</summary>
    public static Func<Dictionary<string, DateTime>> Read { get; set; } = () =>
    {
        var found = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist");
        foreach (var id in root?.GetSubKeyNames() ?? [])
        {
            using var key = root!.OpenSubKey(id + @"\Count");
            foreach (var name in key?.GetValueNames() ?? [])
                if (key!.GetValue(name) is byte[] data && Entry(name, data) is var (what, when) && when > found.GetValueOrDefault(what)) found[what] = when;
        }
        return found;
    };

    /// <summary>One line of that list. Names are written with every letter moved 13 places, and times start at byte 60.</summary>
    public static (string What, DateTime When)? Entry(string name, byte[] data)
    {
        if (data.Length < 68 || BitConverter.ToInt64(data, 60) is <= 125911584000000000 or >= 2650467743999999999) return null; // before the year 2000 means never
        var plain = new string([.. name.Select(c => char.IsAsciiLetterLower(c) ? (char)((c - 'a' + 13) % 26 + 'a') : char.IsAsciiLetterUpper(c) ? (char)((c - 'A' + 13) % 26 + 'A') : c)]);
        if (plain.StartsWith('{') && plain.IndexOf('}') is > 0 and var end && Guid.TryParse(plain[..(end + 1)], out var place)) plain = (Guard.KnownFolder(place) ?? "") + plain[(end + 1)..];
        if (plain.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) plain = Path.GetFileNameWithoutExtension(plain);
        else if (!Trust.IsLocal(plain)) return null;
        return plain.Length == 0 ? null : (plain, DateTime.FromFileTimeUtc(BitConverter.ToInt64(data, 60)));
    }
}

/// <summary>Apps from the Microsoft Store, through Windows' own commands. Neither needs admin rights.</summary>
public static class StoreApps
{
    public static string PowerShell { get; } = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    const string Safely = "$env:PSModulePath = \"$PSHOME\\Modules\"; $ErrorActionPreference = 'Stop'; [Console]::OutputEncoding = [Text.Encoding]::UTF8; ";
    /// <summary>Only what has a name in Start, so parts of Windows and shared pieces stay out of the list.</summary>
    public const string List = Safely + "$names = @{}; Get-StartApps | Where-Object { $_.AppID -like '*!*' } | ForEach-Object { $names[$_.AppID.Split('!')[0]] = $_.Name }; "
        + "ConvertTo-Json -Compress -InputObject @(Get-AppxPackage | Where-Object { $names[$_.PackageFamilyName] -and -not $_.IsFramework -and -not $_.NonRemovable -and $_.SignatureKind -ne 'System' } | ForEach-Object { [pscustomobject]@{ Name = $names[$_.PackageFamilyName]; Full = $_.PackageFullName; Folder = $_.InstallLocation; Version = \"$($_.Version)\" } })";
    public static string Remove(string package) => Safely + $"Remove-AppxPackage -Package {(package.Length > 5 && package.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '~') ? Admin.Quote(package) : throw new ArgumentException("Not a Store app.", nameof(package)))}";

    // Windows, app installs and Ironkeep's own update checks lean on these.
    static readonly string[] keep = ["Microsoft.WindowsStore", "Microsoft.DesktopAppInstaller", "Microsoft.StorePurchaseApp", "Microsoft.SecHealthUI", "Microsoft.WindowsTerminal", "Microsoft.WindowsFileRecovery", "Microsoft.HEIF", "Microsoft.VP9", "Microsoft.WebMedia", "MicrosoftCorporationII.WindowsSubsystemForLinux", "NVIDIACorp", "RealtekSemiconductor", "AppUp.Intel"];

    /// <summary>Apps Microsoft puts on every PC, and Windows runs fine without. Skip marks the ones most people never open, and never one whose own files could be lost.</summary>
    public static IReadOnlyDictionary<string, (string About, bool Skip)> Extras { get; } = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase)
    {
        ["Clipchamp.Clipchamp"] = ("Microsoft's video editor.", true),
        ["Microsoft.Copilot"] = ("Microsoft's AI chat as an app.", true),
        ["Microsoft.MicrosoftOfficeHub"] = ("A shortcut to Office online and its AI. Word, Excel and PowerPoint work without it.", true),
        ["Microsoft.OutlookForWindows"] = ("The new Outlook, for mail and calendar. The classic Outlook that comes with Office is a separate app.", true),
        ["Microsoft.BingNews"] = ("News headlines from MSN.", true),
        ["Microsoft.BingWeather"] = ("Weather forecasts from MSN.", true),
        ["Microsoft.BingSearch"] = ("Puts Bing's web results in Windows' search.", true),
        ["Microsoft.MicrosoftSolitaireCollection"] = ("Solitaire and other card games, with ads.", true),
        ["Microsoft.Todos"] = ("To-do lists that sync with a Microsoft account.", true),
        ["Microsoft.YourPhone"] = ("Shows your phone's messages, calls and photos on this PC.", true),
        ["Microsoft.PowerAutomateDesktop"] = ("Lets you build your own automations for clicking and typing.", true),
        ["Microsoft.WindowsFeedbackHub"] = ("Sends bug reports to Microsoft. Keep it if you test preview versions of Windows.", true),
        ["Microsoft.Getstarted"] = ("Tips about Windows.", true),
        ["MicrosoftCorporationII.QuickAssist"] = ("Lets someone else see or control this PC to help you. Scammers ask people to open it too.", true),
        ["MicrosoftCorporationII.MicrosoftFamily"] = ("Shows Microsoft's parental controls. Keep it if your family uses those.", true),
        ["7EE7776C.LinkedInforWindows"] = ("LinkedIn's website as an app.", true),
        ["Microsoft.Windows.DevHome"] = ("A dashboard for developers.", true),
        ["Microsoft.WindowsMaps"] = ("Microsoft's maps.", true),
        ["Microsoft.People"] = ("An address book for the old Mail app.", true),
        ["microsoft.windowscommunicationsapps"] = ("The old Mail and Calendar. The new Outlook took its place.", true),
        ["Microsoft.549981C3F5F10"] = ("Cortana, Microsoft's old voice assistant.", true),
        ["Microsoft.SkypeApp"] = ("Microsoft's old calls and chat.", true),
        ["Microsoft.MixedReality.Portal"] = ("For Windows' old virtual reality headsets.", true),
        ["Microsoft.Microsoft3DViewer"] = ("Shows 3D models.", true),
        ["Microsoft.MSPaint"] = ("Makes 3D drawings. The normal Paint is a separate app.", true),
        ["Microsoft.ZuneVideo"] = ("Plays videos. Keep it if you bought films from Microsoft.", false),
        ["MSTeams"] = ("Chat and video calls. Keep it if your work or school uses Teams.", false),
        ["Microsoft.MicrosoftStickyNotes"] = ("Notes on your desktop. Notes that aren't synced are deleted with it.", false),
        ["Microsoft.Office.OneNote"] = ("The old OneNote. Notes that aren't synced are deleted with it.", false),
        ["Microsoft.GetHelp"] = ("Microsoft's help. Some of Windows' own troubleshooters open in it.", false),
        ["Microsoft.GamingApp"] = ("Game Pass and games from Xbox need it.", false),
        ["Microsoft.XboxGamingOverlay"] = ("Records games and takes screenshots. Without it, some games keep asking for it.", false),
        ["Microsoft.Windows.Photos"] = ("Opens your photos. Without it you need another app for that.", false),
        ["Microsoft.ZuneMusic"] = ("Plays music and videos.", false),
        ["Microsoft.WindowsNotepad"] = ("Opens text files.", false),
        ["Microsoft.WindowsCalculator"] = ("A calculator.", false),
        ["Microsoft.ScreenSketch"] = ("Takes the screenshots when you press Win+Shift+S.", false),
        ["Microsoft.Paint"] = ("Draws and does simple photo edits.", false),
        ["Microsoft.WindowsCamera"] = ("Takes photos and videos with your webcam.", false),
        ["Microsoft.WindowsSoundRecorder"] = ("Records from your microphone.", false),
        ["Microsoft.WindowsAlarms"] = ("Alarms, timers and focus time.", false),
    };

    /// <summary>A package is called Name_Version_Chip__Maker, and only the exact name counts.</summary>
    public static (string About, bool Skip)? Extra(string? package) => package is not null && Extras.TryGetValue(package.Split('_')[0], out var x) ? x : null;

    public static List<InstalledApp> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var all = JsonDocument.Parse(json);
        var apps = new List<InstalledApp>();
        foreach (var o in all.RootElement.ValueKind == JsonValueKind.Array ? all.RootElement.EnumerateArray().ToArray() : [all.RootElement])
        {
            string? Say(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (Say("Name") is not { } name || Say("Full") is not { } full || keep.Any(k => full.StartsWith(k, StringComparison.OrdinalIgnoreCase) || full.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
            apps.Add(new(name, null, Say("Version"), 0, null, Say("Folder"), null, Extra(full)?.About ?? Trust.Known(name, null)?.About, null) { Shop = "Microsoft Store", Package = full });
        }
        return apps;
    }

    /// <summary>Swapped out by tests.</summary>
    public static Func<Task<List<InstalledApp>>> ReadAsync { get; set; } = async () => await Tools.RunAsync(PowerShell, ["-NoProfile", "-NonInteractive", "-Command", List], default) is { Code: 0 } ran ? Parse(ran.Output) : [];
}
