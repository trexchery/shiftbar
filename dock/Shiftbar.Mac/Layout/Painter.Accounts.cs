using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// The accounts: in full bars, or each app's in one row of tiles.
internal sealed partial class Painter
{
    static string Used(double pct) => pct >= 95 ? "bad" : pct >= Tones.WarnPct ? "warn" : "ok";
    Tint Fill(PanelAccount a, double pct, bool strong) => c[a.Disabled ? "still" : Used(pct) + (strong ? "1" : "0")];
    static string Window(string kind) => kind == "wk" ? "week" : kind == "mo" ? "month" : kind;
    static string Full(PanelAccount a) => a.Name + a.From;

    /// The whole of it, always: in smaller letters, or on two lines, where one has no room.
    void Address(PanelAccount a, double x, double baseline, double size, string colour, Heft bold, double room, double below = 0)
    {
        if (below != 0)
        {
            Shrink(x, baseline, a.Name, size, c[colour], bold, room);
            Shrink(x, baseline + below, a.From.Trim(), size, c[colour], bold, room);
        }
        else Shrink(x, baseline, Full(a), size, c[colour], bold, room);
    }

    /// A reading of a meter, which eases into a new one.
    double Reading(string cli, PanelAccount a, int meter, double pct) => Ease.Rich ? Ease.To($"fill {cli} {a.Number} {meter}", pct, 0.42) : pct;

    int _row;

    /// One account: a bar as full as the limit closest to running out. In use it is tall and in full colour.
    double Account(string cli, PanelAccount a, double x, double y, double w)
    {
        var (strong, pct) = (a.Active, -1.0);
        foreach (var m in a.Meters) pct = Math.Max(pct, m.Pct ?? -1);
        var (figure, off) = (pct < 0 ? "–" : Py.F0(pct) + "%", a.Disabled);
        var ink = off || pct < 0 || a.Stale ? "muted" : "text";
        var (whole, right) = (Full(a), x + w - 12);
        var nx = x + (strong ? 24 + Math.Max(Wides(figure, 27, Heft.Heavy), Wides("88%", 27, Heft.Heavy)) : 24 + Wides("100%", 15, Heft.Heavy));
        var wide = Wides(whole, strong ? 14 : 13, strong ? Heft.Bold : Heft.Plain);
        var wrong = !strong && (a.Disabled || a.Stale || a.Odd) && a.Under.Count > 0; // told whatever else gives way
        var two = wide * 0.92 > right - nx || wrong && wide * 0.94 + 10 + Wides(a.Under[^1], 12) > right - nx;
        double h = strong ? two ? 78 : 62 : two ? 48 : 32;
        var shown = pct > 0 ? Reading(cli, a, -1, pct) : pct;
        if (Opening is { } ms) shown *= Arrive.Sweep(ms, _row);
        _row++;
        Bar(x, y, w, h, [new(x, y, pct > 0 ? Math.Max(3, w * Math.Min(100, shown) / 100) : 0, h, Fill(a, pct, a.Active))], c["trough"]);
        var whose = new Whose(cli, a.Number);
        var what = a.Active || whose == Shown.Account ? "unfold" : "account";
        Click(x, y, w, h, what, whose);
        Tell(what, whose, new($"{Titles[cli]}: {Said(a)}", Open: what == "unfold" ? whose == Shown.Account : null));
        Text(x + 12, Middle(y + h / 2, strong ? 27 : 15), figure, strong ? 27 : 15, c[ink], Heft.Heavy);
        if (strong)
        {
            Address(a, nx, y + (two ? 24 : 27), 14, off ? "muted" : "text", Heft.Bold, right - nx, two ? 17 : 0);
            List<string> until = [];
            if (whose == Shown.Account)
                foreach (var m in a.Meters)
                    if (!string.IsNullOrEmpty(m.Until)) until.Add($"{Window(m.Kind)} resets {m.Until}".Trim());
            List<string> says = [];
            if (until.Count > 0)
            {
                var times = string.Join(" · ", until);
                says = [string.IsNullOrEmpty(a.Hot) ? times : a.Hot + " · " + times, times];
            }
            var under = says.Concat(a.Under).FirstOrDefault(u => Wides(u, 12) <= right - nx) ?? "";
            var hot = a.Hot ?? ""; // a model's own limit about to stop it: the warning in the line
            if (hot.Length > 0 && under.IndexOf(hot, StringComparison.Ordinal) is >= 0 and var at)
            {
                nx += Text(nx, y + h - 17, under[..at], 12, c["on_fill"]);
                nx += Text(nx, y + h - 17, hot, 12, c["hot"]);
                under = under[(at + hot.Length)..];
            }
            Text(nx, y + h - 17, under, 12, c["on_fill"]);
            return y + h;
        }
        var baseline = Middle(y + (two ? 16 : h / 2), 13);
        // The whole address comes first; beside it what there is room for.
        var full = Wides(two ? a.From.Trim() : whole, 13) * (two ? 1 : 0.94);
        var beside = a.Under.FirstOrDefault(u => nx + full + 10 + Wides(u, 12) <= right) ?? (wrong && !two ? a.Under[^1] : "");
        if (two) Text(right - Wides(beside, 12), baseline + 17, beside, 12, c[off ? "muted" : "soft"]);
        else if (beside.Length > 0)
        {
            var taken = Wides(beside, 12);
            Text(right - taken, baseline, beside, 12, c[off ? "muted" : beside == a.Hot ? "hot" : "soft"]);
            right -= taken + 10;
        }
        Address(a, nx, baseline, 13, off ? "muted" : "soft", Heft.Plain, right - nx, two ? 17 : 0);
        return y + h;
    }

