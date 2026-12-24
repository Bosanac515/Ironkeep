using System.Collections.ObjectModel;

namespace Ironkeep;

/// <summary>One page in the sidebar.</summary>
public class NavEntry(Page page, Sidebar bar) : Observable
{
    bool here;
    Status mark;
    public Page Page => page;
    public string Name => page.Name;
    public bool Here { get => here; set => Set(ref here, value); }
    /// <summary>Only a problem or something to look at is shown. Good news stays quiet.</summary>
    public Status Mark { get => mark; set { Set(ref mark, value); Changed(nameof(Loud)); Changed(nameof(Spoken)); } }
    public bool Loud => mark >= Status.Attention;
    public string Spoken => mark switch { Status.Problem => $"{Name}, problem", Status.Attention => $"{Name}, needs a look", _ => Name };
    public Press Open { get; } = new(page.Name, () => bar.Go(page.Name));

    public bool Fixed => Sidebar.Fixed(Name);
    public bool Pinned => Store.Settings.PinnedPages.Contains(Name);
    public bool Hidden => Store.Settings.HiddenPages.Contains(Name);
    public string PinLabel => Pinned ? "Unpin" : "Pin to top";
    public Press Pin { get; } = new("Pin", () => bar.TogglePin(page.Name));
    public Press Hide { get; } = new("Hide", () => bar.ToggleHide(page.Name));
    public Press Up { get; } = new("Move up", () => bar.Move(page.Name, -1));
    public Press Down { get; } = new("Move down", () => bar.Move(page.Name, 1));
}

/// <summary>A section you can fold away.</summary>
public class NavGroup(string? title, IReadOnlyList<NavEntry> entries, Sidebar bar) : Observable
{
    public string? Title => title;
    public IReadOnlyList<NavEntry> Entries => entries;
    public bool Open => title is null || !Store.Settings.ClosedGroups.Contains(title);
    /// <summary>A folded section still shows that something inside needs you.</summary>
    public Status Mark => Open ? Status.Info : entries.Max(e => e.Mark);
    public bool Loud => Mark >= Status.Attention;
    public Press Toggle { get; } = new(title ?? "", () => bar.ToggleGroup(title!));
    public void Refresh() => Changed(null);
}

/// <summary>The sidebar: which pages show, where, and in what order. Every choice is saved.</summary>
public class Sidebar : Observable
{
    static readonly (string Title, string[] Pages)[] sections =
    [
        ("Protect", ["Security", "Arrivals", "Firewall", "Privacy", "Passwords", "VPN", "Backup"]),
        ("Tune up", ["Storage", "Startup", "Performance", "Updates", "Apps", "Gaming"]),
        ("Tools", ["Advisor", "Add-ons", "Developer", "History"]),
    ];
    public static IReadOnlyList<string> Names { get; } = ["Health", .. sections.SelectMany(s => s.Pages), "Settings"];
    /// <summary>Always visible: the home page, and the page that brings the others back.</summary>
    public static bool Fixed(string page) => page is "Health" or "Settings";

    readonly NavEntry[] all;
    public ObservableCollection<NavGroup> Groups { get; } = [];
    public IReadOnlyList<NavEntry> All => all;
    public NavEntry Current { get; private set; }
    public event Action? Moved;

    public Sidebar(IEnumerable<Page> pages)
    {
        all = [.. pages.Select(p => new NavEntry(p, this))];
        Current = all[0];
        Current.Here = true;
        Arrange();
    }

    static List<string> InOrder(IEnumerable<string> pages)
    {
        var order = Store.Settings.PageOrder;
        return [.. pages.Select((p, i) => (p, i)).OrderBy(x => order.IndexOf(x.p) is >= 0 and var at ? at : int.MaxValue).ThenBy(x => x.i).Select(x => x.p)];
    }

    /// <summary>Every page in the order it shows, for the list in Settings.</summary>
    public IEnumerable<(string Section, IEnumerable<NavEntry> Pages)> Sections => sections.Select(s => (s.Title, InOrder(s.Pages).Select(Find)));

