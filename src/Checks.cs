using System.Collections;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace Ironkeep;

public record Check(string Name, string OpenLabel, string OpenUri, Func<CancellationToken, Report> Run);

/// <summary>
/// Asks Windows how things stand. Everything here reads. Nothing writes, needs admin rights or uses the network.
/// Interpretation lives in Verdicts.cs.
/// </summary>
public static class Checks
{
    public static readonly Check[] All =
    [
        new("Antivirus", "Open Windows Security", "windowsdefender://threat", _ => Antivirus()),
        new("Firewall", "Open firewall settings", "windowsdefender://network", _ => Firewall()),
        new("Privacy", "Open privacy settings", "ms-settings:privacy", _ => PrivacySettings()),
        new("Storage", "Open storage settings", "ms-settings:storagesense", Storage),
        new("Updates", "Open Windows Update", "ms-settings:windowsupdate", _ => Updates()),
        new("Startup", "Open startup settings", "ms-settings:startupapps", _ => Verdicts.Startup(Ironkeep.Startup.List())),
        new("Passwords", "Open sign-in settings", "ms-settings:signinoptions", _ => Passwords()),
        new("Backup", "Open Windows backup", "ms-settings:backup", _ => Verdicts.Backup(Store.Settings.BackupTo is not null, Store.Settings.LastBackup, Store.Settings.LastRestoreTest, DateTime.Now)),
    ];

    /// <summary>Every antivirus that has told Windows it's here, whoever made it. Swapped out by tests.</summary>
    public static Func<List<SecurityProduct>> Antiviruses { get; set; } = () => Try(() => Products("AntiVirusProduct")) ?? [];

    static Report Passwords()
    {
        var exe = Tools.KeePassXC;
        return Verdicts.Passwords(exe is not null, exe is null ? null : Tools.VersionOf(exe), Store.Settings.VaultPath is not null, Store.Settings.VaultPath is { } v && File.Exists(v));
    }

    static Report Antivirus()
    {
        var products = Antiviruses();
        Log.Write("check", $"antivirus: {string.Join(", ", products.Select(p => $"{p.RawName}=0x{p.State:X}"))}");
        return Verdicts.Antivirus(products, Defender(), Store.Settings.Trusted.Count);
    }

    public static Func<DefenderInfo?> Defender { get; set; } = () => Try(() => Wmi(@"root\Microsoft\Windows\Defender", "SELECT * FROM MSFT_MpComputerStatus", o => new DefenderInfo(
            Flag(o, "RealTimeProtectionEnabled"), Flag(o, "IsTamperProtected"), Number(o, "AntivirusSignatureAge"),
            Number(o, "QuickScanAge"), Number(o, "FullScanAge"), Number(o, "ComputerState"))).FirstOrDefault());

    static Report Firewall() => Verdicts.Firewall(FirewallProfiles(), Try(() => Products("FirewallProduct")) ?? []);

    /// <summary>Why blocking an app wouldn't work right now, or null when it does. Swapped out by tests.</summary>
    public static Func<string?> Idle { get; set; } = () => Verdicts.Idle(Try(FirewallProfiles) ?? [], Try(() => Products("FirewallProduct")) ?? []);

    public static List<FirewallProfile> FirewallProfiles()
    {
        var policy = Create("HNetCfg.FwPolicy2");
        var inUse = Number(policy, "CurrentProfileTypes");
        FirewallProfile Profile(string network, int id) => new(network, (inUse & id) != 0,
            Convert.ToBoolean(Get(policy, "FirewallEnabled", id)), Convert.ToInt32(Get(policy, "DefaultInboundAction", id)) == 1);
        return [Profile("public", 4), Profile("private", 2), Profile("work", 1)];
    }

    /// <summary>Devices Windows says aren't working. Code 45 is just "not plugged in right now".</summary>
    public static List<Finding> ProblemDevices() => Wmi(@"root\cimv2",
        "SELECT Name, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0 AND ConfigManagerErrorCode <> 45",
        o => Verdicts.Device(Text(o, "Name"), Number(o, "ConfigManagerErrorCode")));

    /// <summary>Swapped out by tests.</summary>
    public static Func<List<PendingUpdate>> Pending { get; set; } = () => Waiting();

    static Report PrivacySettings() =>
        Verdicts.Privacy(Privacy.All.Where(s => s.Id != Privacy.Diagnostics).Select(s => new PrivacySetting(s.Title, s.Detail, s.Sharing)));