    /// Where the agents are not shown: a bar for every account, under its app's name.
    public double Accounts(IReadOnlyList<PanelGroup> groups, double x, double y)
    {
        foreach (var g in groups)
        {
            for (var i = 0; i < g.Accounts.Count; i++)
            {
                var a = g.Accounts[i];
                using (var p = Part($"a{g.Cli}{a.Number}", null, y, edge: i == 0 ? 30 : 6))
                {
                    if (i == 0)
                    {
                        Hear(x, y, List, 24, Titles[g.Cli]);
                        Text(x + 1, y + 16, Titles[g.Cli], 14, c[g.Cli], Heft.Bold);
                        y += 24;
                    }
                    y = p.End = Account(g.Cli, a, x, y, List);
                }
                y = Actions(g.Cli, a, x, y + 5, List, 5);
            }
            y += 9;
        }
        return y - 9;
    }

    /// Every account, a row for each app: the one that is told in full, with both its limits, and each other one a tile whose two
    /// columns show the same. `at`: where each is just now (`Places`; between two of them while it moves).
    public double Strip(IReadOnlyList<PanelGroup> groups, double x, double y, double w, IReadOnlyDictionary<Whose, Place> at)
    {
        var opens = groups.Select(g => g.Accounts.Sum(a => HowOpen(g.Cli, a))).ToList();
        var most = opens.DefaultIfEmpty().Max();
        for (var j = 0; j < groups.Count; j++)
        {
            var (g, part_) = (groups[j], Math.Min(1, opens[j]));
            y += Math.Round((Rim + Off - 4) * part_);
            var (top, begun, card) = (y, s.Ops.Count, 0);
            PanelAccount told = g.Accounts[0];
            PanelAccount? held = null;
            foreach (var a in g.Accounts)
            {
                if (at[new(g.Cli, a.Number)].Full > at[new(g.Cli, told.Number)].Full) told = a;
                if (held == null && new Whose(g.Cli, a.Number) == Held) held = a;
            }
            using (Part("a" + g.Cli, null, y, TileTall, edge: TileTall / 2 - Deck.EdgeTall / 2))
            {
                if (part_ > 0) { card = s.Ops.Count; Rect(0, 0, 0, 0, 0, null); }
                foreach (var a in g.Accounts.OrderBy(a => ReferenceEquals(a, held)))
                {
                    var (dx, wide, full) = at[new(g.Cli, a.Number)];
                    if (ReferenceEquals(a, held)) Rect(x + dx - 3, y, wide + 6, TileTall, 11, c["back"]); // over the others
                    var part = g.Accounts.Count == 1 ? 1 : Math.Min(1, Math.Max(0, (wide - Tile) / 150));
                    var from = s.Ops.Count;
                    AccountTile(g.Cli, a, x + dx, y, wide, full != 0 ? full : wide, part, ReferenceEquals(a, told));
                    if (part_ > 0 && !ReferenceEquals(a, told)) Back(from, "trough", part_, 0.5);
                }
            }
            y += TileTall + 4;
            foreach (var a in g.Accounts) y = Actions(g.Cli, a, x, y, w, 4);
            // The account and what can be done with it stand on one card; the other accounts step back while it is open.
            if (part_ > 0)
                s.Ops[card] = new RectOp(x - Rim + 0.5, top - Rim + 0.5, w + 2 * Rim - 1, Math.Max(0, y - Off * part_ - top + Rim - 1), 14, c["back"].Mix(c["trough"], 1 - part_), c["back"].Mix(c["line"], 1 - part_));
            if (most > part_) Back(begun, "back", most - part_);
        }
        return groups.Count > 0 ? y + 5 : y;
    }

