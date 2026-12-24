using System.IO;

namespace Ironkeep;

/// <summary>One recommendation: what, why, and the button that takes care of it. Leaves means its page does the rest.</summary>
public record Tip(string Key, string Area, string Title, string Why, string Drawing, string Button, Func<Task> Do, bool Leaves = false, Action? Fine = null);

/// <summary>
/// A popup that goes through every recommendation one at a time: fix it, say you're fine with it, or skip it.
/// It shares its window with the tour, so the property names match the ones in Guide.
/// </summary>
public class Walk : Observable
{
    readonly HealthPage health;
    List<Tip> steps = [];
    int at, fixedCount, fineCount;
    bool open;

    public Walk(HealthPage health)
    {
        this.health = health;
        Start = new("Go through them one by one", ShowAsync, true);
        Next = new("Next", () => { if (at >= steps.Count) Close(); else { at++; Changed(null); } });
        Back = new("Back", () => { at = Math.Max(0, at - 1); Changed(null); });
        Skip = new("Stop here", Close);
    }

    public Press Start { get; }
    /// <summary>What the Health page can already tell. The walk itself looks a little further.</summary>
    public int Left => health.Rows.Sum(r => r.Report?.Findings.Count(f => f.Status is Status.Attention or Status.Problem && !Score.IsAccepted(r.Check.Name, f, Store.Settings.Accepted)) ?? 0);
    public bool ShowStart => !health.Running && Left > 0;
    public string StartNote => $"{Left} {(Left == 1 ? "thing" : "things")} to look at";

    public bool Open { get => open; private set => Set(ref open, value); }
    public Press Next { get; }
    public Press Back { get; }
    public Press Skip { get; }

    Tip? Now => at < steps.Count ? steps[at] : null;
    public Art Picture => new(Now?.Drawing ?? "flag");
    public string Title => Now?.Title ?? "That's everything";
    public string Body => Now is { } now ? $"{now.Why}{(now.Leaves ? "\n\nThis one takes a few steps, so it opens its own page. Come back here afterwards and the walkthrough goes on with what's left." : "")}"
        : $"{fixedCount} taken care of, {fineCount} fine by you.\n\nYour score is {health.ScoreText} out of 100. {health.ScoreHint}\n\nYou can undo what Ironkeep changed in History.";
    public string Place => Now is { } now ? $"{at + 1} of {steps.Count}, {now.Area}" : "";
    public bool CanGoBack => at > 0;
    public string NextLabel => Now is null ? "Done" : "Skip";
    /// <summary>The bottom button is only the main one when there's nothing better to press.</summary>
    public bool Quiet => Now is not null;
    public bool StepDone => false;
    public Press? Action => Now is { } now ? new(now.Button, () => DoAsync(now), true) : null;
    public Press? Extra => Now is { Fine: { } fine } now ? new("I'm fine with this", () => { fine(); Store.Save(); fineCount++; steps.Remove(now); health.Refresh(); Changed(null); }) : null;

    async Task ShowAsync()
    {
        steps = await StepsAsync();
        (at, fixedCount, fineCount) = (0, 0, 0);
        if (steps.Count == 0) { Host.Notify("There's nothing left to recommend"); return; }
        Open = true;
        Changed(null);
    }

    public void Close() { Open = false; Changed(null); }

    async Task DoAsync(Tip now)
    {
        if (now.Leaves) Close();
        await now.Do();
        if (now.Leaves) return;
        await health.CheckAsync(now.Area);
        // It's done when it no longer comes up. If you said no to a prompt, it stays right here.
        if ((await StepsAsync()).Any(s => s.Key == now.Key)) { Changed(null); return; }
        fixedCount++;
        steps.Remove(now);
        Changed(null);
    }

