namespace Shiftbar.Mac;

/// A run that has just ended keeps its line for a moment, ticked off, so that the eye sees what became of it (AgentsPane.cs). A line
/// whose workers were on another computer keeps it until the last of them is back.
public sealed class Endings
{
    /// How long, in seconds, where nothing flies; and how long a line takes to fold away.
    public const double Stay = 3, Fold = 0.25;

    /// `At`: when it was over, seconds since 1970; `Until`: when its line is gone, by the steady clock. `Ok` null: nobody said.
    public sealed record End(PanelWindow Window, PanelRun Run, bool? Ok, double At, double Until);

    readonly Dictionary<string, End> _ends = [];
    PanelView? _last;

    public IReadOnlyDictionary<string, End> All => _ends;
    /// Its time is up: what is left of its line folds.
    public bool Leaving(string run, double moment) => _ends.TryGetValue(run, out var e) && moment >= e.Until - Fold;

    public void Clear() => (_last, _) = (null, Drop());
    bool Drop() { _ends.Clear(); return true; }

    /// `view` with the runs that have just ended still in it. `watched`: someone looks, else nothing is kept. `flight`: how long, in
    /// seconds, until the last worker of a gone run is back; 0: none flew.
    public PanelView Update(PanelView view, double wall, double moment, bool watched, Func<PanelWindow, PanelRun, double> flight)
    {
        var live = view.Windows.SelectMany(w => w.Runs).Select(r => r.Id).ToHashSet();
        foreach (var id in _ends.Keys.Where(k => !watched || live.Contains(k) || moment >= _ends[k].Until).ToList()) _ends.Remove(id);
        if (watched && _last != null)
        {
            var up = view.Machines.Where(m => m.Up).Select(m => m.Id).ToHashSet();
            foreach (var w in _last.Windows)
                foreach (var r in w.Runs)
                    // One that never got its turn was called off, and of a computer that went quiet nobody knows.
                    if (!r.Waiting && !live.Contains(r.Id) && !_ends.ContainsKey(r.Id) && up.Contains(r.Machine))
                    {
                        var home = flight(w, r);
                        _ends[r.Id] = new(w, r with { Phase = PanelLayout.Home }, view.Ended?.TryGetValue(r.Id, out var ok) == true ? ok : null, wall,
                            moment + (home > 0 ? home + Fold : Stay));
                    }
        }
        _last = view;
        if (_ends.Count == 0) return view;
        List<PanelWindow> windows = [.. view.Windows];
        foreach (var e in _ends.Values)
        {
            var key = Panel.KeyOf(e.Window);
            var i = windows.FindIndex(w => Panel.KeyOf(w) == key);
            if (i < 0) windows.Add(e.Window with { Runs = [e.Run] });
            else windows[i] = windows[i] with { Runs = [.. windows[i].Runs, e.Run] };
        }
        return view with { Windows = windows };
    }
}
