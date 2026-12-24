namespace Ironkeep;

public record Outcome(bool Worked, string Say, Change? Change = null);

/// <summary>Every change goes through here: do it, check that Windows really took it, write down how to undo it.</summary>
public static class Fixes
{
    public static async Task<Outcome> SetPrivacyAsync(PrivacySwitch s, bool on)
    {
        if (s.Managed) return new(false, $"A policy on this PC controls {s.Title}, so it can't be changed here.");
        var before = s.Current();
        if (await ApplyAsync(s, s.Target(on)) is { } problem) return new(false, problem);
        if (s.Sharing != on) return new(false, $"Windows didn't keep the change to {s.Title}.");
        var data = new Dictionary<string, string?> { ["switch"] = s.Id };
        for (var i = 0; i < before.Length; i++) (data[$"before{i}"], data[$"after{i}"]) = (PrivacySwitch.Text(before[i]), PrivacySwitch.Text(s.Target(on)[i]));
        return new(true, $"{s.Title} is {(on ? "on" : "off")}", Store.Remember(new() { Title = $"Turned {(on ? "on" : "off")} {s.Title}", Kind = "privacy", Data = data }));
    }

    static async Task<string?> ApplyAsync(PrivacySwitch s, int?[] numbers)
    {
        if (!s.NeedsAdmin) { s.Write(numbers); return null; }
        return await Admin.DiagnosticsAsync(numbers[0]) switch { null => "You said no to the Windows prompt, so nothing changed.", 0 => null, var code => $"Windows refused the change (code {code})." };
    }

    public static Outcome SetStartup(StartupApp app, bool on)
    {
        if (!app.CanChange) return new(false, $"{app.Name} starts for everyone on this PC. Change it in Windows' Startup settings.");
        var (before, after) = (Startup.Current(app), Startup.Target(on));
        Startup.Write(app.SwitchKey, app.Name, after);
        return new(true, $"{app.Name} {(on ? "starts" : "no longer starts")} when you sign in", Store.Remember(new()
        {
            Title = $"{(on ? "Let" : "Stopped")} {app.Name} {(on ? "start" : "starting")} with Windows", Kind = "startup",
            Data = new() { ["key"] = app.SwitchKey, ["name"] = app.Name, ["before"] = before is null ? null : Convert.ToHexString(before), ["after"] = Convert.ToHexString(after) }
        }));
    }

    public static async Task<Outcome> TurnOnFirewallAsync()
    {
        var off = Checks.FirewallProfiles().Where(p => !p.On).Select(p => p.Network).ToList();
        if (off.Count == 0) return new(true, "The firewall is already on");
        if (await Admin.FirewallAsync(off, true) is null) return new(false, "You said no to the Windows prompt, so nothing changed.");
        if (Checks.FirewallProfiles().Any(p => !p.On)) return new(false, "Windows didn't turn the firewall on. Another security app may be controlling it.");
        return new(true, "The firewall is on", Store.Remember(new() { Title = $"Turned on the firewall for {string.Join(" and ", off)} networks", Kind = "firewall", Data = new() { ["networks"] = string.Join(',', off) } }));
    }

    /// <summary>Moves files to the Recycle Bin. Skips anything protected or changed since you saw it.</summary>
    public static Outcome Recycle(IReadOnlyList<(string Path, long Size)> items, string what, bool allowProtected = false, Func<string, string?>? recheck = null)
    {
        var moved = new List<(string Path, long Size)>();
        string? why = null;
        foreach (var item in items)
        {
            var problem = !allowProtected && Disk.IsProtected(item.Path) ? "It belongs to Windows or an app." : recheck?.Invoke(item.Path) ?? Disk.Recycle(item.Path);
            if (problem is null) moved.Add(item);
            else { why = problem; Log.Write("recycle", $"kept {item.Path}: {problem}"); }
        }
        if (moved.Count == 0) return new(false, why ?? "There was nothing to move.");
        var kept = items.Count - moved.Count;
        var say = $"Moved {what} to the Recycle Bin, {Verdicts.Size(moved.Sum(m => m.Size))}{(kept > 0 ? $". {kept} still in use, so {(kept == 1 ? "it" : "they")} stayed" : "")}";
        return new(true, say, Store.Remember(new() { Title = $"Moved {what} to the Recycle Bin", Kind = "recycle", Data = new() { ["first"] = moved[0].Path } }));
    }

