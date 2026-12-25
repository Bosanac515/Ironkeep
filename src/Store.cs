using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ironkeep;

public class Settings
{
    public string Provider { get; set; } = "Groq";
    public string? Model { get; set; }
    public string? AiKey { get; set; }        // sealed
    public string? VaultPath { get; set; }
    public string? BackupTo { get; set; }
    public List<string> BackupFolders { get; set; } = [];
    public string? BackupKey { get; set; }    // sealed
    public DateTime? LastBackup { get; set; }
    public DateTime? LastRestoreTest { get; set; }

    public string Theme { get; set; } = "Dark";               // Dark, Light or Windows
    public List<string> Accepted { get; set; } = [];          // findings you said you're fine with
    public bool ShowStrictScore { get; set; } = true;
    public bool GuideSeen { get; set; }
    public bool SetupHidden { get; set; }
    public bool PrivacyReviewed { get; set; }

    // Sidebar
    public List<string> PageOrder { get; set; } = [];
    public List<string> HiddenPages { get; set; } = [];
    public List<string> PinnedPages { get; set; } = [];
    public List<string> ClosedGroups { get; set; } = ["Tune up", "Tools"];

    public List<string> Trusted { get; set; } = [];           // folders Defender was told to skip
    public List<int> Ports { get; set; } = [];                // ports opened from the Developer page
    public List<string> Quiet { get; set; } = [];             // apps to slow down during a game
    public string? PowerBeforeBoost { get; set; }             // set only while a boost is running
    public List<string> Allowed { get; set; } = [];           // programs let past "Block unfamiliar apps"

    public List<string> AllowedSaving { get; set; } = [];     // programs ransomware protection lets save
    public bool VpnFileChecked { get; set; }
    public string? RestoreSpace { get; set; }                 // what Windows last said about restore points

    public string? CleanEvery { get; set; }                   // Daily, Weekly or Monthly. Null means scheduled cleaning is off
    public List<string> CleanSpots { get; set; } = [];        // what it clears. Empty means the usual ones
    public string? LastClean { get; set; }
    public string? BackupEvery { get; set; }                  // Daily or Weekly. Null means Ironkeep only backs up when you press the button
    public string? LastAuto { get; set; }                     // how the last automatic one went
    public bool RemindBackup { get; set; }                    // a note each week when the last backup is old
    public bool WatchAlways { get; set; }                     // keep checking new files after the window closes
}

/// <summary>One thing Ironkeep changed, with what it takes to put it back.</summary>
public class Change
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime When { get; set; } = DateTime.Now;
    public string Title { get; set; } = "";
    public string Kind { get; set; } = "";
    public Dictionary<string, string?> Data { get; set; } = [];
    public bool Undone { get; set; }
}

/// <summary>Files in %LOCALAPPDATA%\Ironkeep. Local on purpose, so OneDrive never uploads them.</summary>
public static class Store
{
    static readonly JsonSerializerOptions json = new() { WriteIndented = true };
    static readonly byte[] purpose = Encoding.UTF8.GetBytes("BosaTek Ironkeep v1");
    static Settings? settings;
    static List<Change>? changes;

    public static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ironkeep");

    public static Settings Settings => settings ??= Load<Settings>("settings.json");
    public static IReadOnlyList<Change> Changes => changes ??= Load<List<Change>>("history.json");

    public static void Save() => Write("settings.json", Settings);

    public static Change Remember(Change change)
    {
        _ = Changes;
        changes!.Insert(0, change);
        if (changes.Count > 500) changes.RemoveRange(500, changes.Count - 500);
        SaveChanges();
        Log.Write("change", $"{change.Kind}: {change.Title}");
        return change;
    }

    /// <summary>Swaps the newest few entries for one line, so cleaning on a timer can't push the changes you can undo off the list.</summary>
    public static void Fold(int newest, Change one)
    {
        _ = Changes;
        changes!.RemoveRange(0, Math.Clamp(newest, 0, changes.Count));
        foreach (var old in changes.Where(c => c.Kind == one.Kind).Skip(9).ToList()) changes.Remove(old);
        Remember(one);
    }

    public static void SaveChanges() => Write("history.json", Changes);

    /// <summary>Forgets what's in memory so the next read comes from disk.</summary>
    public static void Reload() => (settings, changes) = (null, null);

    public static T Load<T>(string name) where T : new()
    {
        var path = Path.Combine(Folder, name);
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("store", e);
            // Keep the damaged file. It may hold the only copy of the sealed backup key.
            try { File.Copy(path, $"{path}.damaged-{DateTime.Now:yyyyMMdd-HHmmss}", true); } catch (IOException) { }
            return new();
        }
    }

    /// <summary>Goes up with every save, so a page knows when to read again.</summary>
    public static int Edits { get; private set; }

    public static void Write<T>(string name, T value)
    {
        Edits++;
        lock (json) WriteNow(name, value); // checks run in the background, and two at once would trip over each other
    }

    static void WriteNow<T>(string name, T value)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, name);
        // Write beside the file, then swap, so a crash halfway can't leave a broken one.
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(value, json));
        File.Move(path + ".new", path, overwrite: true);
    }

    /// <summary>Windows encrypts this for your account. Another user, or the file copied to another PC, can't open it.</summary>
    public static string Seal(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), purpose, DataProtectionScope.CurrentUser));

    public static string? Unseal(string? blob)
    {
        if (string.IsNullOrEmpty(blob)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(blob), purpose, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { Log.Error("store", e); return null; }
    }
}
