using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Ironkeep;

/// <summary>What pages need from the window. Tests supply their own.</summary>
public interface IHost
{
    Task<bool> Confirm(string title, string body, string yes);
    /// <summary>Shows exactly what is about to happen, one line each, before anything does.</summary>
    Task<bool> Review(string title, IReadOnlyList<(string What, string Tag)> list, string note, string yes);
    /// <summary>A list to tick while something checks each line. The button waits until the checking is done or skipped.</summary>
    Task<bool> Choose(string title, string note, IReadOnlyList<Item> items, string yes, Func<CancellationToken, Task>? check = null);
    /// <summary>For the few changes that are hard to take back. The button stays off until the word is typed.</summary>
    Task<bool> ConfirmTyped(string title, string body, string word, string yes);
    Task Tell(string title, string body, string? copy = null);
    /// <summary>Shows anything the window has a template for, such as two files side by side. True when the main button was pressed.</summary>
    Task<bool> Show(string title, string note, object content, string yes);
    void Notify(string text, IReadOnlyList<Change>? undo = null);
    string? PickFile(string title, string filter);
    string? PickFolder(string title);
    void Open(string address);
    void ShowFile(string path);
    void Copy(string text);
    /// <summary>Kept out of clipboard history and off your other devices.</summary>
    void CopySecret(string text);
    void Go(string page);
    /// <summary>Opens the Advisor with a question filled in. Nothing is sent until you press Ask.</summary>
    void AskAi(string question);
}

public abstract class Observable : INotifyPropertyChanged
{
    public static IHost Host { get; set; } = null!;
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed(string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null) { field = value; Changed(name); }
}

/// <summary>A button. Can't be pressed twice at once, and turns any failure into a message and a log entry.</summary>
public class Press(string label, Func<Task> run, bool main = false) : Observable, ICommand
{
    bool busy, shown = true;
    public string Label => label;
    /// <summary>False hides a button that would do nothing right now.</summary>
    public bool Shown { get => shown; set => Set(ref shown, value); }
    public bool Main => main;
    public bool Busy { get => busy; private set { Set(ref busy, value); CanExecuteChanged?.Invoke(this, EventArgs.Empty); } }

    public Press(string label, Action run, bool main = false) : this(label, () => { run(); return Task.CompletedTask; }, main) { }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => !busy;
    public async void Execute(object? parameter) => await RunAsync();

    public async Task RunAsync()
    {
        if (busy) return;
        Busy = true;
        try { await run(); }
        catch (OperationCanceledException) { Host.Notify("Stopped"); }
        catch (Exception e) when (e is AdvisorException or BackupException) { Log.Write("page", $"{label}: {e.Message}"); await Host.Tell("That didn't work", e.Message); }
        catch (Exception e)
        {
            Log.Error("page", e);
            await Host.Tell("Something went wrong", $"{label} stopped with this message: {e.Message}\n\nThe details are in the log. Settings has a debug report you can copy.", Redact.Clean(e.ToString()));
        }
        finally { Busy = false; }
    }
}

/// <summary>One line in a group: words, plus any of a picture, a tick box, a switch, a status label and buttons.</summary>
public class Item(string title, string? detail = null, Status status = Status.Info, params Press[] buttons) : Observable
{
    string title = title;
    string? detail = detail, pill, change;
    Status status = status, pillStatus;
    bool? on;
    bool picked, accepted;
    object? picture;
    IReadOnlyList<string> tags = [];
    IReadOnlyList<Press> buttons = buttons;

    public string Title { get => title; set => Set(ref title, value); }
    public string? Detail { get => detail; set => Set(ref detail, value); }
    public Status Status { get => status; set => Set(ref status, value); }
    public IReadOnlyList<Press> Buttons { get => buttons; set => Set(ref buttons, value); }
    public IReadOnlyList<string> Tags { get => tags; set => Set(ref tags, value); }

    /// <summary>An app's own icon, or one of Ironkeep's pixel drawings.</summary>
    public object? Picture { get => picture; set => Set(ref picture, value); }

