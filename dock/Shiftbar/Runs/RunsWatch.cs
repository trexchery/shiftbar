namespace Shiftbar.Runs;

/// Looks at what runs every couple of seconds on its own thread, and hands each new picture over. Slower while nobody looks.
public sealed class RunsWatch : IDisposable
{
    readonly Func<IReadOnlyList<LiveSession>> _claude;
    readonly Action<RunsView> _seen;
    readonly Action<string> _log;
    readonly RunScan _scan;
    readonly LocalMachine _here = new();
    readonly string _turns = Turns.Folder(StoreSecurity.UserProfile);
    readonly List<FeedCommand> _feeds = [];
    readonly AutoResetEvent _wake = new(false);
    volatile bool _stop, _looking;
    string? _problem;

    /// `feeds`: commands whose output reports more runs (`DockSettings.RunFeeds`).
    public RunsWatch(Func<IReadOnlyList<LiveSession>> claude, Action<RunsView> seen, IEnumerable<IReadOnlyList<string>> feeds, Action<string> log)
    {
        (_claude, _seen, _log) = (claude, seen, log);
        _scan = new(StoreSecurity.UserProfile, new WindowsProcs(), new(Path.Combine(DockSettings.Dir, "run-times.json")));
        foreach (var f in feeds.Where(f => f.Count > 0)) _feeds.Add(new(f[0], [.. f.Skip(1)], log));
    }

    /// Whether the panel is on screen.
    public bool Looking { get => _looking; set { if (_looking == value) return; _looking = value; if (value) _wake.Set(); } }

    public void Start()
    {
        foreach (var f in _feeds) f.Start();
        new Thread(Loop) { IsBackground = true, Name = "runs", Priority = ThreadPriority.BelowNormal }.Start();
    }

    void Loop()
    {
        while (!_stop)
        {
            try
            {
                var view = _scan.Scan(_claude(), [.. _feeds.Select(f => f.Latest).Append(Turns.Read(_turns, Turns.Alive)).OfType<Feed>()], _here.Read(), DateTime.UtcNow);
                if (!_stop) _seen(view);
                _problem = null;
            }
            catch (Exception e) { if (_problem != e.Message) _log("runs: " + (_problem = e.Message)); } // the same problem is logged once
            _wake.WaitOne(_looking ? 1500 : 5000);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        foreach (var f in _feeds) f.Dispose();
    }
}