    /// How far the card around an open account reaches past what is on it, and how far others stay from the card.
    const double Rim = 6, Off = 8;

    /// How far an account is unfolded, 0 to 1.
    double HowOpen(string cli, PanelAccount a)
    {
        var (key, open) = ($"account {cli} {a.Number}", Shown.Account == new Whose(cli, a.Number));
        return open || Ease.Ways.ContainsKey(key) ? Ease.To(key, open ? 1 : 0, Ease.Unfolding, first: 0) : 0;
    }

    /// What was drawn from there on steps back.
    void Back(int begun, string ground, double part, double most = 0.32)
    {
        for (var i = begun; i < s.Ops.Count; i++) s.Ops[i] = s.Ops[i].Pale(c[ground], 1 - most * part);
    }

    /// `part`: 0 a tile, 1 told in full; between them the columns empty as the lanes fill. `full`: how wide it is, told.
    void AccountTile(string cli, PanelAccount a, double x, double y, double w, double full, double part, bool told)
    {
        var (n, h, off) = (a.Meters.Count, TileTall, a.Disabled);
        List<Part> parts = [];
        var idle = off || a.Wrong ? 1 - part : 0; // one that cannot be used is no more than an outline, struck through
        var ground = c["back"].Mix(c["trough"], idle);
        var plain = !a.Wrong && a.Meters.Any(m => m.Pct != null);
        if (part < 0.45 && plain)
        {
            double fade = 1 - part / 0.45, each = Math.Max(1, (w - 6 - 2 * (n - 1)) / n), high = h - 6;
            for (var i = 0; i < n; i++)
            {
                if (a.Meters[i].Pct is not { } used) continue;
                double pct = Math.Min(100, Reading(cli, a, i, used)), left = x + 3 + i * (each + 2);
                var top = y + 3 + Math.Min(high - 3, high * (1 - pct / 100));
                if (off)
                {
                    parts.Add(new(left, top, each, 2, c["muted"].Mix(ground, fade * 0.5)));
                    continue;
                }
                var fill = a.Active || pct < 95 ? LaneFill(a, pct) : Fill(a, pct, false);
                parts.Add(new(left, top, each, y + 3 + high - top, fill.Mix(c["trough"], fade), 3));
                parts.Add(new(left, top, each, 2, c[Used(pct)].Mix(c["trough"], fade)));
            }
        }
        double lane = h / Math.Max(2, n), filled = Math.Max(0, (part - 0.1) / 0.9);
        for (var i = 0; i < n; i++)
        {
            var row = i + LowLane(a);
            if (a.Meters[i].Pct is { } used and not 0 && Reading(cli, a, i, used) is var pct && filled != 0)
                parts.Add(new(x, y + row * lane + (row != 0 ? 0.5 : 0), Math.Max(3, w * Math.Min(100, pct) / 100 * filled), lane - 0.5, LaneFill(a, used).Mix(c["trough"], filled)));
        }
        Bar(x, y, w, h, parts, ground);
        // Just switched to: its app's colour washes over it once.
        if (Ease.Rich)
        {
            var key = $"wash {cli} {a.Number}";
            Ease.Curves[key] = Shiftbar.Motion.Enter;
            var washed = Ease.To(key, a.Active ? 1 : 0, a.Active ? 0.52 : 0.001);
            if (a.Active && washed < 1) s.Ops.Add(new WashOp(x, y, w * Math.Min(1, 0.25 + washed), h, 9, c[cli], 0.5 * (1 - washed)));
        }
        if (idle != 0)
        {
            s.Ops.Add(new DashOp(x, y, w, h, 9, c["faint"].Mix(c["back"], idle)));
            if (off && plain && part < 0.45) s.Ops.Add(new LineOp(x + 8, y + h - 13, x + w - 8, y + 8, 1.5, c["muted"].Mix(ground, 1 - part / 0.45)));
        }
        var its = new Whose(cli, a.Number);
        Click(x, y, w + 4, h, told ? "unfold" : "tile", its);
        Tell(told ? "unfold" : "tile", its, new(told ? $"{Titles[cli]}: {Said(a)}" : Said(a), Open: told ? Shown.Account == its : null));
        if (part < 0.45 && !plain)
        {
            var (mark, ink) = a.Wrong ? ("!", "hot") : ("–", "muted");
            Text(x + (w - Wides(mark, 15, Heft.Bold)) / 2, Middle(y + h / 2, 15), mark, 15, c[ink].Mix(c["trough"], 1 - part / 0.45), Heft.Bold);
        }
        if (a.Active && !told) Rect(x + 0.75, y + 0.75, Math.Max(0, w - 1.5), h - 1.5, 8.25, null, c["text"]);
        var seen = Math.Max(0, (filled - 0.55) / 0.45);
        if (seen <= 0) return;
        var before = s.Ops.Count;
        Lanes(cli, a, x, y, full, told, Math.Min(1, seen));
        // What the tile has not reached yet is not there.
        for (var i = s.Ops.Count - 1; i >= before; i--)
            if (s.Ops[i] is TextOp t && t.X + Wides(t.Text, t.Size, t.Bold) > x + w) s.Ops.RemoveAt(i);
    }

