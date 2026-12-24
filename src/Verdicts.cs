namespace Ironkeep;

/// <summary>Ordered from quietest to loudest. An area takes the loudest status it contains.</summary>
public enum Status { Info, Good, Unknown, Attention, Problem }

public record Finding(Status Status, string Title, string Detail)
{
    /// <summary>A name that stays the same when the title holds a number that changes.</summary>
    public string? Id { get; init; }
}

public record Report(Status Status, string Summary, IReadOnlyList<Finding> Findings)
{
    public static Report From(string allGood, IEnumerable<Finding> findings)
    {
        var list = findings.OrderByDescending(f => f.Status).ToList();
        var worst = list.Count == 0 ? Status.Unknown : list[0].Status;
        if (worst <= Status.Good) return new(Status.Good, allGood, list);
        if (list.Count == 0) return Failed("Windows gave no answer.");
        var more = list.Count(f => f.Status >= Status.Attention) - 1;
        return new(worst, more > 0 ? $"{list[0].Title}, plus {more} more" : list[0].Title, list);
    }

    public static Report Failed(string why) =>
        new(Status.Unknown, "Couldn't check this", [new(Status.Unknown, "Couldn't check this", why)]);
}

// What Windows told us. The code that asks is in Checks.cs.
public record SecurityProduct(string RawName, int State)
{
    // Windows still reports the old product name.
    public string Name => IsDefender ? "Microsoft Defender" : RawName;
    // Microsoft doesn't document productState. These bits are the widely used reading of it.
    public bool On => (State & 0xF000) == 0x1000;
    public bool Expired => (State & 0xF000) == 0x3000;
    public bool OutOfDate => (State & 0xF0) != 0;
    public string? Path { get; init; }
    /// <summary>Uninstalled, but Windows still has it on its list.</summary>
    public bool Gone => !IsDefender && Path is { } p && Startup.Program(p) is { } exe && Trust.IsLocal(exe) && !System.IO.Directory.Exists(System.IO.Path.GetDirectoryName(exe));
    public bool IsDefender => RawName.Contains("Defender", StringComparison.OrdinalIgnoreCase);
}
public record DefenderInfo(bool RealTime, bool TamperProtected, int DefinitionAgeDays, int QuickScanAgeDays, int FullScanAgeDays, int PendingSteps);
public record FirewallProfile(string Network, bool InUse, bool On, bool AllowsIncoming);
public record PrivacySetting(string Title, string Detail, bool? Sharing);
public record Drive(string Name, long Total, long Free);
public record DriveHealth(string Name, int Health);
public record PendingUpdate(string Title, bool Optional, bool Driver) { public string? Id { get; init; } public string? Kind { get; init; } public string? Model { get; init; } }

/// <summary>Turns raw facts into plain-English findings. No Windows calls in here, so all of it can be tested.</summary>
public static class Verdicts
{
    const long GB = 1L << 30;

