namespace Ironkeep;

/// <summary>
/// Turns the health results into a score out of 100. There are two: yours, which leaves out what you said you're fine with,
/// and a strict one that counts everything. No Windows calls in here, so all of it can be tested.
/// </summary>
public static class Score
{
    // What matters most when it's missing counts most.
    public static int Weight(string area) => area switch
    {
        "Antivirus" => 25, "Firewall" => 15, "Updates" => 15, "Backup" => 12, "Passwords" => 10, "Privacy" => 10, "Storage" => 8, _ => 5
    };

    public static string Key(string area, Finding f) => $"{area}: {f.Id ?? f.Title}";

    /// <summary>Only things to look at can be accepted. A real problem, like no antivirus, always counts.</summary>
    public static bool CanAccept(Finding f) => f.Status == Status.Attention;
    public static bool IsAccepted(string area, Finding f, ICollection<string> accepted) => CanAccept(f) && accepted.Contains(Key(area, f));

    static double Cost(string area, Finding f) => f.Status switch
    {
        Status.Problem => 1,
        Status.Attention => area is "Privacy" or "Startup" ? 0.1 : 0.34, // many small choices, so each one counts for less
        _ => 0
    };

    /// <summary>Points this area earns out of its weight.</summary>
    public static double Earned(string area, Report report, ICollection<string> accepted) =>
        Weight(area) * (1 - Math.Min(1, report.Findings.Where(f => !IsAccepted(area, f, accepted)).Sum(f => Cost(area, f))));

    /// <summary>Null when too little could be checked for a number to mean anything.</summary>
    public static int? Total(IEnumerable<(string Area, Report? Report)> areas, ICollection<string> accepted)
    {
        var known = areas.Where(a => a.Report is { Status: not Status.Unknown }).Select(a => (a.Area, Report: a.Report!)).ToList();
        double most = known.Sum(a => Weight(a.Area)), earned = known.Sum(a => Earned(a.Area, a.Report, accepted));
        if (most < 50) return null;
        var score = (int)Math.Round(100 * earned / most, MidpointRounding.AwayFromZero);
        if (score == 100 && earned < most) score = 99;
        // One real problem outweighs a lot of small good news.
        return known.Any(a => a.Report.Findings.Any(f => f.Status == Status.Problem)) ? Math.Min(score, 59) : score;
    }

    public static string Word(int? score) => score switch { null => "Not enough checked", >= 90 => "Excellent", >= 75 => "Good", >= 60 => "Fair", _ => "Needs work" };

    /// <summary>The status an area shows once you've accepted some of it.</summary>
    public static (Status Status, string Summary) Shown(string area, Report report, ICollection<string> accepted)
    {
        var fine = report.Findings.Count(f => IsAccepted(area, f, accepted));
        if (fine == 0) return (report.Status, report.Summary);
        var left = report.Findings.Where(f => !IsAccepted(area, f, accepted)).ToList();
        var worst = left.Select(f => f.Status).DefaultIfEmpty(Status.Good).Max();
        var open = left.Where(f => f.Status >= Status.Attention).ToList();
        return open.Count == 0
            ? (worst == Status.Unknown ? worst : Status.Good, $"{fine} {(fine == 1 ? "thing" : "things")} you're fine with")
            : (worst, $"{open[0].Title}{(open.Count > 1 ? $", plus {open.Count - 1} more" : "")}");
    }
}
