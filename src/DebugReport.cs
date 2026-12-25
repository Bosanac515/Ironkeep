using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Ironkeep;

public static class DebugReport
{
    public static string Version { get; } = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(DebugReport).Assembly)?.InformationalVersion ?? "?";

    /// <summary>Where the window was put, for "it opened in the wrong place".</summary>
    public static string Placement { get; set; } = "?";

    /// <summary>Runs every check fresh and describes it, with personal details removed.</summary>
    public static string Build()
    {
        var text = new StringBuilder($"Ironkeep {Version} debug report, {DateTime.Now:yyyy-MM-dd HH:mm}\n");
        text.Append($"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, .NET {Environment.Version}, {CultureInfo.CurrentUICulture.Name}\n");
        foreach (var (name, exe) in new[] { ("winget", Winget.Exe), ("KeePassXC", Tools.KeePassXC), ("restic", Tools.Restic), ("WireGuard", Tools.WireGuard) })
            text.Append($"{name}: {(exe is null ? "not found" : name == "winget" ? "found" : Tools.VersionOf(exe)?.ToString() ?? "found")}\n");
        text.Append($"AI: {Store.Settings.Provider}, key {(Store.Settings.AiKey is null ? "not set" : Store.Unseal(Store.Settings.AiKey) is null ? "can't be unlocked" : "saved")}\n");
        text.Append($"Backup: {(Store.Settings.BackupTo is null ? "not set up" : $"set up, last {Store.Settings.LastBackup:d}")}\nChanges made: {Store.Changes.Count}\n\nCHECKS\n");
        foreach (var check in Checks.All)
        {
            var clock = Stopwatch.StartNew();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                var report = check.Run(limit.Token);
                text.Append($"{check.Name}: {report.Status}, {report.Summary} ({clock.ElapsedMilliseconds} ms)\n");
                foreach (var f in report.Findings) text.Append($"  {f.Status}: {f.Title} | {f.Detail}\n");
            }
            catch (Exception e) { text.Append($"{check.Name}: FAILED {e}\n"); }
        }
        text.Append("\nPRIVACY VALUES\n");
        foreach (var s in Privacy.All) text.Append($"  {s.Id}: {string.Join(',', s.Current().Select(n => PrivacySwitch.Text(n) ?? "-"))}{(s.Managed ? " (policy)" : "")}\n");
        text.Append("\nEXTRAS\n");
        void Say(string what, Func<object?> read) { try { text.Append($"  {what}: {read()}\n"); } catch (Exception e) { text.Append($"  {what}: FAILED {(e.InnerException ?? e).Message}\n"); } }
        Say("antivirus apps", () => string.Join(", ", Checks.Antiviruses().Select(p => $"{p.RawName}=0x{p.State:X}{(p.Gone ? " (gone)" : "")}")));
        Say("defender options", () => Defense.Read() is { } r ? string.Join(", ", r.Select(x => $"{x.Key}={x.Value}")) : "no answer");
        Say("threats", () => string.Join(", ", Defense.Threats().Select(t => $"{t.Name} active={t.Active} state={t.State} severity={t.Severity}")));
        Say("firewall rules", () => $"{Network.Rules().Count}, incoming apps {Network.Visitors().Count}, blocked {Network.Blocked().Count}");
        Say("linux", () => string.Join(", ", Linux.List().Select(d => $"{d.Name} v{d.Version}")) + $", mirrored={Linux.Mirrored()}");
        Say("trusted places", () => Store.Settings.Trusted.Count);
        Say("games", () => Games.List().Count);
        Say("apps", () => Installed.List().Count);
        Say("drivers", () => Drivers.List().Count);
        Say("unfamiliar apps stopped", () => $"{Defense.Stopped().Count}, allowed {Store.Settings.Allowed.Count}");
        Say("smart app control", () => Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState", null) ?? "not set");
        Say("arrivals", () => $"watching={Guard.Watching}, {string.Join(", ", Guard.Items.GroupBy(a => $"{a.Kind} {a.Look}").Select(g => $"{g.Key}={g.Count()}"))}");
        Say("background", () => Background.On);
        Say("online apps", () => Network.Online().Count);
        Say("camera and mic", () => Sensors.Recent().Count);
        Say("schedule", () => $"{Store.Settings.CleanEvery ?? "off"}, next {Schedule.Next(Schedule.Cleaning)}, backs up {Store.Settings.BackupEvery ?? "by hand"}, next {Schedule.Next(Schedule.Backups)}, last {Store.Settings.LastClean ?? "never"}");
        Say("browsers", () => string.Join(", ", Cleanup.Browsers.Where(b => b.Caches().Count > 0).Select(b => $"{b.Name}{(Cleanup.BrowserExe(b) is null ? " (program not found)" : "")}")));
        Say("restore points", () => $"on={Restore.IsOn()}, space {Store.Settings.RestoreSpace ?? "not checked"}");
        Say("last opened dates", () => Disk.KeepsOpened);
        Say("live numbers", () => Task.Run(Meter.SettleAsync).GetAwaiter().GetResult());
        Say("drives", () => string.Join(", ", System.IO.DriveInfo.GetDrives().Select(d => $"{d.Name} {d.DriveType}{(d.IsReady ? $" {d.DriveFormat}" : " not ready")}")));
        Say("games", () => string.Join(", ", Games.List().GroupBy(g => g.Store).Select(g => $"{g.Key} {g.Count()}")));
        Say("Store apps", () => Task.Run(StoreApps.ReadAsync).GetAwaiter().GetResult().Count);
        Say("last used dates", () => Usage.Read().Count);
        Say("slowing down", () => string.Join(" ", Speed.Factors(Speed.Now()).Select(f => f.Id)));
        Say("allowed to save", () => Store.Settings.AllowedSaving.Count);
        Say("window", () => Placement);
        text.Append($"\nLOG\n{Log.Tail(150)}\n");
        return Redact.Clean(text.ToString());
    }
}
