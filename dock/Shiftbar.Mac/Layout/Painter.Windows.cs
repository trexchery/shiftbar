using System.Globalization;
using Shiftbar.Runs;
using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// The computers and the windows on them.
internal sealed partial class Painter
{
    /// Where memory and disk end, from the right, so that they stand under each other on every computer.
    (double Disk, double Ram, bool Tight) _places;

    Tint Cli(PanelWindow w) => c.Cli(w.Cli);
    Tint Tinted(PanelWindow w) => Cli(w).Mix(c["card"], 0.2);
    static string Count(double workers, bool plural) => workers.ToString(CultureInfo.InvariantCulture) + " worker" + (plural ? "s" : "");

    /// The bar itself: how long, on a slab in its app's colour, and along its foot how far the work is.
    void Row(PanelWindow win, double x, double y, double w, double h, Tint slab, Tint ink, string lead, double size = 17, double part = 0, Tint? line = null)
    {
        List<Part> parts = [new(x, y, Slab, h, slab)];
        if (part > 0)
        {
            parts.Add(new(x + Slab, y + h - 4, w - Slab, 4, c["core"]));
            parts.Add(new(x + Slab, y + h - 4, (w - Slab) * Math.Min(1, part), 4, line!.Value));
        }
        Bar(x, y, w, h, parts, c["text"].Mix(c["card"], 0.05 * Lit(win)));
        Click(x, y, w, h, "window", win);
        if (lead.Length == 0) return;
        size *= Math.Min(1, (Slab - 12) / Math.Max(1, Wides(lead, size, Heft.Heavy)));
        Text(x + (Slab - Wides(lead, size, Heft.Heavy)) / 2, Middle(y + h / 2, size), lead, size, ink, Heft.Heavy);
    }

    void Tag(PanelWindow win, double x, double baseline)
    {
        if (!string.IsNullOrEmpty(win.Tag)) Text(x + Slab + 14, baseline, win.Tag, 13, c["muted"], Heft.Bold);
    }

    /// A window stopped at a limit, or waiting for an answer.
    double NeedBar(PanelWindow win, double x, double y, double w)
    {
        double h = Panel.Bar, tx = x + Slab + 14 + Panel.Tag, right = x + w - 14;
        var stopped = win.Stopped != null;
        var since = Plan.Since(win, now);
        Row(win, x, y, w, h, c["alarm"], c["on_alarm"], stopped ? "stopped" : since.Length > 0 ? since : "now");
        var baseline = Middle(y + h / 2, 14);
        right = Ends(win, right, y + h / 2);
        Tell("window", win, new(Shiftbar.Fly.Spoken.Join(Who(win), stopped ? "stopped" : "waiting for your answer", stopped ? Why(win) : since, Stands(win))));
        const string waits = "waiting for you";
        var end = stopped ? right : right - Wides(waits, 12) - 12;
        var used = Named(win, tx, baseline, "text", end - tx);
        Tag(win, x, baseline);
        if (!stopped) Text(end + 12, baseline, waits, 12, c["muted"]);
        if (stopped) After(tx + used, baseline, Why(win), right, Back(win));
        else After(tx + used, baseline, Stands(win), end);
        return y + h + Gap;
    }

    // ---- What can be done with a Claude Code window ----

    double Lit(PanelWindow win) => Over.Count > 0 ? Over.GetValueOrDefault(KeyOf(win)) : 0;

    ClaudeWindow? Known(PanelWindow win) => win.Cli == "claude" ? State.Windows.FirstOrDefault(w => w.Pid == win.Pid && w.Session == win.Session) : null;

    /// The name, and after it the window's pin; gives how far they and the air after them reach. `quiet`: the pin shows under the
    /// pointer only.
    double Named(PanelWindow win, double x, double baseline, string colour, double room, bool quiet = false, double size = 14)
    {
        var pin = Known(win);
        var used = Text(x, baseline, Plan.NameOf(win), size, c[colour], Heft.Bold, Math.Max(40, room - (pin != null ? 28 : 0)));
        if (pin == null) return used + 14;
        double lit = Lit(win), y = baseline - 5, kept = pin.StaysOn != null ? 0.9 : 0.4;
        var strong = quiet && pin.StaysOn == null ? lit : kept + (1 - kept) * lit;
        if (strong > 0) s.Ops.Add(new IconOp(x + used + 16, y, 12, pin.StaysOn != null ? "pin.fill" : "pin", c["muted"].Mix(c["card"], strong)));
        s.Hits.Add(new(x + used + 4, y - 12, 24, 24, "keep", win) { Unseen = strong <= 0.4 && quiet });
        return used + 34;
    }

