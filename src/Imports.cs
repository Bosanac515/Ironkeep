using System.IO;

namespace Ironkeep;

/// <summary>How to get passwords out of another app, and a look at the exported file before it's used.</summary>
public record ImportSource(string Name, string Export, string Import);

public static class Imports
{
    const string Csv = "In KeePassXC choose Database, Import, then Comma-separated values, and pick the file.";

    public static readonly ImportSource[] All =
    [
        new("Chrome, Edge or Brave", "In the browser open Settings, Passwords (Edge calls it Wallet), and choose Export passwords.", Csv),
        new("Firefox", "Open Passwords from the menu, then the three dots, and choose Export passwords.", Csv),
        new("Bitwarden", "In the Bitwarden app choose File, Export vault. Pick the password-protected JSON format if it's offered.", "In KeePassXC choose Database, Import, then Bitwarden, and pick the file."),
        new("1Password", "In the 1Password app choose File, Export, and save a 1PUX file.", "In KeePassXC choose Database, Import, then 1Password Export, and pick the file."),
        new("Proton Pass", "In Proton Pass open Settings, Export, and choose JSON.", "In KeePassXC choose Database, Import, then Proton Pass, and pick the file."),
        new("Norton or another app", "Look for Export in its settings and save a CSV file.", Csv),
    ];

    /// <summary>Counts what's inside without keeping any of it, and says where the file is a risk.</summary>
    public static (string? Problem, int Count, List<string> Warnings) Look(string path, string? cloudFolder)
    {
        var warnings = new List<string>();
        try
        {
            var size = new FileInfo(path).Length;
            if (size == 0) return ("That file is empty. Export it again.", 0, warnings);
            if (size > 200 << 20) return ("That file is far too big to be a password export.", 0, warnings);
            if (cloudFolder is { Length: > 0 } && Disk.Inside(path, cloudFolder)) warnings.Add("It's in OneDrive, so a copy may already be online. After you import it, also empty the OneDrive recycle bin.");
            if (!Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase)) return (null, 0, warnings);
            using var reader = new StreamReader(path);
            var header = reader.ReadLine() ?? "";
            if (!header.Contains("pass", StringComparison.OrdinalIgnoreCase)) return ("That doesn't look like a password export. Its first line should name a password column.", 0, warnings);
            return (null, Rows(reader), warnings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ("Ironkeep can't read that file. Close it in any other app and try again.", 0, warnings); }
    }

    // A quoted note can span several lines, so count line ends outside quotes.
    static int Rows(TextReader reader)
    {
        int rows = 0, c;
        bool quoted = false, any = false;
        while ((c = reader.Read()) >= 0)
        {
            if (c == '"') quoted = !quoted;
            if (c == '\n' && !quoted) { if (any) rows++; any = false; }
            else if (c is not '\r' and not '\n') any = true;
        }
        return any ? rows + 1 : rows;
    }
}

/// <summary>Reads a WireGuard file for problems before it's trusted. Never logs or shows its keys.</summary>
public static class Tunnel
{
    /// <summary>The name of the WireGuard connection that's on right now, or null.</summary>
    public static string? On()
    {
        try { return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) && n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)?.Name; }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return null; }
    }

    public static (string? Problem, List<Finding> Findings) Look(string text)
    {
        var values = text.Split('\n').Select(l => l.Split('#')[0].Trim()).Where(l => l.Contains('=')).Select(l => (Name: l[..l.IndexOf('=')].Trim().ToLowerInvariant(), Value: l[(l.IndexOf('=') + 1)..].Trim())).ToList();
        string? One(string name) => values.FirstOrDefault(v => v.Name == name).Value;
        bool Key(string? v) => v is { Length: 44 } && Convert.TryFromBase64String(v, new byte[33], out var n) && n == 32;

        if (!text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase) || !text.Contains("[Peer]", StringComparison.OrdinalIgnoreCase)) return ("That isn't a WireGuard file. It needs an [Interface] and a [Peer] part.", []);
        if (!Key(One("privatekey"))) return ("The private key is missing or damaged. Download the file again from your VPN.", []);
        if (!Key(One("publickey"))) return ("The server's key is missing or damaged. Download the file again from your VPN.", []);
        if (One("endpoint") is not { Length: > 0 } endpoint) return ("The file doesn't say which server to use.", []);

        var found = new List<Finding>();
        // These run programs, with full rights, whenever the tunnel starts. A VPN file rarely needs them.
        if (values.Where(v => v.Name is "preup" or "postup" or "predown" or "postdown").Select(v => v.Value).ToList() is { Count: > 0 } scripts)
            found.Add(new(Status.Problem, "This file wants to run commands on your PC", $"It would run: {scripts[0][..Math.Min(scripts[0].Length, 160)]}. Don't use it unless you wrote it yourself."));
        var routes = string.Join(',', values.Where(v => v.Name == "allowedips").Select(v => v.Value)).Replace(" ", "");
        var all4 = routes.Contains("0.0.0.0/0") || routes.Contains("0.0.0.0/1") && routes.Contains("128.0.0.0/1");
        var all6 = routes.Contains("::/0") || routes.Contains("::/1") && routes.Contains("8000::/1");
        found.Add(all4 && all6 ? new(Status.Good, "Everything goes through the VPN", "Websites and your internet provider can't see your real address or traffic.")
            : all4 ? new(Status.Attention, "Newer IPv6 traffic skips the VPN", "Some sites could still see your real address. Ask your VPN for a file that covers ::/0 too.")
            : new(Status.Info, "Only some traffic uses the VPN", "That's normal for reaching a home or work network. It won't hide your browsing."));
        if (all4) found.Add(One("dns") is { Length: > 0 }
            ? new(Status.Good, "Website lookups go through the VPN", "Your internet provider can't see which sites you look up.")
            : new(Status.Attention, "No DNS server is set", "Your internet provider may still see which sites you look up."));
        found.Add(new(Status.Info, $"Server: {endpoint}", "Check that this belongs to the VPN you signed up for."));
        return (null, found);
    }
}
