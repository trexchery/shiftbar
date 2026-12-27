namespace Shiftbar.Mac;

/// What is in the hand: an account's tile ("tile"), an app's row ("row") or a computer ("machine"); a CLI in the settings' strip
/// ("order") moves as a tile does. `start`: where the pointer took it; `top`: where it stood; `keys`: how they all stood, `sizes`
/// how tall (or wide) each is. A tile's keys are its app's account numbers.
public sealed class Hold(string kind, string key, (double X, double Y) start, double top, IEnumerable<string> keys, IEnumerable<double> sizes, string? cli = null)
{
    public string Kind => kind;
    public string Key => key;
    public (double X, double Y) Start => start;
    public double Top => top;
    public IReadOnlyList<string> Keys { get; } = [.. keys];
    public IReadOnlyList<double> Sizes { get; } = [.. sizes];
    public string? Cli => cli;
    /// How they stand now.
    public List<string> Now { get; private set; } = [.. keys];
    public double By { get; private set; }
    /// The account whose tile it is.
    public Whose Whose => new(cli!, int.Parse(key));
    /// Whether it is one of the list's own pieces, which go up and down.
    public bool Upright => kind is not ("tile" or "order");
    /// The key of its piece in the list.
    public string Piece => (kind == "row" ? "a" : "m") + key;

    /// It is this far from where it was taken. True: the others have to make room.
    public bool To(double by)
    {
        By = by;
        var i = Keys.ToList().IndexOf(key);
        var now = Keys.Where(k => k != key).ToList();
        now.Insert(i + Arrangement.Steps(by, [.. Sizes.Take(i).Reverse()], [.. Sizes.Skip(i + 1)]), key);
        var changed = !now.SequenceEqual(Now);
        Now = now;
        return changed;
    }

    public bool Moved => !Now.SequenceEqual(Keys);

    /// Takes hold of what the pointer went down on at `start`, it being at `at` by now. Null: it has no other place to go to.
    /// `places`: the tiles'.
    public static Hold? Take(PanelState state, Scene scene, string what, object? about, (double X, double Y) start, (double X, double Y) at, IReadOnlyDictionary<Whose, Place> places)
    {
        var stands = new Dictionary<string, double>();
        foreach (var p in scene.Parts) stands[p.Key] = p.Y;
        if (what == "order" && about is Chip { On: true } chip)
        {
            var chips = scene.Hits.Where(h => h is { What: "order", About: Chip { On: true } }).Select(h => (Hit: h, ((Chip)h.About!).Cli)).ToList();
            if (chips.Count > 1) return new("order", chip.Cli, start, chips.First(c => c.Cli == chip.Cli).Hit.X, chips.Select(c => c.Cli), chips.Select(c => c.Hit.W));
        }
        if (about is Whose whose && what is "tile" or "account" or "unfold" && state.Strips)
        {
            whose = (Whose)about!;
            var rest = (state.Accounts.FirstOrDefault(g => g.Cli == whose.Cli)?.Accounts ?? []).Where(a => !a.Active).Select(a => a.Number).ToList();
            if (rest.Contains(whose.Number) && rest.Count > 1 && (Math.Abs(at.X - start.X) > Math.Abs(at.Y - start.Y) || state.Accounts.Count < 2))
                return new("tile", $"{whose.Number}", start, places[whose].X, rest.Select(n => $"{n}"), rest.Select(n => places[new(whose.Cli, n)].W + 4), whose.Cli);
            if (state.Accounts.Count > 1 && stands.TryGetValue("a" + whose.Cli, out var top))
                return new("row", whose.Cli, start, top, state.Accounts.Select(g => g.Cli), state.Accounts.Select(_ => Panel.TileTall + 4));
        }
        if (what == "machine" && about is string id && state.View is { } view)
        {
            var ids = Panel.MachinesIn(view).Select(m => m.Id).ToList();
            if (ids.Count > 1 && ids.Contains(id) && ids.All(i => stands.ContainsKey("m" + i)))
            {
                List<double> tops = [.. ids.Select(i => stands["m" + i]), scene.Height];
                return new("machine", id, start, stands["m" + id], ids, tops.Zip(tops.Skip(1), (a, b) => b - a));
            }
        }
        return null;
    }

    /// The order while something is in the hand, and what to save once it is let go: what is not there just now keeps its place.
    public static Arrangement InHand(Arrangement order, Hold? hold)
    {
        if (hold == null || hold.Kind == "order") return order;
        var now = new Arrangement { Apps = order.Apps, Accounts = order.Accounts, Machines = order.Machines };
        if (hold.Kind == "tile") now.Accounts = Arrangement.Keep(hold.Now.Select(n => $"{hold.Cli}:{n}"), order.Accounts);
        else if (hold.Kind == "row") now.Apps = Arrangement.Keep(hold.Now, order.Apps);
        else now.Machines = Arrangement.Keep(hold.Now, order.Machines);
        return now;
    }
}
