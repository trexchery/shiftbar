namespace Shiftbar;

/// The order the person has dragged things into. What was never dragged keeps the order it comes in, and what is new stands after what
/// it would have followed anyway.
public sealed class Arrangement
{
    List<string> _apps = [], _accounts = [], _machines = [];
    /// The CLIs, by id.
    public List<string> Apps { get => _apps; set => _apps = value ?? []; }
    /// Each CLI's accounts, as "claude:3".
    public List<string> Accounts { get => _accounts; set => _accounts = value ?? []; }
    /// The computers, by id.
    public List<string> Machines { get => _machines; set => _machines = value ?? []; }

    public static string Key(Account a) => $"{a.Provider}:{a.Number}";

    /// `first`, and each of `rest` that is not among them after the one it follows in `rest`.
    static List<string> Weave(IEnumerable<string> first, IReadOnlyList<string> rest)
    {
        List<string> all = [.. first.Distinct()];
        for (var i = 0; i < rest.Count; i++)
            if (!all.Contains(rest[i])) all.Insert(i == 0 ? 0 : all.IndexOf(rest[i - 1]) + 1, rest[i]);
        return all;
    }

    /// These things, in the order that was `saved`.
    public static List<T> Show<T>(IEnumerable<T> items, Func<T, string> key, IReadOnlyList<string> saved)
    {
        var list = items.ToList();
        if (saved.Count == 0 || list.Count < 2) return list;
        List<string> keys = [.. list.Select(key)];
        var order = Weave(saved.Where(keys.Contains), keys);
        return [.. list.OrderBy(x => order.IndexOf(key(x)))];
    }

    /// What to save once these stand in this order. What is not there just now, such as a computer that is off, keeps its place.
    public static List<string> Keep(IEnumerable<string> shown, IReadOnlyList<string> saved) => Weave(shown, saved);

    /// How many places something has moved that was dragged `by` this far: past each neighbour once it is over half of it, or over
    /// this much of a tall one. The neighbours' sizes, the nearest first.
    public static int Steps(double by, IReadOnlyList<double> before, IReadOnlyList<double> after)
    {
        const double most = 120;
        var (n, passed) = (0, 0.0);
        foreach (var size in by < 0 ? before : after)
        {
            var s = Math.Min(size, most);
            if (Math.Abs(by) <= passed + s / 2) break;
            passed += s;
            n++;
        }
        return by < 0 ? -n : n;
    }
}
