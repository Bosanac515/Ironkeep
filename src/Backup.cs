using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ironkeep;

public record Snapshot(string Id, DateTime When, string[] Paths);

/// <summary>Encrypted backups with restic. The key only ever travels in the child program's environment, never on a command line or in the log.</summary>
public class Backup(string restic, string repository, string key)
{
    const string Letters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no I, O, 0 or 1, so it survives being written by hand

    /// <summary>125 bits of randomness in groups you can copy onto paper.</summary>
    public static string NewKey() => string.Join('-', RandomNumberGenerator.GetString(Letters, 25).Chunk(5).Select(c => new string(c)));

    /// <summary>Forgives lower case, spaces and missing dashes when someone types a key back in.</summary>
    public static string TidyKey(string typed)
    {
        var plain = new string([.. typed.ToUpperInvariant().Where(char.IsLetterOrDigit)]);
        return plain.Length == 25 ? string.Join('-', plain.Chunk(5).Select(c => new string(c))) : typed.Trim();
    }

    public static bool Exists(string folder) => File.Exists(Path.Combine(folder, "config")) && Directory.Exists(Path.Combine(folder, "keys"));

    /// <summary>Stops: things that would fail or eat themselves. Warnings: things you should know.</summary>
    public static (string? Stop, List<string> Warnings) Review(string to, IReadOnlyList<string> folders)
    {
        var warnings = new List<string>();
        if (folders.Count == 0) return ("Choose at least one folder to back up.", warnings);
        if (folders.FirstOrDefault(f => !Directory.Exists(f)) is { } gone) return ($"{gone} isn't there any more. Remove it from the list, or reconnect its drive.", warnings);
        if (!Directory.Exists(to)) return ($"{to} isn't available. Plug in the drive it's on, then try again.", warnings);
        if (Keybase.WhyNot(to) is { } shared) return (shared, warnings);
        if (folders.FirstOrDefault(f => Disk.Inside(to, f)) is { } around) return ($"The backup can't go inside a folder it's backing up ({around}). Choose another place.", warnings);
        if (folders.Any(f => Path.GetPathRoot(f) == Path.GetPathRoot(to))) warnings.Add("The backup is on the same drive as your files. If that drive dies, you lose both. An external drive is safer.");
        if (Keybase.Owns(to)) warnings.Add("Keybase's drive stays connected, so ransomware on this PC could reach it too. Now and then, back up to a drive you unplug as well.");
        return (null, warnings);
    }

    Task<Ran> Run(IEnumerable<string> args, CancellationToken stop, Action<string>? onLine = null, Stream? raw = null) =>
        Tools.RunAsync(restic, ["-r", repository, .. args], stop, new Dictionary<string, string> { ["RESTIC_PASSWORD"] = key }, onLine, raw);

    static void Check(Ran ran, params int[] fine)
    {
        if (ran.Code == 0 || fine.Contains(ran.Code)) return;
        var said = ran.Errors.Trim();
        throw new BackupException(ran.Code == 12 || said.Contains("wrong password", StringComparison.OrdinalIgnoreCase) ? "That recovery key doesn't open this backup."
            : ran.Code == 10 || said.Contains("Is there a repository", StringComparison.OrdinalIgnoreCase) ? "There's no backup in that folder."
            : ran.Code == 11 || said.Contains("already locked", StringComparison.OrdinalIgnoreCase) ? "Another backup is using this folder right now. Wait for it to finish."
            : said.Contains("no space left", StringComparison.OrdinalIgnoreCase) || said.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ? "The backup drive is full."
            : $"The backup tool stopped: {(said.Length > 0 ? said.Split('\n')[^1] : $"code {ran.Code}")}");
    }

    public async Task CreateAsync(CancellationToken stop) => Check(await Run(["init"], stop));