    /// An app with one limit has it where every other one has that limit: the week below (1), five hours above (0).
    static int LowLane(PanelAccount a) => a.Meters.Count == 1 && a.Meters[0].Kind != "5h" ? 1 : 0;

    /// Red says it is used up; of one at rest it need not shout.
    Tint LaneFill(PanelAccount a, double pct) => a.Active || a.Disabled ? Fill(a, pct, true) : Fill(a, pct, true).Mix(Fill(a, pct, false), 0.5);

    /// Its figures first, one for each limit; then whose it is and when they start anew. `seen`: how far its words have come.
    void Lanes(string cli, PanelAccount a, double x, double y, double w, bool told, double seen)
    {
        Tint Ink(string name) => c[name].Mix(c["trough"], seen);
        var (n, h, off, right, tx) = (a.Meters.Count, TileTall, a.Disabled, x + w - 12, x + 92);
        double first = y + 15.5, second = y + 32.5;
        var low = LowLane(a) == 1;
        for (var i = 0; i < Math.Min(2, n); i++)
        {
            var m = a.Meters[i];
            var baseline = i == 0 && !low ? first : second;
            var figure = m.Pct is { } pct ? Py.F0(pct) + "%" : "–";
            var (size, ink) = (m.Pct is null or < 99.5 ? 14 : 12.5, off || m.Pct == null ? "muted" : "text");
            // A new reading rolls in, up when it has grown.
            if (Ease.Rich && Ease.Roll($"figure {cli} {a.Number} {i}", figure, 0.32) is var (was, part))
            {
                var up = (m.Pct ?? 0) >= (double.TryParse(was.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture, out var b) ? b : 0) ? 1 : -1;
                Text(x + 12, baseline - 9 * part * up, was, size, c[ink].Mix(c["trough"], seen * (1 - part)), Heft.Heavy);
                Text(x + 12, baseline + 9 * (1 - part) * up, figure, size, c[ink].Mix(c["trough"], seen * part), Heft.Heavy);
            }
            else Text(x + 12, baseline, figure, size, Ink(ink), Heft.Heavy);
            Text(x + 57, baseline, Window(m.Kind), 12, Ink(off ? "muted" : "soft"));
        }
        var name = Wides(Titles[cli], 13, Heft.Bold);
        Text(tx, first, Titles[cli], 13, Ink("text"), Heft.Bold);
        var whole = Full(a);
        // In words, or, where a line has no room for them, all as the time alone.
        var brief = new string[n];
        var said = new string[n];
        var open = Shown.Account == new Whose(cli, a.Number);
        for (var i = 0; i < n; i++)
        {
            var m = a.Meters[i];
            brief[i] = m.Left == "ready" ? "" : m.Left;
            said[i] = brief[i].Length == 0 ? "" : (m.Pct >= 99.5 ? "back in " : "resets in ") + brief[i];
            if (!open) continue; // the time itself, once its person has asked for more
            brief[i] = m.Until ?? "";
            said[i] = brief[i].Length == 0 ? "" : "resets " + brief[i];
        }
        double last = right, address = Wides(whole, 13);
        var whose = new Whose(cli, a.Number);
        if (told && !a.Active)
        {
            var button = Wides("Switch", 12, Heft.Bold) + 16;
            double left = x + w - button - 8, top = y + (h - 26) / 2;
            var quiet = off || a.Wrong; // to one that cannot be used now it is there, but does not invite
            Rect(left, top, button, 26, 5, quiet ? null : Ink("text"), quiet ? Ink("faint") : null);
            Text(left + 8, Middle(y + h / 2, 12), "Switch", 12, Ink(quiet ? "soft" : "back"), Heft.Bold);
            Click(left, top, button, 26, "account", whose);
            Tell("account", whose, new($"Switch: {a.Email}"));
            last = left - 7;
        }
        var room = last - tx - 10;
        // What is out of the ordinary: all of it, or the most telling part.
        var meta = !string.IsNullOrEmpty(a.Meta) ? a.Meta : a.Hot ?? "";
        var pieces = meta.Split(" · ");
        string[] says = [meta, .. pieces[1..], pieces[0]];
        var least = 0.0;
        if (meta.Length > 0)
        {
            least = double.MaxValue;
            foreach (var t in says) least = Math.Min(least, Wides(t, 12));
            least += 9;
        }
        bool Fits(string[] t) => t.Length > 0 && Wides(t[0], 12) <= room - (low ? address : least + name) && (n == 1 || Wides(t[1], 12) <= room - address);
        var some = brief;
        if (!open) some = [.. brief.Select(t => t.Length == 0 ? "" : "in " + t)];
        var rest = Fits(said) ? said : a.Active && Fits(some) ? some : brief;
        var edge = last;
        if (rest.Length > 0 && rest[0].Length > 0)
        {
            var wide = Wides(rest[0], 12);
            Text(last - wide, low ? second : first, rest[0], 12, Ink(off ? "muted" : "on_fill"));
            edge = last - wide - 10;
        }
        var extra = says.FirstOrDefault(t => Wides(t, 12) <= (low ? last : edge) - tx - name - 9) ?? "";
        var used = Text(tx + name + 9, first, extra, 12, Ink(off ? "muted" : "hot"));
        if (open && extra.Length > 0 && extra == a.Hot && !string.IsNullOrEmpty(a.HotUntil))
        {
            var when = $"resets {a.HotUntil}";
            if (tx + name + 9 + used + 5 + Wides(when, 12) <= (low ? last : edge)) used += 5 + Text(tx + name + 9 + used + 5, first, when, 12, Ink("soft"));
        }
        // What it is paid with, once it is open.
        if (open && a.Plan is { } plan && tx + name + 9 + (used > 0 ? used + 9 : 0) is var next && next + Wides(plan, 12) <= (low ? last : edge)) Text(next, first, plan, 12, Ink("muted"));
        if (!low)
        {
            edge = last;
            // The address comes before the time.
            if (n > 1 && rest[1].Length > 0 && (a.Active || address * 0.94 + 10 + Wides(rest[1], 12) <= last - tx))
            {
                var wide = Wides(rest[1], 12);
                Text(last - wide, second, rest[1], 12, Ink(off ? "muted" : "on_fill"));
                edge = last - wide - 10;
            }
        }
        Shrink(tx, second, whole, 13, Ink(off ? "muted" : "text"), Heft.Plain, edge - tx);
    }
}
