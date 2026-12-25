using System.Diagnostics;
using System.IO;

namespace Ironkeep;

/// <summary>One merlon of the score battlement.</summary>
public record Block(double Height, Status Look);

public class HealthPage : Page
{
    // Top to foundation. What everything else rests on is at the bottom.
    static readonly string[] order = ["Passwords", "Privacy", "Startup", "Updates", "Backup", "Storage", "Firewall", "Antivirus"];
    CancellationTokenSource? running;
    Press? firewall;
    string headline = "", subhead = "", lastChecked = "";
    Row selected;

    public HealthPage(Check[] checks) : base("Health", "M3,3 h3 v3 h2.5 v-3 h3 v3 h2.5 v-3 h3 v6 h-1.5 v8 h-11 v-8 h-1.5 z", "")
    {
        Rows = [.. checks.Select((c, i) => new Row(c, i % 2 == 1, () => { foreach (var r in Rows!) r.Refresh(); ShowHeadline(); }, [.. ButtonsFor(c)]))];
        Tower = [.. Rows.OrderBy(r => Array.IndexOf(order, r.Check.Name))];
        selected = Rows[0];
        CheckOrStop = new("Check all layers", () => { if (running is null) _ = RunAsync(); else running.Cancel(); });
        Guide = new(this);
        Walk = new(this);
        ShowHeadline();
    }

    /// <summary>Set when an update went in, so Health asks Windows Update again.</summary>
    public static bool Updated { get; set; }
    public Row[] Rows { get; }
    public Row[] Tower { get; }
    public Row Selected { get => selected; set { if (value is not null) Set(ref selected, value); } }
    public Guide Guide { get; }
    public Walk Walk { get; }
    public Press CheckOrStop { get; }
    public event Action? Checked;
    public bool Running => running is not null;
    public bool AllGood => Rows.All(r => r.Done && r.Mark is Status.Good or Status.Info) && Rows.All(r => r.Done);
    public string Headline { get => headline; private set => Set(ref headline, value); }
    public string Subhead { get => subhead; private set => Set(ref subhead, value); }
    public string LastChecked { get => lastChecked; private set => Set(ref lastChecked, value); }

    int? Total(ICollection<string> accepted) => Rows.All(r => r.Done) ? Score.Total(Rows.Select(r => (r.Check.Name, r.Report)), accepted) : null;
    int? Mine => Total(Store.Settings.Accepted);
    public string ScoreText => Mine is { } n ? $"{n}" : "–";
    public string ScoreWord => Rows.All(r => r.Done) ? Score.Word(Mine) : "Checking";
    public string ScoreSpoken => Mine is { } n ? $"Your score is {n} out of 100, {Score.Word(n)}" : "No score yet";
    public string StrictText => Total([]) is { } n ? $"{n}" : "–";
    public bool ShowStrict => Store.Settings.ShowStrictScore;
    public string ScoreHint
    {
        get
        {
            if (Mine is not { } mine) return "";
            if (mine == 100) return "Nothing left to do.";
            var best = Rows.Where(r => r.Report is { Status: not Status.Unknown }).Select(r => (r.Check.Name, Left: Score.Weight(r.Check.Name) - Score.Earned(r.Check.Name, r.Report!, Store.Settings.Accepted))).MaxBy(x => x.Left);
            return $"Biggest gain: {best.Name}, up to {Math.Max(1, Math.Round(best.Left)):0} {(Math.Round(best.Left) <= 1 ? "point" : "points")}.";
        }
    }
    public IReadOnlyList<Block> Blocks
    {
        get
        {
            const int count = 25;
            var look = Mine switch { null => Status.Info, >= 75 => Status.Good, >= 60 => Status.Attention, _ => Status.Problem };
            var full = (int)Math.Round((Mine ?? 0) / 100.0 * count);
            return [.. Enumerable.Range(0, count).Select(i => new Block(i % 2 == 0 ? 15 : 10, i < full ? look : Status.Info))];
        }
    }

    IEnumerable<Press> ButtonsFor(Check c)
    {
        yield return new($"Go to {(c.Name == "Antivirus" ? "Security" : c.Name)}", () => Host.Go(c.Name == "Antivirus" ? "Security" : c.Name), true);
        if (c.Name == "Antivirus") yield return new("Quick scan", () => Actions.ScanAsync(false));
        if (c.Name == "Firewall") yield return firewall = new("Turn firewall on", async () => { await Actions.FirewallAsync(); await RunAsync(); }) { Shown = false };
        if (c.Name is not ("Passwords" or "Backup")) yield return new(c.OpenLabel, () => Host.Open(c.OpenUri));
    }

    protected override Task LoadAsync() { _ = RunAsync(); return Task.CompletedTask; }
    protected override TimeSpan Fresh => TimeSpan.Zero; // quick, and it's the page that has to be right

    /// <summary>Coming back here picks up what changed on other pages, without starting everything over.</summary>
    protected override async Task AgainAsync()
    {
        if (running is not null) return;
        // Asking Windows Update takes a while, so only after Ironkeep installed something.
        var updated = Updated;
        Updated = false;
        if (updated) Checks.AskAgain();
        await Task.WhenAll(Rows.Where(r => r.Check.Name != "Updates" || updated).Select(r => RunOneAsync(r, default)));
        foreach (var r in Rows) r.Refresh();
        ShowHeadline();
        Checked?.Invoke();
    }

    public async Task RunAsync()
    {
        if (running is not null) return;
        using var stop = running = new();
        Checks.AskAgain();
        Changed(nameof(Running));
        LastChecked = "";
        foreach (var row in Rows) row.Report = null;
        ShowHeadline();
        await Task.WhenAll(Rows.Select(row => RunOneAsync(row, stop.Token)));
        running = null;
        Changed(nameof(Running));
        LastChecked = $"Checked at {DateTime.Now:t}";
        // Open on what needs you most.
        if (selected.Mark < Status.Attention) Selected = Rows.MaxBy(r => r.Mark)!;
        ShowHeadline();
        Checked?.Invoke();
    }

    /// <summary>Looks at one area again, after something in it changed.</summary>
    public async Task CheckAsync(string area) { if (Rows.FirstOrDefault(r => r.Check.Name == area) is { } row) await RunOneAsync(row, default); Checked?.Invoke(); }

    /// <summary>Counts again after you said you're fine with something.</summary>
    public void Refresh() { foreach (var r in Rows) r.Refresh(); ShowHeadline(); }

    async Task RunOneAsync(Row row, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var started = Environment.TickCount64;
        try
        {
            // shortcut: a Windows call that hangs keeps its background thread after we give up on it.
            // Move the checks to a separate process if that ever shows up in practice.
            row.Report = await Task.Run(() => row.Check.Run(limit.Token)).WaitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            row.Report = Ironkeep.Report.Failed(stop.IsCancellationRequested ? "You stopped this check." : "Windows took too long to answer. Try again.");
        }
        catch (Exception e) // one failed check must not take the others down
        {
            Log.Error("check", e);
            row.Report = Ironkeep.Report.Failed($"Windows returned an error: {(e.InnerException ?? e).Message}");
        }
        if (row.Check.Name == "Firewall" && firewall is { } turn) turn.Shown = row.Report!.Status >= Status.Attention;
        Log.Write("check", $"{row.Check.Name}: {row.Mark}, {row.Summary} ({Environment.TickCount64 - started} ms)");
        ShowHeadline();
    }

    void ShowHeadline()
    {
        // Things you're fine with no longer lead the page.
        (Headline, Subhead) = Verdicts.Headline([.. Rows.Select(r => (r.Check.Name, r.Report is { } x ? x with { Status = r.Mark } : null))]);
        Changed(null);
        Guide.Refresh();
        Walk.Refresh();
    }
}

/// <summary>Things more than one page can start.</summary>
public static class Actions
{
    static IHost Host => Observable.Host;

    static void Report(Outcome o)
    {
        if (o.Worked) Host.Notify(o.Say, o.Change is { } c && Fixes.CanUndo(c) ? [c] : null);
        else _ = Host.Tell("Nothing changed", o.Say);
    }

    public static async Task FirewallAsync()
    {
        if (await Host.Confirm("Turn on Windows Firewall?", "This turns it on for every type of network. Windows will ask for your permission next.\n\nYou can undo this in History.", "Turn on"))
            Report(await Fixes.TurnOnFirewallAsync());
    }

    static async Task<bool> DefenderInChargeAsync()
    {
        if (await Task.Run(Checks.Defender) is { RealTime: true }) return true;
        await Host.Tell("Defender isn't your antivirus right now", "Another antivirus is in charge of this PC, or Defender is turned off. Open Windows Security to see which.");
        return false;
    }

    const string Window = "\n\nWindows will ask for your permission, then a black window shows the progress. It closes when it's done.";

    public static async Task ScanAsync(bool full)
    {
        if (!await DefenderInChargeAsync()) return;
        if (!await Host.Confirm(full ? "Start a full scan?" : "Start a quick scan?",
            (full ? "This checks every file and can take a few hours. You can keep using your PC." : "This checks the places malware usually hides and takes a few minutes.") + Window, "Start scan")) return;
        await ResultAsync(await Admin.ScanAsync(full));
    }

    public static async Task ScanFolderAsync(string path)
    {
        if (!await DefenderInChargeAsync()) return;
        if (!await Host.Confirm("Scan this now?", $"{path}{Window}", "Start scan")) return;
        await ResultAsync(await Admin.ScanAsync(path));
    }

    static async Task ResultAsync(int? code)
    {
        switch (code)
        {
            case null: await Host.Tell("The scan didn't start", "You said no to the Windows prompt."); break;
            case 0: Host.Notify("Scan finished, nothing left to remove"); break;
            case 2: await Host.Tell("The scan found something", "It's listed under Threats on the Security page, where you can remove it."); break;
            default: await Host.Tell("The scan stopped early", $"Defender ended with code {code}. Try it from Windows Security."); break;
        }
    }

    public static async Task OfflineScanAsync()
    {
        if (!await DefenderInChargeAsync()) return;
        if (await Host.Confirm("Restart and scan?", "Your PC restarts and Defender checks it before Windows loads, which catches malware that hides while Windows is running. It takes about 15 minutes.\n\nSave your work first. Windows will ask for your permission next.", "Restart and scan"))
            await Admin.OfflineScanAsync();
    }