    // Something that takes a while shows a bar on its own line, and one at the bottom of the sidebar, so you can look at other pages meanwhile.
    public static ObservableCollection<Item> Busy { get; } = [];
    readonly Estimate left = new();
    bool working, unsure;
    double done;
    public bool Working { get => working; private set => Set(ref working, value); }
    /// <summary>It's going, but nobody can say how far it is.</summary>
    public bool Unsure { get => unsure; private set => Set(ref unsure, value); }
    public double Done { get => done; private set => Set(ref done, value); }

    /// <summary>Says what's happening. With a share from 0 to 1 it also says how far it is and about how long is left.</summary>
    public Item Work(string step, double? share = null)
    {
        Unsure = share is null;
        Done = Math.Clamp(share ?? 0, 0, 1);
        Detail = share is null ? step : string.Join(", ", new[] { step, $"{Math.Floor(Done * 100):0}%", left.Say(Done) }.OfType<string>());
        if (share is null) left.Restart();
        if (working) return this;
        Working = true;
        Busy.Add(this);
        return this;
    }

    /// <summary>A moving bar for a short wait, on its own line only. The answer replaces the line.</summary>
    public Item Wait() { Unsure = Working = true; return this; }
    public void Finish() { Working = false; Busy.Remove(this); left.Restart(); }

    /// <summary>A short status label on the right, such as Off or Not set.</summary>
    public string? Pill { get => pill; set => Set(ref pill, value); }
    public Status PillStatus { get => pillStatus; set => Set(ref pillStatus, value); }

    /// <summary>You said you're fine with this. It stays easy to spot.</summary>
    public bool Accepted { get => accepted; set => Set(ref accepted, value); }

    /// <summary>Off for lines there's nothing to ask about, such as the AI's own answers.</summary>
    public bool CanAsk { get; init; } = true;
    /// <summary>The small question mark beside a title. Only there with an AI key, on lines that stand for something real. A path stays out of the question.</summary>
    public Press? Ask => !CanAsk || Store.Settings.AiKey is null || picture is null && Flip is null && !CanPick ? null
        : new("?", () => Host.AskAi($"\"{title}\" in Ironkeep: what does it mean for my PC, and what would you do?{(detail is { } d && !d.Contains(@":\", StringComparison.Ordinal) ? $"\n\nIronkeep says: {d.Split('\n')[0]}" : "")}"));

    /// <summary>What this line stands for, for the page that made it.</summary>
    public object? Of { get; init; }

    // Ticking a line only marks it. Nothing happens until you review the whole list.
    public Action? OnPick { get; set; }
    public bool CanPick => OnPick is not null;
    public string? Change { get => change; set { Set(ref change, value); Changed(nameof(Turns)); Changed(nameof(ChangeText)); } }
    /// <summary>True when ticking this turns something on, false when it turns it off, null for anything else.</summary>
    public bool? Turns => change?.EndsWith("→ On", StringComparison.Ordinal) == true ? true : change?.EndsWith("→ Off", StringComparison.Ordinal) == true ? false : null;
    public string? ChangeText => Turns switch { true => "Turning on", false => "Turning off", _ => change };
    public bool Picked { get => picked; set { if (picked == value) return; Set(ref picked, value); Changed(nameof(Changing)); OnPick?.Invoke(); } }
    /// <summary>Ticked, and there's a before and after to show.</summary>
    public bool Changing => picked && change is not null;

    /// <summary>Null means the line has no switch.</summary>
    public bool? On { get => on; set => Set(ref on, value); }
    public bool HasSwitch => Flip is not null;
    bool locked;
    public bool Locked { get => locked; set => Set(ref locked, value); }
    public Press? Flip { get; private set; }

    /// <summary>Adds a switch. The function does the change and returns where the switch really ended up.</summary>
    public Item WithSwitch(bool start, Func<bool, Task<bool>> change)
    {
        on = start;
        Flip = new(title, async () =>
        {
            try { On = await change(on != true); }
            finally { Changed(nameof(On)); } // on failure, snap the switch back to the truth
        });
        return this;
    }

    public Item WithPill(string text, Status look) { (Pill, PillStatus) = (text, look); return this; }