    /// <summary>Returns how many files couldn't be read. The rest are safely backed up.</summary>
    public async Task<(long Files, long Added, int Skipped)> SaveAsync(IReadOnlyList<string> folders, IProgress<double>? progress, CancellationToken stop)
    {
        await Run(["unlock"], stop); // clears locks left by a crash, never one that's in use
        // Newer versions can skip OneDrive files that aren't on this PC. Older ones would download them all, so ask first.
        var help = await Run(["backup", "--help"], stop);
        string[] cloud = help.Output.Contains("exclude-cloud-files", StringComparison.Ordinal) ? ["--exclude-cloud-files"] : [];
        long files = 0, added = 0;
        var skipped = 0;
        var ran = await Run(["backup", "--json", "--tag", "ironkeep", "--exclude-caches", .. cloud, "--", .. folders], stop, line =>
        {
            if (Read(line) is not { } m) return;
            switch (Word(m, "message_type"))
            {
                case "status": progress?.Report(Number(m, "percent_done")); break;
                case "summary": (files, added) = ((long)Number(m, "total_files_processed"), (long)Number(m, "data_added")); break;
            }
        });
        // 3 means the backup was made, but some files couldn't be read.
        Check(ran, 3);
        if (ran.Code == 3) skipped = Math.Max(1, ran.Errors.Split('\n').Count(l => l.Contains("\"message_type\":\"error\"", StringComparison.Ordinal) || l.StartsWith("error:", StringComparison.Ordinal)));
        return (files, added, skipped);
    }

    public async Task<List<Snapshot>> ListAsync(CancellationToken stop)
    {
        var ran = await Run(["snapshots", "--json"], stop);
        Check(ran);
        using var all = JsonDocument.Parse(ran.Output.Trim() is { Length: > 0 } text ? text : "[]");
        return all.RootElement.ValueKind != JsonValueKind.Array ? [] : [.. all.RootElement.EnumerateArray()
            .Select(s => new Snapshot(Word(s, "short_id"), s.GetProperty("time").GetDateTimeOffset().LocalDateTime, [.. s.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!)]))
            .OrderByDescending(s => s.When)];
    }

    /// <summary>Checks the stored data, then really pulls a few files back out and compares them with what the backup says it holds.</summary>
    public async Task<int> TestAsync(CancellationToken stop)
    {
        Check(await Run(["check", "--read-data-subset=5%"], stop));
        var candidates = new List<(string Path, long Size)>();
        Check(await Run(["ls", "latest", "--json"], stop, line =>
        {
            if (Read(line) is { } n && Word(n, "type") == "file" && Number(n, "size") is > 0 and < 20 << 20) candidates.Add((Word(n, "path"), (long)Number(n, "size")));
        }));
        if (candidates.Count == 0) throw new BackupException("The backup is intact, but it holds no files small enough to test.");
        var chosen = RandomNumberGenerator.GetItems(candidates.ToArray(), Math.Min(5, candidates.Count)).DistinctBy(c => c.Path).ToList();
        foreach (var (path, size) in chosen)
        {
            using var got = new MemoryStream();
            Check(await Run(["dump", "latest", path], stop, raw: got));
            if (got.Length != size) throw new BackupException($"A test file came back the wrong size: {path}. Make a new backup in a different place.");
        }
        return chosen.Count;
    }

    public async Task RestoreAsync(string snapshot, string to, IProgress<double>? progress, CancellationToken stop)
    {
        if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any()) throw new BackupException("Choose an empty folder, so nothing you have now gets replaced.");
        Check(await Run(["restore", snapshot, "--target", to, "--json"], stop, line => { if (Read(line) is { } m && Word(m, "message_type") == "status") progress?.Report(Number(m, "percent_done")); }));
    }

    static JsonElement? Read(string line)
    {
        if (!line.StartsWith('{')) return null;
        try { using var doc = JsonDocument.Parse(line); return doc.RootElement.Clone(); } catch (JsonException) { return null; }
    }
    static string Word(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    static double Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}

public class BackupException(string message) : Exception(message);

/// <summary>Keybase's online drive. Everything in its private folder is encrypted before it leaves this PC. Anyone can read its public folder.</summary>
public static partial class Keybase
{
    public const string Id = "Keybase.Keybase";