    const string SaidNo = "You said no to the Windows prompt, so nothing changed.";
    static string Refused(int code) => $"Windows refused the change (code {code}).";

    /// <summary>Changes several Defender options with one Windows prompt.</summary>
    public static async Task<Outcome> SetDefenseAsync(IReadOnlyList<(DefenderSwitch Switch, bool On)> options, IReadOnlyList<string>? letIn = null)
    {
        if (Defense.Read() is not { } before) return new(false, "Defender isn't your antivirus right now, so it can't be changed.");
        switch (await Admin.DefenderOptionsAsync(options, letIn)) { case null: return new(false, SaidNo); case not 0 and var code: return new(false, Refused(code.Value)); }
        var after = Defense.Read() ?? [];
        var missed = options.Where(o => o.Switch.IsOn(after.GetValueOrDefault(o.Switch.Id)) != o.On).Select(o => o.Switch.Title).ToList();
        if (missed.Count > 0) return new(false, $"Windows didn't keep the change to {string.Join(", ", missed)}. A policy or tamper protection may control it.");
        foreach (var (list, id) in new[] { (Store.Settings.Allowed, Defense.Unfamiliar), (Store.Settings.AllowedSaving, "ransomware") })
            if (options.Any(o => o.On && o.Switch.Id == id)) list.AddRange((letIn ?? []).Except(list, StringComparer.OrdinalIgnoreCase).ToList());
        Store.Save();
        return new(true, $"{options.Count} Defender {(options.Count == 1 ? "option" : "options")} changed", Store.Remember(new()
        {
            Title = string.Join(", ", options.Select(o => $"Turned {(o.On ? "on" : "off")} {o.Switch.Title}")), Kind = "defender",
            Data = options.ToDictionary(o => o.Switch.Id, o => (string?)(o.Switch.IsOn(before.GetValueOrDefault(o.Switch.Id)) ? "on" : "off"))
        }));
    }

    /// <summary>Tells Defender to skip places, or to scan them again.</summary>
    public static async Task<Outcome> TrustAsync(string what, IReadOnlyList<string> places, bool skip)
    {
        switch (await Admin.TrustAsync(places, skip)) { case null: return new(false, SaidNo); case not 0 and var code: return new(false, Refused(code.Value)); }
        var list = Store.Settings.Trusted;
        list.RemoveAll(t => places.Contains(t, StringComparer.OrdinalIgnoreCase));
        if (skip) list.AddRange(places);
        Store.Save();
        var change = Store.Remember(new() { Title = $"{(skip ? "Trusted" : "Stopped trusting")} {what}", Kind = skip ? "trust" : "note", Data = places.Select((p, i) => (p, i)).ToDictionary(x => $"place{x.i}", x => (string?)x.p) });
        return new(true, skip ? $"Defender now skips {what}" : $"Defender scans {what} again", change);
    }

    /// <summary>Lets one program past "Block unfamiliar apps", or save under ransomware protection. Or takes that back.</summary>
    public static async Task<Outcome> AllowAppAsync(string program, bool allow, bool saving = false)
    {
        if (allow && Defense.WhyNotAllow(program) is { } problem) return new(false, problem);
        switch (await Admin.AllowAppAsync(program, allow, saving)) { case null: return new(false, SaidNo); case not 0 and var code: return new(false, Refused(code.Value)); }
        var list = saving ? Store.Settings.AllowedSaving : Store.Settings.Allowed;
        list.RemoveAll(p => p.Equals(program, StringComparison.OrdinalIgnoreCase));
        if (allow) list.Add(program);
        Store.Save();
        var app = System.IO.Path.GetFileName(program);
        return new(true, allow ? $"{app} can run. If it's open, restart it" : $"{app} is checked like any other app again", Store.Remember(new() { Title = $"{(allow ? "Allowed" : "Stopped allowing")} {app}", Kind = allow ? "allow" : "note", Data = new() { ["program"] = program, ["list"] = saving ? "saving" : null } }));
    }

