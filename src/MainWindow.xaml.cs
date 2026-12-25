using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Ironkeep;

public partial class MainWindow : Window, IHost
{
    readonly SemaphoreSlim oneDialog = new(1, 1);
    readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    TaskCompletionSource<bool>? answer;
    IReadOnlyList<Change>? toastUndo;
    string? copyText, mustType;
    Action? skipChecking;

    public Page[] Pages { get; }
    public Sidebar Sidebar { get; }
    public Guide Guide { get; }
    readonly HealthPage health;
    (WindowStyle Style, ResizeMode Resize, WindowState State)? beforeFullScreen;
    readonly AdvisorPage advisor;
    string doubt = "";

    public MainWindow(Check[] checks)
    {
        InitializeComponent();
        Observable.Host = this;
        health = new HealthPage(checks);
        var apps = new AppsPage();
        advisor = new(health, apps);
        Pages = [health, new SecurityPage(), new ArrivalsPage(), new FirewallPage(), new PrivacyPage(), new PasswordsPage(), new VpnPage(), new BackupPage(), new StoragePage(), new StartupPage(), new PerformancePage(), new UpdatesPage(), apps, new GamingPage(), advisor, new AddOnsPage(), new DeveloperPage(), new HistoryPage(), new SettingsPage(() => Sidebar!, ApplyTheme, () => Guide!.Show())];
        Sidebar = new(Pages);
        Nav.ItemsSource = Sidebar.Groups;
        Sidebar.PropertyChanged += (_, _) => Navigate();
        health.Checked += () => _ = ReadAheadAsync();
        Activated += (_, _) => Page.Doubt(); // you may have changed something in another app
        health.Checked += () => { foreach (var r in health.Rows) Sidebar.MarkPage(AreaPage(r.Check.Name), r.Mark); };
        Guide = health.Guide;
        Tour.DataContext = Guide;
        Guide.PropertyChanged += (_, e) => { if (e.PropertyName is null or nameof(Guide.Open)) ShowTour(); };
        health.Walk.PropertyChanged += (_, e) => { if (e.PropertyName is null or nameof(Walk.Open)) ShowTour(); };
        Jobs.ItemsSource = Item.Busy;
        Version.Text = $"Free and local, {DebugReport.Version}";
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };

