using Shiftbar.Fly;

namespace Shiftbar.Mac;

/// The panel's measures, and what is known of its settings.
public static class Panel
{
    public const string Here = "here", Unplaced = "any";
    /// The margin; the panel, whatever it shows; how long, at the left of a bar.
    public const double Edge = Measures.Edge, Wide = 440, Height = Measures.Tall, Slab = Measures.Slab;
    public const double List = Wide - 2 * Edge;
    /// The space over the agents; over the accounts alone; the actions.
    public const double Head = Edge, Title = Measures.Head, Foot = Measures.Foot;
    /// An account at rest.
    public const double Tile = Measures.Tile, TileTall = Measures.TileTall;
    /// A window's short name has its own narrow column before its name.
    public const double Tag = 25;
    /// Every window is as tall as the next one, whatever it does.
    public const double Bar = Measures.Bar, Gap = Measures.Gap;

    public static readonly IReadOnlyDictionary<string, string> Titles = new Dictionary<string, string> { ["claude"] = "Claude", ["codex"] = "Codex", ["grok"] = "Grok", ["agy"] = "Antigravity" };
    /// `Titles`, in their order.
    public static readonly string[] Clis = ["claude", "codex", "grok", "agy"];

    /// The baseline of letters whose capitals stand around `y`.
    public static double Middle(double y, double size) => y + 0.355 * size;

    public static string KeyOf(PanelWindow w) => $"{w.Cli ?? "None"}:{(w.Session is { Length: > 0 } s ? s : w.Pid != 0 ? w.Pid.ToString() : w.Folder ?? "None")}:{w.Pid}";

    /// The computers a view shows: the others first, this one last, unless they were dragged elsewhere.
    public static List<PanelMachine> MachinesIn(PanelView view) => Arranged(view.Machines.OrderBy(m => m.Id == Here), m => m.Id, view.Order);

    /// The order the person has dragged things into; what was never dragged keeps the order it comes in.
    public static List<T> Arranged<T>(IEnumerable<T> items, Func<T, string> key, IReadOnlyList<string>? saved) => Arrangement.Show(items, key, saved ?? []);

    /// The accounts as they were arranged: the one in use always first in its app's row.
    public static List<PanelGroup> AccountsIn(IReadOnlyList<PanelGroup> groups, Arrangement? order) =>
        [.. Arranged(groups, g => g.Cli, order?.Apps).Select(g => g with
        {
            Accounts = [.. Arranged(g.Accounts.OrderBy(a => a.Number), a => $"{g.Cli}:{a.Number}", order?.Accounts).OrderBy(a => !a.Active)],
        })];
}
