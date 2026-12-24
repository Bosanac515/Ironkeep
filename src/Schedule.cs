using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;

namespace Ironkeep;

/// <summary>
/// Cleaning and backup reminders on a timer, both off until you turn them on. Windows' own Task Scheduler starts
/// Ironkeep as you, never as admin. It does that one thing and closes again.
/// </summary>
public static class Schedule
{
    public const string Cleaning = "BosaTek Ironkeep cleaning", Reminder = "BosaTek Ironkeep backup reminder";
    public static readonly string[] Often = ["Daily", "Weekly", "Monthly"];

    /// <summary>What may be cleared without you there. The Recycle Bin never is, since that can't be taken back.</summary>
    public static IEnumerable<Spot> Allowed => Cleanup.All.Where(s => s.Id != "bin");
    static bool Usual(Spot s) => s.Id != "shaders"; // clearing it makes games stutter once, so it's only cleared when asked
    public static bool Chosen(Spot s) => Store.Settings.CleanSpots is { Count: > 0 } picked ? picked.Contains(s.Id) : Usual(s);

    /// <summary>Remembers one choice. An empty list means the usual ones, so "nothing at all" is kept as a word of its own.</summary>
    public static void Choose(Spot spot, bool on)
    {
        var now = Allowed.Where(s => s.Id == spot.Id ? on : Chosen(s)).Select(s => s.Id).ToList();
        Store.Settings.CleanSpots = now.Count > 0 ? now : ["none"];
        Store.Save();
    }

    /// <summary>Swapped out by tests. Adds or replaces the task, or removes it when there's nothing to add.</summary>
    public static Action<string, string?> Write { get; set; } = (name, xml) =>
    {
        var folder = Top();
        if (xml is not null) { Checks.Call(folder, "RegisterTask", name, xml, 6, null!, null!, 3, null!); return; } // 6: add or replace, 3: only while you're signed in
        if (Find(name) is not null) Checks.Call(folder, "DeleteTask", name, 0);
    };

    /// <summary>When Windows will start it next, or null when the task isn't there.</summary>
    public static Func<string, DateTime?> Next { get; set; } = name =>
        Find(name) is { } task && Checks.Flag(task, "Enabled") ? Checks.Get(task, "NextRunTime") as DateTime? : null;

    // Windows reports a missing task as a missing file, so that counts as "not there" too.
    static bool Expected(Exception e) => e is COMException or TargetInvocationException or IOException or UnauthorizedAccessException or NotImplementedException;
    static object? Find(string name) { try { return Checks.Call(Top(), "GetTask", name); } catch (Exception e) when (Expected(e)) { return null; } }

    static object Top()
    {
        var service = Checks.Create("Schedule.Service");
        Checks.Call(service, "Connect");
        return Checks.Call(service, "GetFolder", @"\")!;
    }

    public static Outcome Set(string? often)
    {
        if (often is not null && !Often.Contains(often)) throw new ArgumentException("Not a known schedule.", nameof(often));
        var exe = Defense.Own[0];
        if (often is not null && !File.Exists(exe)) return new(false, "Ironkeep couldn't find its own program file, so Windows wouldn't know what to start.");
        if (often is null) { Store.Settings.CleanEvery = null; Store.Save(); } // off means off, even if Windows won't let go of the task
        try { Write(Cleaning, often is null ? null : Xml(exe, often, DateTime.Now, WindowsIdentity.GetCurrent().User?.Value ?? "")); }
        catch (Exception e) when (Expected(e)) { Log.Error("schedule", e); return new(false, often is null ? "Scheduled cleaning is off. Windows kept the empty task, which does nothing now." : "Windows wouldn't save the schedule. A policy on this PC may control scheduled tasks."); }
        Store.Settings.CleanEvery = often;
        Store.Save();
        return new(true, often is null ? "Scheduled cleaning is off" : $"Ironkeep cleans {often.ToLowerInvariant()} now", Store.Remember(new() { Title = often is null ? "Turned off scheduled cleaning" : $"Turned on {often.ToLowerInvariant()} cleaning", Kind = "note" }));
    }

