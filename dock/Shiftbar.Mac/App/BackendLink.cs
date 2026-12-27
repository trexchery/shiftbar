namespace Shiftbar.Mac;

/// The backend within this app: `BackendCore` on a thread of its own, where all of it runs. `heard`: what it says by itself, handed
/// on through `onMain`. Stopped, it says so with a `StoppedEvent`, and may be started anew.
internal sealed class BackendLink(Action<BackendEvent> heard, Action<Action> onMain) : IBackend
{
    /// What is asked and not yet answered: it fails when the backend ends, for its thread does nothing more.
    readonly HashSet<Action> _waiting = [];
    BackendCore? _core;
    SynchronizationContext? _context;
    Thread? _thread;
    readonly object _starts = new();

    public void Start()
    {
        lock (_starts)
        {
            if (_thread != null) return;
            _thread = new(Run) { IsBackground = true, Name = "backend" };
            _thread.Start();
        }
    }

    void Run()
    {
        Exception? why = null;
        try
        {
            HostContext.Host(() =>
            {
                var core = new BackendCore(e => onMain(() => heard(e)));
                lock (_starts) (_core, _context) = (core, SynchronizationContext.Current);
                return core.RunAsync();
            });
        }
        catch (Exception e)
        {
            Program.Log(e);
            why = e;
        }
        Action[] left;
        lock (_starts)
        {
            (_core, _context, _thread) = (null, null, null);
            left = [.. _waiting];
            _waiting.Clear();
        }
        foreach (var fail in left) fail();
        onMain(() => heard(new StoppedEvent(why)));
    }

    /// Asks it something on its own thread; fails while it is stopped.
    public Task<T> Ask<T>(Func<BackendCore, Task<T>> ask)
    {
        var said = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        BackendCore? core;
        SynchronizationContext? context;
        Action fail = () => said.TrySetException(new InvalidOperationException("The backend stopped."));
        lock (_starts)
        {
            (core, context) = (_core, _context);
            if (core != null) _waiting.Add(fail);
        }
        if (core == null || context == null) return Task.FromException<T>(new InvalidOperationException("The backend is not running."));
        context.Post(async _ =>
        {
            try { said.TrySetResult(await ask(core)); }
            catch (Exception e) { said.TrySetException(e); }
            lock (_starts) _waiting.Remove(fail);
        }, null);
        return said.Task;
    }

    public Task<T> Ask<T>(Func<BackendCore, T> ask) => Ask(c => Task.FromResult(ask(c)));
    public Task Tell(Action<BackendCore> tell) => Ask(c => { tell(c); return true; });

    /// How everything stands, as its own copy: the backend goes on changing its.
    public Task<BackendStatus> Status() => Ask(c => c.Status().Copy());

    public Task<PanelBrowser> Browser() => Ask(c => c.BrowserInfo());
    public Task<bool> Refresh(bool looked = false) => Ask(c => c.RefreshAsync(looked));
    public Task Save(string name, object? value, string? name2 = null, object? value2 = null) =>
        Ask(c => { c.SaveSettings(name2 == null ? [(name, value)] : [(name, value), (name2, value2)]); return true; });
    public Task<TurnedOn> CodexLiveSwap(bool on) => Ask(c => c.CodexLiveSwapAsync(on));
    public Task<DelaySet> SwitchDelay(int seconds) => Ask(c => c.SwitchDelayAsync(seconds));
    public Task<TurnsTaken> TakeTurns(bool on) => Ask(c => c.TakeTurnsAsync(on));
    public Task SwitchOther(string cli, int number) => Ask(c => c.SwitchOtherAsync(cli, number));
    public Task<IReadOnlyList<string>> Prime() => Ask(c => c.PrimeNowAsync());
    public Task Press(string what) => Tell(c => c.Press(what));
    public Task Settled() => Tell(c => c.Settled());
    public Task<IReadOnlyList<ClaudeWindow>> Windows() => Ask(c => c.WindowsAsync());
    public Task<ContinueAnswer> Continue(string session, int? offered) => Ask(c => c.ContinueAsync(session, offered));
    public Task<KeepAnswer> Keep(string session) => Ask(c => c.KeepAsync(session));
    public Task<string> Reconnect(string session) => Ask(c => c.ReconnectAsync(session));
    public Task Look(bool on) => Tell(c => c.Look(on));
    public Task WatchAgain() => Tell(c => c.WatchAgain());
    public Task<bool> Typing() => Ask(c => c.Typing);

    /// Stops it and waits until its lock on the data folder is gone.
    public void Stop()
    {
        Thread? thread;
        lock (_starts) thread = _thread;
        if (thread == null) return;
        _ = Tell(c => c.Quit());
        thread.Join(TimeSpan.FromSeconds(5));
    }
}
