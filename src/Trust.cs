using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ironkeep;

/// <summary>What an app is, in plain words, and how far to trust it.</summary>
public record Opinion(string? About, string? Warning, string? Signer, bool Windows);

/// <summary>Judges programs from what's on this PC. Nothing is sent anywhere.</summary>
public static class Trust
{
    // Matched against an app's name and file name. The second text is only for apps many people end up with by accident.
    static readonly (string[] Match, string About, string? Unwanted)[] known =
    [
        (["ironkeep"], "This app. It checks new files after you close its window.", null),
        (["securityhealth"], "Shows the Windows Security shield by the clock.", null),
        (["onedrive"], "Keeps your files in sync with Microsoft's cloud storage.", null),
        (["ms-teams", "teams"], "Microsoft's chat and meetings app. It opens fine without starting early.", null),
        (["microsoftedgeautolaunch", "msedge"], "The Edge browser. It can start early so it opens faster.", null),
        (["googlechromeautolaunch", "chrome"], "The Chrome browser. It can keep running after you close it.", null),
        (["googledrive", "googledrivefs"], "Keeps your files in sync with Google Drive.", null),
        (["discord"], "Voice and text chat. It opens fine without starting early.", null),
        (["steam"], "Steam's game store and library.", null),
        (["epicgameslauncher", "epic games"], "Epic's game store and library.", null),
        (["battle.net"], "Blizzard's game launcher.", null),
        (["riotclient", "riot client"], "Launches Riot's games, such as Valorant.", null),
        (["riot vanguard", "vgtray"], "Riot's anti-cheat. Valorant won't run without it.", null),
        (["eadesktop", "ealauncher", "ea app"], "EA's game launcher.", null),
        (["upc.exe", "ubisoft connect"], "Ubisoft's game launcher.", null),
        (["galaxyclient", "gog galaxy"], "GOG's game library.", null),
        (["overwolf"], "Runs overlay apps on top of games.", null),
        (["spotify"], "Music player. It opens fine without starting early.", null),
        (["rtkaud", "realtek"], "Sound driver helper. Notices when you plug in headphones.", null),
        (["nahimic"], "Sound effects that came with your PC or motherboard.", null),
        (["nvcontainer", "nvidia", "nvbackend"], "Settings and updates for your NVIDIA graphics card.", null),
        (["radeonsoftware", "amdrsserv", "amdnoisesuppression", "amd "], "Settings for your AMD graphics card or processor.", null),
        (["igfx", "intelgraphics", "intel graphics", "gfxui"], "Settings for Intel's built-in graphics.", null),
        (["msi center", "msi.centralserver", "msicenter", "dragon center"], "MSI's app for fans, lights and performance modes.", null),
        (["steelseries"], "Settings for SteelSeries keyboards, mice and lights.", null),
        (["lghub", "logitech", "logioptions", "logi options"], "Settings for Logitech mice, keyboards and headsets.", null),
        (["razer"], "Settings for Razer devices.", null),
        (["icue", "corsair"], "Settings for Corsair fans, lights and keyboards.", null),
        (["wallpaper32", "wallpaper64", "wallpaper engine"], "Animated desktop wallpapers.", null),
        (["docker desktop"], "Runs Docker containers. It uses a lot of memory while idle.", null),
        (["ollama"], "Runs AI models on this PC.", null),
        (["keepassxc"], "Your password vault.", null),
        (["bitwarden"], "Password manager.", null),
        (["1password"], "Password manager.", null),
        (["dropbox"], "Keeps your files in sync with Dropbox.", null),
        (["adobegcinvoker", "adobearm", "adobe acrobat", "acrotray", "creative cloud"], "Adobe's updater and helper. Adobe apps still work without it.", null),
        (["ccxprocess"], "Adds templates and tips to Adobe apps. They work without it.", null),
        (["jusched"], "Looks for Java updates.", null),
        (["ituneshelper"], "Opens iTunes when you plug in an iPhone.", null),
        (["zoom"], "Video calls. It opens fine without starting early.", null),
        (["slack"], "Work chat.", null),
        (["skype"], "Microsoft's older call and chat app.", null),
        (["obs64"], "Records and streams your screen.", null),
        (["wireguard"], "VPN app.", null),
        (["tailscale"], "Private network between your own devices.", null),
        (["vmware-tray", "vmware"], "Runs virtual machines.", null),
        (["virtualbox"], "Runs virtual machines.", null),
        (["powertoys"], "Microsoft's extra tools for power users.", null),
        (["everything.exe"], "Fast file search.", null),
        (["norton", "nortonui", "nllservice"], "Norton's antivirus.", null),
        (["mcafee webadvisor"], "Rates websites in your browser.", "Often comes along with another download. Your browser already warns about dangerous sites."),
        (["mcafee security scan"], "Checks whether you have an antivirus, then suggests McAfee.", "Often comes along with another download. Windows already does this check."),
        (["mcafee"], "McAfee's antivirus.", null),
        (["avast", "avgui", "avg antivirus"], "Avast or AVG's antivirus.", null),
        (["ccleaner"], "Cleans up temporary files. The Storage page does the same job.", null),
        (["driver booster", "driverbooster", "driver easy", "drivereasy", "driverfix", "driver updater", "driverupdate", "slimware", "slimdrivers", "driver support"], "Updates drivers.", "Windows Update already brings checked drivers. Driver updaters often push paid upgrades and sometimes install the wrong driver."),
        (["pc accelerate", "reimage", "restoro", "fortect", "outbyte", "pc cleaner pro", "advanced systemcare", "mypc backup", "bytefence", "segurazo", "santivirus", "pc helpsoft", "winzip system utilities", "one system care"], "Promises to clean, repair or speed up your PC.", "Apps like this often exaggerate problems to sell you a fix."),
        (["onelaunch", "wavebrowser", "wave browser", "webcompanion", "web companion", "pc app store", "pcappstore", "clearbar", "onestart", "epibrowser", "pdfpower"], "Changes your browser, search or desktop.", "Usually installed by accident with another download. Most people remove it."),
        (["utorrent web", "utweb"], "Downloads torrents.", "Shows ads and has bundled other software before."),
    ];

