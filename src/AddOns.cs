namespace Ironkeep;

/// <summary>Something free for a job Ironkeep doesn't do itself. Site is its own official page, Id its name in Windows' app catalog.</summary>
public record AddOn(string Group, string Name, string Picture, string Does, string Catch, string Site, string? Id = null)
{
    public bool IsIn(IEnumerable<InstalledApp> apps) => Id is not null && apps.Any(a => a.Name.Equals(Name, StringComparison.OrdinalIgnoreCase) || a.Name.StartsWith(Name + " ", StringComparison.OrdinalIgnoreCase));
}

public static class AddOns
{
    public static IReadOnlyList<AddOn> All { get; } =
    [
        new("Online space", "Keybase", "disk", "250 GB of free online space that shows up as a drive on this PC. Your private files are encrypted before they leave, and Ironkeep can back up to it.",
            "You need an account, and Zoom owns the company. Make a paper key when you sign up: if you lose that and all your devices, nobody can get your files back. Free services can end, so use it as a second copy, not your only one.", "https://keybase.io/download", "Keybase.Keybase"),
        new("Online space", "Cryptomator", "key", "Locks a folder before OneDrive, Google Drive or Dropbox uploads it, so they only hold scrambled files. Open source.",
            "If you forget its password, the files are gone.", "https://cryptomator.org/", "Cryptomator.Cryptomator"),
        new("Browsing and accounts", "Brave", "globe", "A browser that blocks ads and trackers from the start, and has private windows.",
            "It also comes with crypto rewards and an AI helper. You can turn both off in its settings.", "https://brave.com/", "Brave.Brave"),
        new("Browsing and accounts", "uBlock Origin", "wall", "Blocks ads and trackers in the browser you already use. Firefox and Brave run the full version. Chrome only gets a smaller one, called Lite.",
            "Start from this page. Some copies with a similar name aren't the real one.", "https://github.com/gorhill/uBlock"),
        new("Browsing and accounts", "Have I Been Pwned", "flag", "Emails you when your address turns up in a data breach.",
            "It can't see every leak. When it names a site, change that password there and anywhere else you used it.", "https://haveibeenpwned.com/NotifyMe"),
        new("Second opinions", "Malwarebytes", "shield", "A second malware scanner beside Defender. Scanning and removing what it finds is free.",
            "It starts with a free 14-day trial of the paid version. When that ends, it stops guarding your PC and only scans when you ask, unless you pay. During the trial it can take over from Defender, and then Ironkeep's own virus checks stop working. To keep both, turn off \"Always register Malwarebytes in the Windows Security Center\" in its settings.", "https://www.malwarebytes.com/", "Malwarebytes.Malwarebytes"),
        new("Second opinions", "AdwCleaner", "broom", "Malwarebytes' free check for adware and browser hijackers. You run it when you want one, beside Defender.",
            "It lists what it found first. Read the list before you let it remove anything.", "https://www.malwarebytes.com/adwcleaner"),
        new("Second opinions", "Autoruns", "windows", "Microsoft's own list of everything that can start by itself, far more than the Startup page shows.",
            "It's made for experts. Look an entry up before you turn it off.", "https://learn.microsoft.com/sysinternals/downloads/autoruns"),
    ];
}

public class AddOnsPage() : Page("Add-ons", "M8,3 h4 v3 h4 v4 h-1.5 a1.8,1.8 0 0 0 0,3.6 H16 V17 H4 V6 h4 Z", "Free extras for things Ironkeep doesn't do itself. Nothing is installed until you choose it.")
{
    protected override Task LoadAsync() => AgainAsync();

    protected override async Task AgainAsync()
    {
        var apps = await Task.Run(Installed.List);
        Groups.Clear();
        foreach (var kind in AddOns.All.GroupBy(a => a.Group))
            Groups.Add(new Group(kind.Key).With([.. kind.Select(a =>
            {
                var here = a.IsIn(apps);
                List<Press> buttons = [];
                if (here && a.Id == Keybase.Id) buttons.Add(new("Back up to it", async () =>
                {
                    if (await Task.Run(Keybase.Mine) is null) await Host.Tell("Keybase's drive isn't there yet", "Open Keybase and sign in. In its Files settings, turn on showing your files in Explorer. Then try again.");
                    else Host.Go("Backup");
                }, true));
                if (!here && a.Id is { } id) buttons.Add(new("Install", async () => { if (await Actions.InstallAsync(a.Name, id, a.Catch)) await AgainAsync(); }, true));
                buttons.Add(new("Website", () => Host.Open(a.Site)));
                var item = new Item(a.Name, $"{a.Does}\nGood to know: {a.Catch}", Status.Info, [.. buttons]).WithPicture(a.Picture);
                return here ? item.WithPill("Installed", Status.Good) : item;
            })]));
    }
}
