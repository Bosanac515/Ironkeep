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
        await Admin.FirewallAsync(["domain", "private", "public"], true);
        Console.WriteLine($"blocking works here: {Checks.Idle() ?? "yes"}");
        Is("curl is online before", Online(curl));
        var blocked = await Fixes.BlockAppAsync(curl);
        Is("curl can be blocked", blocked.Worked, blocked.Say);
        Is("and then really is offline", !Online(curl));
        if (blocked.Change is { } change) { var undone = await Fixes.UndoAsync(change); Is("undo", undone.Worked, undone.Say); }
        Is("and is online again", Online(curl));

        foreach (var (what, name, set) in new (string, string, Func<bool, Outcome>)[] { ("backup reminder", Schedule.Reminder, Schedule.Remind), ("weekly cleaning", Schedule.Cleaning, on => Schedule.Set(on ? "Weekly" : null)), ("daily backups", Schedule.Backups, on => Schedule.BackUp(on ? "Daily" : null)) })
        {
            var o = set(true);
            Is($"{what} on", o.Worked && Schedule.Next(name) is not null, $"{o.Say}, next {Schedule.Next(name)}");
            o = set(false);
            Is($"{what} off", o.Worked && Schedule.Next(name) is null, o.Say);
        }

        await MachinesAsync();
        await BackupsAsync();
        Console.WriteLine(failed == 0 ? "Real Windows: all good." : $"Real Windows: {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    static async Task Twice(Page page) { await page.OpenAsync(); Page.Doubt(); await page.OpenAsync(); }

    static async Task<string> RunAsync(string exe, params string[] args)
    {
        var ran = await Tools.RunAsync(exe, args, default);
        if (ran.Code != 0) Console.WriteLine($"  {Path.GetFileName(exe)} {string.Join(' ', args)}: code {ran.Code} {ran.Output} {ran.Errors}");
        return ran.Output;
    }

    /// <summary>Real VirtualBox machines and a real, tiny Linux, made here and deleted the way Ironkeep does it.</summary>
    static async Task MachinesAsync()
    {
        var box = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Oracle\VirtualBox\VBoxManage.exe");
        if (!File.Exists(box)) Is("VirtualBox is installed", false);
        else
        {
            var home = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "real-vms")).FullName;
            await RunAsync(box, "createvm", "--name", "Old Kali", "--basefolder", home, "--register");
            await RunAsync(box, "createmedium", "disk", "--filename", Path.Combine(home, "Old Kali", "Old Kali.vdi"), "--size", "64", "--variant", "Fixed");
            await RunAsync(box, "storagectl", "Old Kali", "--name", "SATA", "--add", "sata");
            await RunAsync(box, "storageattach", "Old Kali", "--storagectl", "SATA", "--port", "0", "--type", "hdd", "--medium", Path.Combine(home, "Old Kali", "Old Kali.vdi"));
            await RunAsync(box, "snapshot", "Old Kali", "take", "clean");
            await RunAsync(box, "clonevm", "Old Kali", "--snapshot", "clean", "--options", "Link", "--name", "Copy", "--basefolder", home, "--register");
            foreach (var f in Directory.EnumerateFiles(home, "*.vbox", SearchOption.AllDirectories).Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".VirtualBox", "VirtualBox.xml"))) Console.WriteLine($"=== {f}\n{string.Join('\n', File.ReadLines(f).Where(l => l.Contains("HardDisk") || l.Contains("MediaRegistry") || l.Contains("AttachedDevice") || l.Contains("Image uuid") || l.Contains("MachineEntry") || l.Contains("<Machine")))}");
            Console.WriteLine($"=== hdds\n{await RunAsync(box, "list", "hdds", "--long")}\n=== end");
            var all = Vms.List();
            Is("both real machines are found", all.Count(m => m.Id is not null) == 2, string.Join(", ", all.Select(m => $"{m.Name} {m.Maker} {Verdicts.Size(m.Size)}")));
            if (all.FirstOrDefault(m => m.Name == "Old Kali") is { } old && all.FirstOrDefault(m => m.Name == "Copy") is { } copy)
            {
                var no = await Vms.DeleteAsync(old, all);
                Is("a linked copy protects the one it came from", !no.Worked && no.Say.Contains("Delete Copy first") && File.Exists(old.File), no.Say);
                foreach (var m in new[] { copy, old })
                {
                    var o = await Vms.DeleteAsync(m, Vms.List());
                    var left = await RunAsync(box, "list", "vms");
                    Is($"{m.Name} is deleted", o.Worked && !Directory.Exists(m.Folder) && !left.Contains($"\"{m.Name}\"") && Vms.List().All(x => x.Name != m.Name), $"{o.Say}. VirtualBox still lists: {left.Trim()}");
                }
                var bin = await RunAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c", "dir /s /b /a C:\\$Recycle.Bin");
                Is("and can be put back from the Recycle Bin", bin.Contains("Old Kali.vdi"));
            }
        }

        var tar = Path.Combine(Path.GetTempPath(), "tiny.tar");
        var (from, to) = (Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tiny")).FullName, Path.Combine(Path.GetTempPath(), "tiny-linux"));
        Directory.CreateDirectory(Path.Combine(from, "etc"));
        await File.WriteAllTextAsync(Path.Combine(from, "etc", "hostname"), "tiny");
        await RunAsync(Path.Combine(Environment.SystemDirectory, "tar.exe"), "-cf", tar, "-C", from, "etc");
        Directory.CreateDirectory(to);
        await Linux.RunAsync(["--import", "tiny-test", to, tar, "--version", "1"]);
        if (Linux.List().FirstOrDefault(d => d.Name == "tiny-test") is not { } tiny) { Console.WriteLine("skip deleting a Linux: WSL can't install one here"); return; }
        Is("a real Linux is deleted", await Linux.DeleteAsync(tiny) && !Directory.Exists(Path.Combine(to, "rootfs")));
    }

    /// <summary>A real backup with restic, by hand and then started by Windows with the installed Ironkeep, like it would on your PC.</summary>
    static async Task BackupsAsync()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var (from, to) = (Path.Combine(home, "real-files"), Path.Combine(home, "real-backup"));
        Directory.CreateDirectory(from); Directory.CreateDirectory(to);
        await File.WriteAllTextAsync(Path.Combine(from, "one.txt"), new string('a', 5000));
        if (Tools.Restic is not { } restic) { Is("restic is installed", false); return; }
        var key = Backup.NewKey();
        var backup = new Backup(restic, to, key);
        await backup.CreateAsync(default);
        await backup.SaveAsync([from], null, default);
        Is("test restore", await backup.TestAsync(default) > 0);

        // The installed app keeps its settings in the usual place, and it's what Windows starts.
        var app = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BosaTek Ironkeep", "Ironkeep.exe");
        foreach (var p in Process.GetProcessesByName("Ironkeep")) p.Kill();
        Store.Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ironkeep");
        Store.Reload();
        var s = Store.Settings;
        (s.GuideSeen, s.RemindBackup, s.BackupTo, s.BackupKey, s.BackupFolders, s.LastBackup, s.BackupEvery, s.LastAuto) = (true, false, to, Store.Seal(key), [from], DateTime.Now.AddDays(-2), "Daily", null);
        Store.Save();
        await File.WriteAllTextAsync(Path.Combine(from, "two.txt"), new string('b', 5000));
        Schedule.Write(Schedule.Backups, Schedule.Xml(app, "Daily", DateTime.Now, System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value, "--backup"));
        Is("Windows has the backup planned", Schedule.Next(Schedule.Backups) is not null, $"{Schedule.Next(Schedule.Backups)}");
        using (var start = Process.Start(new ProcessStartInfo("schtasks.exe") { ArgumentList = { "/run", "/tn", Schedule.Backups }, UseShellExecute = false })!) await start.WaitForExitAsync();
        for (var i = 0; i < 90 && (i < 3 || Process.GetProcessesByName("Ironkeep").Length > 0); i++) await Task.Delay(1000);
        Store.Reload();
        Is("Windows started it, it backed up, and it closed again", Store.Settings.LastAuto?.Contains("worked") == true && Process.GetProcessesByName("Ironkeep").Length == 0, Store.Settings.LastAuto);
        Is("both versions are there", (await backup.ListAsync(default)).Count == 2);
        Schedule.Write(Schedule.Backups, null);
    }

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