    /// <summary>Everything worth doing right now, most urgent first.</summary>
    public async Task<List<Tip>> StepsAsync()
    {
        var accepted = Store.Settings.Accepted;
        var (starts, canGoBack, defense) = await Task.Run(() => (Startup.List(), Restore.IsOn(), Checks.Try(Defense.Read)));
        var all = new List<(Status Look, double Weight, Tip What)>();
        static Task Go(string page) { Host.Go(page); return Task.CompletedTask; }
        void Fine(string key) => accepted.Add(key);

        foreach (var row in health.Rows)
        {
            var area = row.Check.Name;
            foreach (var f in row.Report?.Findings.Where(f => f.Status is Status.Attention or Status.Problem && !Score.IsAccepted(area, f, accepted)) ?? [])
            {
                var key = Score.Key(area, f);
                Action? fine = Score.CanAccept(f) ? () => Fine(key) : null;
                Tip Step(string drawing, string button, Func<Task> act, bool leaves = false, string? why = null) => new(key, area, f.Title, why ?? f.Detail, drawing, button, act, leaves, fine);
                if (area == "Privacy" && f.Id == Privacy.All.First(x => x.Id == Privacy.Diagnostics).Title) continue; // it has its own typed warning on the Privacy page
                var step = area switch
                {
                    "Antivirus" when f.Title == "No recent scan" => Step("shield", "Start a quick scan", () => Actions.ScanAsync(false)),
                    "Antivirus" => Step("shield", "Open Security", () => Go("Security"), true),
                    "Firewall" => Step("wall", "Turn firewall on", Actions.FirewallAsync),
                    "Privacy" when Privacy.All.FirstOrDefault(s => s.Title == f.Id) is { } s => Step("globe", "Turn it off", () => SwitchAsync(s), false, $"{s.Detail} It's on right now."),
                    "Startup" when starts.FirstOrDefault(a => a.Name == f.Id) is { CanChange: true } a => Step("ghost", "Stop it from starting", () => { Report(Fixes.SetStartup(a, false)); return Task.CompletedTask; }, false, $"{f.Detail}\n\nIt starts with Windows. Stopping that doesn't uninstall it."),
                    "Startup" => Step("flag", "Open Startup", () => Go("Startup"), true),
                    "Updates" when f.Title.StartsWith("Restart", StringComparison.Ordinal) => Step("windows", "Open Windows Update", () => { Host.Open("ms-settings:windowsupdate"); return Task.CompletedTask; }, true),
                    "Updates" => Step("windows", "Open Updates", () => Go("Updates"), true),
                    "Storage" => Step("disk", "Open Storage", () => Go("Storage"), true),
                    "Passwords" => Step("key", "Open Passwords", () => Go("Passwords"), true),
                    "Backup" => Step("disk", "Open Backup", () => Go("Backup"), true),
                    _ => Step("keep", $"Open {area}", () => Go(area), true)
                };
                all.Add((f.Status, Score.Weight(area), step));
            }
        }

        // Not part of the score, but they save the day when something goes wrong.
        if (!canGoBack && !accepted.Contains("extra: restore")) all.Add((Status.Attention, 11, new("extra: restore", "Backup", "Turn on restore points", "Windows can go back to an earlier day if an update, driver or app breaks something. Your own files aren't touched. Ironkeep shows you how much space it may use before anything changes.", "flag", "Turn them on", Actions.RestorePointAsync, false, () => Fine("extra: restore"))));
        foreach (var s in Defense.Switches.Where(s => defense is not null && !s.IsOn(defense.GetValueOrDefault(s.Id))))
        {
            var key = $"extra: {s.Id}";
            if (accepted.Contains(key)) continue;
            // These two can stop apps you use, so their page checks your apps with you first.
            var careful = s.Id is "ransomware" or Defense.Unfamiliar;
            all.Add((Status.Attention, careful ? 7 : 9, new(key, "Antivirus", s.Title, s.Detail, "shield", careful ? "Open Security" : "Turn it on", careful ? () => Go("Security") : async () => Report(await Fixes.SetDefenseAsync([(s, true)])), careful, () => Fine(key))));
        }
        return [.. all.OrderByDescending(x => x.Look).ThenByDescending(x => x.Weight).Select(x => x.What)];
    }

    static async Task SwitchAsync(PrivacySwitch s) { Store.Settings.PrivacyReviewed = true; Report(await Fixes.SetPrivacyAsync(s, false)); }
    static void Report(Outcome o) { if (o.Worked) Host.Notify(o.Say, o.Change is { } c && Fixes.CanUndo(c) ? [c] : null); else _ = Host.Tell("Nothing changed", o.Say); }

    public void Refresh() => Changed(null);
}