    public static Report Antivirus(IReadOnlyList<SecurityProduct> all, DefenderInfo? defender, int trusted = 0)
    {
        // Only written off when it isn't doing the protecting, so a wrong guess can't hide a working antivirus.
        var gone = all.Where(p => p.Gone && (!p.On || defender?.RealTime == true)).ToList();
        var products = all.Except(gone).ToList();
        var active = products.Where(p => p.On).ToList();
        var defenderActive = active.Any(p => p.IsDefender) || (products.Count == 0 && defender?.RealTime == true);
        if (products.Count == 0 && defender is null) return Report.Failed("Windows didn't say which antivirus is installed.");

        var found = new List<Finding>();
        if (active.Count == 0 && !defenderActive)
            found.Add(new(Status.Problem, "No antivirus is running",
                "Nothing is checking files for malware as you open them. Open Windows Security and turn on real-time protection."));
        foreach (var p in gone)
            found.Add(new(Status.Info, $"{p.Name} is gone, but Windows still lists it", "That's normal right after uninstalling. Restart. If it stays, its maker has a removal tool."));
        if (trusted > 0) found.Add(new(Status.Info, $"{trusted} trusted {(trusted == 1 ? "place isn't" : "places aren't")} scanned", "You set this up on the Developer page. Remove any you no longer need."));
        foreach (var p in products.Where(p => p.Expired))
            found.Add(new(active.Count > 0 ? Status.Attention : Status.Problem, $"{p.Name} has expired",
                "An expired antivirus stops protecting you. Renew it, or uninstall it so Microsoft Defender can take over."));

        foreach (var p in active)
            found.Add(p.OutOfDate
                ? new(Status.Attention, $"{p.Name} is out of date", "It may miss newer malware until it updates.")
                : new(Status.Good, $"{p.Name} is on and up to date", "It checks files as you open them."));

        if (defenderActive && defender is not null)
        {
            if (products.Count == 0) found.Add(new(Status.Good, "Microsoft Defender is on", "It checks files as you open them."));
            if (!defender.RealTime)
                found.Add(new(Status.Problem, "Real-time protection is off", "Defender is installed but isn't checking files as you open them."));
            if (defender.PendingSteps != 0)
                found.Add(new(Status.Problem, "Defender is waiting to finish a cleanup", "It needs a restart, a scan or a decision from you. Open Windows Security to see which."));
            if (!defender.TamperProtected)
                found.Add(new(Status.Attention, "Tamper protection is off", "Malware running on this PC could switch Defender off without asking."));
            if (IsNever(defender.DefinitionAgeDays) || defender.DefinitionAgeDays > 7)
                found.Add(new(Status.Attention, "Defender's malware list is old", $"Last updated: {Ago(defender.DefinitionAgeDays)}. It normally updates every day."));
            // A full scan counts as a quick one.
            var scan = IsNever(defender.QuickScanAgeDays) ? defender.FullScanAgeDays
                : IsNever(defender.FullScanAgeDays) ? defender.QuickScanAgeDays
                : Math.Min(defender.QuickScanAgeDays, defender.FullScanAgeDays);
            found.Add(IsNever(scan) || scan > 30
                ? new(Status.Attention, "No recent scan", $"Last scan: {Ago(scan)}. A quick scan takes a few minutes.")
                : new(Status.Good, $"Last scan: {Ago(scan)}", $"Last full scan: {Ago(defender.FullScanAgeDays)}."));
        }
        else if (active.Count > 0)
            foreach (var p in products.Where(p => p.IsDefender))
                found.Add(new(Status.Info, "Microsoft Defender is standing by", $"That's normal while {active[0].Name} is on. Defender takes over if you uninstall it."));

        return Report.From(active.Count > 0 ? $"{active[0].Name} is on and up to date" : "Microsoft Defender is on", found);
    }

    public static Report Firewall(IReadOnlyList<FirewallProfile> profiles, IReadOnlyList<SecurityProduct> others)
    {
        var other = others.FirstOrDefault(p => p.On);
        if (profiles.Count == 0 && other is null) return Report.Failed("Windows didn't report its firewall settings.");

        var found = new List<Finding>();
        if (other is not null) found.Add(new(Status.Good, $"{other.Name} is on", "It's working as this PC's firewall."));
        foreach (var p in profiles)
        {
            var use = p.InUse ? " You're on this type of network now." : "";
            if (!p.On && other is null)
                found.Add(new(p.InUse ? Status.Problem : Status.Attention, $"Firewall is off on {p.Network} networks",
                    $"Other devices on the network can try to reach apps on this PC.{use}"));
            else if (!p.On)
                found.Add(new(Status.Info, $"Windows Firewall is off on {p.Network} networks", $"{other!.Name} is covering this instead."));
            else if (p.AllowsIncoming)
                found.Add(new(Status.Attention, $"Incoming connections are allowed on {p.Network} networks",
                    $"Windows normally blocks connections you didn't ask for. Here it lets them in.{use}"));
            else
                found.Add(new(Status.Good, $"On for {p.Network} networks", $"Connections you didn't ask for are blocked.{use}"));
        }
        return Report.From(profiles.All(p => p.On) ? "On for every type of network" : $"{other?.Name} is on", found);
    }

