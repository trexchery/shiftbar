namespace Shiftbar.Mac;

/// The backend within this app: `BackendCore` on a thread of its own, where all of it runs. `heard`: what it says by itself, handed
/// on through `onMain`. Stopped, it says so with a `StoppedEvent`, and may be started anew.
internal sealed class BackendLink(Action<BackendEvent> heard, Action<Action> onMain)
{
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
        lock (_starts) (_core, _context, _thread) = (null, null, null);
        onMain(() => heard(new StoppedEvent(why)));
    }

    /// Asks it something on its own thread; fails while it is stopped.
    public Task<T> Ask<T>(Func<BackendCore, Task<T>> ask)
    {
        var said = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        BackendCore? core;
        SynchronizationContext? context;
        lock (_starts) (core, context) = (_core, _context);
        if (core == null || context == null) return Task.FromException<T>(new InvalidOperationException("The backend is not running."));
        context.Post(async _ =>
        {
            try { said.SetResult(await ask(core)); }
            catch (Exception e) { said.SetException(e); }
        }, null);
        return said.Task;
    }

    public Task<T> Ask<T>(Func<BackendCore, T> ask) => Ask(c => Task.FromResult(ask(c)));
    public Task Tell(Action<BackendCore> tell) => Ask(c => { tell(c); return true; });

    /// How everything stands, as its own copy: the backend goes on changing its.
    public Task<BackendStatus> Status() => Ask(c => c.Status().Copy());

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
