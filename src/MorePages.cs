using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace Ironkeep;

public class SecurityPage : Page
{
    readonly Group who = new("Your antivirus", "Any antivirus that registers with Windows shows up here, whoever makes it."), threats = new("Threats"),
        scans = new("Scans", "All of these use Microsoft Defender. Windows asks for permission, then shows the progress."),
        options = new("Stronger protection", "Built into Windows, and mostly off until you ask for it. Tick what you want to change."),
        strangers = new("Stopped and allowed apps", "What your protections stopped, and what you let through. Defender still checks allowed apps for malware."),
        locks = new("Windows' own locks", "Protection that sits underneath everything else.") { Folds = true, Open = false };

    public SecurityPage() : base("Security", "M10,1.8 L17,4.5 V9.5 C17,13.8 14,17 10,18.4 C6,17 3,13.8 3,9.5 V4.5 Z M7,9.8 L9.2,12 L13.2,7.6", "See what's guarding this PC, scan it, and deal with anything that was found.") =>
        Basket = new("option ticked", "options ticked", "You can undo it in History", "Review and apply", ApplyAsync, ClearPicks);

    protected override Task LoadAsync()
    {
        Top.Add(new("Quick scan", () => ThenLookAsync(() => Actions.ScanAsync(false)), true));
        Top.Add(new("Open Windows Security", () => Host.Open("windowsdefender://threat")));
        foreach (var g in new[] { who, threats, scans, options, locks }) Groups.Add(g);
        who.With(new Item("Asking Windows").Wait());
        return AgainAsync();
    }

    async Task ThenLookAsync(Func<Task> run) { await run(); await AgainAsync(); }

    protected override async Task AgainAsync()
    {
        var (products, defender, settings, found, under, stopped) = await Task.Run(() => (Checks.Antiviruses(), Checks.Defender(), Defense.Read(), Defense.Threats(), Defense.Locks(), Defense.Stopped()));
        var inCharge = defender is { RealTime: true };

        who.With([.. products.OrderByDescending(p => p.On).Select(object (p) => Product(p, inCharge))]);
        if (products.Count == 0) who.Items.Add(inCharge ? new Item("Microsoft Defender", "Free, built into Windows, and updated every day.").WithPicture("shield").WithPill("On", Status.Good) : new Item("Windows didn't say", "Open Windows Security to see what's protecting this PC.", Status.Unknown));

        Item Scan(string title, string about, string drawing, int? age, Func<Task> run) => new Item(title, about, Status.Info, new Press("Start", () => ThenLookAsync(run))) { Tags = age is { } d ? [d is < 0 or >= 65535 ? "Never run" : d == 0 ? "Last run today" : $"Last run {Count(d, "day", "days")} ago"] : [] }.WithPicture(drawing);
        scans.With(
            Scan("Quick scan", "Checks the places malware usually hides. A few minutes. Good for once a week.", "shield", defender?.QuickScanAgeDays, () => Actions.ScanAsync(false)),
            Scan("Full scan", "Checks every file on every drive. A few hours, and you can keep working. Good after removing an old antivirus.", "disk", defender?.FullScanAgeDays, () => Actions.ScanAsync(true)),
            Scan("One folder or drive", "Checks only what you choose, such as a download or a USB stick.", "folder", null, async () => { if (Host.PickFolder("Choose what to scan") is { } f) await Actions.ScanFolderAsync(f); }),
            Scan("Offline scan", "Restarts your PC and checks it before Windows loads. About 15 minutes. Use it when something keeps coming back.", "chip", null, Actions.OfflineScanAsync),
            new Item("Update Defender's malware list", defender is null ? "Windows does this by itself every day." : $"Windows does this by itself every day. {(defender.DefinitionAgeDays is < 0 or >= 65535 ? "It has never been updated." : defender.DefinitionAgeDays == 0 ? "Updated today." : $"Last updated {Count(defender.DefinitionAgeDays, "day", "days")} ago.")}", Status.Info, new Press("Update now", async () =>
            {
                switch (await Admin.UpdateDefenderAsync()) { case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); break; case 0: Host.Notify("Defender's list is up to date"); break; case var code: await Host.Tell("The update didn't finish", $"Defender ended with code {code}. Check your internet connection, then try again."); break; }
                await AgainAsync();
            })).WithPicture("globe"));

        Threats(found);