    /// <summary>Shows a drawing right away and swaps in the app's own icon when it's been read.</summary>
    public Item WithPicture(string drawing, string? iconFrom = null)
    {
        Picture = new Art(drawing);
        if (iconFrom is not null) _ = LoadAsync();
        return this;
        async Task LoadAsync() { if (await Task.Run(() => Icons.For(iconFrom)) is { } icon) Picture = icon; }
    }
}

public class Group(string title, string? detail = null) : Observable
{
    string? detail = detail;
    bool open = true;
    public string Title => title;
    public string? Detail { get => detail; set => Set(ref detail, value); }
    /// <summary>Long lists start folded so the page stays calm.</summary>
    public bool Folds { get; init; }
    public bool Open { get => open; set => Set(ref open, value); }
    public ObservableCollection<object> Items { get; } = [];
    public ObservableCollection<Press> Buttons { get; } = [];

    public Group With(params object[] items)
    {
        if (ticks is not null)
        {
            foreach (var i in Items.OfType<Item>().Where(i => i.CanPick)) ticks[Same(i)] = i.Picked;
            foreach (var i in items.OfType<Item>().Where(i => i is { CanPick: true, Locked: false })) if (ticks.TryGetValue(Same(i), out var on)) i.Picked = on;
        }
        Items.Clear();
        foreach (var i in items) Items.Add(i);
        return this;
    }

    Dictionary<(string, string?), bool>? ticks;
    /// <summary>While this is on, new lines take over the ticks of the ones they replace. For coming back to a page, not for after a change.</summary>
    public void KeepTicks(bool on) => ticks = on ? [] : null;
    // "On → Off" is part of what you agreed to, a size isn't.
    static (string, string?) Same(Item i) => (i.Title, i.Change is { } c && c.Contains('→') ? c : null);

    public Group Offer(params Press[] buttons) { Buttons.Clear(); foreach (var b in buttons) Buttons.Add(b); return this; }
}

/// <summary>The bar at the bottom of a page: how much is ticked, and the button that reviews it.</summary>
public class Basket(string one, string many, string promise, string go, Func<Task> review, Action clear, params Press[] more) : Observable
{
    int count;
    string? size;
    /// <summary>What the ticked things add up to, such as 4.2 GB.</summary>
    public string? Size { get => size; set { size = value; Changed(null); } }
    public IReadOnlyList<Press> More => more;
    public int Count { get => count; set { count = value; Changed(null); } }
    public string Text => $"{count:N0} {(count == 1 ? one : many)}{(size is null || count == 0 ? "" : $", {size}")}";
    public string Promise => promise;
    public bool Any => count > 0;
    public Press Go { get; } = new(go, review, true);
    public Press Clear { get; } = new("Untick all", clear);
}

/// <summary>How long something still needs, judged by how fast it went so far. Says nothing until it has seen enough to be fair.</summary>
public class Estimate(Func<TimeSpan>? clock = null)
{
    readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
    TimeSpan from;
    double start = -1;
    TimeSpan Now => clock?.Invoke() ?? watch.Elapsed;

    public void Restart() => start = -1;

    public string? Say(double done)
    {
        if (start < 0 || done < start) { (start, from) = (done, Now); return null; }
        var (moved, took) = (done - start, Now - from);
        if (took < TimeSpan.FromSeconds(3) || moved < 0.01 || done >= 1) return null;
        return Words(took * ((1 - done) / moved));
    }

    public static string Words(TimeSpan left) => left.TotalSeconds < 10 ? "a few seconds left" : left.TotalSeconds < 50 ? "less than a minute left"
        : Math.Ceiling(left.TotalMinutes - 0.2) is var m && m < 60 ? $"about {m:0} min left" : $"about {Math.Floor(m / 60):0} h {m % 60:0} min left";
}

/// <summary>One option in a row of them.</summary>
public class Choice(string id, string text, Action<string> chosen) : Observable
{
    string text = text;
    bool on;
    public string Id => id;
    public string Text { get => text; set => Set(ref text, value); }
    public bool On { get => on; set { Set(ref on, value); Changed(nameof(Spoken)); } }
    public string Spoken => on ? $"{text}, chosen" : text;
    public Press Pick { get; } = new(text, () => chosen(id));
}

