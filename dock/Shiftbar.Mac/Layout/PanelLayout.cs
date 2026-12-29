using Shiftbar.Runs;
using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// The Mac panel's layout: the accounts and what the agents do, the head, the foot, and where the tiles stand.
/// It is made of what `Painter` draws; `measure` says how wide a text is.
public sealed class PanelLayout(Measure measure) : ILayout
{
    /// The phase of work that is over, while its line is still there and its workers fly back.
    internal const string Home = "home";

    /// The accounts and what the agents do; without the agents, the accounts alone.
    public Scene Body(PanelState state, Look look, double now, BodyHow how)
    {
        if (state.Problem is { } problem) return new Painter(measure, look, now).ProblemBody(problem);
        var (groups, view, setup) = (state.Accounts, state.View, state.Setup);
        var clis = setup?.Clis;
        SetupView? over = setup?.Now, under = null;
        if (over is { Last: true }) (over, under) = (null, over);
        var choose = state.Welcome ? over : null;
        if (choose != null) over = null;
        var p = new Painter(measure, look, now)
        {
            State = state, Shown = how.Shown, Ease = how.Ease, Held = how.Held, Hold = how.Hold,
            Opened = how.Opened, Fresh = how.Fresh, Due = how.Due, Over = how.Over, Emails = Emails(groups),
            Endings = how.Endings, Cores = how.Cores, Opening = how.Opening,
        };
        var scene = p.Scene;
        how.Ease.To("under", 1);
        if (!how.Shown.Settings) // they come back folded
            foreach (var key in how.Ease.Ways.Keys.Where(k => k.StartsWith("more ", StringComparison.Ordinal) || k.StartsWith("sure ", StringComparison.Ordinal)).ToList())
                how.Ease.Ways.Remove(key);
        if (state.Welcome) // it has the panel to itself, but for the settings
        {
            scene.Height = p.Asked(clis, "clis", Edge, 0, List);
            if (choose != null && !how.Shown.Settings) scene.Height = p.Choices(choose, Edge, scene.Height, List);
            if (how.Shown.Settings) scene.Height = p.InsteadOfAgents(Edge, scene.Height + 7, List);
            return scene;
        }
        if (!state.Strips)
        {
            var top = p.Asked(clis, "clis", Edge, 0, List);
            top = p.Asked(under, "last", Edge, p.Asked(over, "ask", Edge, top, List), List);
            scene.Height = groups.Count > 0 ? p.Accounts(groups, Edge, top) : top + (clis != null ? 0 : 40);
            if (how.Shown.Settings) scene.Height = p.InsteadOfAgents(Edge, scene.Height + 7, List);
            else if (view == null && !state.Welcome) scene.Height = p.Sessions(state.Windows, Edge, scene.Height);
            const string empty = "No accounts yet. Add one from the menu.";
            if (groups.Count == 0 && clis == null)
            {
                p.Text(Edge + 1, top + 20, empty, 13, look["muted"], room: List);
                p.Scene.Reads.Add(new(Edge, top, List, 30, empty));
            }
            return scene;
        }
        var at = how.At is { Count: > 0 } ? how.At : Places(groups, new Dictionary<string, int>());
        scene.Height = p.Windows(view ?? new(), Edge, 0, List, y => p.Asked(over, "ask", Edge, p.Asked(clis, "clis", Edge, p.Strip(groups, Edge, y, List, at), List), List), under);
        return scene;
    }

    static Dictionary<int, string> Emails(IReadOnlyList<PanelGroup> groups)
    {
        var emails = new Dictionary<int, string>();
        foreach (var g in groups.Where(g => g.Cli == "claude"))
            foreach (var a in g.Accounts) emails[a.Number] = a.From.StartsWith('@') ? a.Name + a.From : a.From.Trim();
        return emails;
    }

