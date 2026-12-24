using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Ironkeep;

/// <summary>A file that was deleted, as Windows' own change log remembers it. Folder is null when the folder is gone too.</summary>
public record DeletedFile(string Name, string? Folder, DateTime When);

/// <summary>
/// Finds the names of files that were deleted for good. Windows logs every change on a drive, but only until the log is full,
/// so how far back it goes depends on how busy the PC is. The log holds names and dates, never contents.
/// </summary>
public static class Deleted
{
    /// <summary>One line: the name, when, and the number of the folder it was in. Reads by what the parts look like, because their titles change with Windows' language.</summary>
    public static (string Name, DateTime When, ulong Folder, bool IsFolder)? Line(string text)
    {
        var parts = Split(text);
        if (parts.Count < 8 || !parts[0].All(char.IsAsciiDigit) || parts[1].Length == 0) return null;
        var reason = parts.FindIndex(p => p.StartsWith("0x", StringComparison.Ordinal) && p.Length == 10);
        if (reason < 0 || reason + 1 >= parts.Count || !Date(parts[reason + 1], out var when)) return null;
        var kind = parts.Skip(reason + 2).FirstOrDefault(p => p.StartsWith("0x", StringComparison.Ordinal) && p.Length == 10);
        var ids = parts.Skip(reason + 2).Where(p => p.Length >= 16 && p.Replace("0x", "", StringComparison.Ordinal).All(char.IsAsciiHexDigit)).ToList();
        ulong.TryParse(ids.ElementAtOrDefault(1) is { } id ? id[^16..] : "", NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var folder);
        return (parts[1], when, folder, kind is not null && uint.TryParse(kind[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flags) && (flags & 0x10) != 0);
    }

    static bool Date(string text, out DateTime when) => DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out when) || DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out when);

    static List<string> Split(string line)
    {
        var parts = new List<string>();
        var now = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
            if (line[i] == '"') { if (quoted && i + 1 < line.Length && line[i + 1] == '"') { now.Append('"'); i++; } else quoted = !quoted; }
            else if (line[i] == ',' && !quoted) { parts.Add(now.ToString().Trim()); now.Clear(); }
            else now.Append(line[i]);
        parts.Add(now.ToString().Trim());
        return parts;
    }

    // Apps make and delete thousands of these a day.
    static readonly HashSet<string> noise = new([".tmp", ".temp", ".log", ".lock", ".etl", ".pf", ".dat", ".db-wal", ".db-shm", ".db-journal", ".sqlite-wal", ".sqlite-shm", ".ldb", ".crdownload", ".part", ".partial", ".cache", ".bak~", ".regtrans-ms", ".blf", ".ses", ".lnk"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Turns the log into files you'd recognize, newest first: nothing from Windows or apps, and each name once.</summary>
    public static (List<DeletedFile> Files, DateTime? Since) Read(IEnumerable<string> lines, Func<ulong, string?> folderOf)
    {
        DateTime? since = null;
        var found = new List<DeletedFile>();
        var folders = new Dictionary<ulong, string?>();
        foreach (var raw in lines)
        {
            var first = raw.StartsWith("first ", StringComparison.Ordinal);
            if (Line(first ? raw[6..] : raw) is not var (name, when, id, isFolder)) continue;
            if (first) { since = when; continue; }
            if (since is null || when < since) since = when;
            if (isFolder || name.StartsWith('~') || name.StartsWith('$') || noise.Contains(Path.GetExtension(name))) continue;
            if (!folders.TryGetValue(id, out var folder)) folders[id] = folder = id == 0 ? null : folderOf(id);
            if (folder is not null && (folder != Path.GetPathRoot(folder) && Disk.IsProtected(Path.Combine(folder, name)) || folder.Split('\\').Any(p => p.StartsWith('.') || p is "node_modules" or "AppData"))) continue;
            if (folder is not null && File.Exists(Path.Combine(folder, name))) continue; // deleted and written again, the way many apps save
            found.Add(new(name, folder, when));
        }
        return ([.. found.OrderByDescending(f => f.When).DistinctBy(f => (f.Name.ToUpperInvariant(), f.Folder?.ToUpperInvariant()))], since);
    }

    /// <summary>Asks Windows for the log through one admin prompt. Null when you said no.</summary>
    public static async Task<(List<DeletedFile> Files, DateTime? Since)?> AskAsync(string drive)
    {
        var name = Guid.NewGuid().ToString("N");
        // Only this account and administrators may write to it, and it only ever holds file names.
        await using var pipe = new NamedPipeServerStream($"ironkeep-{name}", PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var lines = new List<string>();
        async Task ListenAsync()
        {
            await pipe.WaitForConnectionAsync(stop.Token);
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(stop.Token) is { } line && lines.Count < 100_000) if (line.Length < 2000) lines.Add(line);
        }
        var listening = Task.Run(ListenAsync); // away from the window, which would otherwise handle every single line
        var code = await Admin.DeletedNamesAsync(drive, name);
        if (code is not 0) await stop.CancelAsync();
        try { await listening.WaitAsync(TimeSpan.FromSeconds(20)); } catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException) { if (code == 0) Log.Error("deleted", e); }
        if (code is null) return null;
        if (code != 0) throw new BackupException("Windows couldn't read its log of deleted files. The drive may not keep one, which is normal for USB sticks.");
        return await Task.Run(() => { using var hint = Open(drive + "\\"); return Read(lines, id => hint is null ? null : FolderOf(hint, id)); });
    }

    // From a folder's number back to its path. This only works for folders you're allowed to see.
    static SafeFileHandle? Open(string root) { var h = CreateFile(root, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero); if (!h.IsInvalid) return h; h.Dispose(); return null; }
    static string? FolderOf(SafeFileHandle hint, ulong id)
    {
        var what = new FileId { Size = (uint)Marshal.SizeOf<FileId>(), Kind = 0, Id = id };
        using var h = OpenFileById(hint, ref what, 0x80, 7, IntPtr.Zero, 0x02000000);
        if (h.IsInvalid) return null;
        var path = new char[1024];
        var n = GetFinalPathNameByHandle(h, path, (uint)path.Length, 0);
        return n is > 4 and < 1024 && new string(path, 0, (int)n) is var full && full.StartsWith(@"\\?\", StringComparison.Ordinal) && Trust.IsLocal(full[4..]) ? full[4..] : null;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)] struct FileId { [FieldOffset(0)] public uint Size; [FieldOffset(4)] public int Kind; [FieldOffset(8)] public ulong Id; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint how, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern SafeFileHandle OpenFileById(SafeFileHandle hint, ref FileId id, uint access, uint share, IntPtr security, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")][DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint size, uint flags);
}