    /// <summary>Everything worth knowing before the first restore point, then does it all with one Windows prompt.</summary>
    public static async Task RestorePointAsync()
    {
        var on = await Task.Run(Restore.IsOn);
        var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        var gb = Restore.Suggest(drive.TotalSize, drive.AvailableFreeSpace);
        if (on ? !await Host.Confirm("Create a restore point?", $"Windows saves its settings and system files, so you can go back to them if something breaks. Your own files aren't included, so it doesn't replace a backup.\n\nSystem Protection is already on.{(Store.Settings.RestoreSpace is { } space ? $" {space}" : "")} It usually takes a minute, and Windows keeps each point for up to 60 days.\n\nWindows will ask for your permission next.", "Create")
            : !await Host.Confirm("Turn on restore points?", $"Windows can go back to how it is today if an update, driver or app breaks something. That needs System Protection, which is off on this PC.\n\nIronkeep turns it on for {drive.Name.TrimEnd('\\')} and makes the first point:\n- Space: at most {gb} GB of the {Verdicts.Size(drive.AvailableFreeSpace)} you have free. That's a limit, not a reservation. Most points are much smaller.\n- Windows removes the oldest one when it needs room, and after about 60 days.\n- Your own files aren't saved or changed.\n\nIf you turn it on in Windows' own window instead, it may show a general warning about System Protection. That's normal, and you can go on.\n\nYou can change the space later in History. Windows will ask for your permission next.", "Turn on and create")) return;
        var code = await (on ? Admin.RestorePointAsync() : Admin.RestoreSetUpAsync(gb));
        if (code is 0 or 2 or 5) Store.Remember(new() { Title = "Created a restore point", Kind = "note" });
        switch (code)
        {
            case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); break;
            case 0: Host.Notify("Restore point created"); break;
            case 2: await Host.Tell("There's already one from today", "Windows only makes one restore point a day, so you're covered."); break;
            case 5: await Host.Tell("Restore point created", "Windows didn't accept the space limit yet. Set it in History, under Restore points."); break;
            default: await Host.Tell("Windows didn't make one", "Turn it on yourself:\n\n1.  Search for \"Create a restore point\" in Start and open it.\n2.  Choose your C: drive, then Configure.\n3.  Choose \"Turn on system protection\". If Windows shows a general warning, that's normal. Go on.\n4.  Move the Max Usage slider to about 3%, then OK.\n5.  Come back here and try again."); break;
        }
    }

    /// <summary>Asks apps to close, then offers to end the ones that didn't. False when nothing was closed.</summary>
    public static async Task<bool> EndAsync(IReadOnlyList<Busy> apps) => await MayEndAsync(apps) && await EndNowAsync(apps);

    static string Name(Busy b) => b.Path is null ? b.Name : Trust.NameOf(b.Path);

    public static async Task<bool> MayEndAsync(IReadOnlyList<Busy> apps)
    {
        if (apps.Count == 0) { Host.Notify("Tick some apps first"); return false; }
        return await Host.Review($"End {apps.Count} {(apps.Count == 1 ? "app" : "apps")}?", [.. apps.Select(b => ($"{Name(b)}, {Verdicts.Size(b.Memory)}", "Close"))], "Ironkeep asks each one to close, like pressing its X. Save your work in them first.", "End them");
    }

    /// <summary>Only after a yes to the question above.</summary>
    public static async Task<bool> EndNowAsync(IReadOnlyList<Busy> apps)
    {
        var left = (await Task.WhenAll(apps.Select(async b => (App: b, Left: await Boost.CloseAsync(b, false))))).Where(x => x.Left > 0).Select(x => x.App).ToList();
        if (left.Count > 0 && await Host.Review($"{left.Count} still running. End them anyway?", [.. left.Select(b => (Name(b), "Still open"))], "Some apps keep going in the background, or are waiting for you to save something. Look for a question from them first.\n\nEnding them now loses anything that isn't saved.", "End anyway"))
            left = [.. (await Task.WhenAll(left.Select(async b => (App: b, Left: await Boost.CloseAsync(b, true))))).Where(x => x.Left > 0).Select(x => x.App)];
        if (left.Count > 0) await Host.Tell($"{apps.Count - left.Count} of {apps.Count} closed", $"Still running: {string.Join(", ", left.Select(Name))}."); else Host.Notify(apps.Count == 1 ? $"{Name(apps[0])} is closed" : $"{apps.Count} apps are closed");
        return left.Count < apps.Count;
    }

    /// <summary>Startup entries that open this app.</summary>
    public static IEnumerable<StartupApp> StartsWith(Busy b, IEnumerable<StartupApp> starts) => starts.Where(s => s.Exe is { } exe && b.Path is { } path && (exe.Equals(path, StringComparison.OrdinalIgnoreCase)
        // Discord and others start through a small updater that sits in the folder above the app itself.
        || Path.GetDirectoryName(exe) is { Length: > 3 } folder && Disk.Inside(path, folder) && !Disk.Inside(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), folder) && Path.GetFileName(folder).Equals(b.Name, StringComparison.OrdinalIgnoreCase)));

    public static async Task StopStartingAsync(IReadOnlyList<Busy> apps)
    {
        if (apps.Count == 0) { Host.Notify("Tick some apps first"); return; }
        var starts = await Task.Run(Startup.List);
        var found = apps.SelectMany(b => StartsWith(b, starts)).Where(s => s.Enabled).Distinct().ToList();
        var rest = apps.Where(b => !StartsWith(b, starts).Any(s => s.Enabled)).Select(b => b.Path is null ? b.Name : Trust.NameOf(b.Path)).ToList();
        if (found.Count == 0) { Host.Notify(rest.Count == 1 ? $"{rest[0]} doesn't start with Windows, so there's nothing to turn off" : "None of these start with Windows, so there's nothing to turn off"); return; }
        if (!await Host.Review($"Stop {found.Count} {(found.Count == 1 ? "app" : "apps")} from starting with Windows?", [.. found.Select(s => (s.Called, s.CanChange ? "Turning off" : "Only in Windows' settings"))], $"{(rest.Count > 0 ? $"{string.Join(", ", rest)} {(rest.Count == 1 ? "doesn't" : "don't")} start with Windows, so {(rest.Count == 1 ? "it isn't" : "they aren't")} listed.\n\n" : "")}They stay installed and keep running for now. You can undo this in History.", "Turn off")) return;
        var done = found.Where(s => s.CanChange).Select(s => Fixes.SetStartup(s, false)).ToList();
        if (done.Count > 0) Host.Notify($"{done.Count} {(done.Count == 1 ? "app doesn't" : "apps don't")} start with Windows any more", [.. done.Select(d => d.Change).OfType<Change>()]);
        if (found.Any(s => !s.CanChange)) Host.Open("ms-settings:startupapps");
    }

    /// <summary>Clears what Linux can do without, then offers to give the room back to Windows.</summary>
    public static async Task CleanLinuxAsync(Distro d, Item line)
    {
        try
        {
            line.Work($"Looking inside {d.Name}");
            if (await Linux.MeasureAsync(d) is not { } sizes) { await Host.Tell($"{d.Name} didn't answer", "Open it once in Terminal to see if it starts, then try again."); return; }
            line.Finish();
            var lines = Linux.Spare.Where(s => sizes.GetValueOrDefault(s.Id) >= 1 << 20)
                .Select(s => new Item(s.Name, s.Detail) { Of = s.Id, OnPick = () => { }, Picked = s.Safe }.WithPicture("linux").WithPill(Verdicts.Size(sizes[s.Id]), Status.Info)).ToList();
            if (lines.Count > 0)
            {
                if (!await Host.Choose($"Clear these in {d.Name}?", "Ironkeep only clears what you tick. It never touches tools, packages, wordlists or anything you haven't deleted yourself.", lines, "Clear them")) return;
                var chosen = lines.Where(l => l.Picked).Select(l => (string)l.Of!).ToList();
                if (chosen.Count > 0)
                {
                    line.Work($"Clearing {Verdicts.Size(chosen.Sum(id => sizes[id]))}");
                    if (await Linux.ClearAsync(d, chosen) is not { } left) { await Host.Tell("Not everything was cleared", $"{d.Name} stopped before it was done. Try again."); return; }
                    Store.Remember(new() { Title = $"Cleared {Verdicts.Size(Math.Max(0, chosen.Sum(id => sizes[id] - left.GetValueOrDefault(id))))} in {d.Name}", Kind = "note" });
                    sizes = left;
                    line.Finish();
                }
            }
            else Host.Notify($"There's nothing worth clearing in {d.Name}");
            await ShrinkLinuxAsync(d, line, sizes.GetValueOrDefault("used"));
        }
        finally { line.Finish(); }
    }

    static bool shrinking;
    /// <summary>Below this, the gain isn't worth any risk. Swapped out by tests.</summary>
    public static long WorthShrinking { get; set; } = 5L << 30;

    /// <summary>Makes a checked copy, lets WSL shrink the disk, and puts the copy back if Linux isn't healthy afterwards.</summary>
    public static async Task ShrinkLinuxAsync(Distro d, Item line, long used)
    {
        if (shrinking) { Host.Notify("Ironkeep is already working on a Linux disk"); return; }
        line.Finish();
        var copy = Linux.CopyOf(d);
        if (File.Exists(copy)) { await Host.Tell("There's still a safety copy from last time", $"Check that {d.Name} works, then delete that copy on the Developer page. After that you can shrink again."); return; }
        var before = new FileInfo(d.Disk).Length;
        var drive = new DriveInfo(Path.GetPathRoot(d.Disk)!);
        var gain = Math.Max(0, before - used);
        if (used <= 0) { await Host.Tell("Nothing changed", $"{d.Name} didn't say how much of its disk it uses, so Ironkeep can't tell if shrinking is worth it."); return; }
        // Every shrink has some risk, so it has to be worth it.
        if (gain < WorthShrinking || gain < before / 10) { await Host.Tell("Shrinking isn't worth it", $"{d.Name}'s disk file is {Verdicts.Size(before)}, and Linux uses about {Verdicts.Size(used)} of that. Shrinking would only give back about {Verdicts.Size(gain)}, so leave it as it is."); return; }
        if (!Linux.CanShrink((await Linux.RunAsync(["--version"])).Output))
        {
            if (await Host.Confirm("Update WSL first?", $"Shrinking would give back about {Verdicts.Size(gain)}, but doing that safely needs WSL 3.0.1 or newer. Updating closes every Linux window, so save your work there first.\n\nWhen it's done, press Free up space again.", "Update WSL")) await Tools.ShowAsync(Linux.Wsl, ["--update"]);
            return;
        }
        if (drive.AvailableFreeSpace < before + (5L << 30)) { await Host.Tell("Not enough room for a safety copy", $"Ironkeep won't shrink {d.Name} without one. It needs {Verdicts.Size(before + (5L << 30))} free on {drive.Name}, and there's {Verdicts.Size(drive.AvailableFreeSpace)}."); return; }
        if (!await Host.Confirm($"Shrink {d.Name}'s disk?", $"You'd get back about {Verdicts.Size(gain)}. {drive.Name.TrimEnd('\\')} has {Verdicts.Size(drive.AvailableFreeSpace)} free now{(drive.AvailableFreeSpace > drive.TotalSize / 5 ? ", so there's no need to do this today" : "")}.\n\n1.  Ironkeep checks {d.Name}, then shuts Linux down. Save your work there first.\n2.  It copies the whole disk, {Verdicts.Size(before)}, and checks the copy byte for byte.\n3.  WSL's own tool shrinks the disk.\n4.  Ironkeep starts {d.Name} twice, reads every file's details and writes a test file. If anything is wrong, the copy goes back by itself.\n\nSo there's always one whole {d.Name} that shrinking never touched. Shrinking still isn't free of risk, so back up to another drive first if you can't replace what's in there.\n\nA bar shows how long is left. Don't use Linux or turn off your PC until it's done.", "Shut down Linux and shrink")) return;
        shrinking = true;
        Task Tell(string title, string text) { line.Finish(); return Host.Tell(title, text); }
        try
        {
            line.Work("Step 1 of 5: checking it before anything changes");
            if (!await Linux.IsHealthyAsync(d)) { await Tell($"{d.Name} needs a look first", "It didn't start, or Linux already reports damage on its disk. Shrinking could make that worse, so nothing was changed. Copy your files out of it first."); return; }
            line.Work("Step 2 of 5: shutting down Linux");
            await Linux.RunAsync(["-d", d.Name, "-u", "root", "fstrim", "-a"]); // tells the disk file which parts are empty
            if (!await Linux.StopAsync(d)) { await Tell("Nothing changed", "Something keeps using Linux, such as Docker or an open Terminal tab. Close it and try again."); return; }
            var copying = true; // a late report mustn't bring this step's bar back
            await Linux.CopyAsync(d.Disk, copy, new Progress<double>(p => { if (copying) line.Work("Step 3 of 5: safety copy, keep Linux closed", p); }), default);
            copying = false;
            line.Work("Step 4 of 5: shrinking, keep Linux closed and your PC on");
            var code = (await Linux.RunAsync(["--manage", d.Name, "--compact"])).Code;
            line.Work("Step 5 of 5: starting it twice and checking for damage");
            var well = await Linux.IsHealthyAsync(d) && await Linux.StopAsync(d) && await Linux.IsHealthyAsync(d); // some damage only shows after a restart
            if (!well)
            {
                var back = await PutBackAsync(d);
                await Tell(back ? "Nothing was lost" : $"Don't open {d.Name} yet", back ? $"{d.Name} wasn't right after shrinking, so Ironkeep put the copy back. It's exactly as it was before." : $"{d.Name} wasn't right after shrinking, and something keeps its disk busy. Restart your PC, then choose Put it back on the Developer page. Your copy is safe.");
                return;
            }
            var now = new FileInfo(d.Disk).Length;
            if (code != 0 || now >= before)
            {
                File.Delete(copy); // nothing changed, and Linux just passed its check
                await Tell("It didn't get any smaller", code == 0 ? "Linux is using nearly all of it, so there was nothing to give back." : $"WSL couldn't shrink it, so {d.Name} stays as it was.");
                return;
            }
            Store.Remember(new() { Title = $"Shrank {d.Name}'s disk", Kind = "note" });
            await Tell($"{d.Name}'s disk is {Verdicts.Size(before - now)} smaller", $"It went from {Verdicts.Size(before)} to {Verdicts.Size(now)}. {d.Name} starts, and Linux reports no damage.\n\nThe safety copy still takes {Verdicts.Size(before)}. Use {d.Name} for a day or two, then delete the copy on the Developer page.");
        }
        finally { shrinking = false; line.Finish(); }
    }

    /// <summary>A checked copy of a whole Linux on a drive you choose. Changes nothing.</summary>
    public static async Task BackUpLinuxAsync(Distro d, Item line)
    {
        if (shrinking) { Host.Notify("Ironkeep is already working on a Linux disk"); return; }
        if (Host.PickFolder($"Choose where the copy of {d.Name} goes, such as an external drive") is not { } folder) return;
        if (Keybase.WhyNot(Path.Combine(folder, "x")) is { } no) { await Host.Tell("Not that folder", no); return; }
        if (Path.GetPathRoot(folder) is not [_, ':', ..] root) { await Host.Tell("Not that folder", "Choose a folder on a drive with a letter, such as D:."); return; }
        var size = new FileInfo(d.Disk).Length;
        var drive = new DriveInfo(root);
        if (drive.DriveFormat == "FAT32") { await Host.Tell("That drive can't hold it", "It uses FAT32, which stops at 4 GB for one file. Choose a drive with NTFS or exFAT."); return; }
        if (drive.AvailableFreeSpace < size + (1L << 30)) { await Host.Tell("Not enough room there", $"The copy needs {Verdicts.Size(size)}, and {drive.Name} has {Verdicts.Size(drive.AvailableFreeSpace)} free."); return; }
        var to = Path.Combine(folder, $"{d.Name} {DateTime.Now:yyyy-MM-dd HHmm}.vhdx");
        if (!await Host.Confirm($"Back up {d.Name}?", $"Ironkeep copies everything in {d.Name}, {Verdicts.Size(size)}, to:\n{to}\n\nThen it checks the copy byte for byte. {d.Name} itself isn't changed.{(string.Equals(root, Path.GetPathRoot(d.Disk), StringComparison.OrdinalIgnoreCase) ? $" That's the drive {d.Name} is already on, so the copy won't help if the drive breaks." : "")}\n\nThis shuts Linux down, so save your work there first. The copy isn't encrypted, so keep that drive somewhere safe.", "Shut down Linux and back up")) return;
        shrinking = true;
        Task Tell(string title, string text) { line.Finish(); return Host.Tell(title, text); }
        var copying = true;
        using var stop = new CancellationTokenSource();
        var buttons = line.Buttons;
        try
        {
            line.Work("Shutting down Linux");
            if (!await Linux.StopAsync(d)) { await Tell("Nothing was copied", "Something keeps using Linux, such as Docker or an open Terminal tab. Close it and try again."); return; }
            line.Buttons = [new Press("Stop", stop.Cancel)];
            await Linux.CopyAsync(d.Disk, to, new Progress<double>(p => { if (copying) line.Work("Copying and checking, keep Linux closed", p); }), stop.Token);
            Store.Remember(new() { Title = $"Backed up {d.Name}, {Verdicts.Size(size)}", Kind = "note" });
            await Tell($"{d.Name} is backed up", $"The copy matches byte for byte:\n{to}\n\nTo use it on this PC or another one, put a copy of it in its own folder, such as C:\\Linux, and run this in Terminal:\n\nwsl --import-in-place {d.Name}-copy \"C:\\Linux\\{Path.GetFileName(to)}\"");
        }
        finally { copying = shrinking = false; line.Buttons = buttons; line.Finish(); }
    }

    /// <summary>Erases a whole Linux. There's no way back, so you type its name first.</summary>
    public static async Task DeleteLinuxAsync(Distro d, Item line)
    {
        if (shrinking) { Host.Notify("Ironkeep is already working on a Linux disk"); return; }
        if (File.Exists(Linux.CopyOf(d))) { await Host.Tell("It still has a safety copy", $"That's from when its disk was shrunk. Delete the copy first, then {d.Name}, so nothing is left behind."); return; }
        var size = File.Exists(d.Disk) ? $" You get back {Verdicts.Size(new FileInfo(d.Disk).Length)}." : "";
        if (!await Host.ConfirmTyped($"Delete {d.Name} for good?", $"This is the Linux you open in Terminal, in:\n{d.Folder}\n\nIt isn't a VMware or VirtualBox machine. Those are listed separately, even if one has the same name.\n\nEverything inside is erased right away: files, tools, notes and settings.{size} It does not go to the Recycle Bin, and nothing brings it back. If you might need anything from it, cancel and press Back up first.", d.Name, "Delete it")) return;
        shrinking = true;
        line.Work($"Deleting {d.Name}");
        try
        {
            if (!await Linux.DeleteAsync(d)) { line.Finish(); await Host.Tell($"{d.Name} is still there", "WSL couldn't delete it. Close every Linux window and Docker, then try again."); return; }
            Store.Remember(new() { Title = $"Deleted {d.Name}, a whole Linux", Kind = "note" });
            Host.Notify($"{d.Name} is deleted");
            // Otherwise Defender would keep skipping a place that's empty now.
            if (Linux.Places(d) is { Count: > 0 } places && places.Any(p => Store.Settings.Trusted.Contains(p, StringComparer.OrdinalIgnoreCase))) await Fixes.TrustAsync(d.Name, places, false);
        }
        finally { shrinking = false; line.Finish(); }
    }

    public static async Task DeleteMachineAsync(Vm m, IReadOnlyList<Vm> all, Item line)
    {
        line.Work($"Checking {m.Name}");
        var no = await Task.Run(() => Vms.WhyNot(m, all));
        line.Finish();
        if (no is not null) { await Host.Tell($"{m.Name} can't go yet", no); return; }
        if (!await Host.Confirm($"Delete {m.Name}?", $"This is the {m.Maker} machine in:\n{m.Folder}\n\nIts whole folder moves to the Recycle Bin, {Verdicts.Size(m.Size)}, with everything saved inside the machine. You can put it back from there. The space comes back once you empty the bin. If it's too big for the bin, Windows asks before it deletes anything for good.{(Vms.InOneDrive(m.Folder) ? "\n\nIt's in OneDrive, so it also goes from OneDrive online." : "")}\n\nThe Linux you open in Terminal is separate and stays.", "Delete")) return;
        line.Work($"Moving {m.Name} to the Recycle Bin");
        try { Report(await Vms.DeleteAsync(m, all)); } finally { line.Finish(); }
    }

    static async Task<bool> PutBackAsync(Distro d)
    {
        if (!await Linux.StopAsync(d)) return false;
        File.Move(Linux.CopyOf(d), d.Disk, overwrite: true);
        return true;
    }

    /// <summary>The safety copy from the last time, with both ways to be done with it. Null when there isn't one.</summary>
    public static Item? SafetyCopy(Distro d, Func<Task> again)
    {
        if (shrinking || new FileInfo(Linux.CopyOf(d)) is not { Exists: true } copy) return null;
        return new Item($"Safety copy of {d.Name}", $"From {copy.LastWriteTime:g}, just before its disk was shrunk. Delete it once you've used {d.Name} and everything is there.", Status.Info,
            new Press("Put it back", async () =>
            {
                if (!await Host.Confirm($"Put {d.Name} back?", $"{d.Name} becomes exactly what it was on {copy.LastWriteTime:g}. Everything you did in it since then is lost.\n\nThis closes every Linux window.", "Put it back")) return;
                if (await PutBackAsync(d)) { Store.Remember(new() { Title = $"Put {d.Name} back from its safety copy", Kind = "note" }); Host.Notify($"{d.Name} is back to how it was"); }
                else await Host.Tell("Nothing changed", "Something keeps using Linux, such as Docker or an open Terminal tab. Close it and try again.");
                await again();
            }),
            new Press("Delete the copy", async () =>
            {
                if (!await Host.Confirm("Delete the safety copy?", $"This frees {Verdicts.Size(copy.Length)}. It can't be undone, so open {d.Name} first and check that your files are there.", "Delete it")) return;
                File.Delete(copy.FullName);
                Store.Remember(new() { Title = $"Deleted {d.Name}'s safety copy, {Verdicts.Size(copy.Length)}", Kind = "note" });
                await again();
            })).WithPicture("linux").WithPill(Verdicts.Size(copy.Length), Status.Info);
    }

    /// <summary>Before and after, one line each.</summary>
    public static IEnumerable<object> Difference(Reading before, Reading after) => Speed.Compare(before, after).Select(c => new Item(c.What, $"Before: {c.Before}").WithPill($"Now {c.After}", c.Better ? Status.Good : Status.Info));

    public static async Task<bool> InstallAsync(string app, string id, string about, string source = "winget")
    {
        if (Winget.Exe is null) { await Host.Tell("Windows' app installer is missing", "Get \"App Installer\" from the Microsoft Store, then try again."); return false; }
        if (!await Host.Confirm($"Install {app}?", $"{about}\n\nIt comes from Windows' own app catalog. A window shows the progress and may ask you to accept its terms.", "Install")) return false;
        var code = await Winget.InstallAsync(id, source);
        if (code == 0) { Store.Remember(new() { Title = $"Installed {app}", Kind = "note" }); Host.Notify($"{app} is installed"); return true; }
        await Host.Tell($"{app} wasn't installed", $"The installer ended with code 0x{code:X}. Try again, or install it from its official website.");
        return false;
    }

    /// <summary>Asks for a typed word before optional diagnostic data goes off, because Windows makes that hard to take back.</summary>
    public static Task<bool> MayEndDiagnosticsAsync() => Host.ConfirmTyped("Turn off optional diagnostic data?",
        "Microsoft gets less information about how you use this PC, but you lose the way back to Smart App Control.\n\nMicrosoft says it can only be turned on again while this data is on. Otherwise you'd have to reset or reinstall Windows. Turning this switch back on later may not be enough.\n\nIf you might want Smart App Control again, choose Cancel. Leaving this on doesn't lower your score.", "confirm", "Turn it off");

    /// <summary>Everything the AI advisor may pick from right now.</summary>
    public static List<Suggestion> Suggestions(HealthPage health)
    {
        var list = new List<Suggestion>();
        Report? Area(string name) => health.Rows.FirstOrDefault(r => r.Check.Name == name)?.Report;
        if (Area("Firewall")?.Status >= Status.Attention) list.Add(new("firewall-on", "Turn firewall on", "turn on Windows Firewall", FirewallAsync));
        foreach (var s in Privacy.All.Where(s => s.Sharing == true && !s.Managed && s.Id != Privacy.Diagnostics))
            list.Add(new($"privacy-{s.Id}", $"Turn off {s.Title}", $"turn off {s.Title}. {s.Detail}", async () => Report(await Fixes.SetPrivacyAsync(s, false))));
        list.Add(new("quick-scan", "Start quick scan", "run a quick malware scan", () => ScanAsync(false)));
        list.Add(new("restore-point", "Create restore point", "save a Windows restore point", RestorePointAsync));
        list.Add(new("see-updates", "Go to Updates", "look at Windows, driver and app updates", () => { Host.Go("Updates"); return Task.CompletedTask; }));
        list.Add(new("free-space", "Go to Storage", "find large and duplicate files to free up space", () => { Host.Go("Storage"); return Task.CompletedTask; }));
        list.Add(new("review-startup", "Go to Startup", "stop apps from starting with Windows", () => { Host.Go("Startup"); return Task.CompletedTask; }));
        list.Add(new("see-apps", "Go to Apps", "remove apps they don't need, including extras that came with Windows", () => { Host.Go("Apps"); return Task.CompletedTask; }));
        if (Store.Settings.BackupTo is null) list.Add(new("set-up-backup", "Go to Backup", "set up an encrypted backup, there isn't one yet", () => { Host.Go("Backup"); return Task.CompletedTask; }));
        return list;
    }
}

public class PrivacyPage : Page
{
    readonly Group switches = new("What Windows shares and shows"), sensors = new("Who used your camera and microphone", "Windows keeps this list itself. Apps from other user accounts aren't in it.") { Folds = true };

    public PrivacyPage() : base("Privacy", "M1,10 C5,3.5 15,3.5 19,10 C15,16.5 5,16.5 1,10 Z M10,7 a3,3 0 1 0 0.01,0 Z", "What Windows shares about you, and the ads it shows you. Tick what you want to change, then review it.") =>
        Basket = new("change ticked", "changes ticked", "Nothing changes until you apply", "Review and apply", ApplyAsync, ClearPicks);

    protected override Task LoadAsync()
    {
        Groups.Add(switches);
        Groups.Add(sensors);
        sensors.Offer(new Press("Camera settings", () => Host.Open("ms-settings:privacy-webcam")), new Press("Microphone settings", () => Host.Open("ms-settings:privacy-microphone")));
        Top.Add(new("Tick everything that's on", () => { foreach (var i in switches.Items.OfType<Item>()) if (i is { CanPick: true, Accepted: false, Locked: false, Of: PrivacySwitch { Sharing: not false, Id: not Privacy.Diagnostics } }) i.Picked = true; }));
        Top.Add(new("Open privacy settings", () => Host.Open("ms-settings:privacy")));
        return AgainAsync();
    }

    protected override async Task AgainAsync()
    {
        switches.With([.. Privacy.All.Select(Line)]);
        Recount();
        var used = await Task.Run(() => Checks.Try(Sensors.Recent) ?? []);
        sensors.With([.. used.Take(15).Select(object (u) => new Item(u.App, u.Program ?? "From the Microsoft Store, or part of Windows.") { Tags = [u.Sensor] }.WithPicture(u.Sensor == "Camera" ? "camera" : "sound", u.Program)
            .WithPill(u.Stopped is { } when ? $"{when:g}" : "Using it now", u.Stopped is null ? Status.Attention : Status.Info))]);
        if (sensors.Items.Count == 0) sensors.Items.Add(new Item("Nobody has used them", "Windows has no record of any app using your camera or microphone."));
    }

    object Line(PrivacySwitch s)
    {
        var now = s.Sharing;
        var key = $"Privacy: {s.Title}";
        var fine = now == true && Store.Settings.Accepted.Contains(key);
        var note = s.Managed ? " A policy on this PC controls this." : now is null ? " Windows is using its own default." : s.NeedsAdmin ? " Windows asks for permission to change this." : "";
        var scored = s.Id != Privacy.Diagnostics;
        var item = new Item(s.Title, s.Detail + note, Status.Info, now != true || !scored ? [] : [new Press(fine ? "Count it again" : "I'm fine with this", async () =>
        {
            if (fine) Store.Settings.Accepted.Remove(key); else Store.Settings.Accepted.Add(key);
            Store.Settings.PrivacyReviewed = true;
            Store.Save();
            await AgainAsync();
        })])
        { Of = s, Locked = s.Managed, Accepted = fine, Tags = scored ? [] : ["Not in your score"], Change = now == false ? "Off → On" : now is null ? "Default → Off" : "On → Off" };
        return Pickable(item.WithPill(now switch { true => "Sharing", false => "Private", _ => "Not set" }, now switch { true => fine || !scored ? Status.Info : Status.Attention, false => scored ? Status.Good : Status.Info, _ => Status.Unknown }));
    }

    async Task ApplyAsync()
    {
        var picked = Picked.Select(i => (Switch: (PrivacySwitch)i.Of!, i.Change)).ToList();
        if (!await Host.Review($"Change {Count(picked.Count, "setting", "settings")}?", [.. picked.Select(p => (p.Switch.Title, p.Change!.EndsWith("On", StringComparison.Ordinal) ? "Turning on" : "Turning off"))],
            $"{(picked.Any(p => p.Switch.NeedsAdmin) ? "Windows asks for permission for diagnostic data. " : "")}You can undo each one in History.", "Apply")) return;
        if (picked.Any(p => p.Switch is { Id: Privacy.Diagnostics, Sharing: not false }) && !await Actions.MayEndDiagnosticsAsync()) picked.RemoveAll(p => p.Switch.Id == Privacy.Diagnostics);
        if (picked.Count == 0) return;
        var done = new List<(string, Outcome)>();
        foreach (var (s, _) in picked) done.Add((s.Title, await Fixes.SetPrivacyAsync(s, s.Sharing == false)));
        Store.Settings.PrivacyReviewed = true;
        Store.Save();
        await AgainAsync();
        await ReportAsync(done, $"Changed {Count(done.Count, "setting", "settings")}");
    }
}

public class StartupPage : Page
{
    readonly Group mine = new("Starts for you"), everyone = new("Starts for everyone on this PC", "Windows needs admin rights to change these, so use its own Startup page.");

    public StartupPage() : base("Startup", "M10,2 V9.5 M5.6,5 A7,7 0 1 0 14.4,5", "Apps that open when you sign in. Fewer means a faster start. Stopping one doesn't uninstall it.") =>
        Basket = new("change ticked", "changes ticked", "You can undo it in History", "Review and apply", ApplyAsync, ClearPicks);

    protected override Task LoadAsync()
    {
        Top.Add(new("Open startup settings", () => Host.Open("ms-settings:startupapps")));
        Groups.Add(mine);
        Groups.Add(everyone);
        mine.With(new Item("Looking at each app", "Checking who made it and whether its signature is valid.").Wait());
        return AgainAsync();
    }

    protected override async Task AgainAsync()
    {
        var apps = await Task.Run(Startup.List);
        mine.With([.. apps.Where(a => a.CanChange).Select(Line)]);
        everyone.With([.. apps.Where(a => !a.CanChange).Select(Line)]);
        if (mine.Items.Count == 0) mine.Items.Add(new Item("No apps start just for you", "Apps from the Microsoft Store are only listed in Windows' own Startup page."));
        if (everyone.Items.Count == 0) everyone.Items.Add(new Item("None"));
        Recount();
    }

    object Line(StartupApp a)
    {
        var fine = a.Warning is not null && Store.Settings.Accepted.Contains($"Startup: {a.Name}");
        var item = new Item(a.Called, string.Join(" ", new[] { a.About, a.Warning }.OfType<string>().DefaultIfEmpty("Nothing says what this is. Look it up before you keep it.")), a.Warning is not null && !fine ? Status.Attention : Status.Info,
            [.. a.Warning is not null && Trust.IsLocal(a.Exe) && File.Exists(a.Exe) ? new[] { new Press("Scan it", () => Actions.ScanFolderAsync(a.Exe!)), new Press("Show file", () => Host.ShowFile(a.Exe!)) } : [],
             .. a.Warning is not null ? new[] { new Press(fine ? "Count it again" : "I'm fine with this", async () => { var key = $"Startup: {a.Name}"; if (fine) Store.Settings.Accepted.Remove(key); else Store.Settings.Accepted.Add(key); Store.Save(); await AgainAsync(); }) } : []])
        {
            Of = a,
            Accepted = fine,
            Change = a.Enabled ? "On → Off" : "Off → On",
            Tags = a.Signer is { } s ? [$"Signed by {s}"] : a.Publisher is { } p ? [$"Says it's by {p}", "Not signed"] : ["Not signed"]
        };
        item.WithPicture(a.Warning is null ? "app" : "ghost", a.Exe).WithPill(a.Enabled ? "On" : "Off", a.Enabled ? Status.Good : Status.Problem);
        return a.CanChange ? Pickable(item) : item;
    }

    async Task ApplyAsync()
    {
        var picked = Picked.Select(i => (StartupApp)i.Of!).ToList();
        if (!await Host.Review($"Change {Count(picked.Count, "app", "apps")}?", [.. picked.Select(a => ($"{a.Called} starts with Windows", a.Enabled ? "Turning off" : "Turning on"))], "The apps stay installed, and you can still open them yourself.", "Apply")) return;
        var done = picked.Select(a => (a.Called, Fixes.SetStartup(a, !a.Enabled))).ToList();
        await AgainAsync();
        await ReportAsync(done, $"Changed {Count(done.Count, "app", "apps")}");
    }
}

public class StoragePage : Page
{
    readonly Press move;
    public StoragePage() : base("Storage", "M3,4 h14 v12 h-14 z M3,12 h14 M6,14 h2.5", "See what fills your drives and clear what you don't need. Your own files always go to the Recycle Bin first.") =>
        Basket = new("thing ticked", "things ticked", "Only what you tick is touched", "Review and clear", CleanAsync, ClearPicks, move = new("Move to a folder", MoveAsync) { Shown = false });

    readonly Group drives = new("Your drives"), care = new("Drive care", "Windows' own tools, one click away. Each one asks for permission and shows its progress."), special = new("Shred a file for good"),
        rescue = new("Get a deleted file back", "Look in the Recycle Bin first. If it isn't there, Microsoft's free recovery tool may still find it. Save as little as you can to that drive until you're done."),
        timer = new("Clean on a schedule", "Caches and old temporary files only. It never empties the Recycle Bin.") { Folds = true };
    readonly Group map = new("Your files", "See what's using your space, as a list or as blocks, and find things you can let go."), save = new("Ways to save space"),
        temp = new("Clean up", "Tick what to clear. If a browser is still running, Ironkeep offers to end it first.");
    Explorer? files;
    List<Idea> ideas = [];
    long uncounted; // on the drives, but not in the map
    (int Count, long Size) unused; // apps you may not need
    Item? doing; // what's being compared right now
    CancellationTokenSource? working;

    /// <summary>Every drive in or plugged into this PC. Not network or online drives, which are kept somewhere else.</summary>
    public static List<DriveInfo> Drives() => [.. DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady && !Keybase.Owns(d.Name))];
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string System => Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";

    protected override Task LoadAsync()
    {
        foreach (var g in new[] { drives, map, temp, timer, care, rescue, special }) Groups.Add(g);
        temp.Offer(TickAll(temp));
        Ready();
        care.With(
            new Item("Optimize the drive", "Tidies an SSD or defragments a hard drive, whichever yours needs. Windows does this weekly, so once is enough.", Status.Info, new Press("Optimize", () => CareAsync("Optimize this drive?", "It's safe to keep working while it runs.", Admin.OptimizeAsync, "The drive is optimized"))).WithPicture("disk"),
            new Item("Look for drive errors", "Checks how files are stored and fixes small mistakes while Windows keeps running.", Status.Info, new Press("Check", () => CareAsync("Check this drive for errors?", "It can take a few minutes. Windows keeps running.", Admin.CheckDriveAsync, "No errors found"))).WithPicture("shield"),
            new Item("Repair Windows", "Replaces damaged system files with fresh copies from Microsoft. Good for crashes and odd behavior.", Status.Info, new Press("Repair", () => CareAsync("Repair Windows' own files?", "It downloads what it needs from Microsoft and can take half an hour. Your files and apps aren't touched.", _ => Admin.RepairAsync(), "Windows' files are healthy"))).WithPicture("windows"));
        special.With(new Item("Shred a file", "Overwrites it before deleting, so it's very hard to get back.", Status.Info, new Press("Choose a file", ShredAsync)).WithPicture("bin"));
        Field lost = null!;
        lost = new("What was it called?", "report, holiday.jpg, or *.jpg for every photo", new Press("Look for it", () => RecoverAsync(lost.Text, false), true));
        rescue.With(new Item("Find it by name", "Windows keeps a log of recently deleted file names. Ironkeep can show it, without anything from Windows or your apps. Windows asks for permission.", Status.Info, [.. Drives().Select(d => new Press(Drives().Count > 1 ? $"Look on {d.Name.TrimEnd('\\')}" : "Show deleted files", () => DeletedAsync(d.Name[..2].ToUpperInvariant()))).Take(4)]).WithPicture("bin"),
            lost, new Item("Still not found?", "A thorough search reads the whole drive, so it can take hours. It also helps with formatted drives and USB sticks.", Status.Info, new Press("Search thoroughly", () => RecoverAsync(lost.Text, true))).WithPicture("disk"),
            new Item("Recycle Bin", "Deleted files usually wait here first.", Status.Info, new Press("Open Recycle Bin", () => Host.Open("shell:RecycleBinFolder"))).WithPicture("bin"));
        Timer();
        return AgainAsync();
    }

    protected override async Task AgainAsync()
    {
        drives.With([.. Drives().Select(d => new DriveBar(d.Name.TrimEnd('\\'), d.TotalSize, d.AvailableFreeSpace))]);
        if (working is null) Ready();
        if (temp.Items.Count == 0) temp.With(new Item("Adding up what can go").Wait());
        var sizes = await Task.Run(() => Cleanup.All.Where(s => s.Id is "temp" or "bin" || s.Folders().Count > 0).Select(s => (Spot: s, Size: Safe(() => Cleanup.Measure(s, default)))).Where(x => x.Size > 0 || x.Spot.Id is "temp" or "bin").Select(x => (x.Spot, x.Size, Open: Cleanup.OpenApp(x.Spot) is not null)).ToList());
        var browsers = await Task.Run(() => Cleanup.Browsers.Where(b => b.Caches().Count > 0 && Cleanup.BrowserExe(b) is not null).DistinctBy(b => b.Program).ToList());
        temp.With([.. sizes.Select(x =>
        {
            var item = new Item(x.Spot.Name, !x.Open ? x.Spot.Detail : $"{x.Spot.Detail} It's running right now, maybe in the background. Ironkeep can end it first.") { Of = x.Spot, Tags = [x.Spot.Tag], Change = Verdicts.Size(x.Size) }.WithPicture(x.Spot.Drawing).WithPill(x.Size == 0 ? "Empty" : Verdicts.Size(x.Size), x.Size == 0 ? Status.Good : Status.Info);
            return x.Size == 0 ? item : Pickable(item);
        }), new Item("Windows update leftovers", "Update files Windows kept to share with other PCs. Windows asks for permission.", Status.Info, new Press("Clear", async () =>
        {
            switch (await Admin.ClearDeliveryAsync()) { case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); break; case 0: Host.Notify("Cleared Windows update leftovers"); break; default: await Host.Tell("Nothing changed", "Windows couldn't clear them right now. Try again after a restart."); break; }
        })).WithPicture("windows"), new Item("Old Windows update files", "Copies of parts that newer updates replaced. Windows decides what's safe to remove, and it can take ten minutes. You can't uninstall those older updates afterwards.", Status.Info, new Press("Clear", async () =>
        {
            if (!await Host.Confirm("Clear old update files?", "Windows' own cleanup tool runs in a black window. Leave it open until it closes by itself.\n\nWindows will ask for your permission next.", "Start")) return;
            switch (await Admin.ClearOldUpdatesAsync()) { case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); break; case 0: Store.Remember(new() { Title = "Cleared old Windows update files", Kind = "note" }); Host.Notify("Old update files are cleared"); break; case var code: await Host.Tell("It didn't finish", $"Windows' cleanup tool ended with code {code}. Restart your PC and try again."); break; }
        })).WithPicture("windows"), new Item("Browser history and cookies", "Ironkeep leaves these alone. Clearing cookies signs you out of websites, and cleared history can't come back. Your browser lets you choose exactly what goes, and from when.", Status.Info,
            [.. browsers.Select(b => new Press($"Open {b.Name}", () => HistoryAsync(b)))]).WithPicture("globe")]);
        Recount();
        static long Safe(Func<long> read) { try { return read(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; } }
    }

    static async Task HistoryAsync(Browser b)
    {
        if (!await Host.Confirm($"Clear history or cookies in {b.Name}?", $"When {b.Name} opens, press Ctrl + Shift + Delete. Choose what to clear and how far back, and leave Passwords unticked.", $"Open {b.Name}")) return;
        if (Cleanup.BrowserExe(b) is { } exe) global::System.Diagnostics.Process.Start(exe)?.Dispose();
    }

    void Timer()
    {
        var s = Store.Settings;
        var next = s.CleanEvery is null ? null : Schedule.Next(Schedule.Cleaning);
        var on = s.CleanEvery is not null && next is not null;
        var spots = Schedule.Allowed.Where(x => x.Id == "temp" || Checks.Try(x.Folders) is { Count: > 0 });
        timer.With([new Item("Scheduled cleaning", on ? $"Next: {next:f}, or when your PC is next on.{(s.LastClean is { } last ? $" Last: {last}." : "")}" : s.CleanEvery is null ? "Off. Turn it on and Windows starts Ironkeep for a moment to clear what you choose below." : "Windows doesn't have the schedule any more. Turn it on again.")
                .WithSwitch(on, async want => { var o = await Task.Run(() => Schedule.Set(want ? s.CleanEvery ?? "Weekly" : null)); Report(o); Timer(); return o.Worked ? want : on; }),
            .. !on ? [] : new object[] { new Item("How often", "At noon, only when plugged in. Browsers that are open are skipped until next time.", Status.Info, [.. Schedule.Often.Select(f => new Press(f, async () => { Report(await Task.Run(() => Schedule.Set(f))); Timer(); }, s.CleanEvery == f))]) },
            .. !on ? [] : spots.Select(object (x) => new Item(x.Name, x.Detail).WithPicture(x.Drawing).WithSwitch(Schedule.Chosen(x), want => { Schedule.Choose(x, want); return Task.FromResult(want); }))]);
    }

    static string SystemDrive => System.TrimEnd('\\').ToUpperInvariant();

    async Task CareAsync(string title, string body, Func<string, Task<int?>> run, string worked)
    {
        if (!await Host.Confirm(title, $"{body}\n\nWindows will ask for your permission, then a black window shows the progress.", "Start")) return;
        switch (await run(SystemDrive))
        {
            case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); break;
            case 0: Host.Notify(worked); break;
            case var code: await Host.Tell("It didn't finish cleanly", $"The Windows tool ended with code {code}. Restart your PC and try once more. If it happens again, make sure your backup is current."); break;
        }
    }

    async Task ShredAsync()
    {
        if (Host.PickFile("Choose a file to shred", "All files|*.*") is not { } path) return;
        var cloud = Environment.GetEnvironmentVariable("OneDrive") is { Length: > 0 } od && Disk.Inside(path, od) ? "\n\nIt's in OneDrive. Copies may still be in OneDrive's own recycle bin and version history." : "";
        if (!await Host.Confirm($"Shred {Path.GetFileName(path)}?", $"{path}{cloud}\n\nThis can't be undone, and it skips the Recycle Bin.\n\nOn an SSD, small pieces can survive even this. Turning on device encryption in Windows is what really protects old files.", "Shred it")) return;
        Report(await Task.Run(() => Cleanup.ShredAsync(path, null, default)));
    }

    readonly Group gone = new("Recently deleted");
    List<DeletedFile> deleted = [];

    /// <summary>Lists what Windows remembers deleting. Names and dates only: getting the contents back is a second step, and it can fail.</summary>
    async Task DeletedAsync(string drive)
    {
        if (!await Host.Confirm($"Show what was deleted on {drive}?", "Windows writes down the name of every file it deletes, in a log with a fixed size. When it's full, the oldest names go first, so on a busy PC it often covers days to a few weeks.\n\nIt only has names. Most SSDs wipe the contents of a deleted file soon after, so the file itself often can't come back. USB sticks and hard drives have better odds.\n\nNothing is changed. Windows will ask for your permission next, and a black window shows while it reads.", "Show them")) return;
        if (await Deleted.AskAsync(drive) is not var (found, since)) { await Host.Tell("Nothing to show", "You said no to the Windows prompt."); return; }
        deleted = found;
        var search = new Field("Search deleted files", "Part of a name, or .jpg", new Press("Search", () => ShowDeleted(gone.Items.OfType<Field>().First().Text)));
        gone.With(search);
        gone.Detail = $"{Count(found.Count, "file", "files")} on {drive}. {(since is { } s ? $"Windows' log on this drive goes back to {s.ToLocalTime():MMMM d, yyyy, h:mm tt}. Anything deleted before that isn't in it." : "The log is empty.")} Windows' own files and app files are left out.";
        if (!Groups.Contains(gone)) Groups.Insert(Groups.IndexOf(rescue) + 1, gone);
        ShowDeleted("");
    }

    void ShowDeleted(string words)
    {
        var hits = deleted.Where(d => d.Name.Contains(words.Trim(), StringComparison.OrdinalIgnoreCase)).Take(60).ToList();
        gone.With([gone.Items.OfType<Field>().First(), .. hits.Select(object (d) => new Item(Guard.Plainly(d.Name), $"{d.Folder ?? "Its folder is gone too"}\nDeleted {d.When.ToLocalTime():d MMMM yyyy, h:mm tt}", Status.Info, new Press("Try to get it back", () => RecoverAsync(d.Name, false, d.Folder))).WithPicture(Savings.Kind(d.Name).Drawing))]);
        if (hits.Count == 0) gone.Items.Add(new Item("Nothing with that name", "It may have been deleted before Windows' log starts, or moved instead of deleted."));
    }

    async Task RecoverAsync(string name, bool thorough, string? from = null)
    {
        if (!File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winfr.exe"))
            && !await Actions.InstallAsync("Windows File Recovery", "9N26S50LN705", "Microsoft's free tool for getting deleted files back.", "msstore")) return;
        if ((from ?? Host.PickFolder("Which folder was it in? Choose the whole drive if you're not sure")) is not { } folder) return;
        if (Disk.RecoverFilter(folder, name) is not { } filter) { await Host.Tell("Say a bit more", "Type part of the file's name, or something like *.jpg for every photo. To search a whole drive, a name or type is needed."); return; }
        var drive = folder[..2].ToUpperInvariant();
        if (Host.PickFolder($"Where should found files go? Choose a different drive than {drive}") is not { } to) return;
        if (!Trust.IsLocal(to) || to[..2].Equals(drive, StringComparison.OrdinalIgnoreCase)) { await Host.Tell("Choose a different drive", $"Saving to {drive} could overwrite the very file you're looking for. A USB stick works well."); return; }
        if (!await Host.Confirm(thorough ? "Start a thorough search?" : "Look for it now?", $"Looking for: {filter} on {drive}\nFound files go to: {to}\n\n{(thorough ? "This can take hours. " : "This can take a while. ")}Windows will ask for your permission, then a window shows the progress. Your existing files aren't changed.", "Start")) return;
        var code = await Admin.RecoverAsync(drive, filter, Path.TrimEndingDirectorySeparator(to), thorough);
        switch (code)
        {
            case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); break;
            case 0: Host.ShowFile(to); Host.Notify("Search finished. Look for a folder that starts with Recovery"); break;
            case 3: await Host.Tell("Windows File Recovery isn't ready yet", "If you just installed it, wait a minute and try again. Otherwise, open the Microsoft Store and make sure it's installed."); break;
            default: await Host.Tell("The search didn't finish", $"The tool ended with code {code}. You can also run it yourself: open Terminal as administrator and paste the command below.", $"winfr {drive} \"{Path.TrimEndingDirectorySeparator(to)}\" {(thorough ? "/extensive" : "/regular")} /n \"{filter}\""); break;
        }
    }

    void Ready()
    {
        var all = Drives();
        map.Offer(new Press(all.Count > 1 ? "Look at all drives" : $"Look at all of {System.TrimEnd('\\')}", () => MapAsync([.. Drives().Select(d => d.Name)]), true), new Press("Only my files", () => MapAsync([Home])), new Press("Choose a folder", async () => { if (Host.PickFolder("Choose a folder to look at") is { } f) await MapAsync([f]); }));
    }

    async Task<T> WorkAsync<T>(Group where, string title, long of, Func<IProgress<(int Files, long Bytes)>, CancellationToken, T> work)
    {
        using var stop = working = new();
        var line = new Item(title, null, Status.Info, new Press("Stop", stop.Cancel)).Work("Starting");
        where.With(line);
        where.Offer();
        var progress = new Progress<(int Files, long Bytes)>(p => { if (line.Working) line.Work($"{p.Files:N0} files, {Verdicts.Size(p.Bytes)}{(of > 0 ? $" of about {Verdicts.Size(of)}" : "")}", of > 0 ? Math.Min(0.99, (double)p.Bytes / of) : null); });
        try { return await Task.Run(() => work(progress, stop.Token)); }
        catch { where.With(); throw; }
        finally { working = null; line.Finish(); }
    }

    async Task MapAsync(IReadOnlyList<string> places)
    {
        if (places.Count == 0) return;
        await StopWorkAsync();
        ScanResult result;
        List<Idea> found;
        // For whole drives, what's in use is known up front, so the difference shows what Windows keeps to itself.
        var whole = Drives().Where(d => places.Contains(d.Name)).Sum(d => d.TotalSize - d.AvailableFreeSpace);
        try
        {
            result = await WorkAsync(map, $"Reading {(places.Count == 1 ? places[0] : $"{places.Count} drives")}", whole, (p, stop) =>
            {
                Owners.Know(Installed.Merge(Installed.List(), Checks.Try(Games.List) ?? []));
                var clock = Stopwatch.StartNew();
                var read = Disk.Scan(places, p, stop);
                Log.Write("map", $"read {read.Files.Count:N0} files on {string.Join(" ", places)} in {clock.Elapsed.TotalSeconds:0.0} s");
                return read;
            });
            found = await Task.Run(() => Savings.Find(result, Guard.Downloads, DateTime.UtcNow, Disk.KeepsOpened));
        }
        catch { if (files is not null) { map.With(files); Total(); } throw; } // stopped, so the last one is still what's ticked
        finally { Ready(); }
        if (files is not null) { files.Ticked -= Recount; files.Filtered -= ShowIdeas; }
        files = new(result, Disk.KeepsOpened);
        files.Ticked += Recount;
        files.Filtered += ShowIdeas;
        (ideas, uncounted) = (found, whole > 0 ? Math.Max(0, whole - result.Root.Size) : 0);
        twins.Clear();
        map.With(files);
        if (result.Hidden.Count > 0) map.Items.Add(new Item($"{Count(result.Hidden.Count, "folder is", "folders are")} private to Windows", $"{(uncounted > 1 << 30 ? $"They hold about {Verdicts.Size(uncounted)}. " : "")}No program gets to look inside, Ironkeep included.", Status.Info, new Press("What are these?", () => PrivateAsync(result.Hidden))).WithPicture("windows"));
        Recount();
        ShowIdeas();
        if (!Groups.Contains(save)) Groups.Insert(Groups.IndexOf(map) + 1, save);
        await Task.WhenAll(TwinsAsync(), AppsAsync());
    }

    /// <summary>Stops comparing files, so whatever you just pressed can start right away.</summary>
    async Task StopWorkAsync() { if (working is { } now) await now.CancelAsync(); while (working is not null) await Task.Delay(50); }

    static Task PrivateAsync(IReadOnlyList<string> hidden) => Host.Tell("What Windows keeps to itself", $"{string.Join("\n", Disk.Explain(hidden).Select(x => $"- {x.What}: {Count(x.Count, "folder", "folders")}"))}\n\nThese aren't secrets about you. Windows locks them so that no app, and no malware, can change them.\n\nCan you give Ironkeep access? It's possible to take them over from Windows, but please don't. Updates and restore points can break, and any malware on your PC would get the same access.\n\nThe safe ways to get space back from them:\n- Restore points: set a smaller limit in History.\n- Old Windows update files: under Clean up on this page.\n- Store apps: uninstall them on the Apps page.");

    async Task AppsAsync()
    {
        var found = await Task.Run(() => Installed.Everything().Where(a => Installed.Suggest(a, DateTime.UtcNow) is not null).ToList());
        unused = (found.Count, found.Sum(a => a.Size));
        ShowIdeas();
    }

    void Total() => map.Detail = files is not { Scan: var s } ? null : $"{s.Files.Count:N0} files, {Verdicts.Size(s.Root.Size)}. Tick anything, in as many folders as you like, then review it at the bottom.";

    void ShowIdeas()
    {
        Total();
        // Drives you left out don't count here either.
        var ideas = this.ideas.Select(i => files is null ? i : i with { Files = [.. i.Files.Where(f => files.IsOn(f.In))], Folders = [.. i.Folders.Where(files.IsOn)] }).Where(i => i.Count > 0).ToList();
        var total = ideas.Sum(i => i.Size) + unused.Size;
        save.Detail = ideas.Count + unused.Count == 0 ? "Nothing stands out in what you mapped." : $"Up to {Verdicts.Size(total)}. Nothing is ticked until you say so.";
        save.With([.. ideas.Select(object (i) => new Item(i.Title, i.Why, Status.Info, new Press("Look", () => Look(i)), new Press("Tick all", () => { Look(i); files!.Tick(files.Rows, true); })) { Tags = [Count(i.Count, i.Folders.Count > 0 ? "folder" : "file", i.Folders.Count > 0 ? "folders" : "files")] }.WithPicture(i.Drawing).WithPill(Verdicts.Size(i.Size), Status.Info))]);
        save.Offer(new Press("Find photos that look alike", AlikeAsync), new Press("Ask the AI what to clear", AskAsync));
        if (unused.Count > 0) save.Items.Insert(0, new Item("Apps and games you may not need", "Ones you haven't used in months, and ones many people end up with by accident. They're removed with their own uninstaller.", Status.Info, new Press("Look", () => Host.Go("Apps"))) { Tags = [Count(unused.Count, "app", "apps")] }.WithPicture("game").WithPill(Verdicts.Size(unused.Size), Status.Info));
        foreach (var x in More()) save.Items.Add(x);
        if (doing is not null) save.Items.Insert(0, doing);
    }

    // For each extra copy: the one that stays, and all of them.
    readonly Dictionary<string, (FileRow Keep, List<FileRow> All, bool Exact)> twins = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Shows a copy beside the one that stays, after comparing every byte once more.</summary>
    async Task CompareAsync(FileRow f)
    {
        if (!twins.TryGetValue(f.Path, out var t)) return;
        Host.Notify("Comparing them again");
        var (same, sides) = await Task.Run(() => (!t.Exact || Disk.Fingerprint(f.Path, long.MaxValue, default) is { } a && a == Disk.Fingerprint(t.Keep.Path, long.MaxValue, default), Sides.Of(t.Keep, t.All.Where(x => x != t.Keep).OrderByDescending(x => x == f), Disk.KeepsOpened)));
        if (!same) { await Host.Tell("They aren't the same any more", "One of them changed or went away since the map was made. Map again to see it as it is now."); return; }
        var more = t.All.Count - sides.All.Count;
        if (await Host.Show(t.Exact ? "The same file, twice" : "These look alike", t.Exact
            ? $"Ironkeep compared every byte just now, and they match. Names don't matter for that.\n\n{(files!.Scan.IsPart(t.Keep.In) ? "The one that stays is part of an app or project. The extra copy isn't" : "Neither one is part of an app or project")}, as far as Ironkeep can tell.{(more > 0 ? $" There are {more} more copies." : "")}\n\nOnly the extra copy goes, and it waits in the Recycle Bin in case you want it back."
            : "This goes by looks, so they can be different photos. Look closely before you let one go.", sides, "Tick the extra copy") && files!.Rows.FirstOrDefault(r => r.Path == f.Path) is { } row) row.Picked = true;
    }

    void Look(Idea i) => files!.Show(i.Title, i.Folders.Select(f => ((FileRow?)null, (Folder?)f, (string?)null, (Func<string, string?>?)null)).Concat(i.Files.Select(f => ((FileRow?)f, (Folder?)null, notes.GetValueOrDefault(f.Path), lasts.GetValueOrDefault(f.Path)))), f => twins.ContainsKey(f.Path) ? new("Compare", () => CompareAsync(f)) : null);

    readonly Dictionary<string, string> notes = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Func<string, string?>> lasts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Space Windows and Linux hold on to, which isn't a file you can just delete.</summary>
    static IEnumerable<Item> More()
    {
        static long Length(string path) { try { return new FileInfo(path) is { Exists: true } f ? f.Length : 0; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; } }
        if (Length(Path.Combine(System, "hiberfil.sys")) is > 4L << 30 and var sleep)
            yield return new Item("Windows' sleep file", "Windows keeps room to save everything in memory. Shrinking it gives most of that back. Fast startup still works, but Hibernate goes away, so on a laptop save your work before the battery runs out.", Status.Info,
                new Press("Shrink it", async () => await SleepAsync(true)), new Press("Set it back", async () => await SleepAsync(false))).WithPicture("battery").WithPill(Verdicts.Size(sleep), Status.Info);
        foreach (var d in Checks.Try(Linux.List) ?? [])
            if (d.Version == 2 && Length(d.Disk) is > 5L << 30 and var size)
                yield return new Item($"{d.Name}'s disk file", "It grows as you use Linux, but never shrinks by itself. The Developer page clears what Linux doesn't need, then gives the room back to Windows.", Status.Info, new Press("Go to Developer", () => Host.Go("Developer"))).WithPicture("linux").WithPill(Verdicts.Size(size), Status.Info);
        if (Directory.Exists(Path.Combine(System, "Windows.old")))
            yield return new Item("Your previous Windows", "Kept after a big update so you can go back. Windows removes it safely under Temporary files.", Status.Info, new Press("Open cleanup", () => Host.Open("ms-settings:storagesense"))).WithPicture("windows");
    }

    static async Task SleepAsync(bool small)
    {
        if (!await Host.Confirm(small ? "Shrink the sleep file?" : "Set the sleep file back?", small ? "Hibernate disappears from the power menu until you set it back here. Normal sleep and fast startup aren't affected.\n\nWindows will ask for your permission next." : "Hibernate comes back, and the file grows again.\n\nWindows will ask for your permission next.", small ? "Shrink it" : "Set it back")) return;
        switch (await Admin.HibernateAsync(small)) { case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); break; case 0: Store.Remember(new() { Title = small ? "Shrank the sleep file" : "Set the sleep file back", Kind = "note" }); Host.Notify(small ? "The sleep file is smaller" : "The sleep file is back to normal"); break; default: await Host.Tell("Nothing changed", "Windows refused. Hibernation may be turned off on this PC, or its size was set by hand."); break; }
    }

    async Task TwinsAsync()
    {
        if (working is not null || files is null) return;
        var mine = files;
        using var stop = working = new();
        var line = new Item("Looking for duplicates", null, Status.Info, new Press("Stop", stop.Cancel)).Work("You can already use the list above");
        save.Items.Insert(0, doing = line);
        List<List<FileRow>> groups = [];
        try
        {
            var progress = new Progress<(int Files, double Share)>(p => { if (line.Working) line.Work($"{p.Files:N0} compared", p.Share); });
            groups = await Task.Run(() => Disk.Duplicates(mine.Scan.Files.ToList(), progress, stop.Token));
        }
        catch (OperationCanceledException) { }
        finally { working = null; doing = null; save.Items.Remove(line); line.Finish(); }
        if (groups.Count == 0 || files != mine) return;
        Extra("twins", "Extra copies of the same file", "Exactly the same contents. One copy of each always stays.", "box", groups, g => Savings.Keeper(g, Guard.Downloads, f => mine.Scan.IsPart(f.In)), (f, keep) => $"Same as {keep.Name} in {keep.In.Name}", LastCopy);
    }

    async Task AlikeAsync()
    {
        if (files is null) return;
        await StopWorkAsync();
        var mine = files;
        using var stop = working = new();
        var line = new Item("Comparing photos", null, Status.Info, new Press("Stop", stop.Cancel)).Work("Starting");
        save.Items.Insert(0, doing = line);
        List<List<FileRow>> groups;
        try
        {
            var progress = new Progress<(int Done, int Of)>(p => { if (line.Working) line.Work($"{p.Done:N0} of {p.Of:N0} photos", (double)p.Done / p.Of); });
            groups = await Task.Run(() =>
            {
                // shortcut: compares the 6,000 biggest photos, raise it if comparing them stays quick
                var photos = mine.Scan.Files.Where(f => !f.InCloud && f.Size > 30 << 10 && Savings.IsPhoto(f.Name) && !mine.Scan.IsPart(f.In) && !Disk.IsProtected(f.Path)).OrderByDescending(f => f.Size).Take(6000).ToList();
                var prints = new ulong?[photos.Count];
                var done = 0;
                // Only a few at once, because a big photo can take 200 MB of memory while it's open.
                Parallel.For(0, photos.Count, Disk.AtOnce(stop.Token, 6), i =>
                {
                    prints[i] = Savings.Look(photos[i].Path);
                    if (Interlocked.Increment(ref done) is var n && n % 25 == 0) ((IProgress<(int, int)>)progress).Report((n, photos.Count));
                });
                return Savings.Alike([.. photos.Zip(prints).Where(x => x.Second is not null).Select(x => (x.First, x.Second!.Value))]);
            });
        }
        finally { working = null; doing = null; save.Items.Remove(line); line.Finish(); }
        if (files != mine) return;
        if (groups.Count == 0) { Host.Notify("No photos that look alike"); return; }
        Extra("alike", "Photos that look alike", "Resized, edited or taken seconds apart. The biggest one of each is left out. Check them before you tick, because this goes by looks.", "photo", groups, g => g[0], (f, keep) => $"Looks like {keep.Name}", null);
        if (ideas.FirstOrDefault(i => i.Id == "alike") is { } alike) Look(alike); else Host.Notify("The only ones that look alike are part of apps or projects");
    }

    void Extra(string id, string title, string why, string drawing, List<List<FileRow>> groups, Func<List<FileRow>, FileRow> keeper, Func<FileRow, FileRow, string> note, Func<List<FileRow>, string, string?>? last)
    {
        var extra = new List<FileRow>();
        var parts = 0;
        foreach (var g in groups)
        {
            var keep = keeper(g);
            foreach (var f in g.Where(f => f != keep))
            {
                // Apps and projects keep their own copy of a file and look for it there, so those are never offered.
                if (files!.Scan.IsPart(f.In)) { parts++; continue; }
                extra.Add(f);
                twins[f.Path] = (keep, g, last is not null);
                notes[f.Path] = note(f, keep);
                if (last is not null) lasts[f.Path] = path => last(g, path);
            }
        }
        // A file is only counted once, and being a copy says more than being old.
        var paths = extra.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (parts > 0) why += $" {Count(parts, "more copy is", "more copies are")} part of apps or projects, so {(parts == 1 ? "it isn't" : "they aren't")} listed.";
        ideas = [.. ideas.Where(i => i.Id != id).Select(i => i with { Files = [.. i.Files.Where(f => !paths.Contains(f.Path))] }).Append(new(id, title, why, drawing, extra, [])).Where(i => i.Count > 0).OrderByDescending(i => i.Size)];
        ShowIdeas();
    }

    static string? Unchanged(FileRow f) => new FileInfo(f.Path) is { Exists: true } now && (now.Length != f.Size || now.LastWriteTimeUtc != f.Changed) ? "It changed since the map was made. Map again to see it as it is now." : null;

    /// <summary>Checked again at the last moment, so the final copy can never be removed as a "duplicate".</summary>
    static string? LastCopy(List<FileRow> group, string mine)
    {
        var print = Disk.Fingerprint(mine, long.MaxValue, default);
        return print is not null && group.Any(o => o.Path != mine && File.Exists(o.Path) && Disk.Fingerprint(o.Path, long.MaxValue, default) == print) ? null : "It's the last copy, so it stays.";
    }

    async Task AskAsync()
    {
        if (files is null) return;
        if (Advisor.Mine() is not { } ai) { await Host.Tell("Add your free AI key first", "Save a Groq or Gemini key on the Settings page, then come back."); return; }
        var now = DateTime.UtcNow;
        var map = files.Scan;
        var from = ideas.SelectMany(i => i.Files.Take(25).Select(f => (File: f, Idea: (string?)i.Title))).Concat(files.Scan.Files.Where(f => !f.InCloud && f.Size >= 100 << 20 && !map.IsPart(f.In) && !Disk.IsProtected(f.Path)).OrderByDescending(f => f.Size).Take(30).Select(f => (File: f, Idea: (string?)null)))
            .DistinctBy(x => x.File.Path).OrderByDescending(x => x.File.Size).Take(60).ToList();
        if (from.Count == 0) { await Host.Tell("Nothing to ask about", "There are no big or doubtful files in what you mapped."); return; }
        var drive = new DriveInfo(files.Scan.Drives[0].Path);
        var text = $"Drive: {Verdicts.Size(drive.TotalSize)}, {Verdicts.Size(drive.AvailableFreeSpace)} free.\nFiles:\n{string.Join("\n", from.Select((x, i) => $"f{i + 1}: {Savings.Describe(x.File, x.Idea, Guard.Downloads, now, Disk.KeepsOpened)}"))}";
        if (!await Host.Confirm($"Send this to {Store.Settings.Provider}?", $"File names and folders stay on this PC.\n\n{text}", "Send")) return;
        var thinking = new Item("The AI is looking at your files").Work("It sees kinds, sizes and dates");
        List<(int At, string Why)> picks;
        try { picks = await ai.ClearAsync(text, from.Count, default); } finally { thinking.Finish(); }
        if (picks.Count == 0) { await Host.Tell("The AI didn't pick anything", "It didn't see a file that's clearly safe to let go."); return; }
        foreach (var (at, why) in picks) notes[from[at].File.Path] = $"AI: {why}";
        files.Show("What the AI would clear", picks.Select(p => ((FileRow?)from[p.At].File, (Folder?)null, (string?)$"AI: {p.Why}", lasts.GetValueOrDefault(from[p.At].File.Path))));
        Host.Notify("Here's what the AI would clear. Nothing is ticked, and it can be wrong");
    }

    protected override void Recount()
    {
        if (Basket is null) return;
        var chosen = files?.Chosen() ?? [];
        Basket.Size = chosen.Count > 0 ? Verdicts.Size(chosen.Sum(c => c.Size)) : null;
        Basket.Count = Picked.Count() + chosen.Count;
        move.Shown = chosen.Count > 0; // caches and the Recycle Bin can't be moved
    }
    protected override void ClearPicks() { base.ClearPicks(); files?.Clear(); }

    static string CloudNote(IEnumerable<Entry> going) => Environment.GetEnvironmentVariable("OneDrive") is { Length: > 0 } od && going.Count(e => Disk.Inside(e.Path, od)) is > 0 and var n ? $"{Count(n, "of these is", "of these are")} in OneDrive, so {(n == 1 ? "it disappears" : "they disappear")} from your other devices too. " : "";

    async Task MoveAsync()
    {
        if (files?.Chosen() is not { Count: > 0 } going) { Host.Notify("Tick files or folders in the list first"); return; }
        if (Host.PickFolder("Move them where?") is not { } to) return;
        if (Disk.IsProtected(Path.Combine(to, "x")) || going.Any(g => g.IsFolder && Disk.Inside(to, g.Path))) { await Host.Tell("Choose another folder", "That one belongs to Windows or an app, or it's inside something you're moving."); return; }
        if (!await Host.Review($"Move {Count(going.Count, "thing", "things")}, {Verdicts.Size(going.Sum(g => g.Size))}?", [.. going.Select(g => (g.Path, g.SizeText))], $"{CloudNote(going)}They go to {to}. If a name is taken there, the moved one gets a number.", "Move them")) return;
        var problem = await Task.Run(() => going.Select(g => g.File is { } f ? Unchanged(f) : null).OfType<string>().FirstOrDefault() ?? Disk.Move([.. going.Select(g => g.Path)], to));
        var moved = going.Count(g => !File.Exists(g.Path) && !Directory.Exists(g.Path));
        files.Gone(going);
        ideas = [.. ideas.Select(i => i with { Files = [.. i.Files.Where(f => File.Exists(f.Path))], Folders = [.. i.Folders.Where(f => Directory.Exists(f.Path))] }).Where(i => i.Count > 0)];
        ShowIdeas();
        if (moved > 0) Store.Remember(new() { Title = $"Moved {Count(moved, "thing", "things")} to {to}", Kind = "note" });
        if (problem is not null) await Host.Tell($"{moved} of {going.Count} moved", problem); else Host.Notify($"Moved {Count(moved, "thing", "things")} to {to}");
    }

    async Task CleanAsync()
    {
        // The Recycle Bin goes last, so what this moves into it is cleared too.
        var spots = Picked.OrderBy(i => ((Spot)i.Of!).Id == "bin").Select(i => (Spot: (Spot)i.Of!, Size: i.Change)).ToList();
        var going = files?.Chosen() ?? [];
        var all = spots.Count + going.Count;
        if (!await Host.Review($"Clear {Count(all, "thing", "things")}{(going.Count > 0 ? $", {Verdicts.Size(going.Sum(g => g.Size))} of your files" : "")}?",
            [.. going.Select(g => ($"{g.Path}{(g.IsFolder ? $"  ({Count(g.Inside!.Files, "file", "files")})" : "")}, {g.SizeText}", "Recycle Bin")), .. spots.Select(p => ($"{p.Spot.Name}, {p.Size}", p.Spot.Tag))],
            spots.Any(p => p.Spot.Id == "bin") ? $"{CloudNote(going)}The Recycle Bin is emptied too, so files in it are gone for good after this{(going.Count > 0 ? ", including the ones in this list" : "")}." : $"{CloudNote(going)}{(going.Count > 0 ? "Your files go to the Recycle Bin, where you can get them back. " : "")}{(spots.Count > 0 ? "Apps rebuild their caches as they need them. Your passwords, cookies and history stay." : "")}".Trim(), "Clear them")) return;
        var done = new List<(string, Outcome)>();
        var busy = spots.Where(p => Cleanup.OpenApp(p.Spot) is not null).ToList();
        if (busy.Count > 0)
        {
            var names = string.Join(" and ", busy.Select(p => p.Spot.Name.Replace(" cache", "", StringComparison.Ordinal)));
            if (await Host.Confirm($"End {names} first?", $"{names} {(busy.Count == 1 ? "is" : "are")} still running. Most browsers keep going in the background after you close the window, so they open faster next time.\n\nIronkeep asks {(busy.Count == 1 ? "it" : "them")} to close, and ends what's left. Finish any download or form first. Ctrl + Shift + T brings your tabs back.", busy.Count == 1 ? "End it and clear" : "End them and clear"))
                foreach (var p in busy) await Cleanup.EndAsync(p.Spot);
            else spots.RemoveAll(busy.Contains);
        }
        if (going.Count > 0)
        {
            var last = going.Where(g => g.Last is not null).ToDictionary(g => g.Path, g => g.Last!, StringComparer.OrdinalIgnoreCase);
            var rows = going.Where(g => g.File is not null).ToDictionary(g => g.Path, g => g.File!.Value, StringComparer.OrdinalIgnoreCase);
            var folders = going.Where(g => g.IsFolder).Select(g => g.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var moving = new Item("Moving to the Recycle Bin").Work(Count(going.Count, "thing", "things"));
            try
            {
                done.Add(("Your files", await Task.Run(() => Fixes.Recycle([.. going.Select(g => (g.Path, g.Size))], going.Count == 1 ? going[0].Name : Count(going.Count, "thing", "things"),
                    recheck: p => Disk.WhyKeep(p, folders.Contains(p)) ?? (rows.TryGetValue(p, out var f) ? Unchanged(f) : null) ?? last.GetValueOrDefault(p)?.Invoke(p)))));
            }
            finally { moving.Finish(); }
            files!.Gone(going);
            ideas = [.. ideas.Select(i => i with { Files = [.. i.Files.Where(f => File.Exists(f.Path))], Folders = [.. i.Folders.Where(f => Directory.Exists(f.Path))] }).Where(i => i.Count > 0)];
            ShowIdeas();
        }
        var clearing = new Item("Cleaning up");
        try
        {
            foreach (var (p, at) in spots.Select((p, at) => (p, at)))
            {
                clearing.Work(p.Spot.Name, (double)at / spots.Count);
                done.Add((p.Spot.Name, await Task.Run(() => Cleanup.Clear(p.Spot))));
            }
        }
        finally { clearing.Finish(); }
        await AgainAsync();
        if (done.Count == 0) { Host.Notify("Nothing changed"); return; }
        await ReportAsync(done, done.Count == 1 ? done[0].Item2.Say : $"Cleared {Count(all, "thing", "things")}");
    }
}

