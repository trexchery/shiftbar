using System.Globalization;
using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// The settings.
internal sealed partial class Painter
{
    /// In their groups: the name in the desktop's file, what the panel calls it, and what it says under that ("": what is so).
    static readonly (string Key, string Name, string Says)[][] Settings =
    [
        [("autoSwitch", "Auto-switch near a limit", ""),
         ("autoPrime", "Start each 5-hour limit right away", "so the next reset comes sooner"),
         ("browserFollowsAccount", "Switch the browser too", ""),
         ("autoProjectAccount", "Give folders their own account", "choose folders under each account")],
        [("showAgents", "Show what every agent runs", "stays on this computer"),
         ("takeTurns", "Run heavy tests in turn", "so agents don't slow this computer"),
         ("computers", "Run tests on other computers", "")],
        [("quotaNotifications", "Alert me about limits", "at 80%, when one is reached, when it resets"),
         ("checkForUpdates", Fly.SettingsList.Names.Updates, "asks GitHub once a day"),
         ("launchAtLogin", "Start at login", "opens in the menu bar")],
    ];

    /// Whether a setting is on: some are, where a file does not say.
    bool On(string key) => State.Config[key] ?? key is "showAgents" or "reconnectRemoteControl" or "closeOldBrowserWindows";

    /// The settings where the agents were, which begin here.
    public double InsteadOfAgents(double x, double y, double w)
    {
        s.Below = new Below(y, s.Ops.Count, s.Hits.Count, s.Parts.Count);
        return Unfolds("under", true, y, at => SettingBars(x, at, w));
    }

    double SettingBars(double x, double y, double w)
    {
        var allowed = State.Config is { AutoSwitchPolicyAccepted: true, AutoSwitchAnyCliAccepted: true };
        y = NewVersion(x, y, w);
        for (var i = 0; i < Settings.Length; i++)
        {
            if (i > 0) y += 7;
            foreach (var (key, name, says) in Settings[i])
            {
                if (key == "checkForUpdates" && State.Config.CheckForUpdates == null) continue; // a state that knows nothing of it
                var on = On(key);
                bool? more = key is "autoSwitch" or "browserFollowsAccount" or "computers" ? Shown.More.Contains(key) : null;
                var asks = !on && (key == "takeTurns" || key == "autoSwitch" && !allowed);
                var asking = Shown.Asking == key || key == "autoSwitch" && on && !allowed; // on since it was Claude's alone: the others wait for a yes
                var (what, about) = key == "computers" ? ("more", (object)key) : asks ? ("ask", key) : ("set", new SetTo(key, !on));
                SwitchBar("s" + key, x, y, w, 38, name, says.Length > 0 ? says : Says(key, w - Slab - 54), what, about, on, key == "computers" ? "computer" : null, more);
                var under = y + 41;
                y = Unfolds("sure " + key, asking, under, at => Words("?" + key, key == "takeTurns" ? "Adds a short note to each CLI's own instructions file. Off takes it out again."
                    : "Moves only between your own accounts. Keep to each provider's terms.", x + Slab + 14, at, w - Slab - 14 - 92, "soft", button: (x + w - 5, "Turn on", "sure", key)) + 6);
                if (asking) Tell("sure", key, new($"Turn on: {name}"));
                y = Trouble(key, x + Slab + 14, y, w - Slab - 28);
                if (more is { } open) y = Unfolds("more " + key, open, y, at => Under(key, x, at, w) + 5);
                if (key == "browserFollowsAccount")
                    y = Unfolds("says browser", on && State.Browser?.Says is { Length: > 0 }, y, at => Words("?browser", State.Browser?.Says ?? "", x + Slab + 14, at, w - Slab - 28, "soft") + 6);
            }
        }
        return y;
    }

    /// The line of a newer version, over the settings, with its button.
    double NewVersion(double x, double y, double w)
    {
        if (State.Newer is not { } v) return y;
        using (Part("newer", null, y, 48))
        {
            Bar(x, y, w, 48);
            Hear(x, y, w, 48, Shiftbar.Fly.Spoken.Join(v.Title, v.Under));
            Tell("update", null, new($"{v.Button}: {v.Title}"));
            var end = v.Percent == null ? Button(x + w - 5, y + 24, v.Button, true, "update", null) : x + w;
            Icon(x + Slab / 2, y + 24, 14, "arrow.down.circle");
            var (tx, room) = (x + Slab + 14, end - x - Slab - 22);
            Text(tx, y + 20, v.Title, 13.6, c["text"], Heft.Bold, room);
            Shrink(tx, y + 37, v.Under, 12, c["muted"], Heft.Plain, room);
        }
        y += 51;
        if (v.Says.Length > 0 && v.Percent == null) y = Words("newersays", v.Says, x + Slab + 14, y, w - Slab - 28, "muted", 3) + 3;
        return y + 7;
    }