    /// <summary>Whether a path is on Keybase's drive, which looks like an ordinary disk apart from its format. Swapped out by tests.</summary>
    public static Func<string, bool> Owns { get; set; } = path =>
    {
        try { return Path.GetPathRoot(path) is { Length: 3 } root && new DriveInfo(root) is { IsReady: true, DriveFormat: "KBFS" }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    };

    /// <summary>Your own private folder, or null when the drive isn't there.</summary>
    public static string? Mine() => DriveInfo.GetDrives().Where(d => d.DriveType != DriveType.Network).Select(d => d.Name).FirstOrDefault(Owns) is { } drive && Directory.Exists(Path.Combine(drive, "private"))
        ? Directory.EnumerateDirectories(Path.Combine(drive, "private")).FirstOrDefault(d => OnlyYou().IsMatch(Path.GetFileName(d))) : null;

    /// <summary>Why a backup can't go here, or null when it can.</summary>
    public static string? WhyNot(string to) => !Owns(to) || Path.GetFullPath(to)[3..].Split('\\') is ["private", var who, { Length: > 0 }, ..] && OnlyYou().IsMatch(who) ? null
        : "Other people could reach a backup in that Keybase folder. Choose a folder inside \"private\" and then your own name.";

    // Folders shared with someone are named after everyone in them, such as you,friend or you#friend.
    [GeneratedRegex("^[A-Za-z0-9_]+$")]
    private static partial Regex OnlyYou();
}

/// <summary>
/// Backups that run by themselves, off until you turn them on. Windows starts Ironkeep as you, it saves what changed
/// and closes again. It never deletes an old version, and it tells you when a backup didn't happen for too long.
/// </summary>
public static class AutoBackup
{
    /// <summary>The backup you set up, if its tool, place and key are all here.</summary>
    public static Backup? Mine => Tools.Restic is { } exe && Store.Settings.BackupTo is { } to && Store.Unseal(Store.Settings.BackupKey) is { } key ? new(exe, to, key) : null;

    /// <summary>The one that's running now, with how far it is.</summary>
    public static Item? Line { get; private set; }
    public static Task Running { get; private set; } = Task.CompletedTask;

    /// <summary>Runs one. Returns what you need to know, or null when there's nothing to say.</summary>
    public static Task<string?> RunAsync(DateTime now, bool onBattery)
    {
        if (Line is not null) return Task.FromResult<string?>(null);
        var run = OnceAsync(now, onBattery);
        Running = run;
        return run;
    }

    static async Task<string?> OnceAsync(DateTime now, bool onBattery)
    {
        var s = Store.Settings;
        // Anyone could start this by hand. Without your say-so, and a first backup you made yourself, it does nothing.
        if (s.BackupEvery is null || s.BackupTo is null || s.LastBackup is not { } last) return null;
        var late = (now - last).TotalDays >= 6;
        string? Wait(string why) { Note($"skipped. {why}"); return late ? why : null; }
        if (onBattery && !late) return Wait("Your PC was on battery.");
        if (Backup.Review(s.BackupTo, s.BackupFolders).Stop is { } stop) return Wait(stop);
        if (Mine is not { } backup) return Wait("Ironkeep needs your recovery key again, or its backup tool is gone.");

        using var cancel = new CancellationTokenSource(TimeSpan.FromHours(12));
        var line = Line = new Item("Backing up by itself", null, Status.Info, new Press("Stop", cancel.Cancel)).Work("Starting");
        try
        {
            var (files, added, skipped) = await backup.SaveAsync(s.BackupFolders, new Progress<double>(p => { if (line.Working) line.Work("Encrypting and saving", p); }), cancel.Token);
            s.LastBackup = DateTime.Now;
            Note($"worked. {files:N0} files, {Verdicts.Size(added)} new{(skipped > 0 ? $", and {skipped:N0} that couldn't be read" : "")}.");
            return null;
        }
        catch (OperationCanceledException) { Note("stopped before it was done."); return null; }
        catch (Exception e) when (e is BackupException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Error("backup", e);
            Note($"didn't work. {e.Message}");
            return e.Message;
        }
        finally { Line = null; line.Finish(); }

        void Note(string how) { s.LastAuto = $"{now:g} {how}"; Store.Save(); Log.Write("backup", $"automatic: {how}"); }
    }
}