public class UpdatesPage : Page
{
    readonly Group windows = new("Windows and drivers", "Drivers come from Windows Update, where Microsoft has checked them. Skip driver-updater websites."), devices = new("Devices with a problem"),
        apps = new("Your apps", "Looks up your installed apps in Windows' own catalog. This goes online."), drivers = new("Drivers you have", "Old isn't bad by itself. If Windows Update has nothing newer, you're up to date.") { Folds = true, Open = false };

    public UpdatesPage() : base("Updates", "M16.8,10 A6.8,6.8 0 1 1 14.2,4.7 M14.4,1.2 V5.2 H10.4", "Keep Windows, your drivers and your apps current. Old versions are how most malware gets in.") =>
        Basket = new("update ticked", "updates ticked", "App updates can't be undone", "Review and update", ApplyAsync, ClearPicks);

    protected override async Task LoadAsync()
    {
        Top.Add(new("Check again", async () => { Checks.AskAgain(); await ReadAsync(); Host.Notify("Checked again"); }));
        Top.Add(new("Open Windows Update", () => Host.Open("ms-settings:windowsupdate"), true));
        windows.Offer(new Press("Optional updates in Windows", () => Host.Open("ms-settings:windowsupdate-optionalupdates")));
        apps.Offer(TickAll(apps), new Press("Look for app updates", LookAsync));
        foreach (var g in new[] { windows, apps, drivers }) Groups.Add(g);
        await ReadAsync();
    }

