using Shiftbar.Runs;
using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// Lays the panel out into one scene: what every part of it is drawn with. `measure`: how wide a text is.
internal sealed partial class Painter(Measure measure, Look look, double now)
{
    readonly Scene s = new();
    readonly Look c = look;
    public Scene Scene => s;

    public PanelState State { get; init; } = new();
    /// What the person unfolded, and what of it is on its way.
    public Shown Shown { get; init; } = new();
    public Ease Ease { get; init; } = new(still: true);
    /// What is in the hand: an account's tile, or a CLI in the settings' strip.
    public Whose? Held { get; init; }
    public Hold? Hold { get; init; }
    public IReadOnlySet<string> Opened { get; init; } = new HashSet<string>();
    /// Windows whose workers have just come to another computer; and those still flying there.
    public IReadOnlySet<string> Fresh { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> Due { get; init; } = new HashSet<string>();
    /// Whose each Claude account is, for a window that is stopped at its limit.
    public IReadOnlyDictionary<int, string> Emails { get; init; } = new Dictionary<int, string>();

    /// How far the pointer's light has come up on each window.
    public IReadOnlyDictionary<string, double> Over { get; init; } = new Dictionary<string, double>();

    public Endings? Endings { get; init; }
    public CoreFades? Cores { get; init; }
    /// How long ago the panel opened, in ms, while it is still opening.
    public double? Opening { get; init; }

    void Tell(string what, object? about, Told told) => s.Told[(what, about)] = told;

    /// Words that are only drawn, for a screen reader.
    void Hear(double x, double y, double w, double h, string words, bool heading = false, string? asks = null)
    {
        if (words.Length > 0) s.Reads.Add(new(x, y, w, h, words, heading, asks));
    }

    double Wides(string text, double size, Heft bold = Heft.Plain) => measure(text, size, bold);

    /// Draws a text, cut to `room` with "…", and gives its width.
    public double Text(double x, double baseline, string text, double size, Tint colour, Heft bold = Heft.Plain, double? room = null)
    {
        var width = Wides(text, size, bold);
        if (width > room)
        {
            while (text.Length > 0 && width > room)
            {
                text = Py.Less(text).TrimEnd();
                width = Wides(text + "…", size, bold);
            }
            text = text.Length > 0 ? text + "…" : "";
            if (text.Length == 0) width = 0;
        }
        if (text.Length > 0) s.Ops.Add(new TextOp(x, baseline, text, size, bold, colour));
        return width;
    }

    /// A text shown whole: in smaller letters where it would not fit.
    void Shrink(double x, double baseline, string text, double size, Tint colour, Heft bold, double room)
    {
        var width = Wides(text, size, bold);
        size = width <= room ? size : size * room / width;
        while (size > 4 && Wides(text, size, bold) > room + 0.5) size -= 0.2; // small letters stand further apart
        Text(x, baseline, text, size, colour, bold);
    }

    void Rect(double x, double y, double w, double h, double r, Tint? fill, Tint? line = null) => s.Ops.Add(new RectOp(x, y, w, h, r, fill, line));
    void Click(double x, double y, double w, double h, string what, object? about) => s.Hits.Add(new(x, y, w, h, what, about));

    void Bar(double x, double y, double w, double h, IReadOnlyList<Part> parts, Tint ground) =>
        s.Ops.Add(new BarOp(x, y, w, h, 9, ground, c["edge"] != c["card"] ? c["edge"] : null, [.. parts.Where(p => p.W > 0)]));
    void Bar(double x, double y, double w, double h, string ground = "card") => Bar(x, y, w, h, [], c[ground]);

    void Icon(double x, double y, double size, string name, string colour = "text")
    {
        if (name == "computer") // the system's own is filled in where it has one colour
        {
            var (w, h) = (size * 1.15, size * 0.78);
            Rect(x - w / 2, y - h / 2 - 1.5, w, h, 2, null, c[colour]);
            s.Ops.Add(new LineOp(x - w / 5, y + h / 2 + 1.5, x + w / 5, y + h / 2 + 1.5, 1.5, c[colour]));
        }
        else s.Ops.Add(new IconOp(x, y, size, name, c[colour]));
    }

    /// A switch around the middle (x, y); its knob glides.
    void Switch(string key, bool on, double x, double y, bool small = false)
    {
        var (w, h, r, kw, kh, kr) = small ? (36.0, 18.0, 6.0, 15.0, 12.0, 3.5) : (46, 22, 7, 20, 16, 4.5);
        var at = Ease.To("knob " + key, on ? 1 : 0, 0.16);
        Tint ground = c["switch"].Mix(c["still"], at), knob = c["knob"].Mix(c["rest"], at);
        Rect(x - w / 2, y - h / 2, w, h, r, ground);
        Rect(x - w / 2 + 3 + (w - kw - 6) * at, y - kh / 2, kw, kh, kr, small ? knob.Mix(ground, 0.8) : knob);
    }

    /// A button that ends at `right`, around the middle `y`; gives where it begins.
    public double Button(double right, double y, string says, bool bright, string what, object? about, string? fill = null, string? ink = null)
    {
        var wide = Math.Max(48, Wides(says, 12, Heft.Bold) + 22);
        Rect(right - wide, y - 13, wide, 26, 6, c[fill ?? (bright ? "text" : "still")]);
        Text(right - wide / 2 - Wides(says, 12, Heft.Bold) / 2, Middle(y, 12), says, 12, c[ink ?? (bright ? "back" : "text")], Heft.Bold);
        Click(right - wide, y - 13, wide, 26, what, about);
        return right - wide;
    }

    /// The text in lines of whole words.
    List<string> Lines(string text, double size, double room, int most = 9)
    {
        List<string> lines = [""];
        foreach (var word in Py.Words(text))
        {
            if (lines[^1].Length > 0 && lines.Count < most && Wides($"{lines[^1]} {word}", size) > room) lines.Add("");
            lines[^1] = $"{lines[^1]} {word}".Trim();
        }
        return lines;
    }

    /// One piece of the list, from here until it is disposed of; how tall it is may be said by `End` once that is known.
    Piecing Part(string key, PanelWindow? window, double y, double tall = 0, bool heads = false, double edge = 3, string? @is = null) =>
        new(s, key, window == null ? null : KeyOf(window), y, heads, @is) { End = y + tall, Edge = edge };

    sealed class Piecing(Scene s, string key, string? window, double y, bool heads, string? @is) : IDisposable
    {
        readonly int _first = s.Ops.Count;
        public double Y => y;
        public double End { get; set; }
        public double Edge { get; set; }

        public void Dispose()
        {
            s.Parts.Add(new(key, window, y, _first, s.Ops.Count));
            s.Pieces[key] = new(End - y, heads, Edge, @is);
        }
    }

    /// What belongs under something: `draw(y)` lays it out, in parts, and says where it ends. As much of it is there as has
    /// unfolded, and what stands below makes room.
    public double Unfolds(string key, bool open, double y, Func<double, double> draw)
    {
        if (!open && !Ease.Ways.ContainsKey(key)) return y;
        var part = Ease.To(key, open ? 1 : 0, Ease.Unfolding, first: 0);
        if (part <= 0)
        {
            if (!open) Ease.Ways.Remove(key); // folded for good
            return y;
        }
        int first = s.Parts.Count, begun = s.Ops.Count, hits = s.Hits.Count, reads = s.Reads.Count;
        var end = draw(y);
        if (part >= 1)
        {
            if (s.Parts.Count > 0) s.Ends[key] = s.Parts[^1].Key; // none: no accounts and no agent yet
            return end;
        }
        var edge = y + (end - y) * part;
        // A line that is leaving fades as it folds.
        if (key.StartsWith("stay ", StringComparison.Ordinal))
            for (var i = begun; i < s.Ops.Count; i++) s.Ops[i] = s.Ops[i].Pale(c["back"], Math.Min(1, Math.Max(0, part * 1.6 - 0.6)));
        var ops = s.Ops.GetRange(begun, s.Ops.Count - begun);
        var parts = s.Parts.GetRange(first, s.Parts.Count - first);
        s.Ops.RemoveRange(begun, ops.Count);
        s.Parts.RemoveRange(first, parts.Count);
        foreach (var p in parts)
        {
            s.Pieces.Remove(p.Key, out var piece);
            if (p.Y >= edge)
            {
                if (s.Trips.GetValueOrDefault(p.Key[1..]) is { } trip) s.Trips[p.Key[1..]] = trip with { Bar = null };
                continue;
            }
            var mine = ops.GetRange(p.First - begun, p.Last - p.First);
            var whole = p.Y + piece.Tall <= edge;
            s.Parts.Add(p with { First = s.Ops.Count, Last = s.Ops.Count + (whole ? mine.Count : 1) });
            if (whole) s.Ops.AddRange(mine);
            else s.Ops.Add(new ClipOp(0, p.Y, Wide, edge - p.Y, 0, mine));
            s.Pieces[p.Key] = piece with { Tall = Math.Min(piece.Tall, edge - p.Y) };
        }
        for (var i = s.Hits.Count - 1; i >= hits; i--)
            if (s.Hits[i].Y + s.Hits[i].H > edge) s.Hits.RemoveAt(i);
        for (var i = s.Reads.Count - 1; i >= reads; i--)
            if (s.Reads[i].Y + s.Reads[i].H > edge) s.Reads.RemoveAt(i);
        if (s.Field is { } field && !s.Pieces.ContainsKey(field.Key)) s.Field = null;
        return edge;
    }

    /// A sentence of small letters, and beside it the button that answers it.
    double Words(string key, string text, double x, double y, double room, string colour, int most = 9, (double Right, string Says, string What, object? About)? button = null)
    {
        var lines = Lines(text, 12, room, most);
        var tall = Math.Max(16 * lines.Count, button != null ? 30 : 0);
        using (Part(key, null, y, tall))
        {
            Hear(x, y, room, tall, text, asks: button != null ? key : null);
            for (var i = 0; i < lines.Count; i++) Text(x, y + (tall - 16 * lines.Count) / 2.0 + 12 + 16 * i, lines[i], 12, c[colour], room: room);
            if (button is not { } b) return y + tall;
            Button(b.Right, y + tall / 2.0, b.Says, true, b.What, b.About);
            Tell(b.What, b.About, new($"{b.Says}: {text}"));
        }
        return y + tall;
    }

    /// A question of the setup (Runs/Setup.cs) and its bars; null: none.
    public double Asked(SetupView? ask, string name, double x, double y, double w)
    {
        var rows = ask?.Rows ?? [];
        if (rows.Count == 0 && string.IsNullOrEmpty(ask?.Title)) return y;
        var first = string.IsNullOrEmpty(ask!.Title) ? 0 : 46;
        for (var i = 0; i < Math.Max(1, rows.Count); i++)
        {
            var row = rows.Count > 0 ? rows[i] : null;
            using (var p = Part(i == 0 ? name : $"{name}:{row!.Key}", null, y, edge: i > 0 || first == 0 ? 3 : first + 6))
            {
                if (i == 0 && first > 0)
                {
                    Hear(x, y, w, first, Shiftbar.Fly.Spoken.Join(ask.Title, ask.Note), heading: true, asks: name);
                    var end = x + 1 + Text(x + 1, y + 34, ask.Title, 18, c["text"], Heft.Heavy, w);
                    var wide = Math.Min(Wides(ask.Note ?? "", 12), Math.Max(1, x + w - end - 14));
                    Text(x + w - wide, y + 34, ask.Note ?? "", 12, c["muted"], room: wide + 0.5);
                    y += first;
                }
                if (row != null) y += Answer(row, x, y, w);
                p.End = y;
            }
            y += Gap;
        }
        return y - Gap + 10;
    }

    /// What the first start lets be chosen: the same lines as in the settings, its switches among them.
    public double Choices(SetupView ask, double x, double y, double w)
    {
        foreach (var row in ask.Rows)
        {
            if (row.Strip)
            {
                y = StripOf(row.Key, row.Text, [.. row.Buttons.Select(b => (b.Text, b.Primary, (string?)"setup", (object?)b.Do))], x, y - 3, w) + 3;
                continue;
            }
            if (row.Buttons.Length == 0 && row.On == null)
            {
                y = Words("?" + row.Key, row.Note ?? "", x + Slab + 14, y - 3, w - Slab - 28, "soft") + 6;
                continue;
            }
            var act = row.Buttons[0];
            if (row.On is not { } on && row.Icon != "pc")
            {
                y = Words("?" + row.Key, row.Note ?? "", x + Slab + 14, y - 3, w - Slab - 14 - 92, "soft", button: (x + w - 5, act.Text, "setup", act.Do)) + 6;
                continue;
            }
            var begun = s.Ops.Count;
            SwitchBar("s" + row.Key, x, y, w, 38, row.Text, row.Note ?? "", "setup", act.Do, row.On == true, row.On == null ? "computer" : null);
            Dimmed(row.Key, row.Dim, begun);
            y += 41;
        }
        return y + 3;
    }

    /// One bar of a question, as every window has one; gives how tall it is.
    double Answer(SetupRow row, double x, double y, double w)
    {
        string? lead = row.Lead, icon = row.Icon;
        var big = !string.IsNullOrEmpty(row.Big);
        var number = !string.IsNullOrEmpty(lead) && lead is not ("✓" or "!");
        // What it says about itself stands under its name, whole: an address is never cut off.
        var under = !big && row.Note != null && (lead == "!" || icon is "app" or "ok") ? row.Note.Split(", ") : [];
        double h = big ? 104 : number || lead == "✓" ? 48 : under.Length > 0 ? 24 + 16 * under.Length : Panel.Bar, slab = number ? 132 : Slab;
        double tx = x + slab + 14, right = x + w - 14;
        IReadOnlyList<SetupButton> buttons = row.Buttons ?? [];
        var all = 0.0;
        foreach (var b in buttons) all += Math.Max(48, Wides(b.Text, 12, Heft.Bold) + 22);
        var room = (buttons.Count > 0 ? x + w - 5 - all - 5 * buttons.Count : right) - 6 - tx;
        var text = !string.IsNullOrEmpty(row.Short) && Wides(row.Text, 14, Heft.Bold) > room ? row.Short : row.Text;
        var two = lead == "!" && under.Length == 0 && Wides(text, 14, Heft.Bold) > room;
        if (two) h = 48;
        var below = buttons.Count > 0 && under.Any(u => Wides(u, 12) > room); // no room beside the button: under it, over the whole width
        if (below) h += 16;
        var (fill, ink) = lead switch { "✓" => ("ok", "on_slab"), "!" => ("alarm", "on_alarm"), _ => number ? ("text", "back") : ("still", "soft") };
        Bar(x, y, w, h, [new(x, y, slab, h, c[fill])], c["card"]);
        if (!string.IsNullOrEmpty(lead) || icon == "app")
        {
            var says = string.IsNullOrEmpty(lead) ? "–" : lead;
            var size = number ? 25 : says == "✓" ? 22 : 17;
            Text(x + (slab - Wides(says, size, Heft.Heavy)) / 2, Middle(y + h / 2, size), says, size, c[ink], Heft.Heavy);
        }
        else Icon(x + slab / 2, y + h / 2, 14, icon switch { "ok" => "checkmark", "mac" or "pc" => "desktopcomputer", "turns" => "arrow.left.arrow.right", "net" => "network", "more" => "chevron.down", _ => "plus" }, "soft");
        Hear(x, y, w, h, Shiftbar.Fly.Spoken.Join(lead switch { "✓" => "done", "!" => "problem", var l => l }, row.Text, row.Big, row.Under, row.Note), asks: "row " + row.Key);
        foreach (var b in buttons) Tell("setup", b.Do, new($"{b.Text}: {row.Text}"));
        var end = x + w;
        for (var i = buttons.Count - 1; i >= 0; i--)
            end = Button(end - 5, y + (big ? 18 : below ? 19 : h / 2), buttons[i].Text, buttons[i].Primary, "setup", buttons[i].Do);
        if (big)
        {
            Text(tx, y + 22, text, 13, c["text"], Heft.Bold, room);
            Shrink(tx, y + 50, row.Big!, 17, c["text"], Heft.Heavy, right - tx);
            Shrink(tx, y + 82, row.Under ?? "", 12, c["muted"], Heft.Plain, right - tx);
        }
        else if (under.Length > 0)
        {
            var top = y + (below ? 10 : Math.Round((h - 18 - 16 * under.Length) / 2));
            Text(tx, top + 14, text, 13.6, c["text"], Heft.Bold, room);
            for (var i = 0; i < under.Length; i++) Shrink(tx, top + (below ? 28 : 18) + 12 + 16 * i, under[i], 12, c["muted"], Heft.Plain, below || buttons.Count == 0 ? right - tx : room);
        }
        else if (two)
        {
            var words = Py.Words(text);
            var (one, n) = ("", 0);
            while (n < words.Length && Wides($"{one} {words[n]}".Trim(), 12) <= room) one = $"{one} {words[n++]}".Trim();
            Text(tx, y + 20, one, 12, c["text"]);
            Text(tx, y + 36, string.Join(' ', words.Skip(n)), 12, c["text"], room: room);
        }
        else
        {
            var used = Text(tx, Middle(y + h / 2, 14), text, 14, c["text"], Heft.Bold, room);
            if (!string.IsNullOrEmpty(row.Note) && room - used - 14 >= 30)
            {
                var wide = Math.Min(Wides(row.Note, 12), room - used - 14);
                Text(tx + room + 6 - wide, Middle(y + h / 2, 12), row.Note, 12, c["muted"], room: wide + 0.5);
            }
        }
        return h;
    }
}
