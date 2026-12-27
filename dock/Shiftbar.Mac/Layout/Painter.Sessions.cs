using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// The open Claude Code windows under the accounts, where the agents are not shown (Flyout.cs, `AddSessions`; SessionRow.cs).
internal sealed partial class Painter
{
    /// Nothing at all when no window is open.
    public double Sessions(IReadOnlyList<ClaudeWindow> windows, double x, double y)
    {
        List<(string Id, PanelSession Row)> all = [.. windows.Where(w => w.Row != null).Select(w => (w.Session, w.Row!))];
        if (all.Count == 0) return y;
        y += 5;
        using (Part("tsessions", null, y, 26, edge: 12))
        {
            Hear(x, y, List, 26, "Sessions");
            Text(x + 1, y + 18, "Sessions", 12, c["muted"], Heft.Bold);
        }
        y += 26;
        var shown = Shown.AllSessions ? all.Count : Math.Min(all.Count, global::Shiftbar.Sessions.Shown);
        foreach (var (id, s) in all.Take(shown))
        {
            double h = s.Continue != null ? 74 : 44, tx = x + 26, left = x + List - 40;
            using (Part("s" + id, null, y, h))
            {
                Rect(x + 12, y + 13, 6, 6, 3, c[s.Peak is { } p ? Used(p) : "faint"]);
                Hear(x, y, left - x - 6, 40, Shiftbar.Fly.Spoken.Join(s.Folder, s.Meta));
                Text(tx, y + 18, s.Folder, 12, c["text"], Heft.Bold, left - 8 - tx);
                Text(tx, y + 35, s.Meta, 12, c[s.Stopped ? "warn" : "muted"], room: left - 8 - tx);
                Icon(left + 14, y + 22, 13, "terminal", "muted");
                Click(left, y + 9, 28, 26, "sessionterminal", id);
                Tell("sessionterminal", id, new(s.Terminal));
                if (s.Continue is { } go)
                {
                    var wide = Wides(go, 12, Heft.Bold) + 20;
                    Rect(tx, y + 42, wide, 26, 6, c["text"]);
                    Text(tx + 10, Middle(y + 55, 12), go, 12, c["back"], Heft.Bold);
                    Click(tx, y + 42, wide, 26, "sessioncontinue", id);
                }
            }
            y += h + 2;
        }
        if (shown == all.Count) return y;
        var more = $"+{all.Count - shown} more";
        using (Part("smore", null, y, 28))
        {
            Text(x + 12, y + 16, more, 12, c["muted"]);
            Click(x + 8, y + 3, Wides(more, 12) + 8, 20, "allsessions", null);
        }
        return y + 28;
    }
}