    /// The button at a bar's end: the one way on for a window that is stopped, or whose Remote Control a switch dropped. Gives
    /// where the rest of the bar ends.
    double Ends(PanelWindow win, double right, double middle)
    {
        if (Known(win) is not { } its) return right;
        var (says, what) = its.ContinueOn != null || its.ContinueIn != null ? ("Continue", "continue") : its.Reconnect ? ("Reconnect", "reconnect") : ("", "");
        if (says.Length == 0) return right;
        double wide = Wides(says, 12, Heft.Bold) + 24, x = right + 4 - wide;
        var go = what == "continue";
        Rect(x, middle - 12, wide, 24, 5, c[go ? "text" : "still"]);
        Text(x + 12, Middle(middle, 12), says, 12, c[go ? "back" : "text"], Heft.Bold);
        Click(x, middle - 12, wide, 24, what, win);
        return x - 8;
    }

    /// More of a window after its name, as far as there is room: whole or `brief`, else cut unless it is a stub.
    void After(double x, double baseline, string text, double right, string? brief = null, double size = 13)
    {
        var room = right - x;
        if (brief != null && Wides(text, size) > room) text = brief; // half an address is a wrong one
        if (text.Length > 0 && room >= Math.Min(brief != null ? double.MaxValue : 110, Wides(text, size))) Text(x, baseline, text, size, c["muted"], room: room);
    }

    /// The account a window runs on, where that is not the one in use, or where it goes.
    string Stands(PanelWindow win)
    {
        if (Known(win) is not { } its) return "";
        if (its.MovingTo is { } to && Emails.TryGetValue(to, out var there)) return (its.StaysOn != null ? "moves back to " : "moves to ") + there + (win.Status == "idle" ? "" : " when done");
        return its.Account is { } n && State.Accounts.FirstOrDefault(g => g.Cli == "claude")?.Accounts.FirstOrDefault(a => a.Number == n) is { Active: false } ? "on " + Emails[n] : "";
    }

    string Why(PanelWindow win)
    {
        var who = win.Account is { } n ? Emails.GetValueOrDefault(n) : null;
        return (string.IsNullOrEmpty(who) ? "stopped at a limit" : $"{who} hit its limit")
            + (win.Stopped!.Resets is { } at && at > now ? $" · resets {Format.When(Local(at), Local(now))}" : "");
    }