    public static async Task<Outcome> PortAsync(int port, bool open)
    {
        switch (await Admin.PortAsync(port, open)) { case null: return new(false, SaidNo); case not 0 and var code: return new(false, Refused(code.Value)); }
        Store.Settings.Ports.RemoveAll(p => p == port);
        if (open) Store.Settings.Ports.Add(port);
        Store.Save();
        return new(true, $"Port {port} is {(open ? "open" : "closed")}{(open && Checks.Idle() is not null ? " in Windows' firewall, but that isn't the one in charge right now" : "")}", Store.Remember(new() { Title = $"{(open ? "Opened" : "Closed")} port {port}", Kind = open ? "port" : "note", Data = new() { ["port"] = PrivacySwitch.Text(port) } }));
    }

    public static async Task<Outcome> BlockAppAsync(string program)
    {
        var app = System.IO.Path.GetFileNameWithoutExtension(program);
        var rule = Network.BlockPrefix + app;
        if (Network.Blocked().Any(b => b.Program.Equals(program, StringComparison.OrdinalIgnoreCase))) return new(false, $"{app} is already blocked.");
        if (Checks.Idle() is { } idle) return new(false, idle);
        switch (await Admin.BlockAsync(rule, program)) { case null: return new(false, SaidNo); case not 0 and var code: return new(false, Refused(code.Value)); }
        if (!Network.Blocked().Any(b => b.Name == rule)) return new(false, "Windows didn't keep the rule.");
        return new(true, $"{app} can't go online any more", Store.Remember(new() { Title = $"Blocked {app} from the internet", Kind = "block", Data = new() { ["rule"] = rule } }));
    }

    public static async Task<Outcome> UnblockAppAsync(string rule)
    {
        switch (await Admin.RemoveRuleAsync(rule)) { case null: return new(false, SaidNo); case not 0 and var code: return new(false, Refused(code.Value)); }
        var app = rule[Network.BlockPrefix.Length..];
        return new(true, $"{app} can go online again", Store.Remember(new() { Title = $"Let {app} go online again", Kind = "note" }));
    }

    public static async Task<Outcome> SwitchVisitorAsync(FirewallRule rule, bool on)
    {
        switch (await Admin.SwitchRuleAsync(rule.Name, rule.Program, on)) { case null: return new(false, SaidNo); case not 0 and var code: return new(false, Refused(code.Value)); }
        var app = System.IO.Path.GetFileNameWithoutExtension(rule.Program);
        return new(true, $"{app} {(on ? "accepts" : "no longer accepts")} incoming connections", Store.Remember(new() { Title = $"{(on ? "Allowed" : "Stopped")} incoming connections to {app}", Kind = on ? "note" : "visitor", Data = new() { ["rule"] = rule.Name, ["program"] = rule.Program } }));
    }

