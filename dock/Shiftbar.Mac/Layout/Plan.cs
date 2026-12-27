using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// What the agents' part of the panel shows, top to bottom, and the words about a window and a computer.
internal static class Plan
{
    /// The windows that need their person, a computer with what runs on it, what waits for a computer ("next", which has a
    /// title), or windows where no computer is known.
    public sealed class Block
    {
        public PanelWindow? Need { get; init; }
        public PanelMachine? Machine { get; init; }
        public string? Title { get; init; }
        /// One line a window.
        public List<WorkLine> Lines { get; init; } = [];
        public int Working { get; init; }
        public bool Home { get; init; }
        /// The windows that run nothing.
        public List<PanelWindow> Windows { get; init; } = [];
    }

    public static string Age(double seconds) => seconds < 60 ? "" : seconds < 3600 ? $"{(int)(seconds / 60)}m" : seconds < 86400 ? $"{(int)(seconds / 3600)}h" : $"{(int)(seconds / 86400)}d";

    public static string Ticker(double seconds)
    {
        var s = Math.Max(0, (int)seconds);
        return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    public static bool Overdue(PanelRun run, double now) => !run.Waiting && run.Estimate is { } est and not 0 && now - run.Started - est > Math.Max(30, est * 0.25);

    public static double Workers(PanelRun run) => run.Waiting ? 0 : run.Workers != 0 ? run.Workers : Math.Max(1, run.Cores);

    public static string NameOf(PanelWindow w)
    {
        if (!string.IsNullOrEmpty(w.Name)) return w.Name;
        var folder = Py.LastPart((w.Folder ?? "").TrimEnd('/'), "/").After;
        return folder.Length > 0 ? folder : Titles.GetValueOrDefault(w.Cli ?? "") ?? "Your terminal";
    }

    public static string StateOf(PanelWindow w) => w.Status switch { "busy" => "working", "waiting" => "waiting for you", "" => "open", _ => "idle" };

    public static string Since(PanelWindow w, double now) => w.Since is { } since and not 0 ? Age(now - since) : "";

    static bool Needs(PanelWindow w) => w.Stopped != null || w.Status == "waiting";

    /// A computer that does not answer says nothing true about its runs any more.
    public static bool Known(PanelView view, PanelRun run) => view.Machines.FirstOrDefault(m => m.Id == run.Machine)?.Up ?? true;

    /// One line a window: what is late, else what has run longest.
    static List<WorkLine> Lines(string place, List<(PanelWindow W, PanelRun R)> here, double now)
    {
        var groups = new Dictionary<string, List<(PanelWindow W, PanelRun R)>>();
        List<string> keys = [];
        foreach (var one in here)
        {
            var key = KeyOf(one.W);
            if (!groups.TryGetValue(key, out var group))
            {
                groups[key] = group = [];
                keys.Add(key);
            }
            group.Add(one);
        }
        List<WorkLine> lines = [];
        foreach (var key in keys.OrderBy(k => groups[k].Min(x => x.R.Started)))
        {
            var group = groups[key].OrderBy(x => !Overdue(x.R, now)).ThenBy(x => x.R.Waiting).ThenBy(x => x.R.Started).ToList();
            var workers = 0.0;
            foreach (var x in group) workers += x.R.Phase == PanelLayout.Home ? 0 : Workers(x.R);
            lines.Add(new(place + "|" + key, group[0].W, group[0].R, [.. group.Skip(1).Select(x => x.R)], workers));
        }
        return lines;
    }

    /// What is shown, top to bottom: windows that need their person, every computer with what runs on it, and what waits for a
    /// computer. The windows that run nothing are on this one too, and simply go on under what runs on it.
    public static List<Block> Of(PanelView view, double now)
    {
        var windows = view.Windows;
        List<Block> blocks = [.. windows.Where(w => w.Stopped != null).Concat(windows.Where(w => w.Stopped == null && w.Status == "waiting")).Select(w => new Block { Need = w })];
        List<(PanelWindow W, PanelRun R)> runs = [];
        var ids = view.Machines.Select(m => m.Id).ToHashSet();
        // One line each for those that run nothing, whatever two sources say of it.
        var resting = new Dictionary<string, PanelWindow>();
        foreach (var w in windows)
        {
            foreach (var r in w.Runs) runs.Add((w, r));
            if (w.Runs.Count == 0 && !Needs(w)) resting[KeyOf(w)] = w;
        }
        List<PanelWindow> rest = [.. resting.Values];
        var home = view.Machines.FirstOrDefault(m => m.Id == Here) ?? (view.Machines.Count > 0 ? view.Machines[0] : null);
        foreach (var m in MachinesIn(view))
        {
            var mine = ReferenceEquals(m, home);
            var here = runs.Where(x => x.R.Machine == m.Id || mine && x.R.Machine != Unplaced && !ids.Contains(x.R.Machine)).ToList();
            var atWork = here.Where(x => !x.R.Waiting && x.R.Phase != PanelLayout.Home).Select(x => KeyOf(x.W)).ToHashSet();
            if (mine) atWork.UnionWith(resting.Where(w => w.Value.Status == "busy").Select(w => w.Key));
            blocks.Add(new Block { Machine = m, Lines = Lines(m.Id, here, now), Working = atWork.Count, Home = mine, Windows = mine ? rest : [] });
        }
        var queued = runs.Where(x => x.R.Machine == Unplaced).ToList();
        if (queued.Count > 0) blocks.Add(new Block { Title = "Up next", Lines = Lines("", queued, now) });
        if (rest.Count > 0 && home == null) blocks.Add(new Block { Windows = rest });
        return blocks;
    }

    /// How a window's work stands with another computer: on its way there, at work there, or on its way back. Null: it is not away.
    public static Leg? TripOf(WorkLine line, bool home)
    {
        List<PanelRun> runs = [.. line.More.Prepend(line.Run).Where(r => !r.Waiting)];
        if (home || runs.Count == 0) return null;
        if (runs.All(r => r.Phase == PanelLayout.Home)) return Leg.Home;
        if (runs.All(r => r.Phase is "Sending" or "Setting up" or "Getting ready")) return Leg.Going;
        return runs.All(r => r.Phase == "Bringing results back") ? Leg.Returning : Leg.There;
    }

    /// Where its work is between the computers, in the longest words that fit.
    public static string Journey(PanelRun run, string where, Func<string, bool> fits)
    {
        string[] says = run.Phase == "Sending" ? [$"sending to {where}", $"to {where}", "sending"]
            : run.Phase == "Bringing results back" ? ["bringing results back", "coming back"] : ["setting up"];
        return says.FirstOrDefault(fits) ?? says[^1];
    }

    /// How many of so many cores are busy.
    public static double Load(PanelMachine m, int marks) => (m.Cpu ?? 0) / 100 * marks;
    public static int Marks(PanelMachine m) => (m.Cores + Math.Max(1, (m.Cores + 31) / 32) - 1) / Math.Max(1, (m.Cores + 31) / 32);

    /// Which CLI each core works for, one at least for each window and no more than it was given; "other" for the rest of the load,
    /// null for a core at rest; with the window's key, and whether the core is only kept for what is still on its way. `trips`: how
    /// each line stands with this computer. `fresh`: windows whose workers have only just come: all of them are shown at work.
    public static List<(string? Cli, string? Key, bool Held)> Owners(PanelMachine machine, IReadOnlyList<WorkLine> lines, IReadOnlyDictionary<string, Leg> trips,
        IReadOnlySet<string> fresh, IReadOnlySet<string> due, int? lit_ = null)
    {
        List<WorkLine> at = [.. lines.Where(x => x.Workers > 0 && !(trips.TryGetValue(x.Key, out var leg) && leg == Leg.Home))];
        var each = Math.Max(1, (machine.Cores + 31) / 32); // of a bigger processor, each mark stands for several
        var n = (machine.Cores + each - 1) / each;
        List<int> given = [];
        List<(string? Cli, string? Key, bool Held)> who = [];
        // Those still flying count as at work: nothing moves aside when they land.
        var idle = new HashSet<string>();
        foreach (var x in at)
        {
            var flying = trips.TryGetValue(x.Key, out var leg) && leg is Leg.Going or Leg.Returning;
            if (flying) idle.Add(x.Key);
            if (given.Count >= n) continue;
            given.Add((int)Math.Ceiling(x.Workers / each));
            who.Add((x.Window.Cli, x.Key, flying || due.Contains(x.Key)));
        }
        var busy = lit_ ?? (int)Math.Round(Load(machine, n));
        var has = new int[given.Count];
        var left = busy;
        for (var i = 0; i < has.Length; i++)
        {
            has[i] = who[i].Held || fresh.Contains(who[i].Key!) ? given[i] : 1;
            if (!idle.Contains(who[i].Key!)) left -= has[i];
        }
        while (left > 0)
        {
            var before = left;
            for (var i = 0; i < has.Length; i++)
                if (left > 0 && has[i] < given[i]) (has[i], left) = (has[i] + 1, left - 1);
            if (left == before) break;
        }
        List<(string? Cli, string? Key, bool Held)> lit = [];
        for (var i = 0; i < has.Length; i++)
            for (var k = 0; k < has[i] && lit.Count < n; k++) lit.Add(who[i]);
        var counted = 0;
        foreach (var core in lit)
            if (!idle.Contains(core.Key!)) counted++;
        for (var k = counted; k < busy; k++) lit.Add(("other", null, false));
        while (lit.Count < n) lit.Add((null, null, false));
        if (lit.Count > n) lit.RemoveRange(n, lit.Count - n);
        return lit;
    }

    static string Gb(double n) => n >= 1000 * Math.Pow(2, 30) ? $"{Py.F2(n / Math.Pow(2, 40))} TB" : $"{Py.F1(n / Math.Pow(2, 30))} GB";

    /// `tight`: where the longer words have no room.
    public static string DiskOf(PanelMachine m, bool tight) => m.DiskTotal != 0 ? $"{(tight ? "" : "disk ")}{Gb(m.DiskFree)} free" : "";

    public static string RamOf(PanelMachine m, bool tight) =>
        m.RamTotal != 0 ? $"RAM {Py.F1(m.RamUsed / Math.Pow(2, 30))}{(tight ? "/" : " of ")}{Py.F0(m.RamTotal / Math.Pow(2, 30))} GB" : "";
}