    double Under(string key, double x, double y, double w) => key == "autoSwitch" ? OfSwitching(x, y, w) : key == "computers" ? OfComputers(x, y, w) : OfBrowser(x, y, w);

    /// The CLIs a switch may go to, the first first.
    IReadOnlyList<string> Order()
    {
        if (Hold is { Kind: "order" }) return Hold.Now;
        List<string> order = [.. (State.Config.ProviderOrder ?? "").Replace(" ", "").Split(',').Where(Titles.ContainsKey).Distinct()];
        return order.Count > 0 ? order : Clis;
    }

    /// What a setting that has no fixed words says.
    string Says(string key, double room)
    {
        if (key == "autoSwitch")
        {
            var names = Order().Select(cli => Titles[cli]).ToList();
            var chain = string.Join(", then ", names);
            return Wides(chain, 12) <= room ? chain : string.Join(", ", names);
        }
        if (key == "browserFollowsAccount")
            return State.Browser?.Installed is { Count: 0 } ? "needs a Chrome-based browser" : "opens each account's own profile";
        var all = (State.Computers?.Machines ?? []).Select(m => m.Name).ToList();
        if (all.Count == 0) return "none connected";
        for (var n = all.Count; n > 0; n--)
        {
            var says = string.Join(", ", all.Take(n)) + (n < all.Count ? $" and {all.Count - n} more" : "") + " connected";
            if (Wides(says, 12) <= room) return says;
        }
        return $"{all.Count} connected";
    }

    /// A switch that stands under another setting.
    double Belongs(string key, string name, double x, double y, double w)
    {
        var on = On(key);
        return Trouble(key, x + Slab + 14, One("s" + key, x, y, w, name, "set", new SetTo(key, !on), on: on, ground: false), w - Slab - 28);
    }

    double OfSwitching(double x, double y, double w)
    {
        var (order, begun) = (Order(), s.Ops.Count);
        List<(string Text, bool On, string? What, object? About)> choices = [];
        for (var i = 0; i < order.Count; i++)
            choices.Add(($"{i + 1} {Titles[order[i]]}", true, "order", new Chip(order[i], true, string.Join(", ", order.Where(o => o != order[i])))));
        foreach (var cli in Clis)
            if (!order.Contains(cli)) choices.Add(($"{Titles[cli]} off", false, "order", new Chip(cli, false, string.Join(", ", order.Append(cli)))));
        y = StripOf("order", "Order", choices, x, y, w);
        y = Trouble("providerOrder", x + Slab + 14, y, w - Slab - 28);
        var now_ = State.SwitchDelay ?? 0;
        List<(string, bool, string?, object?)> waits = [];
        foreach (var wait in new SortedSet<int> { 0, 15, 30, 60, 300, now_ })
            waits.Add((wait == 0 ? "none" : wait % 60 == 0 ? (wait / 60).ToString(CultureInfo.InvariantCulture) + " min" : wait.ToString(CultureInfo.InvariantCulture) + " s", wait == now_, "set", new SetTo("switchDelay", wait)));
        y = StripOf("delay", "Longest wait", waits, x, y, w);
        Dimmed("autoSwitch", !On("autoSwitch"), begun);
        y = Trouble("switchDelay", x + Slab + 14, y, w - Slab - 28);
        return Belongs("reconnectRemoteControl", Fly.SettingsList.Names.Remote, x, Belongs("codexLiveSwap", Fly.SettingsList.Names.Codex, x, y, w), w);
    }

    double OfBrowser(double x, double y, double w)
    {
        var (browser, begun) = (State.Browser, s.Ops.Count);
        static string Short(string name)
        {
            var left = string.Join(' ', Py.Words(name.Replace("Chrome Canary", "Canary")).Where(t => t is not ("Google" or "Microsoft" or "Browser")));
            return left.Length > 0 ? left : name;
        }
        List<(string, bool, string?, object?)> choices = [];
        foreach (var b in browser?.Installed ?? []) choices.Add((Short(b.Name), b.Id == browser!.Browser, "set", new SetTo("browser", b.Id)));
        if (choices.Count == 0) choices.Add(("none found on this computer", false, null, null));
        y = StripOf("browser", "Browser", choices, x, y, w);
        y = Trouble("browser", x + Slab + 14, y, w - Slab - 28);
        if (State.Config.OpenBrowserMinimized != null) y = Belongs("openBrowserMinimized", Fly.SettingsList.Names.Behind, x, y, w); // the recordings are from before it
        y = Belongs("closeOldBrowserWindows", "Close the old account's windows", x, y, w);
        Dimmed("browser", !On("browserFollowsAccount"), begun);
        return y;
    }