    /// <summary>Several firewall changes at once. Looks at the rules afterwards, so it only claims what Windows really did.</summary>
    public static async Task<List<(string What, Outcome Result)>> FirewallManyAsync(IReadOnlyList<(string Name, string Program, string Do)> changes)
    {
        if (changes.Any(c => c.Do == "block") && Checks.Idle() is { } idle) return [.. changes.Select(c => (System.IO.Path.GetFileNameWithoutExtension(c.Program), new Outcome(false, idle)))];
        if (await Admin.FirewallRulesAsync(changes) is null) return [.. changes.Select(c => (System.IO.Path.GetFileNameWithoutExtension(c.Program), new Outcome(false, SaidNo)))];
        var (blocked, visitors) = (Network.Blocked(), Network.Visitors());
        return [.. changes.Select(c =>
        {
            var app = System.IO.Path.GetFileNameWithoutExtension(c.Program);
            var (done, title, kind) = c.Do switch
            {
                "block" => (blocked.Any(b => b.Name == c.Name), $"Blocked {app} from the internet", "block"),
                "unblock" => (!blocked.Any(b => b.Name == c.Name), $"Let {app} go online again", "note"),
                _ => (visitors.Any(v => v.Name == c.Name && v.Program == c.Program && v.On == (c.Do == "on")), $"{(c.Do == "on" ? "Allowed" : "Stopped")} incoming connections to {app}", c.Do == "on" ? "note" : "visitor")
            };
            return (app, done ? new Outcome(true, title, Store.Remember(new() { Title = title, Kind = kind, Data = new() { ["rule"] = c.Name, ["program"] = c.Program } })) : new Outcome(false, "Windows didn't keep the change."));
        })];
    }

    public static Outcome SetGraphics(Game game, bool fast)
    {
        if (game.Exe is not { } exe) return new(false, "Ironkeep couldn't tell which program starts this game.");
        var before = Games.GraphicsFor(exe);
        var after = fast ? Games.Fast : null;
        Games.SetGraphics(exe, after);
        return new(true, $"{game.Name} {(fast ? "uses your fastest graphics card" : "lets Windows choose the graphics card")}", Store.Remember(new() { Title = $"{(fast ? "Set" : "Cleared")} the graphics card for {game.Name}", Kind = "graphics", Data = new() { ["exe"] = exe, ["before"] = before, ["after"] = after } }));
    }

    static readonly string[] undoable = ["privacy", "startup", "firewall", "defender", "trust", "port", "block", "visitor", "graphics", "allow"];
    public static bool CanUndo(Change c) => !c.Undone && undoable.Contains(c.Kind);

    /// <summary>Whether undoing this turns optional diagnostic data off, which needs its own warning.</summary>
    public static bool EndsDiagnostics(Change c) => c.Kind == "privacy" && c.Data.GetValueOrDefault("switch") == Privacy.Diagnostics && PrivacySwitch.Parse(c.Data.GetValueOrDefault("before0")) is <= 1;

    /// <summary>
    /// Puts one change back. The history file is only a hint: every name in it is matched against what this app
    /// knows how to change, so editing the file can't make it change anything else.
    /// </summary>
    public static async Task<Outcome> UndoAsync(Change c)
    {
        if (!CanUndo(c)) return new(false, "This can't be undone from here.");
        var problem = c.Kind switch
        {
            "privacy" => await UndoPrivacyAsync(c),
            "startup" => UndoStartup(c),
            "firewall" => await UndoFirewallAsync(c),
            "defender" => await UndoDefenseAsync(c),
            "trust" => await UndoTrustAsync(c),
            "port" => PrivacySwitch.Parse(c.Data.GetValueOrDefault("port")) is { } port && Store.Settings.Ports.Contains(port) ? Problem(await PortAsync(port, false)) : "That port is already closed.",
            "block" => c.Data.GetValueOrDefault("rule") is { } rule && Network.Blocked().Any(b => b.Name == rule) ? Problem(await UnblockAppAsync(rule)) : "That app isn't blocked any more.",
            "visitor" => Network.Visitors().FirstOrDefault(v => !v.On && v.Name == c.Data.GetValueOrDefault("rule") && v.Program == c.Data.GetValueOrDefault("program")) is { } visitor ? Problem(await SwitchVisitorAsync(visitor, true)) : Moved,
            "allow" => c.Data.GetValueOrDefault("program") is { } program && (c.Data.GetValueOrDefault("list") == "saving" ? Store.Settings.AllowedSaving : Store.Settings.Allowed).Contains(program, StringComparer.OrdinalIgnoreCase) ? Problem(await AllowAppAsync(program, false, c.Data.GetValueOrDefault("list") == "saving")) : "That app isn't allowed any more.",
            _ => UndoGraphics(c),
        };
        if (problem is not null) return new(false, problem);
        c.Undone = true;
        Store.SaveChanges();
        Log.Write("change", $"undid: {c.Title}");
        return new(true, $"Undid: {c.Title}");
        static string? Problem(Outcome o) => o.Worked ? null : o.Say;
    }