    /// <summary>
    /// Why blocks in Windows' firewall may do nothing right now, or null when they work. Windows can still call its own
    /// firewall "on" after another one has taken over the rules, so the other one being on is what counts.
    /// </summary>
    public static string? Idle(IReadOnlyList<FirewallProfile> profiles, IReadOnlyList<SecurityProduct> others) =>
        others.FirstOrDefault(p => p is { On: true, IsDefender: false }) is { } other ? $"{other.Name} is this PC's firewall, and Ironkeep can only change Windows' own. Block apps in {other.Name} instead."
        : profiles.Any(p => p.InUse && !p.On) ? "Windows' firewall is off on this network, so blocked apps can still go online. Turn it on first." : null;

    public static Report Privacy(IEnumerable<PrivacySetting> settings)
    {
        var found = settings.Select(s => s.Sharing switch
        {
            true => new Finding(Status.Attention, $"{s.Title}: on", s.Detail) { Id = s.Title },
            false => new Finding(Status.Good, $"{s.Title}: off", s.Detail),
            null => new Finding(Status.Info, $"{s.Title}: never set", $"{s.Detail} Windows is using its own default.")
        }).ToList();
        // Never claim nothing is shared when Windows didn't record the answer.
        int on = found.Count(f => f.Status == Status.Attention), unset = found.Count(f => f.Status == Status.Info);
        if (unset == found.Count) return Report.Failed("Windows hasn't recorded any of these settings.");
        return Report.From("", found) with
        {
            Summary = on switch
            {
                0 when unset == 0 => "Nothing optional is turned on",
                0 => $"None are turned on, but {unset} {(unset == 1 ? "was" : "were")} never set",
                1 => "1 optional setting is on",
                _ => $"{on} optional settings are on"
            }
        };
    }

    public static Report Storage(IReadOnlyList<Drive> drives, IReadOnlyList<DriveHealth> disks, long? tempBytes, long? recycleBytes)
    {
        var found = new List<Finding>();
        foreach (var d in disks.Where(d => d.Health is 1 or 2))
            found.Add(d.Health == 2
                ? new(Status.Problem, $"{d.Name} is failing", "The drive reports that it's unhealthy. Back up anything you care about today.")
                : new(Status.Attention, $"{d.Name} reports a warning", "The drive may be wearing out. Make sure your backup is current."));
        foreach (var d in drives)
        {
            var status = d.Free < Math.Min(d.Total / 20, 15 * GB) ? Status.Problem
                : d.Free < Math.Min(d.Total * 15 / 100, 50 * GB) ? Status.Attention : Status.Good;
            var detail = $"{Size(d.Total - d.Free)} used of {Size(d.Total)}.";
            found.Add(status switch
            {
                Status.Problem => new(status, $"{d.Name} is almost full, {Size(d.Free)} left", $"{detail} Windows updates can fail when space runs out."),
                Status.Attention => new(status, $"{d.Name} is getting full, {Size(d.Free)} left", detail) { Id = $"{d.Name} is getting full" },
                _ => new(status, $"{d.Name} has {Size(d.Free)} free", detail)
            });
        }
        if (disks.Count > 0 && disks.All(d => d.Health == 0))
            found.Add(new(Status.Good, disks.Count == 1 ? "Your drive reports it's healthy" : $"All {disks.Count} drives report they're healthy", string.Join(", ", disks.Select(d => d.Name))));
        if (tempBytes is { } t && t >= GB / 10) found.Add(new(Status.Info, $"{Size(t)} of temporary files", "Leftovers from apps and installers."));
        if (recycleBytes is { } r && r >= GB / 10) found.Add(new(Status.Info, $"{Size(r)} in the Recycle Bin", "This space comes back when you empty it."));
        if (drives.Count == 0 && !found.Any(f => f.Status >= Status.Attention)) return Report.Failed("Windows didn't list any drives.");
        return Report.From(drives.Count == 0 ? "" : $"{Size(drives[0].Free)} free on {drives[0].Name}", found);
    }

