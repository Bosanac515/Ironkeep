using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Ironkeep;

public record StartupApp(string Name, string Command, string? Publisher, string? Warning, bool Enabled, bool CanChange, string SwitchKey)
{
    public string? Exe { get; init; }
    public string? About { get; init; }
    public string? Signer { get; init; }
    /// <summary>A name a person would recognize, when the entry itself has an odd one.</summary>
    public string Called { get; init; } = Name;
}

/// <summary>Apps that start when you sign in. Switches them the same way Task Manager does, without deleting anything.</summary>
public static class Startup
{
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string Switches = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    /// <summary>Swapped out by tests.</summary>
    public static Func<List<StartupApp>> List { get; set; } = Read;

    static List<StartupApp> Read()
    {
        var apps = new List<StartupApp>();
        FromRegistry(Registry.CurrentUser, Run, "Run", true);
        FromRegistry(Registry.LocalMachine, Run, "Run", false);
        FromRegistry(Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "Run32", false);
        FromFolder(Registry.CurrentUser, Environment.SpecialFolder.Startup, true);
        FromFolder(Registry.LocalMachine, Environment.SpecialFolder.CommonStartup, false);
        return [.. apps.OrderByDescending(a => a.Warning is not null).ThenByDescending(a => a.Enabled).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)];

        void FromRegistry(RegistryKey hive, string path, string kind, bool mine)
        {
            using var key = Reg.Open(hive, path);
            foreach (var name in key?.GetValueNames() ?? [])
                if (name.Length > 0 && key!.GetValue(name) is string command) Add(hive, kind, name, command, mine);
        }

        void FromFolder(RegistryKey hive, Environment.SpecialFolder folder, bool mine)
        {
            var path = Environment.GetFolderPath(folder);
            if (!Directory.Exists(path)) return;
            foreach (var file in Directory.GetFiles(path).Where(f => !Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                Add(hive, "StartupFolder", Path.GetFileName(file), file, mine);
        }

        void Add(RegistryKey hive, string kind, string name, string command, bool mine)
        {
            using var switches = Reg.Open(hive, Switches + kind);
            // An even first byte means on. No entry means it was never switched off.
            var on = switches?.GetValue(name) is not byte[] { Length: > 0 } state || state[0] % 2 == 0;
            // A shortcut is judged by where it leads.
            if (command.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && Trust.Follow(command) is { Target: { } target } link) command = $"\"{target}\" {link.Arguments}".Trim();
            var exe = Program(command);
            string? publisher = null, description = null, product = null;
            try
            {
                if (Trust.IsLocal(exe) && File.Exists(exe) && FileVersionInfo.GetVersionInfo(exe) is { } v)
                    (publisher, description, product) = (Say(v.CompanyName), Say(v.FileDescription), Say(v.ProductName));
            }
            catch (IOException) { }
            var opinion = Trust.Judge(name, exe, publisher, description);
            apps.Add(new(name, command, publisher, Suspicion(command, exe) ?? opinion.Warning, on, mine, Switches + kind)
            {
                Exe = exe, About = opinion.About, Signer = opinion.Signer,
                Called = Friendly(name, product ?? description)
            });
        }
        static string? Say(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    /// <summary>Some entries are named like "MicrosoftEdgeAutoLaunch_2F9A...". The program's own name reads better.</summary>
    public static string Friendly(string name, string? product)
    {
        if (name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return product is not null && (name.Contains('_') || name.Length > 40 || !name.Any(char.IsLower) || name.Any(char.IsDigit)) && !product.StartsWith("Microsoft® Windows", StringComparison.Ordinal) ? product : name;
    }

    /// <summary>The program at the front of a command line, or null when it can't be told.</summary>
    public static string? Program(string command)
    {
        var text = Environment.ExpandEnvironmentVariables(command).Trim();
        if (text.StartsWith('"')) return text.IndexOf('"', 1) is > 1 and var end ? text[1..end] : null;
        var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? text[..(exe + 4)] : text.Contains(' ') ? null : text;
    }

    /// <summary>Patterns real apps rarely use and malware often does. A hint to look closer, not a verdict.</summary>
    public static string? Suspicion(string command, string? exe)
    {
        bool Has(string s) => command.Contains(s, StringComparison.OrdinalIgnoreCase);
        var tool = exe is null ? "" : Path.GetFileNameWithoutExtension(exe.Replace('\\', '/')).ToLowerInvariant();
        if (tool is "powershell" or "pwsh" or "mshta" or "wscript" or "cscript" or "cmd") return $"Runs a script through {tool}. Make sure you know what added it.";
        if (tool is "rundll32" or "regsvr32" && (Has("http") || Has(@"\Temp\") || Has("javascript"))) return $"Uses {tool} in an unusual way. Make sure you know what added it.";
        if (Has(@"\Temp\") || Has(@"\Downloads\")) return "Starts from a temporary or Downloads folder, which real apps rarely do.";
        if (Trust.IsLocal(exe) && !File.Exists(exe)) return "The program it starts is gone, so this entry does nothing.";
        return null;
    }

    public static byte[]? Current(StartupApp app)
    {
        using var key = Registry.CurrentUser.OpenSubKey(app.SwitchKey);
        return key?.GetValue(app.Name) as byte[];
    }

    public static byte[] Target(bool on)
    {
        var state = new byte[12];
        state[0] = (byte)(on ? 2 : 3);
        if (!on) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(state, 4);
        return state;
    }

    public static void Write(string switchKey, string name, byte[]? state)
    {
        if (!switchKey.StartsWith(Switches, StringComparison.Ordinal)) throw new ArgumentException("Not a startup switch.", nameof(switchKey));
        using var key = Registry.CurrentUser.CreateSubKey(switchKey);
        if (state is null) key.DeleteValue(name, false);
        else key.SetValue(name, state, RegistryValueKind.Binary);
    }
}