    static Report Storage(CancellationToken stop)
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory);
        var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady && !Keybase.Owns(d.Name))
            .OrderByDescending(d => d.Name == system)
            .Select(d => new Drive(d.Name.TrimEnd('\\'), d.TotalSize, d.AvailableFreeSpace)).ToList();
        var disks = Try(() => Wmi(@"root\Microsoft\Windows\Storage", "SELECT FriendlyName, HealthStatus FROM MSFT_PhysicalDisk",
            o => new DriveHealth(Text(o, "FriendlyName"), Number(o, "HealthStatus")))) ?? [];

        return Verdicts.Storage(drives, disks, FolderSize(Path.GetTempPath(), stop), BinSize());
    }

    public static long? BinSize()
    {
        var bin = new RecycleBinInfo { Size = Marshal.SizeOf<RecycleBinInfo>() };
        return SHQueryRecycleBin(null, ref bin) == 0 ? bin.Bytes : null;
    }

    static long? FolderSize(string path, CancellationToken stop)
    {
        // ReparsePoint is skipped so a link inside the folder can't lead the scan somewhere else.
        var everything = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", everything))
            {
                stop.ThrowIfCancellationRequested();
                total += file.Length;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return total;
    }

    // Asking takes many seconds, and several pages want the same answer. One asks, the others wait for it.
    static readonly Lock asking = new();
    static (DateTime When, List<PendingUpdate> Found)? answer;
    /// <summary>For after an update, or when you ask for a new check yourself.</summary>
    public static void AskAgain() { lock (asking) answer = null; }

    static List<PendingUpdate> Waiting()
    {
        lock (asking)
        {
            if (answer is not { } a || DateTime.UtcNow - a.When > TimeSpan.FromMinutes(5)) answer = a = (DateTime.UtcNow, Search());
            return a.Found;
        }
    }

    static List<PendingUpdate> Search()
    {
        var searcher = Call(Create("Microsoft.Update.Session"), "CreateUpdateSearcher")!;
        // Use the result of Windows' own last check instead of going online.
        searcher.GetType().InvokeMember("Online", BindingFlags.SetProperty, null, searcher, [false]);
        var found = Get(Call(searcher, "Search", "IsInstalled=0 and IsHidden=0")!, "Updates")!;
        return Each(found, u => { var driver = Number(u, "Type") == 2; return new PendingUpdate(Text(u, "Title"), Flag(u, "BrowseOnly"), driver) { Id = Try(() => Get(Get(u, "Identity")!, "UpdateID") as string), Kind = driver ? Try(() => Get(u, "DriverClass") as string) : null, Model = driver ? Try(() => Get(u, "DriverModel") as string) : null }; });
    }

    public static bool RestartWaiting() => Flag(Create("Microsoft.Update.SystemInfo"), "RebootRequired");

    static Report Updates()
    {
        var pending = Waiting();
        var restart = RestartWaiting();
        var last = Get(Get(Create("Microsoft.Update.AutoUpdate"), "Results")!, "LastSearchSuccessDate") as DateTime?;
        return Verdicts.Updates(pending, restart, last, DateTime.UtcNow, Environment.OSVersion.Version.Build);
    }

    static List<SecurityProduct> Products(string kind) =>
        Wmi(@"root\SecurityCenter2", $"SELECT * FROM {kind}", o => new SecurityProduct(Text(o, "displayName"), Number(o, "productState")) { Path = Get(o, "pathToSignedProductExe") as string });

    // Windows' scripting objects, called by name so the app needs no extra packages.

    public static List<T> Wmi<T>(string scope, string query, Func<object, T> map) =>
        Each(Call(Call(Create("WbemScripting.SWbemLocator"), "ConnectServer", ".", scope)!, "ExecQuery", query)!, map);

    // Windows can hand back an empty entry, as Defender does when another antivirus replaced it. OfType leaves those out.
    public static List<T> Each<T>(object collection, Func<object, T> map) => ((IEnumerable)collection).OfType<object>().Select(map).ToList();

    public static object Create(string progId) => Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;

    public static object? Get(object o, string name, params object[] args) => o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, args);

    public static object? Call(object o, string name, params object[] args) => o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args);

    public static string Text(object o, string name) => Get(o, name) as string ?? "Unnamed";

    public static bool Flag(object o, string name) => Convert.ToBoolean(Get(o, name));

    // WMI hands "never" back as 4294967295 or -1 depending on the property. Both become -1.
    public static long Long(object o, string name) => Convert.ToInt64(Get(o, name));
    public static int Number(object o, string name) => unchecked((int)Convert.ToInt64(Get(o, name)));

    /// <summary>For sources that may be missing on a healthy PC, such as Defender when another antivirus replaced it.</summary>
    public static T? Try<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception e) when (e is COMException or TargetInvocationException or UnauthorizedAccessException or SecurityException or InvalidCastException or NotImplementedException) { Log.Error("check", e); return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RecycleBinInfo { public int Size; public long Bytes; public long Items; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHQueryRecycleBin(string? root, ref RecycleBinInfo info);
}

/// <summary>Reads the registry. Windows keeps some settings for admins, and which ones changes between versions. Those count as not set, so one of them can't stop a whole page.</summary>
public static class Reg
{
    public static object? Get(string key, string name) => Checks.Try(() => Registry.GetValue(key, name, null));
    public static RegistryKey? Open(RegistryKey hive, string path) => Checks.Try(() => hive.OpenSubKey(path));
}