    static DateTimeOffset Local(double seconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)).ToLocalTime();

    string Back(PanelWindow win)
    {
        if (!(win.Stopped!.Resets is { } resets && resets > now)) return "at its limit";
        var age = Plan.Age(resets - now);
        return $"back in {(age.Length > 0 ? age : "1m")}";
    }

    /// The agents: `between(y)` draws what stands under the windows that need their person, and says where it ended; `under`: a
    /// question under it all.
    public double Windows(PanelView view, double x, double y, double w, Func<double, double> between, SetupView? under)
    {
        var blocks = Plan.Of(view, now);
        Lay(blocks, w);
        var need = false;
        foreach (var b in blocks)
        {
            if (b.Need is not { } win) continue;
            need = true;
            using (Part("w" + KeyOf(win), win, y, Panel.Bar, @is: "idle")) y = NeedBar(win, x, y, w);
        }
        if (need) y += 4;
        y = between(y);
        if (Shown.Settings) return InsteadOfAgents(x, y + 3, w);
        return Unfolds("under", true, y, y =>
        {
            foreach (var b in blocks)
                if (b.Need == null) y = Block(view, b, x, y, w);
            y = Asked(under, "last", x, y, w);
            if (view.Windows.Count == 0 && State.Setup?.Clis == null)
            {
                const string none = "No agent is open. Start one in any terminal and it shows up here.";
                Hear(x, y, w, 30, none);
                Text(x + 1, y + 16, none, 13, c["muted"], room: w);
                y += 30;
            }
            return y;
        });
    }

    double Block(PanelView view, Plan.Block b, double x, double y, double w)
    {
        var trips = new Dictionary<string, Leg>();
        var where = b.Machine?.Name ?? "";
        if (b.Machine is { } machine)
        {
            foreach (var line in b.Lines)
                if (Plan.TripOf(line, b.Home || !machine.Up) is { } leg) trips[line.Key] = leg;
            double top;
            using (var p = Part("m" + machine.Id, null, y, heads: true))
            {
                top = p.Y;
                y = p.End = Computer(machine, b.Lines, trips, b.Working, x, y, w);
                p.Edge = p.End - p.Y > 40 ? 38 : 12;
            }
            if (view.Machines.Count > 1) Click(x, top, w, y - top, "machine", machine.Id); // it can be dragged to another place
        }
        else if (b.Title != null)
        {
            using (Part("t" + b.Title, null, y, 28, heads: true, edge: 12)) Text(x + 1, y + 18, b.Title, 14, c["soft"], Heft.Bold);
            y += 28;
        }
        foreach (var line in b.Lines)
        {
            double One(double at)
            {
                var late = Plan.Known(view, line.Run) && Plan.Overdue(line.Run, now);
                using (Part("h" + line.Key, line.Window, at, Panel.Bar, @is: late ? "late" : "busy"))
                    at = Line(view, line, trips.TryGetValue(line.Key, out var leg) ? leg : null, where, x, at, w);
                if (!Heads(line)) return at;
                foreach (var o in line.More.Prepend(line.Run))
                    using (Part($"r{line.Key}:{o.Id}", null, at, 28)) at = Other(view, line, o, x, at, w);
                return at;
            }
            // Nothing else is left of it: when its time is up it folds, and what is under it is there when it is gone.
            if (Endings == null || !line.More.Prepend(line.Run).All(r => Endings.All.ContainsKey(r.Id))) y = One(y);
            else
            {
                Ease.To("stay " + line.Key, 1, Endings.Fold, first: 1);
                y = Unfolds("stay " + line.Key, !line.More.Prepend(line.Run).All(r => Endings.Leaving(r.Id, Ease.Now)), y, One);
            }
        }
        foreach (var win in b.Windows)
        {
            using (Part("w" + KeyOf(win), win, y, Panel.Bar, @is: win.Status == "busy" ? "busy" : "idle")) Quiet(win, x, y, w);
            y += Panel.Bar + Gap;
        }
        return y + 8;
    }

    /// Its name, its short one and its app, as a screen reader hears them.
    static string Who(PanelWindow win) => Shiftbar.Fly.Spoken.Join(Plan.NameOf(win), win.Tag, Titles.GetValueOrDefault(win.Cli ?? ""));

    /// A window that runs nothing.
    void Quiet(PanelWindow win, double x, double y, double w)
    {
        var (h, busy, right) = (Panel.Bar, win.Status == "busy", x + w - 14);
        var since = Plan.Since(win, now);
        Row(win, x, y, w, h, busy ? Tinted(win) : c["still"], busy ? Cli(win) : c["muted"], since.Length > 0 ? since : "–");
        var (baseline, say) = (Middle(y + h / 2, 14), string.Join(" · ", new[] { Stands(win), Plan.StateOf(win) }.Where(t => t.Length > 0)));
        right = Ends(win, right, y + h / 2);
        Tell("window", win, new(Shiftbar.Fly.Spoken.Join(Who(win), Plan.StateOf(win), since, Stands(win))));
        right -= Text(right - Wides(say, 12), baseline, say, 12, c["muted"]) + 12;
        Named(win, x + Slab + 14 + Panel.Tag, baseline, busy ? "text" : "soft", right - x - Slab - 14 - Panel.Tag, quiet: true);
        Tag(win, x, baseline);
    }

    /// How much room memory and disk take on every computer. A part that has no room beside a whole name is left out of all of them.
    void Lay(List<Plan.Block> blocks, double w)
    {
        List<(PanelMachine M, int Working)> up = [];
        foreach (var b in blocks)
            if (b.Machine is { Up: true } m) up.Add((m, b.Working));
        double Widest(Func<PanelMachine, string> says)
        {
            var most = 0.0;
            foreach (var (m, _) in up)
                if (says(m).Length > 0) most = Math.Max(most, Wides(says(m), 12) + 13);
            return most;
        }
        double disk = Widest(m => Plan.DiskOf(m, false)), ram = Widest(m => Plan.RamOf(m, false)), rest = 0;
        foreach (var (m, working) in up)
            rest = Math.Max(rest, 1 + (m.Cpu is { } cpu ? Wides(Py.F0(cpu) + "%", 20, Heft.Heavy) + 9 : 0) + Wides(m.Name, 15, Heft.Bold)
                + (working != 0 ? 13 + Wides($"{working} working", 12) : 0));
        var tight = rest + disk + ram > w;
        if (tight) (disk, ram) = (Widest(m => Plan.DiskOf(m, true)), Widest(m => Plan.RamOf(m, true)));
        if (rest + disk + ram > w) disk = 0;
        _places = (disk, rest + disk + ram <= w ? ram : 0, tight);
    }

    /// How busy it is, its name, how many windows work on it, its memory and disk; and its cores, in the colours of who has them
    /// at work.
    double Computer(PanelMachine m, List<WorkLine> lines, Dictionary<string, Leg> trips, int working, double x, double y, double w)
    {
        double baseline = y + 21, left = x + 1, right = x + w;
        var up = m.Up;
        if (up && m.Cpu is { } cpu) left += Text(left, baseline, Py.F0(cpu) + "%", 20, c["text"], Heft.Heavy) + 9;
        var (disk, ram, tight) = _places;
        var end = right;

        void Say(string text, string colour, double at)
        {
            if (text.Length == 0) return;
            var wide = Math.Min(Wides(text, 12), at - left - 80);
            Text(at - wide, baseline, text, 12, c[colour], room: wide + 0.5);
            right = Math.Min(right, at - wide - 13);
        }

        // All of it, whether or not there is room to draw it.
        var strained = (m.RamTotal != 0 && m.RamUsed / m.RamTotal >= 0.92, m.DiskTotal != 0 && 1 - m.DiskFree / m.DiskTotal >= 0.96);
        Hear(x, y, w, 30, !up ? Shiftbar.Fly.Spoken.Join(m.Name, "not reachable", m.Note)
            : Shiftbar.Fly.Spoken.Join(m.Name, m.Cpu is { } busy ? $"processor {Py.F0(busy)}%" : "", working > 0 ? $"{working} working" : "",
                Plan.RamOf(m, false), strained.Item1 ? "memory nearly full" : "", Plan.DiskOf(m, false), strained.Item2 ? "disk nearly full" : ""), heading: true);

        if (!up)
        {
            var note = m.Note ?? "";
            Say("not reachable" + (note.Length > 0 ? $" · {char.ToLowerInvariant(note[0])}{note[1..]}" : ""), "warn", end);
        }
        else
        {
            var filled = m.DiskTotal != 0 && 1 - m.DiskFree / m.DiskTotal >= 0.96;
            var full = m.RamTotal != 0 && m.RamUsed / m.RamTotal >= 0.92;
            if (disk != 0 || filled) Say(Plan.DiskOf(m, tight), filled ? "warn" : "muted", end);
            end = filled ? Math.Min(end - disk, right) : end - disk;
            if (ram != 0 || full) Say(Plan.RamOf(m, tight), full ? "warn" : "muted", end);
            end = full ? Math.Min(end - ram, right) : end - ram;
            if (working != 0) Say($"{working} working", "soft", end);
        }
        Text(left, baseline, m.Name, 15, c[up ? "text" : "muted"], Heft.Bold, right - left);
        var marks = up ? Plan.Owners(m, lines, trips, Fresh, Due, Cores?.Lit(m.Id, Plan.Load(m, Plan.Marks(m)))) : [];
        if (marks.Count == 0) return y + 34;
        double part = (w + 3) / marks.Count, h = 20;
        var cores = new Dictionary<string, List<Box>>();
        for (var i = 0; i < marks.Count; i++)
        {
            var (cli, key, held) = marks[i];
            var fill = cli == null ? c["core"] : c.Cli(cli);
            var box = new Box(x + i * part, y + 31, part - 3, h);
            var colour = held ? fill.Mix(c["core"], 0.3) : fill;
            var mine = string.IsNullOrEmpty(key) ? null : cores.TryGetValue(key, out var had) ? had : cores[key] = [];
            if (Cores != null)
            {
                var k = mine?.Count ?? 0;
                var landing = mine != null ? Cores.Landing(key!, k, fill.Mix(c["core"], 0.3), fill, Ease.Now) : null;
                colour = landing ?? Cores.Of(m.Id, i, colour, Ease.Now);
                if (landing != null) Cores.Of(m.Id, i, landing.Value, Ease.Now - 1);
            }
            Rect(box.X, box.Y, box.W, box.H, 3.5, colour);
            mine?.Add(box);
        }
        foreach (var (key, mine) in cores) s.Trips[key] = (s.Trips.GetValueOrDefault(key) ?? new()) with { Cores = mine };
        return y + 31 + h + 7;
    }

    /// It only heads its commands, which all stand under it, each with its own time.
    bool Heads(WorkLine line) => line.More.Count > 0 && Opened.Contains(line.Key);

    /// A window and what it is doing. `way`: how its work stands with another computer; `where`: that computer's name.
    double Line(PanelView view, WorkLine line, Leg? way, string where, double x, double y, double w)
    {
        var (win, r, more) = (line.Window, line.Run, line.More);
        double h = Panel.Bar, tx = x + Slab + 14 + Panel.Tag, right = Ends(win, x + w - 14, y + h / 2);
        var heads = Heads(line);
        var ended = heads ? null : Endings?.All.GetValueOrDefault(r.Id);
        var then = ended?.At ?? now;
        bool sure = Plan.Known(view, r), waiting = r.Waiting, late = Plan.Overdue(r, then) && sure && ended == null && !heads;
        var away = !heads && way is Leg.Going or Leg.Returning && sure && !string.IsNullOrEmpty(r.Phase);
        var (ago, est) = (then - r.Started, r.Estimate ?? 0);
        var full = sure && !waiting && !(away && way == Leg.Going);
        if (way != null) s.Trips[line.Key] = (s.Trips.GetValueOrDefault(line.Key) ?? new()) with { Leg = way, Cli = win.Cli, Bar = new Box(x, y, w, h) };
        var count = full && way != Leg.Home && r.Phase != PanelLayout.Home ? Count(line.Workers, line.Workers != 1) : "";
        var (slab, ink, along) = (full ? Cli(win) : Tinted(win), full ? c["on_slab"] : Cli(win), late ? c["lamp"] : Cli(win).Mix(c["core"], 0.62));
        var done = !heads && full && est != 0 && !away ? Math.Max(0.01, Math.Min(1, ago / est)) : 0;
        double tick = 1;
        if (ended != null)
        {
            // It ends in front of the eye: the bar runs full and takes the colour of how it ended.
            tick = Ease.To("tick " + r.Id, 1, 0.42, first: 0);
            var how = c[ended.Ok switch { true => "ok", false => "bad", _ => "muted" }];
            (slab, ink, along) = (how.Mix(slab, tick), c["on_slab"], how.Mix(along, tick));
            if (ended.Ok == true) done += (1 - done) * tick;
        }
        Row(win, x, y, w, h, slab, ink, heads ? "" : sure ? Plan.Ticker(ago) : "–", part: done, line: along);
        var note = heads || !sure || away || way == Leg.Home || ended != null ? "" : late ? "late" : !string.IsNullOrEmpty(r.Phase) ? char.ToLowerInvariant(r.Phase[0]) + r.Phase[1..] : "";
        const double size = 14;
        var baseline = Middle(y + h / 2, size);
        var end = right;
        var folded = heads ? "" : $"+{more.Count}";
        if (away)
        {
            var space = end - tx - Wides(Plan.NameOf(win), 14, Heft.Bold) - (more.Count > 0 ? Wides(folded, 12, Heft.Bold) + 27 : 0) - 12;
            count = Plan.Journey(r, where, says => Wides(says, 12) <= space);
        }
        var last = ended != null ? ended.Ok switch { true => "done", false => "failed", _ => "ended" } : waiting && sure && !heads ? "queued" : count;
        if (last.Length > 0)
        {
            var wide = Text(end - Wides(last, 12), baseline, last, 12, away ? Cli(win) : c["soft"]);
            // Beside "+3" the workers take as much room on every bar, so that all of those stand under each other.
            end -= (more.Count > 0 && (last.EndsWith("worker", StringComparison.Ordinal) || last.EndsWith("workers", StringComparison.Ordinal)) ? Math.Max(wide, Wides("88 workers", 12)) : wide) + 10;
            if (ended != null)
            {
                Mark(ended.Ok, c[ended.Ok switch { true => "ok", false => "bad", _ => "muted" }], end - 1, y + h / 2, tick);
                end -= 16;
            }
        }
        if (late) end -= Text(end - Wides("late", 12, Heft.Bold), baseline, "late", 12, c["warn"], Heft.Bold) + 10;
        if (more.Count > 0)
        {
            var wide = Wides(folded, 12, Heft.Bold);
            s.Ops.Add(new IconOp(end - 4, baseline - 4, 8, heads ? "chevron.up" : "chevron.down", c["soft"]));
            Text(end - 13 - wide, baseline, folded, 12, c["text"], Heft.Bold);
            Click(end - 21 - wide, y, wide + 29, h, "fold", line.Key);
            Tell("fold", line.Key, new(heads ? $"{more.Count + 1} commands" : more.Count == 1 ? "1 more command" : $"{more.Count} more commands", Open: heads));
            end -= wide + 27;
        }
        // What it is doing, whether or not all of it has room.
        Tell("window", win, new(heads ? Shiftbar.Fly.Spoken.Join(Who(win), sure ? "" : "computer not reachable", count, $"{more.Count + 1} commands") : Shiftbar.Fly.Spoken.Join(Plan.NameOf(win), win.Tag, Titles.GetValueOrDefault(win.Cli ?? ""), r.Label, sure ? Plan.Ticker(ago) : "computer not reachable",
            ended != null ? last : away ? count : !string.IsNullOrEmpty(r.Phase) ? r.Phase : waiting ? "queued" : "", late ? "late" : "", ended == null && !away && !waiting ? count : "",
            more.Count == 0 ? "" : more.Count == 1 ? "1 more command" : $"{more.Count} more commands")));
        var used = Named(win, tx, baseline, sure ? "text" : "soft", end - tx, size: size);
        Tag(win, x, baseline);
        // A stub of a word or two tells nothing.
        var on = Stands(win);
        var label = heads ? on : (note.Length > 0 && !late ? note + " · " : "") + (on.Length > 0 ? on + " · " : "") + r.Label;
        After(tx + used, baseline, label, end - 14);
        return y + h + Gap;
    }

    /// What became of it: a tick, a cross or a dot, which draws itself.
    void Mark(bool? ok, Tint colour, double x, double y, double part)
    {
        void Stroke(double ax, double ay, double bx, double by, double p)
        {
            p = Math.Min(1, p);
            if (p > 0) s.Ops.Add(new LineOp(x + ax, y + ay, x + ax + (bx - ax) * p, y + ay + (by - ay) * p, 1.9, colour));
        }
        if (ok == null) { Rect(x - 2.5, y - 2.5, 5, 5, 2.5, colour); return; }
        if (ok == true)
        {
            Stroke(-3.8, 0.2, -1.1, 2.9, part / 0.35);
            Stroke(-1.1, 2.9, 4, -2.9, (part - 0.35) / 0.65);
            return;
        }
        Stroke(-3, -3, 3, 3, part / 0.5);
        Stroke(3, -3, -3, 3, (part - 0.5) / 0.5);
    }

    /// A command of a window that is opened.
    double Other(PanelView view, WorkLine line, PanelRun o, double x, double y, double w)
    {
        var win = line.Window;
        double h = 28, right = x + w - 14, tx = x + Slab + 14 + Panel.Tag;
        var (sure, n) = (Plan.Known(view, o), Plan.Workers(o));
        var ended = Endings?.All.GetValueOrDefault(o.Id);
        var (baseline, late) = (Middle(y + h / 2, 13), sure && ended == null && Plan.Overdue(o, now));
        var (ago, est) = ((ended?.At ?? now) - o.Started, o.Estimate ?? 0);
        // On its way between computers it is not known how far it is.
        var away = o.Phase is "Sending" or "Setting up" or "Getting ready" or "Bringing results back" or PanelLayout.Home;
        var done = sure && !o.Waiting && !away && est != 0 ? Math.Clamp(ago / est, 0.01, 1) : 0;
        var (slab, ink, along) = (Tinted(win), Cli(win), late ? c["lamp"] : Cli(win).Mix(c["core"], 0.62));
        if (ended != null)
        {
            var tick = Ease.To("tick " + o.Id, 1, 0.42, first: 0);
            var how = c[ended.Ok switch { true => "ok", false => "bad", _ => "muted" }];
            (slab, ink, along) = (how.Mix(slab, tick), c["on_slab"], how.Mix(along, tick));
            if (ended.Ok == true) done += (1 - done) * tick;
        }
        Row(win, x, y, w, h, slab, ink, sure ? Plan.Ticker(ago) : "–", size: 14, part: done, line: along);
        var aside = ended != null ? ended.Ok switch { true => "done", false => "failed", _ => "ended" }
            : late ? "late" : !string.IsNullOrEmpty(o.Phase) ? o.Phase : n != 0 ? Count(n, n > 1) : "queued";
        var wide = Math.Min(Wides(aside, 12), (right - tx) / 2);
        Text(right - wide, baseline, aside, 12, c[late ? "warn" : "muted"], room: wide + 0.5);
        Text(tx, baseline, o.Label, 13, c["soft"], room: right - tx - wide - 12);
        return y + h + Gap;
    }
}