/// <summary>A row of options, such as what a list shows or how it's sorted. The chosen ones stand out.</summary>
public class Choices : Observable
{
    public Choices(string label, Action<string> chosen, params (string Id, string Text)[] options) =>
        (Label, All) = (label, [.. options.Select(o => new Choice(o.Id, o.Text, chosen))]);
    public string Label { get; }
    public IReadOnlyList<Choice> All { get; }
    public Choices Mark(params string[] on) { foreach (var c in All) c.On = on.Contains(c.Id); return this; }
}

/// <summary>Somewhere to type.</summary>
public class Field(string label, string hint, Press press, bool secret = false, bool tall = false) : Observable
{
    string text = "";
    public string Label => label;
    public string Hint => hint;
    public Press Press => press;
    public bool Secret => secret;
    public bool Tall => tall;
    public string Text { get => text; set => Set(ref text, value); }
}

/// <summary>Text to copy.</summary>
public class Snippet(string text) { public string Text => text; public Press Copy { get; } = new("Copy", () => { Observable.Host.Copy(text); Observable.Host.Notify("Copied"); }); }

/// <summary>How a drive is filled.</summary>
public record DriveBar(string Name, long Total, long Free)
{
    public string Used => $"{Verdicts.Size(Total - Free)} used of {Verdicts.Size(Total)}";
    public string Left => $"{Verdicts.Size(Free)} free";
    public double Share => Total == 0 ? 0 : (Total - Free) / (double)Total;
}

public abstract class Page(string name, string icon, string intro) : Observable
{
    bool opened;
    Basket? basket;
    public string Name => name;
    public string Icon => icon;
    public string Intro => intro;
    public ObservableCollection<Group> Groups { get; } = [];
    /// <summary>Buttons beside the page title.</summary>
    public ObservableCollection<Press> Top { get; } = [];
    public Basket? Basket { get => basket; protected set => Set(ref basket, value); }

    protected IEnumerable<Item> Picked => Groups.SelectMany(g => g.Items).OfType<Item>().Where(i => i.Picked);
    protected Item Pickable(Item item) { item.OnPick = Recount; return item; }
    protected virtual void Recount() { if (basket is not null) basket.Count = Picked.Count(); }
    protected virtual void ClearPicks() { foreach (var i in Picked.ToList()) i.Picked = false; }
    protected List<T> PickedAs<T>() => [.. Picked.Select(i => i.Of).OfType<T>()];
    /// <summary>Ticks everything in a group that can be ticked, or clears it when it's all ticked already.</summary>
    public static Press TickAll(Group g)
    {
        List<Item> Can() => [.. g.Items.OfType<Item>().Where(i => i is { CanPick: true, Locked: false, Accepted: false })];
        var press = new Press("Tick all", () =>
        {
            var can = Can();
            var on = !can.All(i => i.Picked);
            foreach (var i in can) i.Picked = on;
        })
        { Shown = Can().Count > 0 };
        g.Items.CollectionChanged += (_, _) => press.Shown = Can().Count > 0;
        return press;
    }

    /// <summary>One guide: what's done, what's next, and what comes after. Only the next step stands out.</summary>
    protected static object[] Steps(params (string Title, string How, bool Done, Press[] Buttons)[] steps)
    {
        var next = Array.FindIndex(steps, s => !s.Done);
        return [.. steps.Select(object (s, i) => new Item($"{i + 1}. {s.Title}", s.How, Status.Info, s.Buttons).WithPill(s.Done ? "Done" : i == next ? "Next" : "Later", s.Done ? Status.Good : i == next ? Status.Attention : Status.Info))];
    }

    /// <summary>Runs when another page takes this one's place.</summary>
    public virtual void Leave() => Showing = false;
    /// <summary>True while this is the page on screen, not one that's being read ahead of time.</summary>
    protected bool Showing { get; private set; }
    /// <summary>Runs every time the page is shown, before anything is read. For quick things only.</summary>
    protected virtual void Enter() { }