    static async Task<string?> UndoDefenseAsync(Change c)
    {
        var back = Defense.Switches.Where(s => c.Data.GetValueOrDefault(s.Id) is "on" or "off").Select(s => (s, c.Data[s.Id] == "on")).ToList();
        if (back.Count == 0) return "The saved history for this change is damaged.";
        return await Admin.DefenderOptionsAsync(back) switch { null => SaidNo, 0 => null, var code => Refused(code.Value) };
    }

    static async Task<string?> UndoTrustAsync(Change c)
    {
        // Only ever hands places back to Defender, and only ones Ironkeep still has on its own list.
        var places = c.Data.Values.OfType<string>().Where(p => Store.Settings.Trusted.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
        if (places.Count == 0) return "Defender already scans this again.";
        return await TrustAsync(c.Title.Replace("Trusted ", "", StringComparison.Ordinal), places, false) is { Worked: false } o ? o.Say : null;
    }

    static string? UndoGraphics(Change c)
    {
        if (c.Data.GetValueOrDefault("exe") is not { } exe || !Trust.IsLocal(exe)) return "The saved history for this change is damaged.";
        if (Games.GraphicsFor(exe) != c.Data.GetValueOrDefault("after")) return Moved;
        if (c.Data.GetValueOrDefault("before") is { } before && (before.Length > 60 || !before.StartsWith("GpuPreference=", StringComparison.Ordinal))) return "The saved history for this change is damaged.";
        Games.SetGraphics(exe, c.Data.GetValueOrDefault("before"));
        return null;
    }

    const string Moved = "This was changed again since, so Ironkeep left it alone.";

    static async Task<string?> UndoPrivacyAsync(Change c)
    {
        if (Privacy.Find(c.Data.GetValueOrDefault("switch")) is not { } s) return "Ironkeep doesn't know this setting any more.";
        if (s.Managed) return "A policy on this PC controls this setting now.";
        int?[] Saved(string which) => [.. s.Values.Select((_, i) => PrivacySwitch.Parse(c.Data.GetValueOrDefault($"{which}{i}")))];
        return s.Current().SequenceEqual(Saved("after")) ? await ApplyAsync(s, Saved("before")) : Moved;
    }

    static string? UndoStartup(Change c)
    {
        var (key, name) = (c.Data.GetValueOrDefault("key"), c.Data.GetValueOrDefault("name"));
        if (Startup.List().FirstOrDefault(a => a.CanChange && a.SwitchKey == key && a.Name == name) is not { } app) return "That app no longer starts with Windows.";
        if (Convert.ToHexString(Startup.Current(app) ?? []) != c.Data.GetValueOrDefault("after")) return Moved;
        byte[]? before;
        try { before = c.Data.GetValueOrDefault("before") is { } hex ? Convert.FromHexString(hex) : null; } catch (FormatException) { return "The saved history for this change is damaged."; }
        Startup.Write(app.SwitchKey, app.Name, before);
        return null;
    }

    static async Task<string?> UndoFirewallAsync(Change c)
    {
        var networks = (c.Data.GetValueOrDefault("networks") ?? "").Split(',').Intersect(["public", "private", "work"]).ToList();
        if (networks.Count == 0) return "The saved history for this change is damaged.";
        return await Admin.FirewallAsync(networks, false) is null ? "You said no to the Windows prompt, so nothing changed." : null;
    }
}