    /// <summary>Turns the weekly backup reminder on or off.</summary>
    public static Outcome Remind(bool on)
    {
        var exe = Defense.Own[0];
        if (on && !File.Exists(exe)) return new(false, "Ironkeep couldn't find its own program file, so Windows wouldn't know what to start.");
        if (!on) { Store.Settings.RemindBackup = false; Store.Save(); }
        try { Write(Reminder, on ? Xml(exe, "Weekly", DateTime.Now, WindowsIdentity.GetCurrent().User?.Value ?? "", remind: true) : null); }
        catch (Exception e) when (Expected(e)) { Log.Error("schedule", e); return new(false, on ? "Windows wouldn't save the schedule. A policy on this PC may control scheduled tasks." : "Backup reminders are off. Windows kept the empty task, which does nothing now."); }
        Store.Settings.RemindBackup = on;
        Store.Save();
        return new(true, on ? "Ironkeep reminds you when a backup is overdue" : "Backup reminders are off", Store.Remember(new() { Title = $"Turned {(on ? "on" : "off")} backup reminders", Kind = "note" }));
    }

    /// <summary>What to say when a backup is overdue, or null when it isn't or you didn't ask for reminders. Six days, so one made on a Sunday afternoon counts as a week old by the next Sunday noon.</summary>
    public static string? Overdue(Settings s, DateTime now) => !s.RemindBackup || s.BackupTo is null ? null
        : s.LastBackup is not { } last ? "Your backup is set up, but it hasn't run yet"
        : (now - last).TotalDays >= 6 ? $"Your last backup was {Math.Round((now - last).TotalDays):0} days ago" : null;

    /// <summary>The task as Windows wants it written: noon, and later the same day if the PC was off. Cleaning also waits for mains power.</summary>
    public static string Xml(string exe, string often, DateTime now, string user, bool remind = false)
    {
        var start = (now.Hour < 12 ? now.Date : now.Date.AddDays(1)).AddHours(12).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        var when = often switch
        {
            "Daily" => "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>",
            "Weekly" => "<ScheduleByWeek><DaysOfWeek><Sunday /></DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek>",
            _ => $"<ScheduleByMonth><DaysOfMonth><Day>1</Day></DaysOfMonth><Months>{string.Concat(CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.Where(m => m.Length > 0).Select(m => $"<{m} />"))}</Months></ScheduleByMonth>"
        };
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Author>BosaTek Ironkeep</Author><Description>{(remind ? "Reminds you when a backup is overdue. Turn it off on Ironkeep's Backup page." : "Clears caches and old temporary files. Turn it off on Ironkeep's Storage page.")}</Description></RegistrationInfo>
              <Triggers><CalendarTrigger><StartBoundary>{start}</StartBoundary><Enabled>true</Enabled>{when}</CalendarTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>{(remind ? "false" : "true")}</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <ExecutionTimeLimit>{(remind ? "PT0S" : "PT30M")}</ExecutionTimeLimit>
                <Priority>{(remind ? 5 : 7)}</Priority>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>{(remind ? "--remind" : "--clean")}</Arguments></Exec></Actions>
            </Task>
            """;
    }

    /// <summary>One scheduled cleaning. Browsers that are open are left for next time.</summary>
    public static string Run()
    {
        // Someone could have started this by hand. Without your say-so it does nothing.
        if (Store.Settings.CleanEvery is null) return "Scheduled cleaning is off";
        long freed = 0;
        var added = Store.Changes.Count;
        var skipped = new List<string>();
        foreach (var spot in Allowed.Where(Chosen))
            try
            {
                if (Cleanup.OpenApp(spot) is not null) { if (spot.Folders().Count > 0) skipped.Add(spot.Name); continue; }
                var before = Cleanup.Measure(spot, default);
                if (before == 0 || !Cleanup.Clear(spot).Worked) continue;
                freed += Math.Max(0, before - Cleanup.Measure(spot, default));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error("clean", e); }
        Store.Fold(Store.Changes.Count - added, new() { Title = $"Scheduled cleaning cleared {Verdicts.Size(freed)}", Kind = "cleaned" });
        Store.Settings.LastClean = $"{DateTime.Now:g}, cleared {Verdicts.Size(freed)}{(skipped.Count > 0 ? $". Skipped {string.Join(", ", skipped)} because the browser was open" : "")}";
        Store.Save();
        return $"Scheduled cleaning cleared {Verdicts.Size(freed)}";
    }
}