    public static Report Updates(IReadOnlyList<PendingUpdate> pending, bool restartNeeded, DateTime? lastCheckUtc, DateTime nowUtc, int build = int.MaxValue)
    {
        var found = new List<Finding>();
        // Windows Update says nothing is waiting on a version Microsoft stopped fixing, so "up to date" would be wrong.
        // shortcut: these dates are written in, check them at each release. The next one is October 12, 2027, for 25H2 (26200) and Windows 10's extended updates.
        if (build < 22000)
            found.Add(new(Status.Attention, "This PC has Windows 10", "Microsoft only fixes it on PCs enrolled in Extended Security Updates, until October 12, 2027. Windows Update shows if this one is, and offers Windows 11 if the PC can run it."));
        else if (build < 26200)
            found.Add(new(Status.Attention, "This version of Windows 11 is too old for security fixes", "Home and Pro stopped getting them by October 13, 2026. The newer version is free in Windows Update."));
        if (restartNeeded)
            found.Add(new(Status.Attention, "Restart to finish updating", "Updates are installed but don't protect you until you restart."));
        // KB2267602 is Defender's daily malware list. Windows installs it by itself, so it's not worth a warning.
        var real = pending.Where(u => !u.Title.Contains("KB2267602", StringComparison.Ordinal)).ToList();
        foreach (var u in real.Where(u => !u.Optional))
            found.Add(new(Status.Attention, u.Title, u.Driver ? "Driver update, ready in Windows Update." : "Ready in Windows Update."));
        foreach (var u in real.Where(u => u.Optional))
            found.Add(new(Status.Info, u.Title, u.Driver ? "Optional driver. Only worth installing if something isn't working." : "Optional."));
        if (lastCheckUtc is not { } last)
            found.Add(new(Status.Unknown, "Windows didn't say when it last looked for updates", "Open Windows Update and choose Check for updates."));
        else
        {
            var days = Math.Max(0, (int)(nowUtc - last).TotalDays);
            found.Add(days > 7
                ? new(Status.Attention, $"Windows last looked for updates {Ago(days)}", "It normally looks every day, so this list may be out of date.") { Id = "Windows hasn't looked for updates" }
                : new(Status.Good, $"Windows last looked for updates {Ago(days)}", "This list comes from that check."));
        }
        var waiting = real.Count(u => !u.Optional);
        var report = Report.From("Windows is up to date", found);
        return waiting == 0 || restartNeeded ? report : report with { Summary = waiting == 1 ? "1 update is waiting" : $"{waiting} updates are waiting" };
    }

    public static Report Startup(IReadOnlyList<StartupApp> apps)
    {
        var on = apps.Where(a => a.Enabled).ToList();
        var found = on.Where(a => a.Warning is not null).Select(a => new Finding(Status.Attention, a.Called, a.Warning!) { Id = a.Name }).ToList();
        found.Add(on.Count > 12
            ? new(Status.Attention, $"{on.Count} apps start with Windows", "Each one makes signing in slower. Turn off the ones you don't need right away.") { Id = "Many apps start with Windows" }
            : new(Status.Good, on.Count == 0 ? "Nothing extra starts with Windows" : $"{on.Count} {(on.Count == 1 ? "app starts" : "apps start")} with Windows", "Fewer means a faster start."));
        return Report.From(found[^1].Title, found);
    }

    public static readonly Version SafeKeePassXC = new(2, 8, 0);

    public static Report Passwords(bool installed, Version? version, bool chosen, bool there)
    {
        if (!installed) return Report.From("", [new(Status.Attention, "No password vault yet", "One encrypted vault means a different password everywhere, without remembering them. Already use another password manager? Say you're fine with this.")]);
        if (version is not null && version < SafeKeePassXC) return Report.From("", [new(Status.Problem, $"KeePassXC {version} has known security holes", "Update it on the Passwords page before you open your vault.")]);
        List<Finding> found = [new(Status.Good, "KeePassXC is installed", version is null ? "" : $"Version {version}.")];
        found.Add(!chosen ? new(Status.Attention, "No vault chosen", "Create one in KeePassXC, or choose the one you have.") : !there ? new(Status.Attention, "Your vault file isn't there", "It moved, or its drive isn't plugged in.") : new(Status.Good, "Your vault is set up", "Ironkeep never sees what's inside."));
        return Report.From("Your vault is set up", found);
    }

