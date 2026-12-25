using System.Runtime.InteropServices;
using System.Windows;

namespace Ironkeep;

public partial class App : Application
{
    // A second start only passes its wish on to the first: two copies would overwrite each other's history.
    const string Prefix = @"Local\BosaTek.Ironkeep";
    Mutex? only;
    MainWindow? window;
    Nudge? nudge;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += (_, x) => { x.Handled = true; Crashed(x.Exception); };
        AppDomain.CurrentDomain.UnhandledException += (_, x) => { if (x.ExceptionObject is Exception bad) Log.Error("crash", bad); };
        TaskScheduler.UnobservedTaskException += (_, x) => { Log.Error("task", x.Exception); x.SetObserved(); };

        only = new(true, Prefix, out var first);
        var wish = e.Args is ["--clean"] or ["--quit"] or ["--watch"] or ["--remind"] or ["--backup"] ? e.Args[0] : "--show";
        if (!first) { Pass(wish); Shutdown(); return; }
        if (wish == "--quit" || wish == "--watch" && !Background.On || wish == "--remind" && Schedule.Overdue(Store.Settings, DateTime.Now) is null || wish == "--backup" && Store.Settings.BackupEvery is null) { Shutdown(); return; }

        Log.Write("app", $"started {DebugReport.Version} on {Environment.OSVersion.VersionString} {wish}");
        try
        {
            if (wish == "--clean")
            {
                // If you open Ironkeep while this runs, it carries on and opens.
                using var asked = new EventWaitHandle(false, EventResetMode.AutoReset, Prefix + "--show");
                Log.Write("clean", Schedule.Run());
                if (!asked.WaitOne(0)) { Shutdown(); return; }
                wish = "--show";
            }
            Listen("--show", ShowWindow);
            Listen("--quit", () => { if (window is null) Shutdown(); else ShowWindow(); });
            Listen("--clean", () => Task.Run(Schedule.Run).ContinueWith(t => { if (t.IsCompletedSuccessfully && window is not null) window.Notify(t.Result); }, TaskScheduler.FromCurrentSynchronizationContext()));
            Listen("--remind", Remind);
            Listen("--backup", BackUp);
            Boost.End(); // in case the last one never got to end
            Palette.Apply();
            Guard.Changed += a => Dispatcher.BeginInvoke(() => { if (window is null && a is { Open: true }) Nudged(a); });
            if (wish == "--show") ShowWindow();
            if (wish == "--remind") Remind();
            if (wish == "--backup") BackUp();
            if (Background.On) Guard.Start();
        }
        catch (Exception x)
        {
            Log.Error("start", x);
            MessageBox.Show($"Ironkeep couldn't start.\n\n{x.Message}\n\nThe details are in:\n{Log.Folder}", "BosaTek Ironkeep", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    static void Pass(string wish) { _ = AllowSetForegroundWindow(-1); using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, Prefix + wish); signal.Set(); }

    void Listen(string wish, Action act) =>
        ThreadPool.RegisterWaitForSingleObject(new EventWaitHandle(false, EventResetMode.AutoReset, Prefix + wish), (_, _) => Dispatcher.BeginInvoke(act), null, Timeout.Infinite, executeOnlyOnce: false);

    void ShowWindow()
    {
        nudge?.Close();
        if (window is null)
        {
            window = new(Checks.All);
            window.Closed += (_, _) => { window = null; LeaveIfDone(); };
            using (var me = System.Diagnostics.Process.GetCurrentProcess()) if (me.PriorityClass != System.Diagnostics.ProcessPriorityClass.Normal) me.PriorityClass = System.Diagnostics.ProcessPriorityClass.Normal; // Windows starts an automatic backup slowed down
            window.Show();
            Guard.Start();
        }
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    void Remind()
    {
        if (Schedule.Overdue(Store.Settings, DateTime.Now) is { } late) Nudged(new() { Kind = "backup", Name = late, Look = Status.Attention, Why = "If it goes to a drive you unplug, plug that in first. Then press Back up now." }, "Backup");
    }

    async void BackUp()
    {
        if (await AutoBackup.RunAsync(DateTime.Now, SystemParameters.PowerLineStatus == PowerLineStatus.Offline) is { } trouble)
            Nudged(new() { Kind = "nobackup", Name = trouble, Look = Status.Attention, Why = "Your last good backup is still there. The Backup page can run one now." }, "Backup");
        else LeaveIfDone();
    }

    /// <summary>Closes Ironkeep when there's no window or note left, no backup is running, and you didn't ask it to keep watching.</summary>
    void LeaveIfDone() { if (window is null && nudge is null && AutoBackup.Line is null && !Background.On) Shutdown(); }

    /// <summary>One small note in the corner. A newer one takes the place of the last.</summary>
    void Nudged(Arrival a, string page = "Arrivals")
    {
        nudge?.Close();
        nudge = new(a, () => { ShowWindow(); window?.Go(page); });
        nudge.Closed += (s, _) =>
        {
            if (ReferenceEquals(nudge, s)) nudge = null;
            // Started only for this note? Then it's done, unless the note just opened the window.
            Dispatcher.BeginInvoke(LeaveIfDone);
        };
        nudge.Show();
    }

    /// <summary>Lets the copy that's already running come to the front.</summary>
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool AllowSetForegroundWindow(int process);

    static void Crashed(Exception e)
    {
        Log.Error("crash", e);
        var details = Redact.Clean(e.ToString());
        if (MessageBox.Show($"Something went wrong, but Ironkeep is still running.\n\n{e.Message}\n\nCopy the details so they can be fixed?", "BosaTek Ironkeep", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            try { Clipboard.SetText(details); } catch (COMException) { }
    }
}
