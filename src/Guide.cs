namespace Ironkeep;

/// <summary>One thing worth setting up, and whether it's done.</summary>
public record SetupStep(string Title, string Why, string Drawing, string Button, Func<bool> Done, Func<Task> Do);

/// <summary>The short tour for new users, and the quick setup list it leaves on the Health page.</summary>
public class Guide : Observable
{
    readonly HealthPage health;
    int at;
    bool open;

    public Guide(HealthPage health)
    {
        this.health = health;
        Task Go(string page) { Close(); Host.Go(page); return Task.CompletedTask; }
        Report? Area(string name) => health.Rows.First(r => r.Check.Name == name).Report;
        Steps =
        [
            new("Check your antivirus and firewall", "Windows has a good antivirus and firewall built in, and both are free. Another antivirus works too. You only need one.", "shield", "Open Security",
                () => Area("Antivirus") is { Status: Status.Good or Status.Attention } && Area("Firewall") is { Status: Status.Good or Status.Attention }, () => Go("Security")),
            new("Create a restore point", "Windows can go back to how it is today if an update, driver or app breaks something. Your own files aren't touched.\n\nIt needs System Protection, which is often off. Ironkeep turns it on for you, sets a limit on the space it may use (about 3% of your drive), and shows you the numbers first. If Windows shows its own general warning about System Protection, that's normal and you can go on.", "flag", "Create restore point",
                () => Store.Changes.Any(c => c.Title == "Created a restore point"), async () => { await Actions.RestorePointAsync(); Refresh(); }),
            new("Choose what Windows shares", "Turn off the ads and tracking you don't want. If you like one of them, say you're fine with it and it stops counting against your score.", "globe", "Open Privacy",
                () => Store.Settings.PrivacyReviewed, () => Go("Privacy")),
            new("Move your passwords into a vault", "One encrypted file on this PC, with a different password for every site. Ironkeep walks you through moving them.", "key", "Open Passwords",
                () => Store.Settings.VaultPath is not null, () => Go("Passwords")),
            new("Set up a backup", "An encrypted copy of your files on another drive. It's the one thing that saves you from ransomware and dead drives.", "disk", "Open Backup",
                () => Store.Settings.BackupTo is not null, () => Go("Backup")),
        ];
        Next = new("Next", () => { if (at == Last) Close(); else { at++; Changed(null); } }, true);
        Back = new("Back", () => { at = Math.Max(0, at - 1); Changed(null); });
        Skip = new("Skip the tour", Close);
        Hide = new("Hide", () => { Store.Settings.SetupHidden = true; Store.Save(); Refresh(); });
        Do = new("Do it", async () => { if (Waiting is { } step) await step.Do(); });
    }

    public IReadOnlyList<SetupStep> Steps { get; }
    int Last => Steps.Count + 1;

    public bool Open { get => open; private set => Set(ref open, value); }
    public Press Next { get; }
    public Press Back { get; }
    public Press Skip { get; }

    // What the tour shows right now: a welcome, one card for each step, and a last word.
    SetupStep? Now => at > 0 && at < Last ? Steps[at - 1] : null;
    public Art Picture => new(Now?.Drawing ?? (at == 0 ? "keep" : "flag"));
    public string Title => at == 0 ? "Welcome to Ironkeep" : Now?.Title ?? "You're ready";
    public string Body => at == 0
        ? "Your PC's protection is drawn as a castle tower. Each layer is one area. A solid green layer is fine, a striped amber one is worth a look, and a cracked red one needs fixing.\n\nNothing changes unless you press a button, and most changes can be undone in History."
        : Now?.Why ?? "Your score is on the Health page. Click a layer of the tower to see what it needs, or press the button under it to go through every recommendation one by one.\n\nIf something is fine the way it is, press \"I'm fine with this\". It stops counting against you, and stays easy to find.\n\nAlt+Enter switches to full screen. Right-click a page in the sidebar to pin, move or hide it.";
    public string Place => $"{at + 1} of {Last + 1}";
    public bool CanGoBack => at > 0;
    public string NextLabel => at == 0 ? "Show me" : at == Last ? "Start using Ironkeep" : "Next";
    public bool StepDone => Now?.Done() == true;
    public Press? Action => Now is { } step && !step.Done() ? new(step.Button, step.Do) : at == Last && health.Walk.ShowStart ? new("Go through my recommendations", () => { Close(); return health.Walk.Start.RunAsync(); }) : null;
    public Press? Extra => null;
    public bool Quiet => false;

    public void Show() { at = 0; Open = true; Changed(null); }
    public void Close() { Open = false; Store.Settings.GuideSeen = true; Store.Save(); Refresh(); }

    // The strip on the Health page
    SetupStep? Waiting => Steps.FirstOrDefault(s => !s.Done());
    int Finished => Steps.Count(s => s.Done());
    public bool ShowStrip => !Store.Settings.SetupHidden && Store.Settings.GuideSeen && !health.Running && Waiting is not null;
    public string StripTitle => $"Quick setup, {Finished} of {Steps.Count} done";
    public string StripNext => Waiting is { } w ? $"Next: {char.ToLowerInvariant(w.Title[0])}{w.Title[1..]}" : "";
    public Press Do { get; }
    public Press Hide { get; }
    public void Refresh() => Changed(null);
}