        options.With(settings is null
            ? [new Item("Defender isn't in charge right now", "These options come back when Microsoft Defender is your antivirus.", Status.Unknown)]
            : [.. Defense.Switches.Select(object (s) =>
            {
                var on = s.IsOn(settings.GetValueOrDefault(s.Id));
                return Pickable(new Item(s.Title, s.Detail) { Of = (s, !on), Change = on ? "On → Off" : "Off → On" }.WithPill(on ? "On" : "Off", on ? Status.Good : Status.Info));
            })]);
        Strangers(settings is not null && Defense.Switches.Any(s => s.Id is Defense.Unfamiliar or "ransomware" && s.IsOn(settings.GetValueOrDefault(s.Id))), stopped);
        locks.With([.. under.Select(object (l) => new Item(l.Title, l.Detail, Status.Info, new Press("Open", () => Host.Open(l.Page))).WithPill(l.On switch { true => "On", false => "Off", _ => "Not reported" }, l.On switch { true => Status.Good, false => Status.Attention, _ => Status.Unknown }))]);
        Recount();
    }

    /// <summary>Lists the apps a new protection may stop, has Defender check each one while you look, and returns the ones you ticked. Null means you canceled.</summary>
    static async Task<List<string>?> ExceptAsync(bool blocks, bool saves)
    {
        Host.Notify("Looking for apps this could affect");
        var apps = await Task.Run(() => Defense.MayStop(saves));
        var already = Store.Settings.Allowed.Concat(Store.Settings.AllowedSaving).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lines = apps.Select(a => new Item(Trust.NameOf(a.Path), a.Path) { Of = a.Path, OnPick = () => { }, Picked = already.Contains(a.Path), Tags = [a.Signer is { } s ? $"Signed by {s}" : "Not signed"] }.WithPicture("app", a.Path).WithPill("Waiting", Status.Unknown)).ToList();
        if (lines.Count == 0) return [];
        var clean = 0;
        var top = new Item("Checking with Defender", $"0 of {lines.Count}", Status.Info, new Press("Tick all clean ones", () => { foreach (var l in lines.Where(l => l.PillStatus == Status.Good)) l.Picked = true; }));
        async Task CheckAsync(CancellationToken stop)
        {
            try
            {
                top.Work($"0 of {lines.Count} apps", 0);
                foreach (var (l, i) in lines.Select((l, i) => (l, i)))
                {
                    stop.ThrowIfCancellationRequested();
                    l.WithPill("Checking", Status.Unknown);
                    var scan = await Guard.ScanAsync((string)l.Of!, stop);
                    if (scan.Threat is { } t) { (l.Picked, l.Locked, l.Detail) = (false, true, $"{l.Of}\nDefender says this is {t}. Remove it on the Security page."); l.WithPill("Threat", Status.Problem); }
                    else l.WithPill(scan.Clean ? "Nothing found" : "Not checked", scan.Clean ? Status.Good : Status.Unknown);
                    if (scan.Clean) clean++;
                    top.Work($"{i + 1} of {lines.Count} apps", (i + 1.0) / lines.Count);
                }
                (top.Title, top.Detail) = ("Finished checking", $"Defender found nothing in {clean} of {lines.Count}.");
            }
            catch (OperationCanceledException) { foreach (var l in lines.Where(l => l.PillStatus == Status.Unknown)) l.WithPill("Not checked", Status.Unknown); (top.Title, top.Detail) = ("Stopped checking", "Only allow apps you know."); throw; }
            finally { var said = top.Detail; top.Finish(); top.Detail = said; }
        }
        var why = blocks && saves ? "Unfamiliar apps can't run, and apps Windows doesn't trust can't change your Documents, Pictures and Desktop." : blocks ? "Apps that few people have and nobody signed can't run." : "Apps Windows doesn't trust can't change files in Documents, Pictures and Desktop.";
        return await Host.Choose("Which of your apps should still work?", $"{why} These are the ones it may stop. Tick the ones you know and use. You can change this later on the Security page.", [top, .. lines], "Continue", CheckAsync)
            ? [.. lines.Where(l => l is { Picked: true, Locked: false }).Select(l => (string)l.Of!)] : null;
    }

    static DefenderSwitch Unfamiliar => Defense.Switches.First(s => s.Id == Defense.Unfamiliar);

    void Strangers(bool on, List<(string Path, DateTime When, bool Saving)> stopped)
    {
        Groups.Remove(strangers);
        var (allowed, saving) = (Store.Settings.Allowed, Store.Settings.AllowedSaving);
        if (!on && allowed.Count + saving.Count == 0) return;
        Groups.Insert(Groups.IndexOf(options) + 1, strangers);
        strangers.Offer(new Press("Allow an app", async () => { if (Host.PickFile("Choose the app to allow", "Apps|*.exe;*.dll;*.scr") is { } f) await LetInAsync(f, false); }), new Press("Let an app save", async () => { if (Host.PickFile("Choose the app that may change protected folders", "Apps|*.exe") is { } f) await LetInAsync(f, true); }));
        strangers.With([
            .. stopped.Where(s => !(s.Saving ? saving : allowed).Contains(s.Path, StringComparer.OrdinalIgnoreCase) && File.Exists(s.Path)).Take(15).Select(object (s) => new Item(Trust.NameOf(s.Path), $"{(s.Saving ? "Tried to change a protected folder" : "Wasn't allowed to run")}, {s.When:g}. {s.Path}", Status.Info, new Press("Show file", () => Host.ShowFile(s.Path)), new Press("Allow", () => LetInAsync(s.Path, s.Saving))).WithPicture("app", s.Path).WithPill("Stopped", Status.Attention)),
            .. allowed.Select(object (p) => new Item(Path.GetFileName(p), p, Status.Info, new Press("Stop allowing", async () => { Report(await Fixes.AllowAppAsync(p, false)); await AgainAsync(); })).WithPicture("app", p).WithPill("May run", Status.Info)),
            .. saving.Select(object (p) => new Item(Path.GetFileName(p), p, Status.Info, new Press("Stop allowing", async () => { Report(await Fixes.AllowAppAsync(p, false, true)); await AgainAsync(); })).WithPicture("app", p).WithPill("May save", Status.Info)),
            new Item("Ironkeep", "Its own two program files are always allowed, or it couldn't open.").WithPicture("keep").WithPill("Allowed", Status.Info)]);
    }

    async Task LetInAsync(string program, bool saving)
    {
        if (Defense.WhyNotAllow(program) is { } problem) { await Host.Tell("That one can't be allowed", problem); return; }
        var signer = await Task.Run(() => Trust.Signer(program));
        if (!await Host.Confirm($"Allow {Path.GetFileName(program)}?", $"{program}\n{(signer is null ? "Nobody has signed it, so Windows can't confirm who made it." : $"Signed by {signer}.")}\n\nOnly allow it if you know where it came from. Defender still checks it for malware.\n\nWindows will ask for your permission next, and you can undo it in History.", "Allow it")) return;
        Report(await Fixes.AllowAppAsync(program, true, saving));
        await AgainAsync();
    }

    static Item Product(SecurityProduct p, bool defenderOn)
    {
        var exe = p.Path is { } path ? Startup.Program(path) : null;
        var gone = p.Gone && (!p.On || defenderOn);
        var item = new Item(p.Name, gone ? "It's uninstalled, but Windows still lists it. Restart first. If it stays, its maker has a removal tool."
            : p.Expired ? "It stopped protecting you when it expired. Renew it, or uninstall it so Microsoft Defender takes over for free."
            : p.IsDefender ? (p.On ? "Free, built into Windows, and updated every day." : "Standing by. It turns itself on when your other antivirus is gone.")
            : p.On ? "In charge right now. Defender steps back while it's on. You only need one." : "Installed, but turned off.");
        item.WithPicture("shield", p.IsDefender ? Path.Combine(Environment.SystemDirectory, "SecurityHealthSystray.exe") : exe);
        return gone ? item.WithPill("Gone", Status.Info) : p.Expired ? item.WithPill("Expired", Status.Attention) : p.On ? item.WithPill(p.OutOfDate ? "Out of date" : "On", p.OutOfDate ? Status.Attention : Status.Good) : item.WithPill("Off", Status.Info);
    }

    void Threats(List<Threat> found)
    {
        var active = found.Count(t => t.Active);
        threats.Detail = found.Count == 0 ? "Defender hasn't recorded any." : active == 0 ? "All of these were already dealt with." : $"{Count(active, "threat is", "threats are")} still on this PC.";
        threats.Offer(active > 0 ? [new Press("Remove all of them", RemoveAsync, true)] : []);
        threats.With([.. found.Take(30).Select(object (t) =>
        {
            var where = t.Files.Count == 0 ? "" : t.Files[0] + (t.Files.Count > 1 ? $" and {t.Files.Count - 1} more" : "");
            var item = new Item(t.Name, $"{(t.When is { } w ? $"{w:g}. " : "")}{where}{(t.Tool ? "\nFlagged for what it can do. If it's a security tool you use, you can allow it." : "")}".Trim(), Status.Info,
                new Press("What is this?", () => Host.Open(MainPages.ThreatInfo + t.Id.ToString(CultureInfo.InvariantCulture))), t.Allowed ? new Press("Stop allowing", () => AllowAsync(t, false)) : new Press("Allow", () => AllowAsync(t, true)))
            { Picture = new Art("ghost", t.Active), Tags = t.Ran ? [t.Level, "It ran"] : [t.Level] };
            return item.WithPill(t.Now, t.Active ? Status.Problem : t.Allowed ? Status.Attention : Status.Good);
        })]);
    }

    async Task RemoveAsync()
    {
        if (!await Host.Confirm("Remove every active threat?", "Defender deletes or locks away everything it lists as still active. Windows will ask for your permission next.", "Remove")) return;
        var code = await Admin.RemoveThreatsAsync();
        if (code is null) { await Host.Tell("Nothing changed", "You said no to the Windows prompt."); return; }
        var left = await Task.Run(() => Defense.Threats().Count(t => t.Active));
        Store.Remember(new() { Title = "Removed active threats", Kind = "note" });
        await AgainAsync();
        if (left == 0) Host.Notify("All active threats are removed");
        else await Host.Tell($"{Count(left, "threat is", "threats are")} still there", "Some malware protects itself while Windows is running. An offline scan restarts your PC and removes it before Windows loads.");
    }

    async Task AllowAsync(Threat t, bool allow)
    {
        if (allow && !await Host.Confirm($"Allow {t.Name}?", $"{(t.Tool ? "This is a kind of security tool or unwanted app." : "Defender says this is harmful. Only allow it if you know exactly what it is.")}\n\nDefender will ignore this threat everywhere on this PC, not just in one folder. For your own tools, a trusted folder on the Developer page is safer.\n\nIf the file was already removed, get it back from Protection history in Windows Security.", "Allow it")) return;
        var code = await Admin.AllowThreatAsync(t.Id, allow);
        if (code == 0) Store.Remember(new() { Title = $"{(allow ? "Allowed" : "Stopped allowing")} {t.Name}", Kind = "note" });
        await AgainAsync();
        if (code == 0) Host.Notify(allow ? $"Defender now allows {t.Name}" : $"Defender blocks {t.Name} again");
        else await Host.Tell("Nothing changed", code is null ? "You said no to the Windows prompt." : $"Defender refused (code {code}).");
    }

    async Task ApplyAsync()
    {
        var picked = Picked.Select(i => ((DefenderSwitch Switch, bool On))i.Of!).ToList();
        var now = await Task.Run(Defense.Read) ?? [];
        bool After(string id) => picked.FirstOrDefault(p => p.Switch.Id == id) is { Switch: not null } p ? p.On : Defense.Switches.First(s => s.Id == id) is var s && s.IsOn(now.GetValueOrDefault(id));
        var notes = new List<string>();
        if (picked.Any(p => p.Switch == Unfamiliar && p.On))
        {
            // The rule asks Microsoft about each program, so it does nothing without this.
            if (!After("cloud")) { picked.RemoveAll(p => p.Switch.Id == "cloud"); picked.Add((Defense.Switches.First(s => s.Id == "cloud"), true)); }
            notes.Add("\"Block unfamiliar apps\" may stop small tools you use. They're listed on this page afterwards, where you can allow each one. Ironkeep's own files are allowed first.");
        }
        else if (After(Defense.Unfamiliar) && !After("cloud")) notes.Add("\"Block unfamiliar apps\" stops working while \"Check new files online\" is off.");
        // These two can stop your own apps, so choose the exceptions before they're on instead of after something breaks.
        var (blocks, saves) = (picked.Any(p => p.Switch == Unfamiliar && p.On), picked.Any(p => p.Switch.Id == "ransomware" && p.On));
        List<string> letIn = [];
        if (blocks || saves)
        {
            if (await ExceptAsync(blocks, saves) is not { } chosen) return;
            letIn = chosen;
            if (saves) notes.Add("Do you write code in Documents, Pictures or Desktop? Then cancel and leave ransomware protection off. It can stop tools like dotnet, Python and Node from saving there, so builds fail. Don't allow those tools, because that lets any script through.\n\nRansomware protection never turns OneDrive on, even if Windows suggests it.");
        }
        notes.Add("Windows will ask for your permission next.");
        if (!await Host.Review($"Change {Count(picked.Count, "option", "options")}?", [.. picked.Select(p => (p.Switch.Title, p.On ? "Turning on" : "Turning off")), .. letIn.Select(p => (p, "Allowed"))],
            string.Join("\n\n", notes), "Apply")) return;
        var o = await Fixes.SetDefenseAsync(picked, letIn);
        await AgainAsync();
        Report(o);
    }
}

/// <summary>Web and app addresses pages may open, besides Windows' own settings.</summary>
public static class MainPages { public const string ThreatInfo = "https://go.microsoft.com/fwlink/?linkid=142185&threatid=", SecondOpinion = "https://www.virustotal.com/gui/file/", ThirdOpinion = "https://hybrid-analysis.com/sample/", ProtonFree = "https://account.protonvpn.com/signup?plan=free", ProtonFiles = "https://account.protonvpn.com/downloads", BreachSource = "https://xposedornot.com/", Home = "https://github.com/Bosanac515/Ironkeep"; }

public class FirewallPage : Page
{
    public FirewallPage() : base("Firewall", "M2,4 H18 V16 H2 Z M2,8 H18 M2,12 H18 M7,4 V8 M13,4 V8 M10,8 V12 M5,12 V16 M14,12 V16", "Who can reach this PC, and which apps can go online.") =>
        Basket = new("app ticked", "apps ticked", "One Windows prompt for all of them", "Review and apply", ApplyAsync, ClearPicks);

    readonly Group state = new("Windows Firewall", "It treats networks differently. Use Public for cafés, hotels and school. Use Private only at home."), blocked = new("Blocked from the internet"),
        online = new("Online right now", "Apps that had a connection to somewhere else when this page last looked."),
        visitors = new("Apps that accept connections") { Folds = true };

    protected override TimeSpan Fresh => TimeSpan.FromSeconds(30);

    protected override Task LoadAsync()
    {
        Top.Add(new("Open firewall settings", () => Host.Open("windowsdefender://network")));
        online.Offer(TickAll(online), new Press("Look again", AgainAsync));
        visitors.Offer(TickAll(visitors));
        foreach (var g in new[] { state, online, blocked, visitors }) Groups.Add(g);
        visitors.With(new Item("Reading the rules").Wait());
        return AgainAsync();
    }

    protected override async Task AgainAsync()
    {
        var report = await Task.Run(() => Checks.Try(() => Checks.All.First(c => c.Name == "Firewall").Run(default))) ?? Ironkeep.Report.Failed("Windows didn't report its firewall settings.");
        var idle = await Task.Run(Checks.Idle);
        state.With([.. report.Findings.Select(f => new Item(f.Title, f.Detail, f.Status))]);
        if (idle is not null) state.Items.Insert(0, new Item("Blocking apps doesn't work from here right now", idle, Status.Attention));
        blocked.Offer(idle is not null ? [] : [new Press("Block an app", async () => { if (Host.PickFile("Choose the app to block", "Apps|*.exe") is { } f) await BlockAsync(f); })]);
        blocked.Detail = idle is null ? "These apps still work, but can't send or receive anything." : "These blocks are saved in Windows' firewall, which isn't in charge right now. The apps may still be online.";
        visitors.Detail = $"Other devices can connect to these. Turn off any you don't recognize. Windows' own parts aren't listed.{(idle is null ? "" : " These are Windows' rules, and Windows' firewall isn't in charge right now.")}";
        state.Offer(report.Findings.Any(f => f.Status >= Status.Attention) ? [new Press("Turn firewall on", async () => { await Actions.FirewallAsync(); await AgainAsync(); }, true)] : []);

        var (stopped, allowed, talking) = await Task.Run(() => (Checks.Try(Network.Blocked) ?? [], Checks.Try(Network.Visitors) ?? [], Checks.Try(Network.Online) ?? []));
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        online.With([.. talking.Select(object (t) =>
        {
            var own = t.Program is null || Disk.Inside(t.Program, windows);
            var free = idle is null && !own && !stopped.Any(b => b.Program.Equals(t.Program, StringComparison.OrdinalIgnoreCase));
            var line = new Item(t.Program is null ? t.Name : Trust.NameOf(t.Program), t.Program is null ? "Windows won't say more about this one. It's part of Windows, or it runs as admin." : Trust.Known(t.Name, t.Program)?.About ?? t.Program, Status.Info,
                !free ? [] : [new Press("Block", () => BlockAsync(t.Program!))]) { Of = free ? (Network.BlockPrefix + Path.GetFileNameWithoutExtension(t.Program!), t.Program!, "block") : null, Change = "Will be blocked", Tags = [own && t.Program is not null ? "Part of Windows" : $"{Count(t.Places, "place", "places")}"] }.WithPicture("app", t.Program).WithPill(Count(t.Connections, "connection", "connections"), Status.Info);
            return free ? Pickable(line) : line;
        })]);
        if (online.Items.Count == 0) online.Items.Add(new Item("Nothing is online", "No app has a connection open right now."));

        blocked.With([.. stopped.Select(object (b) => Pickable(new Item(b.Name[Network.BlockPrefix.Length..], b.Program, Status.Info, new Press("Let it online", async () => { Report(await Fixes.UnblockAppAsync(b.Name)); await AgainAsync(); })) { Of = (b.Name, b.Program, "unblock"), Change = "Can go online" }.WithPicture("app", b.Program).WithPill(idle is null ? "Blocked" : "May be online", idle is null ? Status.Info : Status.Attention)))]);
        if (blocked.Items.Count == 0) blocked.Items.Add(new Item("Nothing is blocked", "Handy for apps that phone home, or an old game with online ads."));
        visitors.Open = allowed.Count is > 0 and <= 8 || allowed.Any(v => v.Odd);
        visitors.With([.. allowed.Select(object (v) => { var line = new Item(Trust.NameOf(v.Program), v.Odd ? File.Exists(v.Program) ? $"{v.Program}\nIt runs from a temporary or Downloads folder, which is unusual." : $"{v.Program}\nThe app is gone, so this rule isn't needed any more." : v.Program, v is { Odd: true, On: true } ? Status.Attention : Status.Info,
                v.Name.Contains('"') ? [] : [new Press(v.On ? "Turn off" : "Turn on", async () => { Report(await Fixes.SwitchVisitorAsync(v, !v.On)); await AgainAsync(); })])
            { Of = (v.Name, v.Program, v.On ? "off" : "on"), Change = v.On ? "On → Off" : "Off → On", Tags = v.Ports is { } p ? [v.Networks, $"Port {p}"] : [v.Networks] }.WithPicture(v.Odd ? "ghost" : "app", v.Program).WithPill(v.On ? "Allowed" : "Off", Status.Info); return v.Name.Contains('"') ? line : Pickable(line); })]);
        if (visitors.Items.Count == 0) visitors.Items.Add(new Item("None", "No installed app has asked for this."));
        Recount();
    }

    async Task ApplyAsync()
    {
        var picked = PickedAs<(string Name, string Program, string Do)>().DistinctBy(p => (p.Name, p.Program)).ToList();
        if (!await Host.Review($"Change {Count(picked.Count, "app", "apps")}?", [.. picked.Select(p => ($"{Trust.NameOf(p.Program)}   {p.Program}", p.Do switch { "block" => "Block", "unblock" => "Let online", "on" => "Turning on", _ => "Turning off" }))], "Blocked apps keep working, but can't go online. Windows asks for your permission once for all of them.", "Apply")) return;
        var done = await Fixes.FirewallManyAsync(picked);
        await AgainAsync();
        await ReportAsync(done, $"Changed {Count(done.Count, "app", "apps")}");
    }

    async Task BlockAsync(string path)
    {
        if (Disk.Inside(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) { await Host.Tell("That one belongs to Windows", "Blocking it could break updates or your internet connection."); return; }
        if (!await Host.Confirm($"Block {Path.GetFileNameWithoutExtension(path)} from the internet?", $"{path}\n\nThe app keeps working, but can't go online. If it has more than one program, block each one.\n\nWindows will ask for your permission next.", "Block")) return;
        Report(await Fixes.BlockAppAsync(path));
        await AgainAsync();
    }
}

public class DeveloperPage() : Page("Developer", "M2,4 h16 v12 h-16 z M5,8 L7.5,10 L5,12 M9.5,12.5 h4", "Let Kali, your tools and your projects run without Windows getting in the way. You open small doors here, so you never have to turn protection off.")
{
    readonly Group linux = new("Linux on this PC", "Turn this on and Defender stops checking that Linux, so your tools aren't slowed down or removed."), folders = new("Trusted project folders", "Defender skips everything in these. Keep them small, and only for code you know."),
        machines = new("Virtual machines", "Whole computers from VMware and VirtualBox. Deleting one moves its folder to the Recycle Bin."),
        ports = new("Open ports", "Lets other devices on a private network reach something you're running, such as a web server in Kali. Public networks stay closed."), windows = new("Windows settings for developers") { Folds = true, Open = false };

    protected override Task LoadAsync()
    {
        folders.Offer(new Press("Trust a folder", AddAsync, true));
        machines.Offer(new Press("Search every drive", SearchAsync));
        foreach (var g in new[] { linux, machines, folders, ports, windows }) Groups.Add(g);
        windows.With(
            new Item("Smart App Control", $"{Smart()} It can't make exceptions. \"Block unfamiliar apps\" on the Security page does a similar job and can.", Status.Info, new Press("Open", () => Host.Open("windowsdefender://smartapp")), new Press("Go to Security", () => Host.Go("Security"))),
            new Item("Developer settings", "Developer mode, long paths, Terminal and sudo.", Status.Info, new Press("Open", () => Host.Open("ms-settings:developers"))),
            new Item("Dev Drive", "A drive just for code. Defender checks it in the background instead of making you wait, so you don't need to trust anything.", Status.Info, new Press("Open", () => Host.Open("ms-settings:disksandvolumes"))),
            new Item("Did Defender remove one of your tools?", "It's listed under Threats on the Security page. You can allow it there.", Status.Info, new Press("Go to Security", () => Host.Go("Security"))));
        return AgainAsync();
    }

    static string Smart() => Reg.Get(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState") switch
    {
        1 => "On. It blocks apps nobody has signed, and that includes programs you build yourself.",
        2 => "Being tried out. Windows may turn it on by itself, and then it blocks programs you build yourself.",
        0 => "Off, so programs you build yourself can run.",
        _ => "Windows didn't say. When it's on, it blocks programs you build yourself."
    };

    protected override async Task AgainAsync()
    {
        var found = await Task.Run(Linux.List);
        var trusted = Store.Settings.Trusted;
        linux.With([.. found.SelectMany(IEnumerable<object> (d) =>
        {
            if (Item.Busy.FirstOrDefault(b => d.Name.Equals(b.Of)) is { } going) return [going];
            var places = Linux.Places(d);
            var on = places.Count > 0 && places.All(p => trusted.Contains(p, StringComparer.OrdinalIgnoreCase));
            var line = new Item(d.Name, on ? "Defender skips this Linux. Files you copy from it into Windows are checked as usual." : "Defender checks its files whenever Windows opens them.") { Tags = [$"WSL {d.Version}"], Locked = places.Count == 0, Of = d.Name }.WithPicture("linux")
                .WithSwitch(on, async want =>
                {
                    if (want && !await AskAsync(d.Name, "Tools in Kali often look like malware to Defender, because that's what they're for. Your Windows files are still checked as usual.", string.Join("\n", places))) return on;
                    var o = await Fixes.TrustAsync(d.Name, places, want);
                    Report(o);
                    return o.Worked ? want : on;
                });
            if (d.Version == 2 && places.Count > 0 && File.Exists(d.Disk)) line.Buttons = [new Press("Free up space", async () => { await Actions.CleanLinuxAsync(d, line); await AgainAsync(); }), new Press("Back up", async () => { await Actions.BackUpLinuxAsync(d, line); await AgainAsync(); })];
            if (places.Count > 0 && Linux.OwnerOf(d) is null) line.Buttons = [.. line.Buttons, new Press("Delete", async () => { await Actions.DeleteLinuxAsync(d, line); await AgainAsync(); })];
            line.Detail += $"\n{d.Folder}{(Linux.OwnerOf(d) is { } app ? $". Belongs to {app}, so remove it there." : "")}";
            return Actions.SafetyCopy(d, AgainAsync) is { } copy ? [line, copy] : [line];
        })]);
        if (linux.Items.Count == 0) linux.Items.Add(new Item("No Linux found", "Install one with \"wsl --install kali-linux\" in Terminal, and it shows up here."));

        await ShowMachinesAsync();

        var system = found.SelectMany(Linux.Places).ToHashSet(StringComparer.OrdinalIgnoreCase);
        folders.With([.. trusted.Where(t => !system.Contains(t)).Select(object (t) => new Item(Path.GetFileName(t), t, Status.Info, new Press("Scan it again", async () => { Report(await Fixes.TrustAsync(Path.GetFileName(t), [t], false)); await AgainAsync(); })).WithPicture("folder").WithPill("Not scanned", Status.Attention))]);
        if (folders.Items.Count == 0) folders.Items.Add(new Item("None yet", "Trust a folder when Defender keeps removing your own builds or tools."));

        Field port = null!;
        port = new("Port number", "8080", new Press("Open port", () => PortAsync(port.Text)));
        ports.With([port, .. Store.Settings.Ports.Order().Select(p => new Item($"Port {p}", "Open on private networks.", Status.Info, new Press("Close", async () => { Report(await Fixes.PortAsync(p, false)); await AgainAsync(); })).WithPicture("plug").WithPill("Open", Status.Attention))]);
        if (found.Count > 0 && !Linux.Mirrored())
            ports.Items.Add(new Item("Linux needs one more setting", "Other devices can only reach Linux when it shares this PC's address. Add these two lines to .wslconfig in your user folder, then run \"wsl --shutdown\".", Status.Info));
        if (found.Count > 0 && !Linux.Mirrored()) ports.Items.Add(new Snippet("[wsl2]\r\nnetworkingMode=mirrored"));
    }

    Item? search;
    bool searched;

    async Task ShowMachinesAsync()
    {
        var all = await Task.Run(Vms.List);
        machines.With([.. new object?[] { search }.OfType<object>(), .. all.Select(m =>
        {
            if (Item.Busy.FirstOrDefault(b => m.File.Equals(b.Of)) is { } going) return going;
            var line = new Item(m.Name, $"{m.Folder}{(m.Used is { } used ? $"\nLast used {used:d}." : "")}{(Vms.InOneDrive(m.Folder) ? " It's in OneDrive, which uploads it again after each use." : "")}") { Tags = [m.Maker], Of = m.File }.WithPicture("monitor").WithPill(m.Size > 0 ? Verdicts.Size(m.Size) : "Size unknown", Status.Info);
            line.Buttons = [new Press("Show folder", () => Host.ShowFile(m.File)), new Press("Delete", async () => { await Actions.DeleteMachineAsync(m, all, line); await ShowMachinesAsync(); })];
            return line;
        }), .. Vms.Searched.Disks.Where(d => File.Exists(d.Path)).Select(d => new Item(Path.GetFileName(d.Path), $"{Path.GetDirectoryName(d.Path)}\n{d.About}", Status.Info, new Press("Show file", () => Host.ShowFile(d.Path))) { Tags = ["Virtual disk"] }.WithPicture("disk").WithPill(Verdicts.Size(d.Size), Status.Info))]);
        // Hyper-V keeps its list from normal apps, so say so instead of leaving it out.
        if (File.Exists(Path.Combine(Environment.SystemDirectory, "virtmgmt.msc"))) machines.Items.Add(new Item("Hyper-V", "Windows only shows its machines to administrators. Open Hyper-V Manager from the Start menu to see or delete them."));
        if (machines.Items.Count == 0) machines.Items.Add(new Item(searched ? "None found" : "None on VMware's or VirtualBox's list", searched ? "There are no virtual machines on your drives." : "One you copied here or no longer have in the app can still be on a drive. Search to find it."));
    }

    async Task SearchAsync()
    {
        if (search is not null) { Host.Notify("Already searching"); return; }
        using var stop = new CancellationTokenSource();
        var line = search = new Item("Searching every drive", null, Status.Info, new Press("Stop", stop.Cancel)).Work("Starting");
        try
        {
            machines.Items.Insert(0, line);
            var drives = StoragePage.Drives();
            var used = (double)drives.Sum(d => d.TotalSize - d.AvailableFreeSpace);
            var progress = new Progress<(int Files, long Bytes)>(p => { if (line.Working) line.Work($"{p.Files:N0} files", used > 0 ? Math.Min(0.99, p.Bytes / used) : null); });
            Vms.Searched = await Task.Run(() => Vms.Sort(Disk.Scan([.. drives.Select(d => d.Name)], progress, stop.Token), Linux.List()));
            searched = true;
        }
        catch (OperationCanceledException) { }
        finally { search = null; line.Finish(); await ShowMachinesAsync(); }
        if (searched && !stop.IsCancellationRequested) Host.Notify($"Found {Count(machines.Items.OfType<Item>().Count(i => i.Tags.Count > 0), "virtual machine or disk", "virtual machines and disks")}");
    }

    static async Task<bool> AskAsync(string what, string why, string places)
    {
        if (await Task.Run(Defense.Read) is null)
        {
            await Host.Tell("Defender isn't your antivirus right now", "This only tells Defender what to skip. If another antivirus is getting in the way, change it in that app, or uninstall it so Defender takes over.");
            return false;
        }
        return await Host.Confirm($"Let Defender skip {what}?", $"{why}\n\nDefender won't check:\n{places}\n\nMalware that gets in there won't be caught, so only do this for things you know. Windows will ask for your permission next, and you can undo it in History.", "Trust it");
    }

    async Task AddAsync()
    {
        if (Host.PickFolder("Choose a project folder to trust") is not { } folder) return;
        folder = Path.TrimEndingDirectorySeparator(folder);
        if (Defense.WhyNotTrust(folder) is { } problem) { await Host.Tell("Choose a smaller folder", problem); return; }
        if (Store.Settings.Trusted.Any(t => Disk.Inside(folder, t))) { Host.Notify("That folder is already trusted"); return; }
        if (!await AskAsync(Path.GetFileName(folder), "Use this for code and tools you wrote or chose yourself.", folder)) return;
        Report(await Fixes.TrustAsync(Path.GetFileName(folder), [folder], true));
        await AgainAsync();
    }

    async Task PortAsync(string text)
    {
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) { await Host.Tell("That's not a port", "Use a number from 1 to 65535, such as 8080."); return; }
        if (Store.Settings.Ports.Contains(port)) { Host.Notify($"Port {port} is already open"); return; }
        var risky = port is 135 or 139 or 445 or 3389 or 5985 or 5986 ? "\n\nThis port belongs to Windows' own file sharing or remote control, which attackers look for first. Only open it if you're sure." : "";
        if (!await Host.Confirm($"Open port {port}?", $"Any device on the same private network can then connect to whatever is listening there.{risky}\n\nWindows will ask for your permission next, and you can close it again here.", "Open port")) return;
        Report(await Fixes.PortAsync(port, true));
        await AgainAsync();
    }
}

public class AppsPage : Page
{
    public AppsPage() : base("Apps", "M3,3 h5.5 v5.5 h-5.5 z M11.5,3 h5.5 v5.5 h-5.5 z M3,11.5 h5.5 v5.5 h-5.5 z M14.25,11 v6.5 M11,14.25 h6.5", "Everything installed on this PC, what it's for, and what you may not need.") =>
        Basket = new("thing ticked", "things ticked", "Uninstallers run one after another", "Review and remove", ApplyAsync, ClearPicks);

    readonly Group extras = new("You may not need these", "Ones you haven't used in months, and ones many people end up with by accident. It's only a suggestion."), list = new("Your apps and games"),
        left = new("Left behind by removed apps", "Folders no app on this PC seems to use, untouched for six months. This goes by names, so it can be wrong. They go to the Recycle Bin.");
    readonly Group stock = new("Microsoft's extra apps");
    readonly Dictionary<string, long> measured = new(StringComparer.OrdinalIgnoreCase);
    List<InstalledApp> apps = [], store = [];
    Field find = null!;
    Choices show = null!, sorts = null!;
    string kind = "All", sort = "Size";
    bool turned, read, measuring;

    protected override Task LoadAsync()
    {
        Top.Add(new("Ask the AI what to remove", SuggestAsync));
        Top.Add(new("Open Windows' list", () => Host.Open("ms-settings:appsfeatures")));
        Groups.Add(list);
        Groups.Add(left);
        left.Offer(TickAll(left), new Press("Look for leftovers", LookAsync));
        extras.Offer(TickAll(extras));
        stock.Offer(new Press("Tick what most people skip", () => { foreach (var i in stock.Items.OfType<Item>()) if (i is { CanPick: true, Of: InstalledApp a } && StoreApps.Extra(a.Package) is { Skip: true }) i.Picked = true; }));
        list.Offer(TickAll(list));
        find = new("Find an app", "Part of its name", new Press("Search", Show));
        show = new("Show", k => { kind = k; Show(); }, ("All", "Everything"), ("Games", "Games"), ("Apps", "Apps"), ("Store", "Microsoft Store"), ("Unused", "Not used in 3 months"));
        sorts = new("Sort by", by => { turned = by == sort && !turned; sort = by; Show(); }, ("Size", "Size"), ("Name", "Name"), ("Used", "Last used"), ("Added", "Installed"));
        list.With(new Item("Reading your apps", "Looking at Windows' list, the Microsoft Store and your game launchers.").Wait());
        return AgainAsync();
    }

    protected override async Task AgainAsync()
    {
        apps = await Task.Run(Installed.Everything);
        Fill();
        try { store = await StoreApps.ReadAsync(); } catch (Exception e) { Log.Error("apps", e); }
        Fill();
        read = true;
        if (Showing) await MeasureAsync();
    }

    protected override void Enter() { if (read) _ = MeasureAsync(); }

    /// <summary>Games from Steam and some others don't tell Windows their size, so this adds up their folders. It keeps the drive busy, so only once you're here.</summary>
    async Task MeasureAsync()
    {
        if (measuring) return;
        measuring = true;
        try
        {
            var blank = apps.Concat(store).Where(a => a.Size == 0 && a.Folder is { } f && !measured.ContainsKey(f) && Installed.CanMeasure(a, apps)).ToList();
            if (blank.Count == 0) return;
            foreach (var a in blank) measured[a.Folder!] = await Task.Run(() => Leftovers.Size(a.Folder!));
            if (!Picked.Any()) Fill();
        }
        finally { measuring = false; }
    }

    void Fill()
    {
        InstalledApp Sized(InstalledApp a) => a.Size == 0 && a.Folder is { } f && measured.TryGetValue(f, out var size) ? a with { Size = size } : a;
        // A game from the Xbox app is in both lists. The Store's way of removing it is the proper one.
        (apps, store) = ([.. apps.Where(a => !(a.Shop == "Xbox" && store.Any(x => x.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase)))).Select(Sized)], [.. store.Select(Sized)]);
        var odd = Everything().Where(a => Installed.Suggest(a, DateTime.UtcNow) is not null).OrderByDescending(a => a.Warning is not null).ThenByDescending(a => a.Size).Take(25).ToList();
        Groups.Remove(extras);
        if (odd.Count > 0) { extras.With([.. odd.Select(Line)]); Groups.Insert(0, extras); }
        Groups.Remove(stock);
        if (store.Where(a => StoreApps.Extra(a.Package) is not null).OrderByDescending(a => StoreApps.Extra(a.Package)!.Value.Skip).ThenByDescending(a => a.Size).ToList() is { Count: > 0 } theirs)
        {
            stock.Detail = $"{Count(theirs.Count, "app", "apps")} that came with Windows, {Verdicts.Size(theirs.Sum(a => a.Size))}. Tick what most people skip, then untick anything you want to keep. You can get each one back from the Microsoft Store. A big Windows update can bring some back too.";
            stock.With([.. theirs.Select(a => { var line = (Item)Line(a); if (!StoreApps.Extra(a.Package)!.Value.Skip) line.Tags = [.. line.Tags, "Worth keeping"]; return line; })]);
            Groups.Insert(Groups.IndexOf(list), stock);
        }
        Show();
    }

    IEnumerable<InstalledApp> Everything() => apps.Concat(store);

    /// <summary>The AI sees names, sizes and dates, and only picks from that list. You untick what stays, and the usual review comes after.</summary>
    public async Task SuggestAsync()
    {
        if (Advisor.Mine() is not { } ai) { await Host.Tell("Add your free AI key first", "Save a Groq or Gemini key on the Settings page, then come back."); return; }
        while (!read) await Task.Delay(200);
        var from = Everything().Where(a => Installed.CanRemove(a) && !Installed.IsNeeded(a)).OrderByDescending(a => a.Size).Take(120).ToList();
        if (from.Count == 0) { await Host.Tell("Nothing to ask about", "There are no apps here that Ironkeep would remove."); return; }
        var now = DateTime.UtcNow;
        var text = Redact.Clean($"This PC:\n{await Task.Run(Machine.Describe)}\n\nApps:\n{string.Join("\n", from.Select((a, i) => $"a{i + 1}: {Installed.Describe(a, now)}"))}");
        if (!await Host.Confirm($"Send this to {Store.Settings.Provider}?", $"Drivers, security tools and parts other apps need are left out.\n\n{text}", "Send")) return;
        var thinking = new Item("The AI is looking at your apps").Work("Thinking");
        List<(int At, string Why)> picks;
        try { picks = await ai.PickAppsAsync(text, from.Count, default); } finally { thinking.Finish(); }
        if (picks.Count == 0) { await Host.Tell("The AI didn't pick anything", "It didn't see an app you clearly don't need."); return; }
        var lines = picks.Select(p => (Item)Line(from[p.At])).ToList();
        foreach (var (line, pick) in lines.Zip(picks)) (line.Detail, line.Buttons, line.OnPick, line.Picked) = ($"AI: {pick.Why}{(from[pick.At].About is { } about ? $"\n{about}" : "")}", [], () => { }, true);
        if (!await Host.Choose("The AI would let these go", "Untick anything you want to keep. The AI doesn't know what matters to you, so it can be wrong. You see one more list before anything is removed.", lines, "Continue")) return;
        if (lines.Where(l => l.Picked).Select(l => (InstalledApp)l.Of!).ToList() is { Count: > 0 } going) await RemoveAsync(going);
    }

    void Show()
    {
        var text = find.Text.Trim();
        var now = DateTime.UtcNow;
        var hits = Everything().Where(a => (text.Length == 0 || a.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase)) && kind switch
        {
            "Games" => a.Game,
            "Apps" => a is { Game: false, Package: null },
            "Store" => a.Package is not null,
            "Unused" => a.Used is { } u && u < now.AddDays(-90),
            _ => true
        });
        hits = (sort, turned) switch
        {
            ("Name", false) => hits.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase),
            ("Name", true) => hits.OrderByDescending(a => a.Name, StringComparer.CurrentCultureIgnoreCase),
            ("Used", false) => hits.OrderBy(a => a.Used is null).ThenBy(a => a.Used),
            ("Used", true) => hits.OrderByDescending(a => a.Used),
            ("Added", false) => hits.OrderByDescending(a => a.Added),
            ("Added", true) => hits.OrderBy(a => a.Added is null).ThenBy(a => a.Added),
            (_, true) => hits.OrderBy(a => a.Size == 0).ThenBy(a => a.Size),
            _ => hits.OrderByDescending(a => a.Size)
        };
        var all = hits.ToList();
        foreach (var c in sorts.All) c.Text = (c.Id, c.Id == sort, turned) switch
        {
            ("Size", true, false) => "Biggest first",
            ("Size", true, true) => "Smallest first",
            ("Name", true, false) => "A to Z",
            ("Name", true, true) => "Z to A",
            ("Used", true, false) => "Longest unused first",
            ("Used", true, true) => "Just used first",
            ("Added", true, false) => "Newest first",
            ("Added", true, true) => "Oldest first",
            ("Used", _, _) => "Last used",
            ("Added", _, _) => "Installed",
            _ => c.Id
        };
        list.Detail = $"{Count(all.Count, "app", "apps")}, {Verdicts.Size(all.Sum(a => a.Size))}.{(all.Count > 80 ? " Showing 80. Search or filter to find the rest." : "")} Tick several to remove them in one go. Each one goes the proper way, through its own uninstaller.";
        list.With([find, show.Mark(kind), sorts.Mark(sort), .. all.Take(80).Select(Line)]);
        if (all.Count == 0) list.Items.Add(new Item("Nothing matches", kind == "Unused" ? "Windows only remembers some of the apps you open, so this list can be short." : null));
        Recount();
    }

    readonly HashSet<string> ticked = []; // an app can be in both lists on this page, so ticks go by app

    static string Key(InstalledApp a) => a.Package ?? $"{a.Name}|{a.Version}";

    object Line(InstalledApp a)
    {
        var why = Installed.Suggest(a, DateTime.UtcNow);
        var used = a.Used switch { null => null, { } u when u == DateTime.MinValue => "Never played.", { } u when u > DateTime.UtcNow.AddDays(-2) => "In use.", { } u => $"Last used {u.ToLocalTime():MMMM yyyy}." };
        var line = new Item(a.Name, string.Join(" ", new[] { a.About, why ?? used }.OfType<string>()) is { Length: > 0 } about ? about : null, a.Warning is not null ? Status.Attention : Status.Info,
            Installed.CanRemove(a) ? [new Press("Uninstall", () => RemoveAsync([a]))] : a.Remover == Installed.EpicLibrary ? [new Press("Uninstall in Epic", () => EpicAsync(a))] : [new Press("Uninstall in Settings", () => Host.Open("ms-settings:appsfeatures"))])
        { Of = a, Tags = [.. new[] { a.Publisher, a.Shop }.OfType<string>().Distinct()] }.WithPicture(a.Warning is not null ? "ghost" : a.Game ? "game" : a.Package is not null ? "app" : "box", a.Icon).WithPill(a.Size > 0 ? Verdicts.Size(a.Size) : "Size unknown", Status.Info);
        if (!Installed.CanRemove(a)) return line;
        line.Picked = ticked.Contains(Key(a));
        line.OnPick = () =>
        {
            if (line.Picked) ticked.Add(Key(a)); else ticked.Remove(Key(a));
            foreach (var twin in Groups.SelectMany(g => g.Items).OfType<Item>().Where(i => i != line && i.Of is InstalledApp b && Key(b) == Key(a) && i.Picked != line.Picked)) twin.Picked = line.Picked;
            Recount();
        };
        return line;
    }

    // Ticks stay when you filter or search, so what's counted can be more than what's on screen.
    List<InstalledApp> Going() => [.. Everything().Where(a => ticked.Contains(Key(a)) && Installed.CanRemove(a))];
    protected override void Recount()
    {
        if (Basket is null) return;
        var (going, folders) = (Going(), PickedAs<Leftover>());
        Basket.Size = going.Sum(a => a.Size) + folders.Sum(f => f.Size) is > 0 and var size ? Verdicts.Size(size) : null;
        Basket.Count = going.Count + folders.Count;
    }
    protected override void ClearPicks() { ticked.Clear(); base.ClearPicks(); Recount(); }

    static async Task EpicAsync(InstalledApp a)
    {
        if (await Host.Confirm($"Uninstall {a.Name} in Epic", "Epic only lets its own launcher do this.\n\n1.  Open your Library there.\n2.  Press the three dots beside the game.\n3.  Choose Uninstall.", "Open Epic")) Host.Open(Installed.EpicLibrary);
    }

    async Task ApplyAsync()
    {
        var (going, folders) = (Going(), PickedAs<Leftover>());
        if (going.Count > 0) await RemoveAsync(going);
        if (folders.Count > 0) await RecycleAsync(folders);
    }

    async Task RemoveAsync(List<InstalledApp> going)
    {
        Host.Notify(going.Count == 1 ? $"Looking at what {going[0].Name} would take with it" : "Looking at what these would take with them");
        var settings = await Task.Run(() => going.SelectMany(a => Leftovers.Of(a, apps)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        var preview = going.Count == 1 ? await Task.Run(() => Leftovers.Preview(going[0], apps)) : [.. going.Select(a => ($"{a.Name}{(a.Size > 0 ? $", {Verdicts.Size(a.Size)}" : "")}", "Uninstall")), .. settings.Select(s => ($"Settings in {s}", "Often stays"))];
        if (!await Host.Review(going.Count == 1 ? $"Uninstall {going[0].Name}?" : $"Uninstall {going.Count} apps?", preview, $"{(going.Count == 1 ? "This is what Ironkeep can see from outside. The app's own uninstaller does the work, and may ask you a few questions." : going.All(a => a.Package is not null) ? "Windows removes them one after another. What you saved inside them goes too." : "Each app's own uninstaller opens, one after another, and may ask you a few questions.")} Ironkeep can't undo it, but you can install the app again.", "Uninstall")) return;
        var done = new List<(string, Outcome)>();
        var registered = await Task.Run(Installed.List);
        var removing = new Item(going.Count == 1 ? "Uninstalling" : $"Uninstalling {going.Count} apps");
        try
        {
            foreach (var a in going)
            {
                removing.Work($"{a.Name}, {done.Count + 1} of {going.Count}", going.Count > 1 ? (double)done.Count / going.Count : null);
                var known = registered.Any(x => x.Name == a.Name && x.Version == a.Version);
                var started = await Installed.RemoveAsync(a);
                var gone = started && a.Package is not null || started && await GoneAsync(a, known);
                if (gone) { ticked.Remove(Key(a)); Store.Remember(new() { Title = $"Uninstalled {a.Name}", Kind = "note" }); }
                done.Add((a.Name, gone ? new(true, "Uninstalled") : new(false, started ? $"{(Installed.HandsOver(a) ? a.Shop ?? "Its launcher" : "Its uninstaller")} is still working, or you canceled it." : "Its uninstaller is missing. Try it in Settings, Apps, Installed apps.")));
            }
        }
        finally { removing.Finish(); }
        await AgainAsync();
        await ReportAsync(done, done.Count == 1 ? $"{going[0].Name} is uninstalled" : $"{done.Count} apps are uninstalled");
        var stayed = await Task.Run(() => Leftovers.Still(settings, going.Zip(done).Where(x => x.Second.Item2.Worked).Select(x => x.First), Installed.List()));
        if (stayed.Count > 0 && await Host.Review("Clear what they left behind?", [.. stayed.Select(s => ($"{s.Path}, {Verdicts.Size(s.Size)}", "Recycle Bin"))], "These can hold your settings and saved games. Keep them if you might install the app again.", "Move to Recycle Bin"))
            Report(await Task.Run(() => Leftovers.Remove(stayed, Count(stayed.Count, "leftover folder", "leftover folders"))));
    }

    /// <summary>A launcher takes over and does the work in its own window, so this waits for the game to really be gone.</summary>
    async Task<bool> GoneAsync(InstalledApp a, bool known)
    {
        Task<bool> Check() => Task.Run(() => Installed.IsGone(a, Installed.List(), known));
        if (await Check() || !Installed.HandsOver(a)) return await Check();
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var waiting = new Item($"Waiting for {a.Shop ?? "the launcher"} to remove {a.Name}", "Confirm it in the window that opened. This goes on by itself when it's done.", Status.Info, new Press("Stop waiting", stop.Cancel)).WithPicture("game");
        list.Items.Insert(0, waiting);
        try { while (!stop.IsCancellationRequested) { if (await Check()) return true; await Task.Delay(2500, stop.Token); } } catch (OperationCanceledException) { } finally { list.Items.Remove(waiting); }
        return await Check();
    }

    async Task LookAsync()
    {
        var looking = new Item("Comparing folders with your apps").Work("This can take a minute");
        left.With(looking);
        List<Leftover> found;
        try { found = [.. await Task.Run(() => Leftovers.Look(Leftovers.Known(), DateTime.UtcNow, default))]; } finally { looking.Finish(); }
        left.With([.. found.Take(60).Select(object (f) => Pickable(new Item(Path.GetFileName(f.Path), $"{f.Path}\nLast changed {f.Changed.ToLocalTime():MMMM yyyy}", Status.Info, new Press("Show folder", () => Host.ShowFile(f.Path))) { Of = f }.WithPicture("folder").WithPill(Verdicts.Size(f.Size), Status.Info)))]);
        if (found.Count == 0) left.Items.Add(new Item("Nothing found", "Every folder is new, in use, or belongs to an app you have.", Status.Good));
        Recount();
    }

    async Task RecycleAsync(List<Leftover> folders)
    {
        if (!await Host.Review($"Move {Count(folders.Count, "folder", "folders")} to the Recycle Bin?", [.. folders.Select(f => ($"{f.Path}, {Verdicts.Size(f.Size)}", "Recycle Bin"))], "Look inside any you don't recognize first. They can hold settings or saved games. You can restore them from the Recycle Bin.", "Move them")) return;
        Report(await Task.Run(() => Leftovers.Remove([.. folders.Select(f => (f.Path, f.Size))], Count(folders.Count, "leftover folder", "leftover folders"))));
        foreach (var i in left.Items.OfType<Item>().Where(i => i.Of is Leftover f && !Directory.Exists(f.Path)).ToList()) left.Items.Remove(i);
        Recount();
    }
}

public class GamingPage() : Page("Gaming", "M6,6 H14 C17,6 18.5,9 18.5,12.5 C18.5,15 16.5,15.5 15,13.5 L14,12 H6 L5,13.5 C3.5,15.5 1.5,15 1.5,12.5 C1.5,9 3,6 6,6 Z M6.5,7.6 v3 M5,9.1 h3 M13,8.2 v0.01 M14.6,9.8 v0.01", "Give your games more of the PC while you play. Protection stays on the whole time.")
{
    readonly Group boost = new("Game boost"), quiet = new("Your other apps", "Tick what can wait while you play. A boost slows those down and keeps them running. Your ticks are remembered."),
        switches = new("Windows' own gaming settings"), games = new("Your games", "Turn this on to always use your fastest graphics card. It helps on laptops with two of them."), card = new("Graphics driver");

    protected override Task LoadAsync()
    {
        Top.Add(new("Graphics settings", () => Host.Open("ms-settings:display-advancedgraphics")));
        foreach (var g in new[] { boost, quiet, switches, games }) Groups.Add(g);
        quiet.With(new Item("Looking at what's running").Wait());
        quiet.Offer(TickAll(quiet));
        games.With(new Item("Looking for games").Wait());
        return AgainAsync();
    }

    protected override async Task AgainAsync()
    {
        ShowBoost();
        switches.With([.. Games.Switches.Select(object (s) =>
        {
            var on = s.Sharing ?? true;
            return new Item(s.Title, s.Detail) { Locked = s.Managed }.WithPill(on == Games.Best(s) ? "Best for games" : "Could be better", on == Games.Best(s) ? Status.Good : Status.Attention)
                .WithSwitch(on, async want => { var o = await Fixes.SetPrivacyAsync(s, want); Report(o); await AgainAsync(); return s.Sharing ?? on; });
        })]);

        var (running, found, drivers) = await Task.Run(() => (Boost.Candidates(), Games.List(), Checks.Try(Drivers.List) ?? []));
        var chosen = Store.Settings.Quiet;
        quiet.With([.. running.Select(object (b) =>
        {
            var item = new Item(b.Path is null ? b.Name : Trust.NameOf(b.Path), Trust.Known(b.Name, b.Path)?.About) { Tags = b.Suggested ? ["Good to slow down"] : [], Of = b, Picked = chosen.Contains(b.Name, StringComparer.OrdinalIgnoreCase) }.WithPicture("app", b.Path).WithPill(Verdicts.Size(b.Memory), Status.Info);
            item.OnPick = () => { chosen.RemoveAll(n => n.Equals(b.Name, StringComparison.OrdinalIgnoreCase)); if (item.Picked) chosen.Add(b.Name); Store.Save(); Recount(); };
            return item;
        })]);
        Recount();
        if (quiet.Items.Count == 0) quiet.Items.Add(new Item("Nothing big is running", "Your PC is already ready for a game."));

        games.With([.. found.Select(object (g) => new Item(g.Name, g.Exe is null ? "Ironkeep couldn't tell which program starts it." : null) { Tags = [.. new[] { g.Store, g.Size > 0 ? Verdicts.Size(g.Size) : null }.OfType<string>()], Locked = g.Exe is null }.WithPicture("game", g.Exe)
            .WithSwitch(g.Exe is { } exe && Games.GraphicsFor(exe) == Games.Fast, on => { var o = Fixes.SetGraphics(g, on); Report(o); return Task.FromResult(o.Worked ? on : !on); }))]);
        if (games.Items.Count == 0) games.Items.Add(new Item("No games found", "Ironkeep looks for games from Steam, Epic and GOG."));

        Groups.Remove(card);
        if (drivers.Where(d => d.Class.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } cards)
        {
            card.Detail = "Game makers tune for new drivers, so this is the one worth keeping current. NVIDIA, AMD and Intel each have their own free app for it.";
            card.With([.. cards.Select(d => { var old = d.Date is { } w && (DateTime.Now - w).TotalDays > 180; return new Item(d.Name, $"Version {d.Version}{(d.Date is { } when ? $", from {when:MMMM yyyy}" : "")}") { Picture = new Art("graphics", old) }.WithPill(Drivers.Age(d.Date, DateTime.Now) is { Length: > 0 } age ? age : "Date unknown", old ? Status.Attention : Status.Good); })]);
            Groups.Add(card);
        }
    }

    void ShowBoost()
    {
        Basket = new("app ticked", "apps ticked", Boost.On ? "Boost is on" : "A boost slows these down", Boost.On ? "Boost with these" : "Start boost", StartAsync, ClearPicks,
            new Press("Don't start with Windows", () => Actions.StopStartingAsync(PickedAs<Busy>())), new Press("End them", async () => { await Actions.EndAsync(PickedAs<Busy>()); await AgainAsync(); }));
        Recount();
        boost.With(Boost.On
        ? new Item("Boost is on", "Full power, and your ticked apps are slowed down. It ends when you close Ironkeep.", Status.Info, new Press("End boost", () => { Boost.End(); ShowBoost(); Host.Notify("Boost ended, everything is back to normal"); }, true)).WithPicture("game").WithPill("On", Status.Good)
        : new Item("Boost is off", "Sets Windows to its best performance mode and slows down the apps you tick below. On battery it drains faster, so plug in.", Status.Info, new Press("Start boost", StartAsync, true)).WithPicture("game").WithPill("Off", Status.Info));
    }

    async Task StartAsync()
    {
        var line = new Item("Starting boost").Work("Measuring first, to show the difference");
        boost.With(line);
        Reading before;
        try { before = await Meter.SettleAsync(); } finally { line.Finish(); ShowBoost(); }
        var (power, slowed) = await Task.Run(() => Boost.Start([.. Store.Settings.Quiet]));
        ShowBoost();
        _ = CompareAsync();
        async Task CompareAsync() { await Task.Delay(2000); var after = await Meter.SettleAsync(); foreach (var line in Actions.Difference(before, after)) boost.Items.Add(line); }
        Host.Notify($"Boost is on{(power ? "" : ", but this PC doesn't offer a best performance mode")}{(slowed > 0 ? $". Slowed down {Count(slowed, "background process", "background processes")}" : "")}");
    }
}

public class PerformancePage : Page
{
    readonly Gauge cpu = new("Processor"), memory = new("Memory"), graphics = new("Graphics"), drive = new("Drive"), net = new("Network"), count = new("Programs");
    readonly Group live = new("Right now"), faster = new("What's slowing this PC down"), result = new("What changed"), running = new("Your apps", "Everything an app runs is added up. Windows' own programs aren't listed."), mine = new("This PC", "What it's made of. No serial numbers, so it's fine to share.") { Folds = true };
    readonly System.Windows.Threading.DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Dictionary<string, Item> lines = new(StringComparer.OrdinalIgnoreCase);
    Meter? meter;
    Reading? before;
    readonly Press tune;
    string sort = "Memory";
    int beat;
    bool reading;
    double fastest = 1 << 20; // the network graph grows with the fastest speed seen

    public PerformancePage() : base("Performance", "M2,15 L6,9 L9.5,12 L13,5 L18,10 M2,18 h16", "How busy your PC is, what's keeping it busy, and what would make it faster.") =>
        Basket = new("thing ticked", "things ticked", "You see the list first", "End them", async () => { var picked = PickedAs<Busy>(); if (await Actions.MayEndAsync(picked)) await RunAsync(() => Actions.EndNowAsync(picked)); }, ClearPicks,
            tune = new("Speed it up", TuneAsync, true) { Shown = false }, new Press("Slow down", SlowAsync), new Press("Don't start with Windows", async () => { await Actions.StopStartingAsync(PickedAs<Busy>()); await ListAsync(); }));

    protected override Task LoadAsync()
    {
        foreach (var g in new[] { live, mine, faster, running }) Groups.Add(g);
        mine.With(new Item("Reading what's in this PC").Wait());
        mine.Offer(new Press("Copy", async () => { Host.Copy(await Task.Run(Machine.Describe)); Host.Notify("Copied"); }));
        live.With(new Gauges(cpu, memory, graphics, drive, net, count));
        clock.Tick += async (_, _) => await BeatAsync();
        faster.With(new Item("Looking for what slows it down").Wait());
        foreach (var by in new[] { "Memory", "Processor" }) running.Buttons.Add(new($"Sort by {by.ToLowerInvariant()}", () => { sort = by; return ListAsync(); }));
        running.Buttons.Add(TickAll(running));
        running.With(new Item("Looking at what's running").Wait());
        return AgainAsync();
    }

    protected override async Task AgainAsync()
    {
        await StartAsync();
        await ListAsync();
        await IdeasAsync();
        if (mine.Items.Count < 2) mine.With([.. (await Task.Run(Machine.Read)).Select(l => new Item(l.What, l.Value))]);
    }

    // Only measures while you're looking, so it doesn't cost anything the rest of the time.
    public override void Leave() { base.Leave(); clock.Stop(); meter?.Dispose(); meter = null; }
    protected override void Enter() => _ = StartAsync();
    protected override TimeSpan Fresh => TimeSpan.FromSeconds(30);

    async Task StartAsync()
    {
        if (!Showing || meter is not null) return;
        var m = await Task.Run(() => new Meter());
        if (!Showing || meter is not null) { m.Dispose(); return; } // you were gone before it was ready
        meter = m;
        clock.Start();
    }

    async Task BeatAsync()
    {
        if (reading || meter is not { } m) return;
        reading = true;
        try
        {
            var every = ++beat % 2 == 0;
            var (r, loads) = await Task.Run(() => (m.Read(), every ? m.Apps() : null));
            Show(r);
            if (loads is not null) foreach (var (name, line) in lines) if (loads.TryGetValue(name, out var l)) Update(line, l); else line.WithPill("Closed", Status.Unknown);
        }
        catch (ObjectDisposedException) { }
        finally { reading = false; }
    }

    void Show(Reading r)
    {
        cpu.Add(r.Processor); cpu.Value = $"{r.Processor:P0}"; cpu.Detail = $"{Environment.ProcessorCount} threads, on for {(Environment.TickCount64 is var t && t > 86400000 ? Count((int)(t / 86400000), "day", "days") : $"{t / 3600000}h {t / 60000 % 60}m")}";
        memory.Add(r.Memory); memory.Value = $"{r.Memory:P0}"; memory.Detail = $"{Verdicts.Size(r.MemoryUsed)} of {Verdicts.Size(r.MemoryTotal)}";
        Maybe(graphics, r.Graphics, "Your busiest graphics card");
        Maybe(drive, r.Drive, "All drives together");
        fastest = Math.Max(fastest, r.Down + r.Up);
        net.Add((r.Down + r.Up) / fastest); net.Value = $"{Verdicts.Size((long)(r.Down + r.Up))}/s"; net.Detail = $"{Verdicts.Size((long)r.Down)}/s down, {Verdicts.Size((long)r.Up)}/s up";
        count.Add(r.Programs / 400.0); count.Value = $"{r.Programs:N0}"; count.Detail = "Running, with Windows' own";
        static void Maybe(Gauge g, double? value, string detail) { g.Add(value ?? 0); g.Value = value is { } v ? $"{v:P0}" : "Not reported"; g.Detail = detail; }
    }

    static void Update(Item line, Load l) => line.WithPill($"{l.Processor:P0}   {Verdicts.Size(l.Memory)}{(l.Drive > 100_000 ? $"   {Verdicts.Size((long)l.Drive)}/s" : "")}", l.Processor > 0.25 ? Status.Attention : Status.Info);

    async Task ListAsync()
    {
        var ticked = PickedAs<Busy>().Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (apps, starts, loads) = await Task.Run(() => (Boost.Running(), Startup.List(), meter?.Apps() ?? []));
        Load Of(Busy b) => loads.GetValueOrDefault(b.Name) ?? new(b.Name, 0, b.Memory, 0);
        lines.Clear();
        running.With([.. (sort == "Processor" ? apps.OrderByDescending(b => Of(b).Processor) : apps.OrderByDescending(b => b.Memory)).Take(50).Select(object (b) =>
        {
            var line = new Item(b.Path is null ? b.Name : Trust.NameOf(b.Path), Trust.Known(b.Name, b.Path)?.About ?? b.Path)
            {
                Of = b, Tags = [.. new[] { b.Count > 1 ? $"{b.Count} parts" : null, Boost.IsCalm(b.Name) ? "Slowed down" : null, Actions.StartsWith(b, starts).Any(s => s.Enabled) ? "Starts with Windows" : null }.OfType<string>()]
            }.WithPicture("app", b.Path);
            Update(line, Of(b));
            lines[b.Name] = line;
            Pickable(line);
            line.Picked = ticked.Contains(b.Name);
            return line;
        })]);
        if (running.Items.Count == 0) running.Items.Add(new Item("Nothing of yours is running"));
        (running.Buttons[0].Shown, running.Buttons[1].Shown) = (sort != "Memory", sort != "Processor");
        Recount();
    }

    Shape? shape;

    async Task IdeasAsync()
    {
        shape = await Task.Run(Speed.Now);
        var found = Speed.Factors(shape);
        var can = found.Count(f => f.Does is not null);
        faster.Detail = found.Count == 0 ? "Nothing stands out. This PC is in good shape." : can == 0 ? "These need you." : $"{Count(found.Count, "thing", "things")}. The ticked ones are safe, and you can undo them.";
        faster.Offer(can > 0 ? [new Press("Speed it up", TuneAsync, true)] : []);
        faster.With([.. found.Select(object (f) => new Item(f.Title, f.Why, Status.Info, f.Id switch
        {
            "space" => [new Press("Go to Storage", () => Host.Go("Storage"))],
            "memory" => [new Press("Tick the biggest", () => { foreach (var l in lines.Values.Where(l => l.Of is Busy { Suggested: true }).Take(5)) l.Picked = true; })],
            "startup" or "later" => [new Press("Go to Startup", () => Host.Go("Startup"))],
            "drivers" => [new Press("See them", () => Host.Go("Updates"))],
            _ => []
        }) { Of = f, OnPick = f.Does is null ? null : Recount, Picked = f.Ticked }.WithPicture(f.Drawing))]);
        Recount();
        // Asking for it again changes nothing, but fails on a PC that has no such mode.
        if (Boost.BestPower && Boost.SetPower(true)) faster.Items.Add(new Item("Best performance is on", "Switch back for a cooler, quieter PC and longer battery life.", Status.Good, new Press("Use balanced", async () => { Boost.SetPower(false); Host.Notify("Back to balanced"); await IdeasAsync(); })));
        faster.Items.Add(new Item("Playing a game?", "Game boost slows down your other apps while you play, and puts everything back afterwards.", Status.Info, new Press("Go to Gaming", () => Host.Go("Gaming"))).WithPicture("game"));
    }

    /// <summary>Does everything that's ticked in one go, then shows the difference. One Undo takes back what can be undone.</summary>
    async Task TuneAsync()
    {
        var picked = PickedAs<Factor>();
        if (picked.Count == 0 || shape is null) { Host.Notify("Tick something first"); return; }
        var starts = (await Task.Run(Startup.List)).Where(Speed.CanWait).ToList();
        var list = picked.SelectMany(f => f.Id switch
        {
            "later" => starts.Select(a => ($"{a.Called} starts with Windows", "Turning off")),
            "helpers" => shape.Helpers.Select(h => ($"{h.Name}, {Verdicts.Size(h.Memory)}", "Slow down")),
            "power" => [("Power mode", "Best performance")],
            "recording" => [("Background recording", "Turning off")],
            "transparency" => [("See-through effects", "Turning off")],
            _ => [(f.Title, f.Does!)]
        }).ToList();
        if (!await Host.Review("Speed up this PC?", list, "Your apps stay installed, and nothing of yours is deleted for good. You can undo each change in History, or switch the power mode back on this page.", "Speed it up")) return;
        await RunAsync(async () =>
        {
            var done = new List<(string, Outcome)>();
            foreach (var f in picked)
                switch (f.Id)
                {
                    case "later": done.AddRange(starts.Select(a => (a.Called, Fixes.SetStartup(a, false)))); break;
                    case "helpers": foreach (var h in shape.Helpers) Boost.Calm(h.Name, true); done.Add(("Background helpers", new(true, "Slowed down"))); break;
                    case "power": done.Add(("Power mode", Boost.SetPower(true) ? new(true, "On", Store.Remember(new() { Title = "Switched to best performance", Kind = "note" })) : new(false, "This PC doesn't offer a best performance mode here. Look in Settings, System, Power."))); break;
                    case "recording": done.Add(("Background recording", await Fixes.SetPrivacyAsync(Games.Switches[1], false))); break;
                    case "transparency": done.Add(("See-through effects", await Fixes.SetPrivacyAsync(Speed.Transparency, false))); break;
                    case "junk": done.Add(("Temporary files", await Task.Run(() => Cleanup.Clear(Cleanup.All[0])))); break;
                }
            await ReportAsync(done, $"Done. {Count(done.Count(d => d.Item2.Worked), "change", "changes")} made");
            return done.Any(d => d.Item2.Worked);
        });
    }

    // The bar offers what fits what's ticked: speeding up for ideas, ending or slowing down for apps.
    protected override void Recount()
    {
        if (Basket is not { } bar) return;
        var (apps, ideas) = (PickedAs<Busy>().Count, PickedAs<Factor>().Count);
        bar.Count = apps + ideas;
        tune.Shown = ideas > 0;
        foreach (var p in bar.More.Where(p => p != tune).Append(bar.Go)) p.Shown = apps > 0 || ideas == 0;
    }

    /// <summary>Does something, then shows what it did for the PC.</summary>
    async Task RunAsync(Func<Task<bool>> act)
    {
        var line = new Item("Working on it").Work("Measuring first, to show the difference");
        try
        {
            result.With(line);
            if (!Groups.Contains(result)) Groups.Insert(1, result);
            before = await Meter.SettleAsync();
            if (!await act()) { Groups.Remove(result); await ListAsync(); return; }
            line.Work("Measuring again");
            await Task.Delay(1500);
            var after = await Meter.SettleAsync();
            result.With([.. Actions.Difference(before, after)]);
        }
        catch { Groups.Remove(result); throw; }
        finally { line.Finish(); }
        await ListAsync();
        await IdeasAsync();
    }

    async Task SlowAsync()
    {
        var picked = PickedAs<Busy>();
        if (picked.Count == 0) { Host.Notify("Tick some apps first"); return; }
        var slow = !picked.All(b => Boost.IsCalm(b.Name));
        var worked = picked.Count(b => Boost.Calm(b.Name, slow));
        Host.Notify(worked == 0 ? "Windows wouldn't let Ironkeep change those" : slow ? $"Slowed down {Count(worked, "app", "apps")} until they restart or you close Ironkeep" : $"{Count(worked, "app is", "apps are")} back to normal speed");
        await ListAsync();
    }
}

public class ArrivalsPage : Page
{
    public ArrivalsPage() : base("Arrivals", "M3,17.5 V9 A7,7 0 0 1 17,9 V17.5 M10,5.5 V13 M6.8,10 L10,13.2 L13.2,10 M1.5,17.5 h17", "Everything new on this PC: downloads, apps and startup entries. Defender checks each one, and you decide what happens to it.") =>
        Basket = new("thing ticked", "things ticked", "Locked files can be put back", "Lock away", () => ManyAsync("Lock away", "They move into Ironkeep's own folder and can't run. You can put them back.", Guard.LockAway), ClearPicks,
            new Press("It's fine", () => ManyAsync("Keep", "This takes them off the list. Defender can still block them.", a => { Guard.Keep(a, true); return new(true, "Kept"); })),
            new Press("Delete", () => ManyAsync("Delete", "They're deleted for good and skip the Recycle Bin.", Guard.Delete)));

    async Task ManyAsync(string what, string note, Func<Arrival, Outcome> act)
    {
        var picked = PickedAs<Arrival>();
        if (picked.Count == 0) { Host.Notify("Tick something first"); return; }
        if (!await Host.Review($"{what} {Count(picked.Count, "thing", "things")}?", [.. picked.Select(a => (a.Name, a.Look == Status.Problem ? "Threat" : "Be careful"))], note, what)) return;
        var done = await Task.Run(() => picked.Select(a => (a.Name, act(a))).ToList());
        await ReportAsync(done, $"Done with {Count(done.Count, "thing", "things")}");
    }

    readonly Group watch = new("Watching"), open = new("Take a look", "Decide what happens to these."), locked = new("Locked away", "These can't run. Put one back if you're sure it's fine."), all = new("History") { Folds = true };

    protected override Task LoadAsync()
    {
        Top.Add(new("Check a file", async () => { if (Host.PickFile("Choose a file to check", "All files|*.*") is { } f) await Actions.ScanFolderAsync(f); }));
        foreach (var g in new[] { watch, open, locked, all }) Groups.Add(g);
        open.Offer(TickAll(open));
        return AgainAsync();
    }

    protected override Task AgainAsync() { Show(); return Task.CompletedTask; }

    public void Show()
    {
        watch.With(new Item("Downloads, new apps and startup", Guard.Watching ? "Each new one is checked as it arrives. Anything that came while Ironkeep was closed is checked when you open it." : "Not watching right now. Close Ironkeep and open it again.").WithPicture("shield").WithPill(Guard.Watching ? "On" : "Off", Guard.Watching ? Status.Good : Status.Attention),
            new Item("Keep watching when Ironkeep is closed", "Starts quietly with Windows and shows a small note when something needs a look. It uses some memory all the time. Defender protects you either way.").WithSwitch(Background.On, on => { var o = Background.Set(on); Report(o); return Task.FromResult(Background.On); }));
        var items = Guard.Items;
        var ticked = PickedAs<Arrival>().Select(a => a.Id).ToHashSet(); // a new arrival mustn't wipe what you were ticking
        open.With([.. items.Where(a => a.Open).OrderByDescending(a => a.Look == Status.Problem).ThenByDescending(a => a.When).Take(40).Select(Line)]);
        foreach (var i in open.Items.OfType<Item>().Where(i => i is { CanPick: true, Of: Arrival a } && ticked.Contains(a.Id))) i.Picked = true;
        Recount();
        if (open.Items.Count == 0) open.Items.Add(new Item("Nothing needs a look", null, Status.Good));
        locked.With([.. items.Where(a => a.Fate == "locked").Select(Line)]);
        if (locked.Items.Count == 0) Groups.Remove(locked); else if (!Groups.Contains(locked)) Groups.Insert(Groups.IndexOf(open) + 1, locked);
        all.With([.. items.Where(a => !a.Open && a.Fate != "locked").Take(100).Select(Line)]);
        all.Offer(all.Items.Count == 0 ? [] : [new Press("Clear history", async () => { if (await Host.Confirm("Clear this list?", "Your files aren't touched. Locked files stay listed, so you can still get them back.", "Clear")) Guard.Forget(); })]);
        if (all.Items.Count == 0) all.Items.Add(new Item("Nothing yet", "New downloads, apps and startup entries show up here."));
    }

    object Line(Arrival a)
    {
        var file = a.Kind == "download";
        Press[] buttons = a switch
        {
            { Fate: "locked" } => [new("Put back", () => ReleaseAsync(a)), new("Delete", () => DeleteAsync(a))],
            { Fate: not null } => [],
            { Kind: "app" } => [new("Go to Apps", () => Host.Go("Apps")), .. Fine(a)],
            { Kind: "startup" } => [new("Go to Startup", () => Host.Go("Startup")), .. Fine(a)],
            { Open: true } => [new("Lock away", async () => Report(await Task.Run(() => Guard.LockAway(a))), a.Look == Status.Problem), new("Delete", () => DeleteAsync(a)), new("Second opinion", () => LookUpAsync(a)), .. Fine(a)],
            _ => [new("Check again", async () => { await Guard.AgainAsync(a, default); Host.Notify($"Checked {a.Name} again"); }), .. a.Kind == "download" ? [new Press("Second opinion", () => LookUpAsync(a))] : Array.Empty<Press>(), new("Show file", () => Host.ShowFile(a.Path))]
        };
        var item = new Item(a.Name, $"{a.Why}\n{a.When:g}{(file && a.Path.Length > 0 && !Guard.Downloads.Equals(Path.GetDirectoryName(a.Path), StringComparison.OrdinalIgnoreCase) ? $". {Guard.Plainly(a.Path)}" : "")}", Status.Info, buttons)
        {
            Of = a,
            Tags = [.. new[] { a.Kind switch { "app" => "New app", "startup" => "Starts with Windows", _ => "Download" }, a.From is { } from ? $"From {from}" : null, a.Signer is { } s ? $"Signed by {s}" : null, a.Size > 0 ? Verdicts.Size(a.Size) : null }.OfType<string>()]
        };
        item.WithPicture(a.Look == Status.Problem ? "ghost" : a.Kind switch { "app" => "box", "startup" => "flag", _ => "folder" }, a.Look == Status.Problem || a.Fate is not null || !a.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? null : a.Path);
        if (a.Open && file) Pickable(item);
        return a.Fate switch
        {
            "locked" => item.WithPill("Locked away", Status.Info),
            "deleted" => item.WithPill("Deleted", Status.Info),
            "blocked" => item.WithPill("Blocked by Defender", Status.Good),
            _ => a.Kept ? item.WithPill("You said it's fine", Status.Info)
            : item.WithPill(a.Look switch { Status.Problem => "Threat", Status.Attention => "Be careful", Status.Good => "Nothing found", _ => "Not checked" }, a.Look)
        };
    }

    static Press[] Fine(Arrival a) => a.Open ? [new("It's fine", () => KeepAsync(a))] : [];

    static async Task KeepAsync(Arrival a)
    {
        if (a.Look == Status.Problem && !await Host.Confirm($"Keep {a.Name}?", $"{a.Why}\n\nThis only takes it off the list. Defender can still block it.", "It's fine")) return;
        Guard.Keep(a, true);
    }

    static async Task DeleteAsync(Arrival a)
    {
        if (await Host.Confirm($"Delete {a.Name}?", "It's deleted for good and skips the Recycle Bin.", "Delete")) Report(await Task.Run(() => Guard.Delete(a)));
    }

    static async Task ReleaseAsync(Arrival a)
    {
        if (await Host.Confirm($"Put {a.Name} back?", $"{a.Why}\n\nIt goes back to where it was and can run again.", "Put it back")) Report(await Task.Run(() => Guard.Release(a)));
    }

    static async Task LookUpAsync(Arrival a)
    {
        if (await Task.Run(() => Guard.Fingerprint(a)) is not { } print) { await Host.Tell("The file isn't there any more", "It moved or changed since it was checked."); return; }
        if (!await Host.Confirm("Look it up on two sites?", "This opens both in your browser. They only get the file's fingerprint, never the file or its name.\n\n1.  VirusTotal shows what dozens of antivirus companies say about it.\n2.  Hybrid Analysis shows what it did when somebody ran it on a test PC. If it says 404 Page Not Found, it doesn't know the file.\n\nNot known means nobody has checked this file there yet. That's normal for something new or homemade, but it isn't a good sign for a popular app. You can upload a file there yourself, but others may then get to see it, so never upload anything private.", "Open both")) return;
        Host.Open(MainPages.SecondOpinion + print);
        Host.Open(MainPages.ThirdOpinion + print);
    }
}