    public static Report Backup(bool setUp, DateTime? last, DateTime? tested, DateTime now)
    {
        if (!setUp) return Report.From("", [new(Status.Attention, "No backup yet", "If this PC broke today, your files would be gone. A backup on another drive fixes that.")]);
        var days = last is { } l ? Math.Max(0, (int)(now - l).TotalDays) : -1;
        return Report.From(days < 0 ? "" : $"Backed up {Ago(days)}",
        [
            days < 0 ? new(Status.Attention, "Nothing has been backed up yet", "Your backup is set up. Run it once to fill it.")
                : days > 14 ? new(Status.Attention, $"Last backup was {days} days ago", "Newer files aren't in it.") { Id = "The backup is old" } : new(Status.Good, $"Backed up {Ago(days)}", "Encrypted, on the drive you chose."),
            tested is null ? new(Status.Attention, "The backup was never tested", "A test proves your files really come back.") : new(Status.Good, "The backup passed its test", $"Last tested {tested:d}."),
        ]);
    }

    public static Finding Device(string name, int code) => code switch
    {
        22 => new(Status.Info, name, "Turned off in Device Manager."),
        28 => new(Status.Attention, name, "Has no driver. Look in Windows Update's optional updates, then on the maker's website."),
        _ => new(Status.Attention, name, $"Isn't working properly (code {code}). Reinstalling or updating its driver usually fixes it.")
    };

    /// <summary>Decides whether the password vault should open right now.</summary>
    public static (bool Open, bool Sure, string Why) Gate(Report antivirus, DefenderInfo? defender)
    {
        if (antivirus.Status == Status.Problem) return (false, true, $"{antivirus.Findings[0].Title}. Fix that first, because malware could read your passwords while the vault is open.");
        if (antivirus.Status == Status.Unknown) return (true, false, "Ironkeep couldn't confirm that an antivirus is running.");
        if (defender is { RealTime: true } && (IsNever(defender.FullScanAgeDays) || defender.FullScanAgeDays > 30))
            return (true, true, $"Your antivirus is on. Last full scan: {Ago(defender.FullScanAgeDays)}, so a full scan is a good idea.");
        return (true, true, "Your antivirus is on and nothing is waiting to be cleaned up.");
    }

    /// <summary>The headline over everything. Null reports are still being checked.</summary>
    public static (string Title, string Detail) Headline(IReadOnlyList<(string Name, Report? Report)> areas)
    {
        if (areas.Any(a => a.Report is null)) return ("Checking your PC", "This usually takes less than a minute.");
        string[] At(Status s) => areas.Where(a => a.Report!.Status == s).Select(a => a.Name).ToArray();
        var (problem, attention, unknown) = (At(Status.Problem), At(Status.Attention), At(Status.Unknown));
        var missed = unknown.Length == 0 ? "" : $" {Join(unknown)} couldn't be checked.";
        if (problem.Length > 0)
            return ($"{Join(problem)} {(problem.Length == 1 ? "needs" : "need")} fixing now",
                (attention.Length == 0 ? "Everything else that was checked looks fine." : $"After that, take a look at {JoinLower(attention)}.") + missed);
        if (attention.Length > 0)
            return ($"{Join(attention)} could use a look", unknown.Length == 0 ? "Nothing here is urgent." : $"Nothing found so far is urgent, but {JoinLower(unknown)} couldn't be checked.");
        if (unknown.Length > 0)
            return ($"{Join(unknown)} couldn't be checked", unknown.Length == areas.Count ? "Try again, or open Windows Security to look yourself." : "Everything else looks fine.");
        return ("Your PC is in good shape", "Every area looks fine.");
    }

    static string Join(string[] names)
    {
        var s = JoinLower(names);
        return char.ToUpperInvariant(s[0]) + s[1..];
    }

    static string JoinLower(string[] names) => (names.Length < 2 ? names[0]
        : string.Join(", ", names[..^1]) + " and " + names[^1]).ToLowerInvariant();

    static bool IsNever(int days) => days is < 0 or >= 65535;

    static string Ago(int days) => IsNever(days) ? "never" : days switch { 0 => "today", 1 => "yesterday", _ => $"{days} days ago" };

    public static string Size(long bytes) => bytes switch
    {
        >= 1024 * GB => $"{bytes / (1024.0 * GB):0.0} TB",
        >= 10 * GB => $"{bytes / GB} GB",
        >= GB => $"{bytes / (double)GB:0.0} GB",
        >= 10L << 20 => $"{bytes / (1L << 20)} MB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{(bytes + 1023) / 1024} KB"
    };
}