    /// <summary>What's known about an app by name, or null.</summary>
    public static (string About, string? Unwanted)? Known(string name, string? exe)
    {
        var file = exe is null ? "" : Path.GetFileName(exe);
        foreach (var k in known)
            if (k.Match.Any(m => name.Contains(m, StringComparison.OrdinalIgnoreCase) || file.Contains(m, StringComparison.OrdinalIgnoreCase))) return (k.About, k.Unwanted);
        return null;
    }

    static readonly string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    static readonly string[] installed = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];

    /// <summary>Only files on this PC's own drives. Opening a path on another computer would send it your Windows sign-in.</summary>
    public static bool IsLocal(string? path) => path is { Length: >= 3 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/' && !path.Contains('\0');

    public static Opinion Judge(string name, string? exe, string? publisher, string? description)
    {
        var known = Known(name, exe);
        // Only an administrator can put files in these folders, so what's there is what Windows or an installer put there.
        var inWindows = exe is not null && windows.Length > 0 && Disk.Inside(exe, windows) && !Disk.Inside(exe, Path.Combine(windows, "Temp"));
        var there = IsLocal(exe) && File.Exists(exe);
        var signer = there && !inWindows ? Signer(exe!) : null;
        var warning = known?.Unwanted;
        if (warning is null && there && !inWindows && signer is null && !installed.Any(p => p.Length > 0 && Disk.Inside(exe!, p)))
            warning = "Nobody has signed this app, so Windows can't confirm who made it. Fine if it's yours or you know where it came from.";
        var about = known?.About ?? (inWindows ? "Part of Windows." : Sentence(description) is { } d && !d.StartsWith(name, StringComparison.OrdinalIgnoreCase) ? d : publisher is not null ? $"Made by {publisher}." : null);
        return new(about, warning, inWindows ? "Microsoft Windows" : signer, inWindows);
    }

    /// <summary>What a program calls itself, or its file name.</summary>
    public static string NameOf(string path)
    {
        try { if (IsLocal(path) && File.Exists(path) && System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() is { Length: > 1 and < 50 } says) return says; } catch (IOException) { }
        return Path.GetFileNameWithoutExtension(path);
    }

    static string? Sentence(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim().TrimEnd('.') + ".";

    /// <summary>The name on a file's signature, only if Windows says the signature is valid and the file wasn't altered.</summary>
    public static string? Signer(string path)
    {
        if (!Verified(path)) return null;
        try
        {
#pragma warning disable SYSLIB0057 // .NET has no newer way to read the certificate out of a signed program
            using var plain = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            using var certificate = new X509Certificate2(plain);
            return certificate.GetNameInfo(X509NameType.SimpleName, false) is { Length: > 0 } name ? name : null;
        }
        catch (Exception e) when (e is CryptographicException or IOException) { return null; }
    }

    static bool Verified(string path)
    {
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            // No windows, and nothing is downloaded to check it.
            var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), Ui = 2, Choice = 1, File = pointer, State = 1, Flags = 0x1000 };
            var result = WinVerifyTrust(new(-1), ref action, ref data);
            data.State = 2;
            _ = WinVerifyTrust(new(-1), ref action, ref data);
            return result == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
        finally { Marshal.DestroyStructure<TrustFile>(pointer); Marshal.FreeHGlobal(pointer); }
    }

    /// <summary>Where a shortcut really leads.</summary>
    public static (string? Target, string Arguments) Follow(string shortcut)
    {
        try
        {
            var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
            var link = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [shortcut])!;
            string? Read(string what) => link.GetType().InvokeMember(what, BindingFlags.GetProperty, null, link, null) as string;
            return (Read("TargetPath") is { Length: > 0 } target ? target : null, Read("Arguments") ?? "");
        }
        catch (Exception e) when (e is COMException or TargetInvocationException or NotImplementedException) { return (null, ""); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TrustFile { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr Handle, KnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    struct TrustData { public uint Size; public IntPtr Policy, Client; public uint Ui, Revocation, Choice; public IntPtr File; public uint State; public IntPtr StateData, Url; public uint Flags, Context; public IntPtr Settings; }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
}