    // Coming right back to a page shows what it already read. It reads again when Ironkeep changed something, when you were in another app, or after a while.
    protected virtual TimeSpan Fresh => TimeSpan.FromMinutes(2);
    static int doubts;
    public static void Doubt() => Interlocked.Increment(ref doubts);
    (int Doubts, int Edits)? seen;
    DateTime at;
    Task reading = Task.CompletedTask;
    void Seen() => (seen, at) = ((doubts, Store.Edits), DateTime.UtcNow);

    /// <summary>Runs the first time a page is shown.</summary>
    protected virtual Task LoadAsync() => Task.CompletedTask;

    public async Task OpenAsync()
    {
        Showing = true;
        ShowFine();
        Enter();
        if (!opened) await (reading = ReadAsync("read", new Press(name, LoadAsync).RunAsync));
        else if (reading.IsCompleted && (seen != (doubts, Store.Edits) || DateTime.UtcNow - at >= Fresh)) await (reading = ReadAsync("read again", new Press(name, KeepingTicksAsync).RunAsync));
    }

    /// <summary>Reads the page before you open it, so it's ready when you do. If that goes wrong, it stays quiet until you open the page.</summary>
    public async Task ReadAheadAsync()
    {
        if (opened) return;
        await (reading = ReadAsync("read ahead", async () =>
        {
            try { await LoadAsync(); }
            catch (Exception e)
            {
                Log.Error("page", e);
                seen = null;
                if (Showing) await new Press(name, KeepingTicksAsync).RunAsync();
            }
        }));
    }

    async Task ReadAsync(string how, Func<Task> read)
    {
        opened = true;
        Seen();
        var start = Environment.TickCount64;
        await read();
        Log.Write("page", $"{name} {how} in {Environment.TickCount64 - start} ms");
    }

    async Task KeepingTicksAsync()
    {
        var mine = Groups.ToList();
        foreach (var g in mine) g.KeepTicks(true);
        try { await AgainAsync(); }
        finally { foreach (var g in mine) g.KeepTicks(false); }
        Recount();
    }

    readonly Group fine = new("You're fine with these", "They don't count against your score. Your strict score still counts them.");

    /// <summary>Puts what you accepted in this area at the top of its page, so it's never forgotten. Privacy and Startup mark their own lines instead.</summary>
    void ShowFine()
    {
        var area = name == "Security" ? "Antivirus" : name;
        var mine = Store.Settings.Accepted.Where(k => k.StartsWith(area + ": ", StringComparison.Ordinal)).ToList();
        Groups.Remove(fine);
        if (mine.Count == 0 || area is "Privacy" or "Startup") return;
        fine.With([.. mine.Select(k => new Item(k[(area.Length + 2)..], null, Status.Info, new Press("Count it again", () => { Store.Settings.Accepted.Remove(k); Store.Save(); ShowFine(); })) { Accepted = true })]);
        Groups.Insert(0, fine);
    }

    /// <summary>Runs every later time, for pages that should notice changes made elsewhere.</summary>
    protected virtual Task AgainAsync() => Task.CompletedTask;

    protected static void Report(Outcome o)
    {
        if (o.Worked) Host.Notify(o.Say, o.Change is { } c && Fixes.CanUndo(c) ? [c] : null);
        else _ = Host.Tell("Nothing changed", o.Say);
    }

    /// <summary>Several changes made together: one message, one Undo.</summary>
    protected static async Task ReportAsync(IReadOnlyList<(string What, Outcome Result)> done, string said)
    {
        var undo = done.Select(d => d.Result.Change).OfType<Change>().Where(Fixes.CanUndo).ToList();
        var failed = done.Where(d => !d.Result.Worked).ToList();
        if (failed.Count == 0) { Host.Notify(said, undo.Count > 0 ? undo : null); return; }
        if (undo.Count > 0) Host.Notify($"{done.Count - failed.Count} of {done.Count} changed", undo);
        await Host.Tell($"{done.Count - failed.Count} of {done.Count} changed", string.Join("\n\n", failed.Select(f => $"{f.What}: {f.Result.Say}")));
    }

    protected static string Count(int n, string one, string many) => $"{n:N0} {(n == 1 ? one : many)}";
}