    DateTime read;
    // Asking Windows takes a while, so coming right back doesn't ask again.
    protected override Task AgainAsync() => DateTime.UtcNow - read < TimeSpan.FromMinutes(5) ? Task.CompletedTask : ReadAsync();

    async Task ReadAsync()
    {
        read = DateTime.UtcNow;
        windows.Offer(windows.Buttons[^1]); // the button for all drivers is about the old list
        windows.With(new Item("Checking", "Reading what Windows Update already knows.").Wait());
        drivers.With(new Item("Reading your drivers").Wait());
        await Task.WhenAll(Fill(windows, WindowsLines), Fill(drivers, DriverLines), ProblemsAsync());
        ShowDrivers();
        Recount();
    }

    /// <summary>One button for every newer driver, when there are any.</summary>
    void ShowDrivers()
    {
        var ready = windows.Items.OfType<Item>().Where(i => i.CanPick).ToList();
        var link = windows.Buttons[^1];
        windows.Offer(ready.Count == 0 ? [link] : [new Press($"Update {Count(ready.Count, "driver", "drivers")}", async () => { ClearPicks(); foreach (var i in ready) i.Picked = true; await ApplyAsync(); }, true), link]);
    }

    static async Task Fill(Group group, Func<List<object>> read)
    {
        try { group.With([.. await Task.Run(read)]); }
        catch (Exception e) { Log.Error("updates", e); group.With(new Item("Couldn't check this", $"Windows returned an error: {(e.InnerException ?? e).Message}", Status.Unknown)); }
    }

