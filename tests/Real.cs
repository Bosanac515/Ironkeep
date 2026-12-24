// Run with: dotnet run --project tests -- real
// Opens every page against real Windows, then really changes Defender, firewall and schedule settings and puts them back.
using System.Diagnostics;
using System.IO;
using Ironkeep;

static class Real
{
    static int failed;
    static void Is(string what, bool good, string? said = null)
    {
        if (!good) failed++;
        Console.WriteLine($"{(good ? "ok  " : "FAIL")} {what}{(said is null ? "" : $": {said}")}");
    }

    public static async Task<int> RunAsync()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") { Console.WriteLine("This changes real Windows settings, so it only runs on GitHub's throwaway machines."); return 2; }
        Store.Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ironkeep-real");
        var host = new Hears();
        Observable.Host = host;

        if (!File.Exists(Defense.Own[0])) File.WriteAllText(Defense.Own[0], ""); // a schedule needs a program to point at

        var health = new HealthPage(Checks.All);
        var apps = new AppsPage();
        Page[] pages = [health, new SecurityPage(), new ArrivalsPage(), new FirewallPage(), new PrivacyPage(), new PasswordsPage(), new VpnPage(), new BackupPage(), new StoragePage(), new StartupPage(), new PerformancePage(), new UpdatesPage(), apps, new GamingPage(), new AdvisorPage(health, apps), new AddOnsPage(), new DeveloperPage(), new HistoryPage()];
        foreach (var page in pages)
        {
            host.Said.Clear();
            var clock = Stopwatch.StartNew();
            var opening = Twice(page);
            var done = await Task.WhenAny(opening, Task.Delay(TimeSpan.FromMinutes(3))) == opening;
            page.Leave();
            Is($"{page.Name} opens, and opens again ({clock.Elapsed.TotalSeconds:0.0} s, {page.Groups.Sum(g => g.Items.Count)} lines)", done && host.Said.Count == 0, done ? string.Join(" / ", host.Said) : "still busy after 3 minutes");
        }

        if (Defense.Read() is null) Console.WriteLine("skip Defender's options: Defender isn't in charge here");
        else foreach (var s in Defense.Switches)
        {
            var was = s.IsOn(Defense.Read()!.GetValueOrDefault(s.Id));
            foreach (var on in new[] { !was, was }) { var o = await Fixes.SetDefenseAsync([(s, on)]); Is($"{s.Title} {(on ? "on" : "off")}", o.Worked, o.Say); }
        }

        var curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        await Admin.FirewallAsync(["Domain", "Private", "Public"], true);
        Console.WriteLine($"blocking works here: {Checks.Idle() ?? "yes"}");
        Is("curl is online before", Online(curl));
        var blocked = await Fixes.BlockAppAsync(curl);
        Is("curl can be blocked", blocked.Worked, blocked.Say);
        Is("and then really is offline", !Online(curl));
        if (blocked.Change is { } change) { var undone = await Fixes.UndoAsync(change); Is("undo", undone.Worked, undone.Say); }
        Is("and is online again", Online(curl));

        foreach (var (what, name, set) in new (string, string, Func<bool, Outcome>)[] { ("backup reminder", Schedule.Reminder, Schedule.Remind), ("weekly cleaning", Schedule.Cleaning, on => Schedule.Set(on ? "Weekly" : null)) })
        {
            var o = set(true);
            Is($"{what} on", o.Worked && Schedule.Next(name) is not null, $"{o.Say}, next {Schedule.Next(name)}");
            o = set(false);
            Is($"{what} off", o.Worked && Schedule.Next(name) is null, o.Say);
        }

        Console.WriteLine(failed == 0 ? "Real Windows: all good." : $"Real Windows: {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    static async Task Twice(Page page) { await page.OpenAsync(); await page.OpenAsync(); }

    static bool Online(string curl)
    {
        using var p = Process.Start(new ProcessStartInfo(curl, "-s -o NUL -m 15 https://github.com") { UseShellExecute = false })!;
        p.WaitForExit();
        return p.ExitCode == 0;
    }
}

/// <summary>Says no to every question, and keeps what a page wanted to tell you.</summary>
class Hears : Silent, IHost
{
    public List<string> Said { get; } = [];
    Task IHost.Tell(string title, string body, string? copy) { Said.Add($"{title}: {body} {copy}"); return Task.CompletedTask; }
}
