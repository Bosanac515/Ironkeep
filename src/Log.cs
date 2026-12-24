using System.IO;
using System.Text.RegularExpressions;

namespace Ironkeep;

/// <summary>Removes details that identify you. Used for logs, debug reports and anything sent to an AI.</summary>
public static partial class Redact
{
    static readonly string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly Regex names = new(string.Join('|', new[] { Environment.UserName, Environment.MachineName }
        .Where(n => n.Length > 2).Select(n => $@"\b{Regex.Escape(n)}\b").DefaultIfEmpty("(?!)")), RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <param name="keepDomains">Keeps the part after @, which is often the giveaway in a scam.</param>
    public static string Clean(string text, bool keepDomains = false)
    {
        if (home.Length > 3) text = text.Replace(home, "<home>", StringComparison.OrdinalIgnoreCase);
        text = ApiKey().Replace(text, "<key>");
        text = UserFolder().Replace(text, "$1<user>");
        text = Email().Replace(text, keepDomains ? "<someone>$1" : "<email>");
        text = names.Replace(text, "<name>");
        text = Address().Replace(text, "<ip>");
        return Phone().Replace(text, "<phone>");
    }

    [GeneratedRegex(@"\b(gsk_|AIza|sk-|ghp_|xox[a-z]-)[A-Za-z0-9_\-]{8,}|\b(?=[A-Za-z0-9+/_\-]*\d)(?=[A-Za-z0-9+/_\-]*[A-Za-z])[A-Za-z0-9+/_\-]{40,}={0,2}")]
    private static partial Regex ApiKey();
    [GeneratedRegex(@"([\\/]Users[\\/])[^\\/\s""']+", RegexOptions.IgnoreCase)] private static partial Regex UserFolder();
    [GeneratedRegex(@"[\w.+\-]+(@[\w\-]+(?:\.[\w\-]+)+)")] private static partial Regex Email();
    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b(?!\.\d)")] private static partial Regex Address();
    [GeneratedRegex(@"(?<![\d.])(?:\+?1[\s.\-]?)?(?:\(\d{3}\)\s?|\d{3}[\s.\-])\d{3}[\s.\-]\d{4}(?![\d.])")] private static partial Regex Phone();
}

/// <summary>A plain text log, one file a day, kept for a week. Personal details are removed before anything is written.</summary>
public static class Log
{
    static readonly Lock gate = new();
    static bool tidied;

    public static string Folder { get; set; } = Path.Combine(Store.Folder, "logs");
    static string Today => Path.Combine(Folder, $"ironkeep-{DateTime.Now:yyyy-MM-dd}.log");

    public static void Write(string area, string message)
    {
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(Folder);
                if (!tidied)
                {
                    tidied = true;
                    foreach (var old in Directory.GetFiles(Folder, "ironkeep-*.log").OrderDescending().Skip(7)) File.Delete(old);
                }
                File.AppendAllText(Today, $"{DateTime.Now:HH:mm:ss.fff} [{area}] {Redact.Clean(message)}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // logging must never break the app
    }

    public static void Error(string area, Exception e) => Write(area, $"ERROR {e}");

    public static string Tail(int lines)
    {
        try { lock (gate) return File.Exists(Today) ? string.Join(Environment.NewLine, File.ReadLines(Today).TakeLast(lines)) : "(empty)"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"(couldn't read the log: {e.Message})"; }
    }
}