    List<object> WindowsLines()
    {
        // KB2267602 is Defender's daily malware list. Windows installs it by itself.
        var waiting = Checks.Pending().Where(u => !u.Title.Contains("KB2267602", StringComparison.Ordinal)).ToList();
        // What's waiting still shows if the rest can't be read.
        var rest = Checks.Try(() => Checks.All.First(c => c.Name == "Updates").Run(default).Findings) ?? [new(Status.Unknown, "Windows didn't say when it last looked for updates", "Open Windows Update and choose Check for updates.")];
        return [.. waiting.OrderBy(u => u.Optional).Select(u => new Item(u.Title, Drivers.IsFirmware(u) ? "Firmware for your PC itself. Install it in Windows Update, with your charger plugged in." : u.Driver ? "A newer driver is ready. Tick it to install it from here." : "Ready in Windows Update.")
                { Of = u, OnPick = u.Driver && !Drivers.IsFirmware(u) && Guid.TryParse(u.Id, out _) ? Recount : null, Picture = new Art(Drivers.DrawingFor(u), !u.Optional || u.Driver), Tags = [u.Driver ? "Driver" : "Windows"] }
                .WithPill(u.Optional ? "Optional" : "Waiting", u.Optional ? Status.Info : Status.Attention)),
            .. rest.Where(f => !waiting.Any(u => u.Title == f.Title)).Select(f => new Item(f.Title, f.Detail.Length > 0 ? f.Detail : null, f.Status))];
    }