    public Scene Header(PanelState state, Look look, double now)
    {
        var p = new Painter(measure, look, now);
        if (state.Problem is { } problem) return p.ProblemHead(problem);
        if (!state.Strips)
        {
            p.Text(Edge + 1, 23, "Shiftbar", 14, look["text"], Heft.Bold);
            p.Text(Edge + 1, 42, state.Headline ?? "", 11.7, look["muted"], room: Wide - 2 * Edge - 1);
            p.Scene.Reads.Add(new(Edge, 8, List, 40, Shiftbar.Fly.Spoken.Join("Shiftbar", state.Headline), Heading: true));
        }
        p.Scene.Height = state.Strips ? Head : Title;
        return p.Scene;
    }

    /// The actions, out of the way at the left; beside them how the accounts are, or for ten minutes what an agent's command
    /// failed at. At the right the setup's button, while there is one.
    public Scene Footer(PanelState state, Look look, double now, bool pinned, bool settings, bool onTop = false, bool anew = false, Hint hint = Hint.None)
    {
        var asks = state.Setup?.Now;
        var p = new Painter(measure, look, now);
        var scene = p.Scene;
        if (state.Problem != null) return p.ProblemFoot();
        double x = Edge, y = Foot / 2;
        foreach (var (what, symbol) in new[] { ("refresh", "arrow.clockwise"), ("settings", "gearshape"), ("pin", pinned ? "pin.fill" : "pin"), ("close", "xmark"), ("plus", "plus") })
        {
            if (what == "close" && !pinned) continue; // a click elsewhere closes it
            var lit = what == "settings" && settings;
            if (lit) scene.Ops.Add(new RectOp(x + 1.5, y - 11.5, 25, 23, 6, look["text"]));
            scene.Ops.Add(new IconOp(x + 14, what == "pin" && onTop ? y + 2 : y, 13, symbol, look[lit ? "back" : "muted"]));
            if (what == "pin" && onTop) scene.Ops.Add(new RectOp(x + 8, y - 8, 12, 1.5, 0.75, look["muted"], null)); // it lies against the ceiling
            if (what == "settings" && state.Newer != null) // a new version is out: a dot, ringed so that it shows on the lit gear too
            {
                scene.Ops.Add(new RectOp(x + 17.5, y - 13.5, 11, 11, 5.5, look["back"]));
                scene.Ops.Add(new RectOp(x + 19.5, y - 11.5, 7, 7, 3.5, look["text"]));
            }
            scene.Hits.Add(new(x, y - 14, 28, 28, what, null));
            var name = what switch
            {
                "refresh" => Shiftbar.Fly.Spoken.Refresh(state.Refreshing ? "" : state.Listed > 0
                    ? "updated " + DateTimeOffset.FromUnixTimeMilliseconds((long)(state.Listed * 1000)).ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) : ""),
                "settings" => state.Newer != null ? "Settings, a new version is out" : "Settings", "pin" => !pinned || anew ? "Keep on top" : onTop ? "Pin to desktop" : "Unpin and hide",
                "close" => "Hide", _ => "Add an account or a computer",
            };
            scene.Told[(what, null)] = new(name);
            x += 30;
        }
        var edge = Wide - Edge;
        if (asks?.Foot is { } foot)
        {
            var wide = Math.Max(48, measure(foot.Text, 12, Heft.Bold) + 22);
            scene.Ops.Add(new RectOp(edge - wide, y - 13, wide, 26, 6, look[foot.Primary ? "text" : "still"]));
            p.Text(edge - wide / 2 - measure(foot.Text, 12, Heft.Bold) / 2, Middle(y, 12), foot.Text, 12, look[foot.Primary ? "back" : "text"], Heft.Bold);
            scene.Hits.Add(new(edge - wide, y - 13, wide, 26, "setup", foot.Do));
            edge -= wide + 10;
        }
        if (asks != null) hint = Hint.None;
        if (hint == Hint.Asks)
        {
            edge = p.Button(edge, y, Fly.SettingsList.Names.Keep, false, "keepplace", null) - 10;
            scene.Told[("keepplace", null)] = new(Fly.SettingsList.Names.Keep);
        }
        scene.Height = Foot;
        var before = scene.Ops.Count;
        if (!string.IsNullOrEmpty(asks?.Says)) p.Text(x + 16, y + 4, asks.Says, 12, look["muted"], room: edge - x - 16);
        else if (hint != Hint.None) p.Text(x + 16, y + 4, hint == Hint.Asks ? Fly.SettingsList.Names.WentUp : Fly.SettingsList.Names.Stays, 12, look["ok"], Heft.Bold, edge - x - 16);
        else if (state.View is { } view) FootSays(p, state, view.Last, look, now, x + 16, y + 4, edge);
        var says = string.Join(" ", scene.Ops.Skip(before).OfType<TextOp>().Select(t => t.Text));
        if (says.Length > 0) scene.Reads.Add(new(x + 16, y - 9, Math.Max(0, edge - x - 16), 18, says));
        return scene;
    }

    void FootSays(Painter p, PanelState state, PanelLast? last, Look look, double now, double x, double baseline, double right)
    {
        var (says, colour) = (state.Headline ?? "", "muted");
        var ago = now - (last?.At ?? 0);
        if (last is { Ok: false } && ago < 600)
        {
            var (what, how) = Py.LastPart(last.Text, " · ");
            x += p.Text(x, baseline, what.Length > 0 ? how : "failed", 12, look["bad"], Heft.Bold) + 8;
            if (!string.IsNullOrEmpty(last.Window)) x += p.Text(x, baseline, last.Window, 12, look.Cli(last.Cli), room: right - x) + 8;
            (says, colour) = ((what.Length > 0 ? what : last.Text) + (ago >= 60 ? $" · {Plan.Age(ago)} ago" : ""), "soft");
        }
        while (measure(says, 12) > right - x && says.Contains(" · ", StringComparison.Ordinal)) says = Py.LastPart(says, " · ").Before; // what has no room goes whole
        if (colour == "muted" || right - x >= 100 || measure(says, 12) <= right - x) p.Text(x, baseline, says, 12, look[colour], room: right - x);
    }

    /// Where each account's tile lies in its app's row, how wide it is and, for the one that is told in full, that width again.
    /// `told`: that one's number, for each app where it is not the account in use, which stands first.
    public IReadOnlyDictionary<Whose, Place> Places(IReadOnlyList<PanelGroup> groups, IReadOnlyDictionary<string, int> told)
    {
        var places = new Dictionary<Whose, Place>();
        foreach (var g in groups.Where(g => g.Accounts.Count > 0))
        {
            var one = (told.TryGetValue(g.Cli, out var number) ? g.Accounts.FirstOrDefault(a => a.Number == number) : null) ?? g.Accounts[0];
            var whole = measure(one.Name + one.From, 13);
            var left = 0.0;
            foreach (var m in one.Meters) left = Math.Max(left, measure(m.Left, 12));
            var needs = 92 + whole + 10 + left + 12;
            if (!one.Active) needs += measure("Switch", 12, Heft.Bold) + 20;
            var (others, x, tile) = (g.Accounts.Count - 1, 0.0, 0.0);
            // Many tiles draw together; a few stay wide enough to be read.
            if (others > 0) tile = Math.Min(Tile, Math.Max(Math.Min(24, Math.Max(10, 150 / others - 4)), Math.Floor((List - needs) / others) - 4));
            foreach (var a in g.Accounts)
            {
                var wide = ReferenceEquals(a, one) ? List - others * (tile + 4) : tile;
                places[new(g.Cli, a.Number)] = new(x, wide, ReferenceEquals(a, one) ? wide : 0);
                x += wide + 4;
            }
        }
        return places;
    }

    public IReadOnlyDictionary<string, Leg> Trips(PanelView view, double now)
    {
        var trips = new Dictionary<string, Leg>();
        foreach (var b in Plan.Of(view, now))
            if (b.Machine is { } m)
                foreach (var line in b.Lines)
                    if (Plan.TripOf(line, b.Home || !m.Up) is { } leg) trips[line.Key] = leg;
        return trips;
    }

    public IReadOnlyDictionary<string, WorkLine> Out(PanelView view, double now)
    {
        var how = Trips(view, now);
        var away = new Dictionary<string, WorkLine>();
        foreach (var b in Plan.Of(view, now))
            if (b.Machine != null)
                foreach (var line in b.Lines)
                    if (how.TryGetValue(line.Key, out var leg) && leg is Leg.There or Leg.Returning) away[line.Key] = line;
        return away;
    }
}