    NavEntry Find(string name) => all.First(e => e.Name == name);

    void Arrange()
    {
        var s = Store.Settings;
        bool Shows(string p) => !s.HiddenPages.Contains(p);
        Groups.Clear();
        Groups.Add(new(null, [Find("Health"), .. s.PinnedPages.Where(p => Shows(p) && !Fixed(p) && all.Any(e => e.Name == p)).Select(Find)], this));
        foreach (var (title, pages) in sections)
            if (InOrder(pages).Where(p => Shows(p) && !s.PinnedPages.Contains(p)).Select(Find).ToList() is { Count: > 0 } shown) Groups.Add(new(title, shown, this));
        Groups.Add(new(null, [Find("Settings")], this));
    }

    void Rearranged() { Store.Save(); Arrange(); Moved?.Invoke(); }

    public void Go(string page)
    {
        var next = Find(page);
        if (Store.Settings.ClosedGroups.FirstOrDefault(g => sections.Any(s => s.Title == g && s.Pages.Contains(page)) && !next.Pinned) is { } closed) ToggleGroup(closed);
        Current.Here = false;
        Current = next;
        Current.Here = true;
        Changed(nameof(Current));
    }

    public void ToggleGroup(string title)
    {
        if (!Store.Settings.ClosedGroups.Remove(title)) Store.Settings.ClosedGroups.Add(title);
        Store.Save();
        foreach (var g in Groups) g.Refresh();
    }

    static void Flip(List<string> list, string page) { if (!list.Remove(page)) list.Add(page); }
    public void TogglePin(string page) { if (Fixed(page)) return; Flip(Store.Settings.PinnedPages, page); Store.Settings.HiddenPages.Remove(page); Rearranged(); }
    public void ToggleHide(string page) { if (Fixed(page)) return; Flip(Store.Settings.HiddenPages, page); Rearranged(); }

    /// <summary>The pages it can trade places with, in order. A pinned page moves among the pinned ones, any other within its own section.</summary>
    static List<string> Beside(string page)
    {
        var s = Store.Settings;
        // Only what you can see. Stepping over a hidden page would look like nothing happened.
        return s.PinnedPages.Contains(page) ? s.PinnedPages : [.. InOrder(sections.First(x => x.Pages.Contains(page)).Pages).Where(p => p == page || !(s.HiddenPages.Contains(p) || s.PinnedPages.Contains(p)))];
    }

    /// <summary>False at the end of the list, where a button would do nothing.</summary>
    public static bool CanMove(string page, int by) => !Fixed(page) && Beside(page) is var b && b.IndexOf(page) + by is >= 0 and var to && to < b.Count;

    public void Move(string page, int by)
    {
        if (Fixed(page)) return;
        var s = Store.Settings;
        if (s.PinnedPages.Contains(page)) { Shift(s.PinnedPages, page, by); Rearranged(); return; }
        var section = InOrder(sections.First(x => x.Pages.Contains(page)).Pages);
        var seen = Beside(page);
        var next = seen[Math.Clamp(seen.IndexOf(page) + by, 0, seen.Count - 1)];
        Shift(section, page, section.IndexOf(next) - section.IndexOf(page));
        s.PageOrder = [.. s.PageOrder.Except(section), .. section];
        Rearranged();
    }

    static void Shift(List<string> list, string page, int by)
    {
        var at = list.IndexOf(page);
        var to = Math.Clamp(at + by, 0, list.Count - 1);
        list.RemoveAt(at);
        list.Insert(to, page);
    }

    public void Reset()
    {
        var s = Store.Settings;
        (s.PageOrder, s.HiddenPages, s.PinnedPages) = ([], [], []);
        Rearranged();
    }

    public void MarkPage(string page, Status status)
    {
        Find(page).Mark = status;
        foreach (var g in Groups) g.Refresh();
    }
}