    static List<object> DriverLines()
    {
        var waiting = Checks.Try(Checks.Pending) ?? [];
        var found = Drivers.List().Select(object (d) =>
        {
            var newer = waiting.Any(u => Drivers.IsFor(u, d));
            var item = new Item(d.Name, $"Version {d.Version}{(d.Date is { } when ? $", from {when:MMMM yyyy}" : "")}") { Picture = new Art(Drivers.Drawing(d.Class) ?? "chip", newer), Tags = d.Maker is { } m ? [m] : [] };
            return newer ? item.WithPill("Newer one waiting", Status.Attention) : Drivers.Age(d.Date, DateTime.Now) is { Length: > 0 } age ? item.WithPill(age, Status.Info) : item;
        }).ToList();
        return found.Count > 0 ? found : [new Item("Only Microsoft's own drivers", "They update together with Windows.")];
    }

    async Task ProblemsAsync()
    {
        var bad = await Task.Run(() => Checks.Try(Checks.ProblemDevices)) ?? [];
        Groups.Remove(devices);
        if (bad.Count == 0) return;
        devices.With([.. bad.Select(f => new Item(f.Title, f.Detail, f.Status).WithPicture("chip"))]);
        Groups.Insert(1, devices);
    }

    async Task DriversAsync(List<PendingUpdate> picked)
    {
        var safe = Restore.IsOn();
        if (!await Host.Review($"Update {Count(picked.Count, "driver", "drivers")}?", [.. picked.Select(u => (u.Title, "From Windows Update"))],
            $"{(safe ? "Windows makes a restore point first, unless it already made one today, so you can go back if a driver gives you trouble." : "Restore points are off on this PC. Turning them on in History first gives you a way back if a driver gives you trouble.")}\n\nSave your work. Your screen may flicker, and Wi-Fi or sound can drop for a moment. If a driver has license terms, this accepts them.\n\nWindows will ask for your permission next.", "Update them")) return;
        var code = await Admin.InstallUpdatesAsync([.. picked.Select(u => u.Id!)], safe);
        switch (code)
        {
            case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); return;
            case 0 or 3: HealthPage.Updated = true; Checks.AskAgain(); Store.Remember(new() { Title = $"Updated {Count(picked.Count, "driver", "drivers")}", Kind = "note" }); await Host.Tell("Your drivers are updated", code == 3 ? "Restart your PC to finish." : "You can go on right away."); break;
            case 4: await Host.Tell("Windows doesn't offer these any more", "It may have just installed them, or taken them back."); break;
            default: await Host.Tell("Not every driver went in", "Open Windows Update to see which one stopped, and try again after a restart."); break;
        }
        await Fill(windows, WindowsLines);
        ShowDrivers();
        Recount();
    }

    async Task LookAsync()
    {
        if (Winget.Exe is null) { await Host.Tell("Windows' app installer is missing", "Get \"App Installer\" from the Microsoft Store, then try again."); return; }
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var looking = new Item("Looking for updates", null, Status.Info, new Press("Stop", stop.Cancel)).Work("This can take a minute");
        apps.With(looking);
        List<AppUpdate> found;
        try { found = await Winget.UpdatesAsync(stop.Token); } catch { apps.With(); throw; } finally { looking.Finish(); }
        Show(found, await Task.Run(Installed.List));
    }

    public void Show(IReadOnlyList<AppUpdate> found, IReadOnlyList<InstalledApp> installed)
    {
        apps.Detail = found.Count == 0 ? "Every app Windows can check is up to date." : $"{Count(found.Count, "app has", "apps have")} an update. Close an app before you update it.";
        apps.With([.. found.Select(object (u) =>
        {
            var app = installed.FirstOrDefault(a => a.Name.Equals(u.Name, StringComparison.OrdinalIgnoreCase)) ?? installed.FirstOrDefault(a => a.Name.StartsWith(u.Name.TrimEnd('…', ' '), StringComparison.OrdinalIgnoreCase));
            var item = new Item(u.Name, app?.About) { Of = u, Change = $"{u.Installed} → {u.Available}" }.WithPicture("app", app?.Icon).WithPill($"{u.Installed} → {u.Available}", Status.Info);
            return Winget.CanInstall(u.Id) ? Pickable(item) : item;
        })]);
        Recount();
    }

    async Task ApplyAsync()
    {
        if (PickedAs<PendingUpdate>() is { Count: > 0 } drivers) await DriversAsync(drivers);
        var picked = Picked.Where(i => i.Of is AppUpdate).ToList();
        if (picked.Count == 0) return;
        if (!await Host.Review($"Update {Count(picked.Count, "app", "apps")}?", [.. picked.Select(i => ($"{i.Title}: {i.Change}", "Can't be undone"))], "Each one opens its own window, one after another. Close the apps first so nothing is lost.", "Update")) return;
        var failed = new List<string>();
        foreach (var i in picked)
        {
            var u = (AppUpdate)i.Of!;
            if (await Winget.UpdateAsync(u.Id) is not 0) { failed.Add(u.Name); continue; }
            Store.Remember(new() { Title = $"Updated {u.Name} to {u.Available}", Kind = "note" });
            apps.Items.Remove(i);
        }
        Recount();
        if (failed.Count == 0) Host.Notify($"Updated {Count(picked.Count, "app", "apps")}");
        else await Host.Tell($"{picked.Count - failed.Count} of {picked.Count} updated", $"These stopped before they finished:\n\n{string.Join("\n", failed)}\n\nThe app may be open, or it may only update itself from its own menu.");
    }
}

public class PasswordsPage() : Page("Passwords", "M3,7 a4,4 0 1 0 8,0 a4,4 0 1 0 -8,0 M9.9,9.9 L17,17 M14,14 L16.4,11.6", "Your passwords live in KeePassXC, a free, open-source vault. Ironkeep never sees what's inside.")
{
    readonly Group maker = new("Make a password", "Made on this PC with secure random numbers, and never saved."), vault = new("Your vault"), move = new("Move your passwords in", "Pick where they are now.") { Folds = true, Open = Store.Settings.VaultPath is null }, breach = new("Has a password leaked?", "Checks it against billions of leaked passwords. Only the first 5 characters of its scrambled fingerprint are sent, never the password."),
        mail = new("Has your email address leaked?", "Looks it up in known breaches with XposedOrNot, a free service. This one needs your whole address, so it's sent when you press Check. The service says it doesn't keep it, and neither does Ironkeep."),
        keys = new("API keys for your scripts", "Save the key as the password of an entry called Groq, then paste this in PowerShell. It asks for your vault password, so no key sits in a file.");
    protected override Task LoadAsync()
    {
        foreach (var g in new[] { vault, maker, move, breach, mail, keys }) Groups.Add(g);
        maker.With(new Generator());
        move.With([.. Imports.All.Select(s => new Item(s.Name, null, Status.Info, new Press("Show me how", () => MoveAsync(s))))]);
        Field field = null!;
        field = new("Password to check", "", new Press("Check", async () =>
        {
            var password = field.Text;
            field.Text = "";
            if (password.Length == 0) { Host.Notify("Type a password first"); return; }
            var times = await Advisor.TimesBreachedAsync(password, default);
            breach.With(field, times > 0
                ? new Item($"Found in leaks {times:N0} {(times == 1 ? "time" : "times")}", "Attackers try leaked passwords first. Change it everywhere you use it.", Status.Problem)
                : new Item("Not in any known leak", "That doesn't make it strong. Long and never reused is what counts.", Status.Good));
        }), secret: true);
        breach.With(field);
        ShowLeaks(null);
        return AgainAsync();
    }

    /// <summary>The place to type an address, and what the last one turned up. Null means nothing was checked yet.</summary>
    void ShowLeaks(List<Breach>? found)
    {
        Field address = null!;
        address = new("Email address", "", new Press("Check", async () =>
        {
            var typed = address.Text.Trim();
            if (typed.Length == 0) { Host.Notify("Type an email address first"); return; }
            ShowLeaks(await Advisor.BreachesAsync(typed, default));
        }));
        mail.With([address,
            .. found switch
            {
                null => Array.Empty<Item>(),
                [] => [new Item("Not in any breach this service knows", "It can't see every leak, so keep using a different password for every site.", Status.Good)],
                _ => [new Item($"Found in {Count(found.Count, "breach", "breaches")}", "Change your password on these sites and anywhere else you used it. Then turn on two-step sign-in, starting with your email account.", found.Any(b => b.Passwords) ? Status.Problem : Status.Attention),
                    .. found.Take(60).Select(b => new Item(b.Year is { } y ? $"{b.Name} ({y})" : b.Name, b.Leaked.Count > 0 ? $"Leaked: {string.Join(", ", b.Leaked)}." : "It doesn't say what was in this one.", b.Passwords ? Status.Problem : Status.Attention))]
            },
            new Item("Hear about the next one", "Have I Been Pwned emails you when your address shows up in a new breach. It's free, and you sign up on its own page.", Status.Info, new Press("Sign up", () => Host.Open("https://haveibeenpwned.com/NotifyMe")), new Press("About XposedOrNot", () => Host.Open(MainPages.BreachSource)))]);
    }

    protected override Task AgainAsync()
    {
        if (Tools.KeePassXC is not { } exe)
        {
            vault.With(new Item("KeePassXC isn't installed", "It keeps every password in one encrypted file on this PC.", Status.Info, new Press("Install", async () => { if (await Actions.InstallAsync("KeePassXC", "KeePassXCTeam.KeePassXC", "A free password vault that works without an account or the internet.")) await AgainAsync(); }, true)));
            return Task.CompletedTask;
        }
        var version = Tools.VersionOf(exe);
        var path = Store.Settings.VaultPath;
        var missing = path is not null && !File.Exists(path);
        vault.With(version < Verdicts.SafeKeePassXC
            ? new Item($"KeePassXC {version} has known security holes", "Update it before you open your vault.", Status.Problem, new Press("Update", async () => { await Winget.UpdateAsync("KeePassXCTeam.KeePassXC"); await AgainAsync(); }, true))
            : new Item("KeePassXC is installed", version is null ? null : $"Version {version}").WithPicture("key", exe).WithPill("Ready", Status.Good),
            path is null ? new Item("No vault chosen", "Open KeePassXC to create one, or choose one you already have.", Status.Info, new Press("Open KeePassXC", () => OpenVaultAsync(null), true), new Press("Choose vault", Choose))
            : missing ? new Item("Your vault file isn't there", $"{path}. It may have moved, or its drive isn't plugged in.", Status.Attention, new Press("Choose vault", Choose))
            : new Item(Path.GetFileName(path), "Ironkeep checks your antivirus first, then opens it in KeePassXC.", Status.Info, new Press("Open vault", () => OpenVaultAsync(path), true), new Press("Choose another", Choose)));
        var file = path ?? @"$HOME\secrets.kdbx";
        keys.With(new Snippet($"$env:GROQ_API_KEY = & \"{Path.Combine(Path.GetDirectoryName(exe)!, "keepassxc-cli.exe")}\" show -s -a Password \"{file}\" \"Groq\""));
        return Task.CompletedTask;
    }

    void Choose()
    {
        if (Host.PickFile("Choose your vault", "KeePass vault|*.kdbx") is not { } path) return;
        Store.Settings.VaultPath = path;
        Store.Save();
        _ = AgainAsync();
    }

    /// <summary>True when KeePassXC was opened.</summary>
    async Task<bool> OpenVaultAsync(string? path)
    {
        var (antivirus, defender) = await Task.Run(() => (Checks.All[0].Run(default), Checks.Defender()));
        var (open, sure, why) = Verdicts.Gate(antivirus, defender);
        Log.Write("vault", $"open={open} sure={sure}");
        if (!open)
        {
            if (await Host.Confirm("Your vault stays closed for now", $"{why}\n\nA Defender offline scan restarts your PC and checks it before Windows loads. It takes about 15 minutes. Save your work first.", "Restart and scan"))
                await Admin.OfflineScanAsync();
            return false;
        }
        if (!sure && !await Host.Confirm("Open your vault anyway?", why, "Open anyway")) return false;
        if (Tools.KeePassXC is { } exe) _ = Tools.ShowAsync(exe, path is null ? [] : [path]);
        Host.Notify(why);
        return true;
    }

    async Task MoveAsync(ImportSource s)
    {
        if (!await Host.Confirm($"Get your passwords out of {s.Name}", $"1.  {s.Export}\n\n2.  Save it in Downloads, not in OneDrive. Anyone who opens this file can read every password in it.\n\n3.  Come back here and choose the file.", "I have the file")) return;
        if (Host.PickFile("Choose the exported file", "Password exports|*.csv;*.json;*.1pux;*.zip;*.xml|All files|*.*") is not { } path) return;
        var (problem, count, warnings) = await Task.Run(() => Imports.Look(path, Environment.GetEnvironmentVariable("OneDrive")));
        if (problem is not null) { await Host.Tell("That file won't work", problem); return; }
        if (!await Host.Confirm(count > 0 ? $"Found {Count(count, "login", "logins")}" : "Ready to import", $"{string.Concat(warnings.Select(w => w + "\n\n"))}4.  {s.Import}\n\n5.  Check that your passwords are there, and save the vault.", "Open KeePassXC")) return;
        if (!await OpenVaultAsync(Store.Settings.VaultPath))
        {
            await Host.Tell("Import stopped", $"The exported file is still there, and anyone can read it. Finish the import soon, or delete it:\n\n{path}");
            return;
        }
        if (!await Host.Confirm("Are your passwords in KeePassXC?", $"If you can see them in your saved vault, delete the exported file now. It isn't encrypted.\n\n{path}\n\nThis deletes it for good and skips the Recycle Bin.", "Yes, delete the file")) return;
        File.Delete(path);
        Store.Remember(new() { Title = $"Deleted the password export from {s.Name}", Kind = "note" });
        Host.Notify("The exported file is deleted");
    }
}

public class BackupPage() : Page("Backup", "M3,6 L10,2.5 L17,6 L10,9.5 Z M3,10 L10,13.5 L17,10 M3,14 L10,17.5 L17,14", "Encrypted copies of your files, on a drive you choose. Ransomware and dead drives stop being a disaster.")
{
    readonly Group guide = new("Set up your backup", "Follow these in order. Each one ticks itself off."), state = new("Your backup"), what = new("Folders to back up"), past = new("Saved versions");
    CancellationTokenSource? working;

    static Backup? Ready => AutoBackup.Mine;

    protected override Task LoadAsync() { foreach (var g in new[] { state, what }) Groups.Add(g); return AgainAsync(); }