        void Later(Action run) => Dispatcher.BeginInvoke(run);
        void Retheme(object? s, UserPreferenceChangedEventArgs e) => Later(ApplyTheme);
        void Moved(object? s, EventArgs e) => Later(() => { if (Screens.Lost(this)) Place(); }); // a monitor was unplugged or changed
        SourceInitialized += (_, _) => { Palette.ColorTitleBar(this); Place(); };
        SystemEvents.UserPreferenceChanged += Retheme;
        SystemEvents.DisplaySettingsChanged += Moved;
        Closed += (_, _) => { SystemEvents.UserPreferenceChanged -= Retheme; SystemEvents.DisplaySettingsChanged -= Moved; Guard.Changed -= Arrived; Boost.End(); Boost.ReleaseAll(); };
        Guard.Changed += Arrived;
        MarkArrivals();
        Loaded += (_, _) => { Navigate(); if (!Store.Settings.GuideSeen) Guide.Show(); };
    }

    static string AreaPage(string area) => area == "Antivirus" ? "Security" : area;

    void Place() => Screens.Center(this, 1140, 760, 820, 540);

    public void ApplyTheme() { Palette.Apply(); Palette.ColorTitleBar(this); Palette.Repaint(this); }

    // A page that was drawn once stays drawn while it's hidden, so going back to it takes no time.
    readonly Dictionary<Page, System.Windows.Controls.ContentControl> drawn = [];

    void Navigate()
    {
        var page = Sidebar.Current.Page;
        if (!drawn.TryGetValue(page, out var view)) Stage.Children.Add(drawn[page] = view = new() { Content = page, Focusable = false });
        foreach (var other in drawn.Values.Where(v => v != view && v.Visibility == Visibility.Visible)) { ((Page)other.Content).Leave(); other.Visibility = Visibility.Collapsed; }
        view.Visibility = Visibility.Visible;
        // A page starts at its top, even when you come back to it.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ScrollerIn(view)?.ScrollToHome());
        view.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, (Duration)FindResource("Quick")));
        _ = page.OpenAsync();
    }

    bool ahead;
    /// <summary>Once Health is done, reads the other pages one at a time, so they're ready when you click them. It only looks at this PC and never goes online.</summary>
    async Task ReadAheadAsync()
    {
        if (ahead) return;
        ahead = true;
        string[] last = ["Updates", "Apps"]; // the slow ones, so the rest doesn't wait for them
        foreach (var page in Pages.Where(p => !Store.Settings.HiddenPages.Contains(p.Name)).OrderBy(p => Array.IndexOf(last, p.Name)))
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); // what you click comes first
            if (!IsLoaded) return;
            await page.ReadAheadAsync();
        }
    }

    static System.Windows.Controls.ScrollViewer? ScrollerIn(DependencyObject from)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(from); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(from, i);
            if ((child as System.Windows.Controls.ScrollViewer ?? ScrollerIn(child)) is { } found) return found;
        }
        return null;
    }

    // Full screen

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.F11 || (e.Key == Key.System && e.SystemKey == Key.Enter)) { if (!e.IsRepeat) ToggleFullScreen(); e.Handled = true; }
        else if (e.Key == Key.Escape && beforeFullScreen is not null && Dialog.Visibility != Visibility.Visible && Tour.Visibility != Visibility.Visible) { ToggleFullScreen(); e.Handled = true; }
    }

    public void ToggleFullScreen()
    {
        if (beforeFullScreen is not { } before)
        {
            beforeFullScreen = (WindowStyle, ResizeMode, WindowState);
            // In this order, or Windows keeps the taskbar on top.
            WindowState = WindowState.Normal;
            (WindowStyle, ResizeMode) = (WindowStyle.None, ResizeMode.NoResize);
            WindowState = WindowState.Maximized;
            Notify("Full screen. Alt+Enter or Esc goes back");
            return;
        }
        beforeFullScreen = null;
        WindowState = WindowState.Normal;
        (WindowStyle, ResizeMode) = (before.Style, before.Resize);
        WindowState = before.State;
        Palette.ColorTitleBar(this);
        if (Screens.Lost(this)) Place();
    }

    // The tour

    void ShowTour()
    {
        // The tour and the walkthrough take turns in the same window.
        var walk = Guide.Open ? null : health.Walk.Open ? health.Walk : null;
        var open = Guide.Open || walk is not null;
        if (open) Tour.DataContext = walk is null ? Guide : walk;
        if (open == (Tour.Visibility == Visibility.Visible)) return;
        Tour.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Everything.IsEnabled = !open;
        if (open) _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => TourNext.Focus());
    }

    void TourKey(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; if (Guide.Open) Guide.Close(); else health.Walk.Close(); } }

    void Announce(object? sender, DataTransferEventArgs e) => UIElementAutomationPeer.FromElement((UIElement)e.OriginalSource)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    // Dialogs

    async Task<bool> AskAsync(string title, string body, string yes, bool canCancel, string? copy, IReadOnlyList<(string What, string Tag)>? list = null, string? word = null, IReadOnlyList<Item>? items = null, Func<CancellationToken, Task>? check = null, object? content = null)
    {
        await oneDialog.WaitAsync();
        try
        {
            (DialogTitle.Text, DialogBody.Text, DialogYes.Content, copyText) = (title, body, yes, copy);
            DialogNo.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
            DialogCopy.Visibility = copy is null ? Visibility.Collapsed : Visibility.Visible;
            DialogAi.Visibility = canCancel && Store.Settings.AiKey is not null && Sidebar.Current.Page is not AdvisorPage ? Visibility.Visible : Visibility.Collapsed;
            doubt = Doubt(title, list?.Select(l => l.What) ?? items?.Where(i => i.CanPick).Select(i => i.Title) ?? []);
            DialogNote.Visibility = DialogNo.Visibility;
            DialogList.ItemsSource = list?.Select(l => new { l.What, l.Tag, Turns = l.Tag switch { "Turning on" => (bool?)true, "Turning off" => false, _ => null } }).ToList();
            DialogItems.ItemsSource = items;
            DialogItems.Visibility = items is null ? Visibility.Collapsed : Visibility.Visible;
            (DialogContent.Content, DialogContent.Visibility) = (content, content is null ? Visibility.Collapsed : Visibility.Visible);
            DialogBox.Width = content is not null ? 860 : items is null && list is not { Count: > 12 } ? 540 : 780;
            DialogCard.Visibility = list is null ? Visibility.Collapsed : Visibility.Visible;
            DialogBody.ScrollToHome();
            (mustType, DialogTyped.Text, DialogAsk.Text) = (word, "", $"Type {word} to go on");
            DialogType.Visibility = word is null ? Visibility.Collapsed : Visibility.Visible;
            DialogYes.IsEnabled = word is null;
            answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = Keyboard.FocusedElement;
            Everything.IsEnabled = Tour.IsEnabled = false;
            Dialog.Visibility = Visibility.Visible;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => (word is not null ? DialogTyped : canCancel ? DialogNo : (UIElement)DialogYes).Focus()); // Enter by accident does nothing
            using var stopChecking = new CancellationTokenSource();
            var checking = Task.CompletedTask;
            if (check is not null)
            {
                (DialogYes.IsEnabled, DialogSkip.Visibility, DialogSkip.IsEnabled) = (false, Visibility.Visible, true);
                skipChecking = stopChecking.Cancel;
                checking = RunCheckAsync();
                async Task RunCheckAsync()
                {
                    try { await check(stopChecking.Token); }
                    catch (OperationCanceledException) { }
                    catch (Exception e) { Log.Error("check", e); }
                    (DialogYes.IsEnabled, DialogSkip.Visibility) = (true, Visibility.Collapsed);
                }
            }
            var result = await answer.Task;
            await stopChecking.CancelAsync();
            await checking;
            skipChecking = null;
            DialogSkip.Visibility = Visibility.Collapsed;
            (DialogItems.ItemsSource, DialogContent.Content) = (null, null);
            Dialog.Visibility = Visibility.Collapsed;
            (Everything.IsEnabled, Tour.IsEnabled) = (Tour.Visibility != Visibility.Visible, true);
            before?.Focus();
            return result;
        }
        finally { oneDialog.Release(); }
    }

    public Task<bool> Confirm(string title, string body, string yes) => AskAsync(title, body, yes, true, null);
    public Task<bool> Review(string title, IReadOnlyList<(string What, string Tag)> list, string note, string yes) => AskAsync(title, note, yes, true, null, list);
    public Task<bool> Choose(string title, string note, IReadOnlyList<Item> items, string yes, Func<CancellationToken, Task>? check = null) => AskAsync(title, note, yes, true, null, items: items, check: check);
    public Task<bool> Show(string title, string note, object content, string yes) => AskAsync(title, note, yes, true, null, content: content);
    void SkipCheck(object sender, RoutedEventArgs e) { DialogSkip.IsEnabled = false; skipChecking?.Invoke(); }
    public Task<bool> ConfirmTyped(string title, string body, string word, string yes) => AskAsync(title, body, yes, true, null, word: word);
    public Task Tell(string title, string body, string? copy = null) => AskAsync(title, body, "OK", false, copy);

    void AnswerYes(object sender, RoutedEventArgs e) => answer?.TrySetResult(true);
    void Typed(object sender, System.Windows.Controls.TextChangedEventArgs e) => DialogYes.IsEnabled = mustType is null || DialogTyped.Text.Trim().Equals(mustType, StringComparison.OrdinalIgnoreCase);
    void AnswerNo(object sender, RoutedEventArgs e) => answer?.TrySetResult(false);
    void CopyDialog(object sender, RoutedEventArgs e) { if (copyText is { } text) { CopySecret(text); DialogCopy.Content = "Copied"; _ = Task.Delay(1500).ContinueWith(_ => Dispatcher.BeginInvoke(() => DialogCopy.Content = "Copy"), TaskScheduler.Default); } }
    void DialogKey(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; answer?.TrySetResult(false); } }

    protected override void OnClosing(CancelEventArgs e) { base.OnClosing(e); answer?.TrySetResult(false); }

    // Short messages

    public void Notify(string text, IReadOnlyList<Change>? undo = null)
    {
        (ToastText.Text, toastUndo) = (text, undo);
        ToastUndo.Visibility = undo is null ? Visibility.Collapsed : Visibility.Visible;
        ToastUndo.Content = undo?.Count > 1 ? "Undo all" : "Undo";
        Toast.Visibility = Visibility.Visible;
        toastTimer.Stop();
        toastTimer.Start();
        UIElementAutomationPeer.CreatePeerForElement(ToastText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    async void UndoToast(object sender, RoutedEventArgs e)
    {
        if (toastUndo is not { } changes) return;
        toastUndo = null;
        await new Press("Undo", async () =>
        {
            var problems = new List<string>();
            foreach (var change in changes) if (Fixes.EndsDiagnostics(change) && !await Actions.MayEndDiagnosticsAsync()) problems.Add($"{change.Title}: You kept it on."); else if (await Fixes.UndoAsync(change) is { Worked: false } o) problems.Add($"{change.Title}: {o.Say}");
            if (problems.Count == 0) Notify(changes.Count > 1 ? $"Undid {changes.Count} changes" : $"Undid: {changes[0].Title}");
            else await Tell(problems.Count == changes.Count ? "Nothing changed" : $"{changes.Count - problems.Count} of {changes.Count} undone", string.Join("\n\n", problems));
        }).RunAsync();
        await Sidebar.Current.Page.OpenAsync();
    }

    // Windows

    public string? PickFile(string title, string filter)
    {
        var d = new OpenFileDialog { Title = title, Filter = filter };
        return d.ShowDialog(this) == true ? d.FileName : null;
    }

    public string? PickFolder(string title)
    {
        var d = new OpenFolderDialog { Title = title };
        return d.ShowDialog(this) == true ? d.FolderName : null;
    }

    void Arrived(Arrival? a) => Dispatcher.BeginInvoke(() =>
    {
        Page.Doubt();
        MarkArrivals();
        if (Sidebar.Current.Page is ArrivalsPage page) page.Show();
        if (a is { Open: true }) Notify($"Take a look at {a.Name} on the Arrivals page");
    });

    void MarkArrivals() => Sidebar.MarkPage("Arrivals", Guard.Items.Where(i => i.Open).Select(i => i.Look).DefaultIfEmpty(Status.Good).Max());

    static readonly string[] allowed = ["ms-settings:", "windowsdefender:", "shell:RecycleBinFolder"];

    public void Open(string address)
    {
        var threat = address.StartsWith(MainPages.ThreatInfo, StringComparison.Ordinal) && long.TryParse(address[MainPages.ThreatInfo.Length..], out _);
        var lookUp = new[] { MainPages.SecondOpinion, MainPages.ThirdOpinion }.Any(site => address.StartsWith(site, StringComparison.Ordinal) && address[site.Length..] is { Length: 64 } print && print.All(char.IsAsciiHexDigit));
        if (!threat && !lookUp && address is not (MainPages.ProtonFree or MainPages.ProtonFiles or MainPages.BreachSource or MainPages.Home or Installed.EpicLibrary) && !allowed.Any(a => address.StartsWith(a, StringComparison.Ordinal)) && AddOns.All.All(a => a.Site != address)) throw new ArgumentException("Not a Windows page.", nameof(address));
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException) { Log.Error("open", e); _ = Tell("Windows couldn't open that page", "Search for it in the Start menu instead."); }
    }

    public void ShowFile(string path)
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (Directory.Exists(path)) Process.Start(explorer, [path])?.Dispose();
        // explorer needs /select,"path" as one piece. A Windows path can't contain a quote, so this can't break out.
        else if (File.Exists(path)) Process.Start(new ProcessStartInfo(explorer) { Arguments = $"/select,\"{path}\"" })?.Dispose();
        else _ = Tell("It isn't there any more", "The file was moved or deleted since the map was made.");
    }

    public void Copy(string text) => Copy(text, secret: false);
    public void CopySecret(string text) => Copy(text, secret: true);

    static void Copy(string text, bool secret)
    {
        var data = new DataObject(DataFormats.UnicodeText, text);
        // Dialogs can hold a recovery key. These tell Windows to keep it out of clipboard history and off your other devices.
        if (secret) foreach (var rule in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" }) data.SetData(rule, new MemoryStream(new byte[4]));
        // Another app can hold the clipboard for a moment.
        for (var i = 0; ; i++)
            try { Clipboard.SetDataObject(data, true); return; }
            catch (COMException) when (i < 5) { Thread.Sleep(60); }
    }

    public void Go(string page) => Sidebar.Go(page);

    public void AskAi(string question)
    {
        answer?.TrySetResult(false); // a question from inside a box closes that box first, and closing always means no
        Go("Advisor");
        advisor.Prepare(question);
    }

    /// <summary>What someone unsure about a box could ask. Only its title and the names in its list, never its text, which can hold a recovery key.</summary>
    static string Doubt(string title, IEnumerable<string> names) => $"Ironkeep asks \"{title}\" What would that do on my PC, is it safe, and can I undo it?{(string.Join(", ", names.Where(n => !n.Contains(@":\", StringComparison.Ordinal)).Take(20)) is { Length: > 0 } all ? $"\n\nIt's about: {all}" : "")}";
    void AskDialog(object sender, RoutedEventArgs e) => AskAi(doubt);
}
