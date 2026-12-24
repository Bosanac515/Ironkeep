namespace Ironkeep;

/// <summary>One area on the Health page: a layer of the tower, its details, and what it adds to the score.</summary>
public class Row(Check check, bool odd, Action changed, params Press[] buttons) : Observable
{
    Report? report;

    public Check Check => check;
    public bool Odd => odd;
    public IReadOnlyList<Press> Buttons => buttons;

    /// <summary>Null while the check is running.</summary>
    public Report? Report { get => report; set { report = value; Refresh(); } }

    /// <summary>Rebuilds what's shown, for example after you say you're fine with something.</summary>
    public void Refresh()
    {
        var accepted = Store.Settings.Accepted;
        (Mark, Summary) = report is null ? (Status.Info, "Checking") : Score.Shown(check.Name, report, accepted);
        Points = report is null ? "" : report.Status == Status.Unknown ? "Not counted" : $"{Score.Earned(check.Name, report, accepted):0.#} of {Score.Weight(check.Name)}";
        Lines = report is null ? [] : [.. report.Findings.Select(f => (f, fine: Score.IsAccepted(check.Name, f, accepted))).OrderBy(x => x.fine).ThenByDescending(x => x.f.Status).Select(x => Line(x.f, x.fine))];
        Changed(null);
    }

    Item Line(Finding f, bool fine) => new(f.Title, f.Detail.Length > 0 ? f.Detail : null, fine ? Status.Good : f.Status,
        fine ? [new Press("Count it again", () => Accept(f, false))] : Score.CanAccept(f) ? [new Press("I'm fine with this", () => Accept(f, true))] : []) { Accepted = fine };

    void Accept(Finding f, bool fine)
    {
        var key = Score.Key(check.Name, f);
        if (fine) Store.Settings.Accepted.Add(key); else Store.Settings.Accepted.Remove(key);
        Store.Save();
        Log.Write("score", $"{(fine ? "accepted" : "counts again")}: {key}");
        changed();
    }

    public bool Done => report is not null;
    public Status Mark { get; private set; }
    public string Summary { get; private set; } = "Checking";
    public string Points { get; private set; } = "";
    public IReadOnlyList<Item> Lines { get; private set; } = [];
    public string Word => report is null ? "Checking" : Mark switch { Status.Problem => "Fix now", Status.Attention => "Take a look", Status.Unknown => "Not checked", _ => "Good" };
    public string SpokenName => $"{check.Name}. {Word}. {Summary}";
}