    double OfComputers(double x, double y, double w)
    {
        var (known, tx, adding) = (State.Computers, x + Slab + 14, State.Adding);
        foreach (var m in known?.Machines ?? [])
        {
            if (Shown.Asking == Shown.Part(m.Host))
                y += Question("c" + m.Host, x, y, w, $"Disconnect {m.Name}?", "Tests no longer run on it.", "Disconnect", ("gone", m.Host), "Keep", gone: true, keep: "computer") + 2;
            else
                y = One("c" + m.Host, x, y, w, m.Name, null, null, icon: "computer", note: m.Cores is { } cores and not 0 ? $"{cores} cores" : "", cross: ("part", m.Host), ground: false);
        }
        y = One("c+", x, y, w, "Connect a computer", "connect", null, icon: "plus", ground: false);
        if (!string.IsNullOrEmpty(adding)) y = One("c+ssh", x, y, w, adding, null, null, icon: "plus", note: "connecting…", ground: false);
        else if (!Shown.Typing) y = One("c+ssh", x, y, w, "Connect over SSH", "ssh", null, icon: "plus", ground: false);
        else
        {
            using (Part("c+ssh", null, y, 36))
            {
                Icon(x + Slab / 2, y + 18, 12, "plus");
                Box("c+ssh", x, y, w, 36, "Connect", 13, "", "name or user@address");
            }
            y += 38;
        }
        if (Shown.Typing && string.IsNullOrEmpty(adding))
            foreach (var host in (known?.Found ?? []).Take(5))
                y = One("c+" + host, x, y, w, host, "addhost", host, icon: "plus", note: "from your SSH settings", ground: false);
        return Trouble("computers", tx, y, w - Slab - 28);
    }

    /// One of several, or an order, side by side; each: its words, whether it is chosen, what a click does, about what.
    double StripOf(string key, string label, IReadOnlyList<(string Text, bool On, string? What, object? About)> choices, double x, double y, double w)
    {
        double left = x + Slab + 14, full = w - Slab - 14;
        using (Part("j" + key, null, y, 30))
        {
            Shrink(x + Math.Max(2, (Slab - Wides(label, 12)) / 2), Middle(y + 15, 12), label, 12, c["muted"], Heft.Plain, Slab - 4);
            var needs = new double[choices.Count];
            double most = 0, all = 0;
            for (var i = 0; i < needs.Length; i++)
            {
                needs[i] = Wides(choices[i].Text, 12.5, choices[i].On ? Heft.Bold : Heft.Plain) + 10;
                (most, all) = (Math.Max(most, needs[i]), all + needs[i]);
            }
            double size = 12.5, each = full / choices.Count;
            var wides = new double[choices.Count];
            Array.Fill(wides, each);
            if (most > each) // some need more than others
            {
                size = 12.5 * Math.Min(1, full / all);
                var spare = Math.Max(0, full - all) / choices.Count;
                for (var i = 0; i < wides.Length; i++) wides[i] = needs[i] * size / 12.5 + spare;
            }
            List<Part> grounds = [];
            List<Op> texts = [];
            var at = left;
            for (var i = 0; i < choices.Count; i++)
            {
                var (text, on, what, about) = choices[i];
                var wide = wides[i];
                var chip = key == "order" ? (Chip)about! : default;
                var held = key == "order" && Hold is { Kind: "order" } && chip.Cli == Hold.Key ? Hold : null;
                double to;
                if (held != null)
                {
                    var before = 0.0;
                    for (var n = 0; n < Math.Min(held.Now.Count, wides.Length); n++) before += wides[n];
                    to = Math.Min(Math.Max(left, held.Top + held.By), left + before - wide);
                    Ease.Ways[$"chip {held.Key}"] = new(to, to, Ease.Now - 9, 0.2); // let go, it glides from here to its place
                }
                else to = key == "order" ? Ease.To($"chip {chip.Cli}", at) : at;
                List<Part> mine = [];
                if (on) mine.Add(new(to, y + 1, wide, 28, c["still"]));
                if (what != null)
                    Tell(what, about, key == "order" ? new(Shiftbar.Fly.Spoken.Join(text, label), On: on) : new(Shiftbar.Fly.Spoken.Join(text, label), Chosen: on));
                if (i > 0 || held != null) mine.Add(new(to, y + 1, 1, 28, c["back"]));
                var bold = on ? Heft.Bold : Heft.Plain;
                var ink = new TextOp(to + (wide - Wides(text, size, bold)) / 2, Middle(y + 15, size), text, size, bold, c[on ? "text" : "muted"]);
                // What is in the hand is drawn last, over the others.
                if (held != null)
                {
                    mine.Add(new(to + wide - 1, y + 1, 1, 28, c["back"]));
                    grounds.AddRange(mine);
                    texts.Add(ink);
                }
                else
                {
                    grounds.InsertRange(0, mine);
                    texts.Insert(0, ink);
                }
                if (what != null) Click(at, y, wide, 30, what, about);
                at += wide;
            }
            Bar(left, y + 1, full, 28, grounds, c["card"]);
            s.Ops.AddRange(texts);
        }
        return y + 32;
    }
}