    protected override async Task AgainAsync()
    {
        if (working is not null) return;
        var s = Store.Settings;
        var mine = s.BackupTo is null ? await Task.Run(Keybase.Mine) : null;
        var here = await Task.Run(() => s.BackupFolders.ToList().Where(Directory.Exists).ToHashSet()); // a drive that's asleep or far away answers slowly
        what.With([.. s.BackupFolders.Select(object (f) => new Item(f, here.Contains(f) ? null : "Not there right now", here.Contains(f) ? Status.Info : Status.Attention, new Press("Remove", async () => { s.BackupFolders.Remove(f); Store.Save(); await AgainAsync(); })))]);
        if (s.BackupFolders.Count == 0) what.Items.Add(new Item("No folders yet"));
        what.Offer(new Press("Add a folder", AddAsync), new Press("Add Documents, Pictures and Desktop", UsualAsync));
        Groups.Remove(past);
        var (tool, to) = (Tools.Restic is not null, s.BackupTo is not null);
        var online = s.BackupTo is { } place ? Keybase.Owns(place) : mine is not null;
        Groups.Remove(guide);
        if (!tool || !to || s.LastBackup is null || s.LastRestoreTest is null)
        {
            guide.With(Steps(
                ("Install the backup tool", "restic is free and open-source. It encrypts everything before it leaves this PC.", tool, tool ? [] : [new Press("Install", async () => { if (await Actions.InstallAsync("restic", "restic.restic", "A free tool that makes encrypted backups.")) await AgainAsync(); }, true)]),
                ("Choose what to back up", "Pick anything you couldn't get again. Documents, Pictures and Desktop are a good start.", s.BackupFolders.Count > 0, s.BackupFolders.Count > 0 ? [] : [new Press("Add the usual three", UsualAsync, tool), new Press("Add a folder", AddAsync)]),
                ("Choose where it goes", "Plug in an external drive or USB stick, make an empty folder on it, and choose that. No spare drive? Keybase gives you 250 GB online for free. You get a recovery key next. Write it down, because nobody can open the backup without it.", to, to || !tool ? [] : [new Press("Choose the place", ChooseAsync, s.BackupFolders.Count > 0), mine is null ? new Press("Get free online space", () => Host.Go("Add-ons")) : new Press("Use Keybase", () => SetUpAsync(Path.Combine(mine, "Ironkeep backup"))), new Press("I already have a backup", ConnectAsync)]),
                ("Run the first backup", "The first one takes the longest. After that, only what changed is saved.", s.LastBackup is not null, to && s.LastBackup is null && Ready is not null ? [new Press("Back up now", RunAsync, true)] : []),
                ("Test it", $"Pulls a few files back out, to prove you can. {(online ? "Keep this PC on until Keybase has uploaded everything." : "Then unplug the drive, so ransomware can't reach it.")}", s.LastRestoreTest is not null, s.LastBackup is not null && s.LastRestoreTest is null && Ready is not null ? [new Press("Test now", TestAsync, true)] : [])));
            Groups.Insert(0, guide);
        }

        if (Tools.Restic is null)
        {
            Groups.Remove(state); // the guide says what to do
            return;
        }
        if (s.BackupTo is null)
        {
            Groups.Remove(state);
            return;
        }
        ShowState();
        if (Ready is null)
        {
            state.With(new Item("Ironkeep needs your recovery key again", $"Windows couldn't unlock the saved copy. The backup in {s.BackupTo} is still fine.", Status.Attention, new Press("Enter key", ConnectAsync, true)));
            return;
        }
        if (AutoBackup.Line is { } going)
        {
            state.With(going);
            _ = ThenAsync(AutoBackup.Running);
            return;
        }
        var days = s.LastBackup is { } last ? (int)(DateTime.Now - last).TotalDays : (int?)null;
        var next = s.BackupEvery is null ? null : await Task.Run(() => Schedule.Next(Schedule.Backups));
        var auto = s.BackupEvery is not null && next is not null;
        state.With([new Item(days is null ? "Ready for the first backup" : days <= 0 ? "Backed up today" : days == 1 ? "Backed up yesterday" : $"Last backup was {days} days ago",
                $"Goes to {s.BackupTo}", days is null or > 7 ? Status.Attention : Status.Good, new Press("Back up now", RunAsync, true)),
            new Item("Test the backup", s.LastRestoreTest is { } t ? $"Last passed on {t:d}. A backup you've never tested isn't a backup." : "Pulls a few files back out to prove it works.", s.LastRestoreTest is null ? Status.Attention : Status.Good, new Press("Test now", TestAsync)),
            new Item("Back up by itself", s.LastBackup is null ? "Run the first backup yourself. After that, Ironkeep can do the next ones." : auto ? $"Next: {next:f}, or when your PC is next on.{(s.LastAuto is { } how ? $"\nLast time: {how}" : "")}"
                : s.BackupEvery is null ? "Off. If you turn it on, Windows starts Ironkeep for a moment at noon, and it saves what changed." : "Windows lost the schedule. Turn it on again.") { Locked = s.LastBackup is null }.WithSwitch(auto, async want =>
            {
                if (want && !await Host.Confirm("Back up by itself every day?", $"Windows starts Ironkeep at noon, or later that day if your PC was off. It saves what changed in {Count(s.BackupFolders.Count, "folder", "folders")} to {s.BackupTo}, then closes.\n\nIt never deletes an old version, so the backup slowly grows. You get a note if none has worked for about a week.\n\n{(Keybase.Owns(s.BackupTo) ? "Keybase has to be running and signed in." : "The drive has to be plugged in at that time. Ransomware can reach a drive that's always plugged in, so unplug it now and then.")}", "Turn it on")) return auto;
                var o = await Task.Run(() => Schedule.BackUp(want ? "Daily" : null));
                Report(o);
                await AgainAsync();
                return o.Worked ? want : auto;
            }),
            .. !auto ? Array.Empty<object>() : [new Item("How often", "At noon. On battery it waits for the next time, unless the last backup is old.", Status.Info, [.. new[] { "Daily", "Weekly" }.Select(f => new Press(f, async () => { Report(await Task.Run(() => Schedule.BackUp(f))); await AgainAsync(); }, s.BackupEvery == f))])],
            new Item("Remind me", "Windows starts Ironkeep for a moment on Sundays at noon. If your last backup is about a week old, you get a small note.").WithSwitch(s.RemindBackup && await Task.Run(() => Schedule.Next(Schedule.Reminder)) is not null, async want => { var o = await Task.Run(() => Schedule.Remind(want)); Report(o); return o.Worked ? want : s.RemindBackup; }),
            new Item("Recovery key", "Without it, nobody can open the backup, including you.", Status.Info, new Press("Show key", ShowKeyAsync), new Press("Use another place", MoveAsync))]);
        past.With().Offer(new Press("Show saved versions", VersionsAsync));
        past.Detail = null;
        Groups.Add(past);
    }

    async Task ThenAsync(Task running) { await running; if (Showing) await AgainAsync(); }

    async Task AddAsync()
    {
        if (Host.PickFolder("Choose a folder to back up") is not { } f) return;
        if (Store.Settings.BackupFolders.Contains(f, StringComparer.OrdinalIgnoreCase)) { Host.Notify("That folder is already on the list"); return; }
        Store.Settings.BackupFolders.Add(f);
        Store.Save();
        await AgainAsync();
    }

    async Task UsualAsync()
    {
        var had = Store.Settings.BackupFolders.Count;
        foreach (var f in new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.DesktopDirectory }.Select(Environment.GetFolderPath))
            if (Directory.Exists(f) && !Store.Settings.BackupFolders.Contains(f, StringComparer.OrdinalIgnoreCase)) Store.Settings.BackupFolders.Add(f);
        Store.Save();
        if (Store.Settings.BackupFolders.Count == had) Host.Notify("They're already on the list");
        await AgainAsync();
    }

    async Task ChooseAsync() { if (Host.PickFolder("Choose an empty folder for the backup") is { } to) await SetUpAsync(to); }

    async Task SetUpAsync(string to)
    {
        if (Keybase.WhyNot(to) is { } no) { await Host.Tell("Not that folder", no); return; }
        if (Backup.Exists(to)) { await Host.Tell("There's already a backup there", "Choose \"I already have a backup\" to connect to it, or pick another folder."); return; }
        if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any()) { await Host.Tell("That folder isn't empty", "Make a new, empty folder for the backup so nothing gets mixed up."); return; }
        var key = Backup.NewKey();
        if (!await Host.Confirm("Save your recovery key", $"{key}\n\nThis is the only way into your backup if this PC breaks. Write it on paper, or save it in KeePassXC and keep a copy somewhere else.\n\nNobody can recover it for you.", "I've saved it")) return;
        Field check = null!;
        check = new("Type the last group of your key to show you have it", "", new Press("Finish", async () =>
        {
            if (!check.Text.Trim().Equals(key[(key.LastIndexOf('-') + 1)..], StringComparison.OrdinalIgnoreCase)) { await Host.Tell("That doesn't match", $"The key was:\n\n{key}\n\nType only the letters after the last dash."); return; }
            await new Backup(Tools.Restic!, to, key).CreateAsync(default);
            Keep(to, key);
            Host.Notify("Your backup is set up");
            await AgainAsync();
        }, true));
        ShowState();
        state.With(check);
    }

    void ShowState() { if (!Groups.Contains(state)) Groups.Insert(Groups.Contains(guide) ? 1 : 0, state); }

    static void Keep(string to, string key)
    {
        (Store.Settings.BackupTo, Store.Settings.BackupKey, Store.Settings.LastBackup, Store.Settings.LastRestoreTest) = (to, Store.Seal(key), null, null);
        Store.Save();
        Store.Remember(new() { Title = $"Set up a backup in {to}", Kind = "note" });
    }

    async Task ConnectAsync()
    {
        var to = Store.Settings.BackupTo ?? Host.PickFolder("Choose the folder that holds your backup");
        if (to is null) return;
        if (!Backup.Exists(to)) { await Host.Tell("There's no backup in that folder", "Choose the folder that has files named config and keys in it."); return; }
        Field field = null!;
        field = new("Recovery key", "", new Press("Connect", async () =>
        {
            var key = Backup.TidyKey(field.Text);
            if (key.Length == 0) { Host.Notify("Type your recovery key first"); return; }
            var versions = await new Backup(Tools.Restic!, to, key).ListAsync(default);
            Keep(to, key);
            if (versions.Count > 0) { Store.Settings.LastBackup = versions[0].When; if (Store.Settings.BackupFolders.Count == 0) Store.Settings.BackupFolders.AddRange(versions[0].Paths.Where(Directory.Exists)); Store.Save(); }
            Host.Notify($"Connected, with {versions.Count} saved {(versions.Count == 1 ? "version" : "versions")}");
            await AgainAsync();
        }, true), secret: true);
        ShowState();
        state.With(field);
    }

    async Task WorkAsync(string title, Func<Item, CancellationToken, Task> work)
    {
        if (working is not null) return;
        using var stop = working = new();
        var line = new Item(title, null, Status.Info, new Press("Stop", stop.Cancel)).Work("Starting");
        state.With(line);
        try { await work(line, stop.Token); }
        finally { working = null; line.Finish(); await AgainAsync(); }
    }

    async Task RunAsync()
    {
        var s = Store.Settings;
        var (stop, warnings) = Backup.Review(s.BackupTo!, s.BackupFolders);
        if (stop is not null) { await Host.Tell("Can't back up yet", stop); return; }
        if (s.LastBackup is null && warnings.Count > 0 && !await Host.Confirm("Back up here?", string.Join("\n\n", warnings), "Back up anyway")) return;
        await WorkAsync("Backing up", async (line, cancel) =>
        {
            var progress = new Progress<double>(p => { if (line.Working) line.Work("Encrypting and saving", p); });
            var (files, added, skipped) = await Ready!.SaveAsync(s.BackupFolders, progress, cancel);
            s.LastBackup = DateTime.Now;
            Store.Save();
            Store.Remember(new() { Title = $"Backed up {files:N0} files", Kind = "note" });
            if (skipped > 0) await Host.Tell("Backed up, with a few gaps", $"{files:N0} files are safe. {skipped:N0} couldn't be read, usually because an app had them open. Close your apps and back up again to catch them.");
            else Host.Notify($"Backed up {files:N0} files, {Verdicts.Size(added)} new");
            if (Keybase.Owns(s.BackupTo!)) await Host.Tell("Keybase is still uploading", "It sends the backup in the background. Keep this PC on and online until the Keybase app says it's done.");
        });
    }

    Task TestAsync() => WorkAsync("Testing the backup", async (line, stop) =>
    {
        line.Work("Checking the stored data and pulling a few files back out");
        var count = await Ready!.TestAsync(stop);
        Store.Settings.LastRestoreTest = DateTime.Now;
        Store.Save();
        Host.Notify($"The backup works. {count} test {(count == 1 ? "file" : "files")} came back complete");
    });

    async Task MoveAsync()
    {
        var s = Store.Settings;
        if (!await Host.Confirm("Back up somewhere else?", $"The backup in {s.BackupTo} stays as it is, but Ironkeep forgets its recovery key. Make sure you have that key first, because you need it to use that backup again.\n\nThe new place gets its own key.", "I have the key")) return;
        if (s.BackupEvery is not null) await Task.Run(() => Schedule.BackUp(null)); // the new place starts with a backup you make yourself
        (s.BackupTo, s.BackupKey, s.LastBackup, s.LastRestoreTest) = (null, null, null, null);
        Store.Save();
        await AgainAsync();
    }

    async Task ShowKeyAsync()
    {
        if (await Host.Confirm("Show your recovery key?", "Make sure nobody can see your screen.", "Show") && Store.Unseal(Store.Settings.BackupKey) is { } key) await Host.Tell("Your recovery key", key, key);
    }

    async Task VersionsAsync()
    {
        var versions = await Ready!.ListAsync(default);
        past.Detail = versions.Count == 0 ? "Nothing saved yet." : versions.Count > 20 ? $"{versions.Count} versions. Showing the 20 newest." : null;
        past.With([.. versions.Take(20).Select(v => new Item($"{v.When:f}", string.Join(", ", v.Paths), Status.Info, new Press("Restore", async () =>
        {
            if (Host.PickFolder("Choose an empty folder to restore into") is not { } to) return;
            await WorkAsync("Restoring", async (line, stop) => { await Ready!.RestoreAsync(v.Id, to, new Progress<double>(p => { if (line.Working) line.Work($"Copying files to {to}", p); }), stop); Host.Notify("Your files are restored"); Host.ShowFile(to); });
        })))]);
    }
}

public class VpnPage() : Page("VPN", "M3,17.5 V10 A7,7 0 0 1 17,10 V17.5 M7,17.5 V11 A3,3 0 0 1 13,11 V17.5", "WireGuard hides your traffic on networks you don't trust. You bring the VPN server, from a provider or your own.")
{
    readonly Group guide = new("Set up your VPN", "Follow these in order. Each one ticks itself off."), file = new("Check a VPN file", "Look inside a .conf file before you trust it. Its keys are never shown or saved.");

    protected override Task LoadAsync()
    {
        Top.Add(new("Look again", async () => { await AgainAsync(); Host.Notify(await Task.Run(Tunnel.On) is { } name ? $"Connected through {name}" : "No VPN is on right now"); }));
        file.Offer(new Press("Choose a file", CheckAsync));
        Groups.Add(guide);
        Groups.Add(file);
        return AgainAsync();
    }

    protected override async Task AgainAsync()
    {
        var exe = Tools.WireGuard;
        var on = await Task.Run(Tunnel.On);
        var ready = Store.Settings.VpnFileChecked || on is not null;
        guide.With(Steps(
            ("Install WireGuard", "The official, free app from the people who made the protocol.", exe is not null, exe is not null ? [] : [new Press("Install", async () => { if (await Actions.InstallAsync("WireGuard", "WireGuard.WireGuard", "The official WireGuard VPN app.")) await AgainAsync(); }, true)]),
            ("Get a VPN file", "WireGuard is only the app. A VPN server gives you a file that ends in .conf.\n\nFree, with Proton VPN. It never needs a card, so say no to every offer, such as the $1 one that renews at full price:\n1.  Make a free account. The page should say \"Your Proton Free plan\". If a deal pops up, choose \"Continue with free\".\n2.  Get the file: sign in, then find WireGuard configuration under Downloads. Type a short name without spaces, pick Windows, and leave the options as they are.\n3.  Pick a server with FREE in its name, such as US-FREE#5, then Create and Download. If it asks you to upgrade, you picked a paid server or option.\nThe free plan covers one device at a time. If you only want a VPN, Proton's own Windows app is simpler, and free too.\n\nFor work, school or home, ask whoever runs the server, or make the file on your own router.\n\nDon't share the file. It holds your private key.", ready, ready ? [] : [new Press("Make a free account", () => Host.Open(MainPages.ProtonFree)), new Press("Get the file", () => Host.Open(MainPages.ProtonFiles))]),
            ("Check the file here", "Ironkeep looks for commands and settings that could harm you, before WireGuard uses it.", ready, ready ? [] : [new Press("Choose the file", CheckAsync, exe is not null)]),
            ("Turn it on", "In WireGuard, choose \"Import tunnel(s) from file\", pick your file, then choose Activate.", on is not null, exe is null ? [] : [new Press("Open WireGuard", () => { _ = Tools.ShowAsync(exe, []); }, ready && on is null)]),
            ("Make sure it works", on is not null ? $"Connected through {on}. Turn it off in WireGuard when you don't need it." : "Once it says Active, choose Look again at the top. Websites should then see your VPN's address instead of yours.", on is not null, [])));
    }

    async Task CheckAsync()
    {
        if (Host.PickFile("Choose a WireGuard file", "WireGuard file|*.conf") is not { } path) return;
        if (new FileInfo(path).Length > 1 << 20) { await Host.Tell("That file won't work", "It's far too big to be a VPN file."); return; }
        var (problem, findings) = Tunnel.Look(await File.ReadAllTextAsync(path));
        file.With(problem is not null ? [new Item("That file won't work", problem, Status.Problem)] : [.. findings.OrderByDescending(f => f.Status).Select(f => new Item(f.Title, f.Detail, f.Status))]);
        var fine = problem is null && findings.All(f => f.Status != Status.Problem);
        if (fine) { Store.Settings.VpnFileChecked = true; Store.Save(); }
        await Host.Tell(problem is not null ? "That file won't work" : fine ? "This file looks fine" : "Don't use this file yet", problem ?? (fine ? "Next, import it in WireGuard and activate it. The details are at the bottom of this page." : "Something in it could be used against you. The details are at the bottom of this page."));
        await AgainAsync();
    }
}

public class AdvisorPage : Page
{
    readonly HealthPage health;
    readonly AppsPage apps;
    readonly Group chat = new("Ask anything", "About Ironkeep, a setting you're unsure of, or this PC. It knows Ironkeep's manual and what's in this PC. It can't change anything."), ask = new("Let it look for you"),
        scam = new("Is this a scam?", "Paste a message, email or link. Don't open the link first.");
    readonly Field question;
    readonly Press again;
    readonly List<(string Question, string Answer)> said = [];
    string? uses;
    string? facts; // what you agreed to send, for as long as this conversation lasts

    public AdvisorPage(HealthPage health, AppsPage apps) : base("Advisor", "M7,6.5 h6 l2,9 h-10 z M7.5,6.5 a2.5,3 0 0 1 5,0 M4,18 h12 M10,9.5 v3", "Ask an AI about your PC, a setting or a suspicious message. It can only suggest. You press the buttons.")
    {
        (this.health, this.apps) = (health, apps);
        question = new("Your question", "Is it safe to remove Phone Link? What does Block unfamiliar apps do?", new Press("Ask", ChatAsync, true), tall: true);
        again = new("Start over", () => { said.Clear(); facts = null; chat.With(question); again!.Shown = false; }) { Shown = false };
    }

    /// <summary>Fills in a question, ready for you to change or send.</summary>
    public void Prepare(string text) => question.Text = text;

    protected override Task LoadAsync()
    {
        foreach (var g in new[] { chat, ask, scam }) Groups.Add(g);
        chat.Offer(again);
        chat.With(question);
        Field field = null!;
        field = new("Message or link", "Your package is waiting, pay $1.99 here", new Press("Check it", () => ScamAsync(field)), tall: true);
        scam.With(field);
        return AgainAsync();
    }

    protected override Task AgainAsync()
    {
        var s = Store.Settings;
        if (Advisor.Mine() is null)
        {
            ask.With(new Item("Add your free API key first", "It stays encrypted on this PC and is only ever sent to the AI you choose.", Status.Info, new Press("Go to Settings", () => Host.Go("Settings"), true)));
            ask.Offer();
        }
        else if (ask.Buttons.Count == 0 || uses != s.Provider)
        {
            uses = s.Provider;
            ask.With(new Item($"Uses {s.Provider}", s.Provider == "Gemini" ? "On Gemini's free plan, Google can use what you send to improve its products, and people may read it." : "You see the exact text before the first one is sent. Names of people, folders and files are left out."));
            ask.Offer(new Press("Ask what to do next", AskAsync, true), new Press("Find apps I don't need", () => { Host.Go("Apps"); return apps.SuggestAsync(); }));
        }
        return Task.CompletedTask;
    }

    async Task ChatAsync()
    {
        var text = question.Text.Trim();
        if (text.Length < 3) { await Host.Tell("Type a question first", "For example: what does Block unfamiliar apps do?"); return; }
        if (Advisor.Mine() is not { } ai) { await Host.Tell("Add your free AI key first", "Save a Groq or Gemini key on the Settings page, then come back."); Host.Go("Settings"); return; }
        if (text.Length > 2000) text = text[..2000];
        if (facts is null)
        {
            var mine = Advisor.Describe([.. health.Rows.Select(r => (r.Check.Name, r.Report))], null, await Task.Run(Machine.Describe));
            if (!await Host.Confirm($"Send this to {Store.Settings.Provider}?", $"Ironkeep's manual goes along too. Your next questions in this conversation are sent right away, with the same facts.\n\nYour question:\n{Redact.Clean(text)}\n\n{mine}", "Send")) return;
            facts = mine;
        }
        var line = new Item(text.Split('\n')[0].Trim()) { CanAsk = false }.Work("Thinking");
        chat.Items.Insert(1, line);
        try
        {
            var a = await ai.AnswerAsync(facts, said, text, Sidebar.Names, default);
            said.Add((Redact.Clean(text), a.Text));
            line.Finish();
            line.Detail = a.Text;
            if (a.Page is { } page) line.Buttons = [new Press($"Go to {page}", () => Host.Go(page))];
            (question.Text, again.Shown) = ("", true);
            if (said.Count == 1) chat.Items.Add(new Item("AI can be wrong", "Ironkeep always shows you what's about to happen before it does anything.") { CanAsk = false });
        }
        catch { line.Finish(); chat.Items.Remove(line); throw; }
    }

    async Task AskAsync()
    {
        if (Advisor.Mine() is not { } ai) { Host.Go("Settings"); return; }
        if (health.Running) { await Host.Tell("Still checking your PC", "Wait for the health check to finish, then ask again."); return; }
        var choices = await Task.Run(() => Actions.Suggestions(health));
        var text = Advisor.Describe([.. health.Rows.Select(r => (r.Check.Name, r.Report))], choices, await Task.Run(Machine.Describe));
        if (!await Host.Confirm($"Send this to {Store.Settings.Provider}?", text, "Send")) return;
        using var stop = new CancellationTokenSource();
        var thinking = new Item("Looking at your PC's health", null, Status.Info, new Press("Stop", stop.Cancel)).Work("Thinking");
        ask.With(thinking);
        try
        {
            var advice = await ai.AdviseAsync(text, choices, stop.Token);
            ask.With([new Item(advice.Summary, "Written by AI, so it can be wrong."), .. advice.Steps.Select(s => new Item(s.What.Label, s.Why, Status.Info, new Press(s.What.Label, s.What.Do)))]);
        }
        catch { ask.Offer(); await AgainAsync(); throw; }
        finally { thinking.Finish(); }
    }

    async Task ScamAsync(Field field)
    {
        var text = field.Text.Trim();
        if (text.Length < 4) { await Host.Tell("Paste something first", "Copy the whole message, including who it says it's from."); return; }
        if (Advisor.Mine() is not { } ai) { await Host.Tell("Add your free AI key first", "Save a Groq or Gemini key on the Settings page, then come back."); Host.Go("Settings"); return; }
        if (text.Length > 6000) text = text[..6000];
        var thinking = new Item("Is this a scam?").Work("Thinking");
        ScamOpinion result;
        try { result = await ai.JudgeAsync(text, default); } finally { thinking.Finish(); }
        var (status, title) = result.Verdict switch { "likely scam" => (Status.Problem, "This looks like a scam"), "no clear signs" => (Status.Info, "No clear signs of a scam"), _ => (Status.Attention, "Be careful with this") };
        scam.With([field, new Item(title, result.Why, status), .. result.Signs.Select(s => new Item(s)), new Item("AI can be wrong", "When money or a password is involved, contact the company yourself with a number or address you already know.")]);
    }
}

public class HistoryPage() : Page("History", "M10,2 A8,8 0 1 0 10.01,2 Z M10,5.5 V10 L13.4,12", "Everything Ironkeep has changed on this PC, newest first.")
{
    readonly Group safety = new("Restore points", "Let Windows go back to an earlier day if an update, driver or app breaks something. Your own files aren't part of them."), list = new("Changes", "Tick several to undo them in one go.");

    protected override Task LoadAsync()
    {
        Basket = new("change ticked", "changes ticked", "Newest first", "Undo them", UndoManyAsync, ClearPicks);
        list.Offer(TickAll(list));
        Groups.Add(safety);
        Groups.Add(list);
        return AgainAsync();
    }

    static string Drawing(string kind) => kind switch { "privacy" => "globe", "startup" => "app", "firewall" or "block" or "visitor" => "wall", "defender" => "shield", "trust" or "port" => "linux", "recycle" => "bin", "graphics" => "game", _ => "flag" };

    async Task SafetyAsync()
    {
        var on = await Task.Run(Restore.IsOn);
        var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        var good = Restore.Suggest(drive.TotalSize, drive.AvailableFreeSpace);
        safety.With(
            new Item("System Protection", on ? $"Windows can make restore points for {drive.Name.TrimEnd('\\')}." : "Windows needs this for restore points. Ironkeep can turn it on, set a sensible limit and make the first point.", Status.Info, new Press(on ? "Create a restore point" : "Turn on and create one", async () => { await Actions.RestorePointAsync(); await AgainAsync(); }, !on)).WithPicture("flag").WithPill(on ? "On" : "Off", on ? Status.Good : Status.Attention),
            new Item("Space they may use", $"{(Store.Settings.RestoreSpace is { } known ? $"{known} " : "")}It's a limit, not a reservation, and Windows removes the oldest first. {good} GB suits this drive.", Status.Info,
                !on ? [] : [new Press("Check now", CheckAsync), .. new[] { 5, 10, 20 }.Append(good).Distinct().Order().Select(gb => new Press($"{gb} GB", () => LimitAsync(gb), gb == good))]).WithPicture("disk"),
            new Item("Go back to a restore point", "Opens Windows' recovery settings. Windows restarts, and apps and drivers added since then are removed.", Status.Info, new Press("Open", () => Host.Open("ms-settings:recovery"))).WithPicture("windows"));
    }

    async Task CheckAsync()
    {
        if (await Admin.RestoreStateAsync() is not { } code) { await Host.Tell("Nothing to show", "Windows only tells this to admins, and you said no to the prompt."); return; }
        if (Restore.Unpack(code) is not var (used, limit, points)) { await Host.Tell("Windows didn't say", "It couldn't read its restore points right now. Try again after a restart."); return; }
        Store.Settings.RestoreSpace = $"Using {used:0.#} GB{(limit is { } l ? $" of {l:0.#} GB" : ", with no limit")}, {Count(points, "restore point", "restore points")} on {DateTime.Now:MMM d}.";
        Store.Save();
        await SafetyAsync();
    }

    async Task LimitAsync(int gb)
    {
        if (!await Host.Confirm($"Let restore points use up to {gb} GB?", "If they use more than that now, Windows deletes the oldest ones to fit.\n\nWindows will ask for your permission next.", "Set the limit")) return;
        switch (await Admin.RestoreLimitAsync(gb)) { case null: await Host.Tell("Nothing changed", "You said no to the Windows prompt."); break; case 0: Store.Settings.RestoreSpace = $"Limit set to {gb} GB."; Store.Save(); Store.Remember(new() { Title = $"Set restore points to use up to {gb} GB", Kind = "note" }); Host.Notify($"Restore points may use up to {gb} GB"); await AgainAsync(); break; default: await Host.Tell("Nothing changed", "Windows didn't accept the limit. Create a restore point first, then try again."); break; }
    }

    async Task UndoManyAsync()
    {
        var picked = PickedAs<Change>();
        if (!await Host.Review($"Undo {Count(picked.Count, "change", "changes")}?", [.. picked.Select(c => (c.Title, $"{c.When:MMM d}"))], "Some of these need the Windows prompt, so it may ask more than once.", "Undo them")) return;
        var done = new List<(string, Outcome)>();
        foreach (var c in picked) done.Add((c.Title, Fixes.EndsDiagnostics(c) && !await Actions.MayEndDiagnosticsAsync() ? new(false, "You kept it on.") : await Fixes.UndoAsync(c)));
        await AgainAsync();
        await ReportAsync(done, $"Undid {Count(done.Count, "change", "changes")}");
    }

    protected override Task AgainAsync()
    {
        list.With([.. Store.Changes.Take(100).Select(object (c) =>
        {
            var item = new Item(c.Title, $"{c.When:g}", Status.Info, Fixes.CanUndo(c) ? [new Press("Undo", () => UndoAsync(c))] : c.Kind == "recycle" ? [new Press("Open Recycle Bin", () => Host.Open("shell:RecycleBinFolder"))] : []) { Of = c }.WithPicture(Drawing(c.Kind));
            return c.Undone ? item.WithPill("Undone", Status.Info) : Fixes.CanUndo(c) ? Pickable(item) : item;
        })]);
        if (list.Items.Count == 0) list.Items.Add(new Item("Nothing yet", "Changes you make in Ironkeep show up here."));
        Recount();
        return SafetyAsync();
    }

    async Task UndoAsync(Change c)
    {
        if (c.Kind == "firewall" && !await Host.Confirm("Turn the firewall off again?", "Other devices on your network could try to reach apps on this PC.", "Turn it off")) return;
        if (Fixes.EndsDiagnostics(c) && !await Actions.MayEndDiagnosticsAsync()) return;
        Report(await Fixes.UndoAsync(c));
        await AgainAsync();
    }
}

public class SettingsPage(Func<Sidebar> sidebar, Action applyTheme, Action showTour) : Page("Settings", "M2,6 H18 M2,14 H18 M7,3.5 v5 M13,11.5 v5", "How Ironkeep looks, your AI key, and help when something goes wrong.")
{
    readonly Group look = new("Look and score"), bar = new("Sidebar", "Pin, move or hide pages. You can also right-click a page in the sidebar.") { Folds = true, Open = false }, ai = new("AI advisor"),
        debug = new("When something goes wrong", "Names, folders, keys and addresses are removed before anything is written down."), about = new("About");

    protected override Task LoadAsync()
    {
        foreach (var g in new[] { look, bar, ai, debug, about }) Groups.Add(g);
        bar.Offer(new Press("Reset sidebar", () => sidebar().Reset()));
        sidebar().Moved += Arrange;
        debug.With(new Item("Debug report", "Copies your results, versions and recent log, ready to paste.", Status.Info, new Press("Copy report", async () => { Host.Notify("Putting the report together"); Host.Copy(await Task.Run(DebugReport.Build)); Host.Notify("Debug report copied"); }, true)),
            new Item("Log files", "One a day, kept for a week.", Status.Info, new Press("Open folder", () => { Directory.CreateDirectory(Log.Folder); Host.ShowFile(Log.Folder); })));
        about.With(new Item($"BosaTek Ironkeep {DebugReport.Version}", "No ads and nothing to buy. Nothing runs in the background unless you turn on scheduled cleaning, automatic backups, backup reminders or background watching. Goes online only when you ask the AI, check a password or email address, look for and install apps, or check for a new version. Never runs as admin.", Status.Info, new Press("Check for a new version", async () =>
            {
                if (await Advisor.NewerAsync(DebugReport.Version, default) is not { } newer) Host.Notify("You have the newest version");
                else if (await Host.Confirm($"Ironkeep {newer} is out", $"You have {DebugReport.Version}. Download it from Ironkeep's page with Code, Download ZIP. Unpack it and run Start Ironkeep. Your settings stay.", "Open the page")) Host.Open(MainPages.Home);
            })).WithPicture("keep"),
            new Item("Thanks to", "KeePassXC, restic and WireGuard, which do the heavy lifting. Email breaches come from XposedOrNot. The word list for passwords is the EFF's (CC BY 3.0)."));
        return AgainAsync();
    }

    void Arrange() => bar.With([.. sidebar().Sections.SelectMany(s => s.Pages.Select(p => new Item(p.Name, null, Status.Info, p.Hidden ? [new Press("Show", () => sidebar().ToggleHide(p.Name))] : [.. Sidebar.CanMove(p.Name, -1) ? new[] { p.Up } : [], .. Sidebar.CanMove(p.Name, 1) ? new[] { p.Down } : [], new Press(p.Pinned ? "Unpin" : "Pin", () => sidebar().TogglePin(p.Name)), p.Hide]) { Tags = [p.Hidden ? "Hidden" : p.Pinned ? "Pinned" : s.Section] }))]);

    void Look()
    {
        var s = Store.Settings;
        Press Theme(string name, string label) => new(label, () => { s.Theme = name; Store.Save(); applyTheme(); Look(); }, s.Theme == name);
        look.With(new Item("Colors", "High contrast in Windows always wins.", Status.Info, Theme("Dark", "Dark"), Theme("Light", "Light"), Theme("Windows", "Match Windows")),
            new Item("Strict score", "A second score that also counts what you said you're fine with.").WithSwitch(s.ShowStrictScore, on => { s.ShowStrictScore = on; Store.Save(); return Task.FromResult(on); }),
            new Item("Things you're fine with", s.Accepted.Count == 0 ? "Nothing yet. Press \"I'm fine with this\" next to something on the Health page." : $"{Count(s.Accepted.Count, "thing doesn't", "things don't")} count against your score.", Status.Info, s.Accepted.Count == 0 ? [] : [new Press("Count them all again", () => { s.Accepted.Clear(); Store.Save(); Look(); Host.Notify("Everything counts again"); })]),
            new Item("Tour and quick setup", "Shows the welcome tour again.", Status.Info, new Press("Start the tour", () => { s.SetupHidden = false; Store.Save(); showTour(); })));
    }

    protected override Task AgainAsync()
    {
        Look();
        Arrange();
        var s = Store.Settings;
        var has = Store.Unseal(s.AiKey) is not null;
        Field key = null!, model = null!;
        key = new(has ? $"Replace your {s.Provider} key" : $"Your {s.Provider} API key", "", new Press("Save key", async () =>
        {
            var typed = key.Text.Trim();
            key.Text = "";
            if (typed.Length < 20) { await Host.Tell("That's not a whole key", "Copy the full key from your account page and paste it here."); return; }
            s.AiKey = Store.Seal(typed);
            Store.Save();
            Host.Notify("Key saved and encrypted");
            await AgainAsync();
        }, true), secret: true);
        model = new("Model", Advisor.DefaultModel(s.Provider), new Press("Save model", async () => { s.Model = model.Text.Trim() is { Length: > 0 } m ? m : null; Store.Save(); Host.Notify(s.Model is null ? "Using the default model" : "Model saved"); await AgainAsync(); })) { Text = s.Model ?? "" };
        ai.With(new Item($"Using {s.Provider}", s.Provider == "Gemini" ? "Google can use what you send on the free plan, and people may read it. Only for adults, and not on the free plan in Europe or the UK." : "Recommended. Get a free key at console.groq.com.", Status.Info,
                new Press(s.Provider == "Gemini" ? "Switch to Groq" : "Switch to Gemini", async () => { if (has && !await Host.Confirm("Switch to another AI?", $"Your saved {s.Provider} key is removed from this PC. You'll need a key for the other one.", "Switch")) return; (s.Provider, s.Model, s.AiKey) = (s.Provider == "Gemini" ? "Groq" : "Gemini", null, null); Store.Save(); await AgainAsync(); })),
            key, model);
        if (has) ai.Items.Insert(1, new Item("A key is saved", "Encrypted for your Windows account.", Status.Good, new Press("Remove key", async () => { s.AiKey = null; Store.Save(); Host.Notify("Key removed"); await AgainAsync(); })));
        return Task.CompletedTask;
    }
}
