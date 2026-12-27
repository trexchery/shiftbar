using System.Collections.Concurrent;

namespace Shiftbar;

/// One thread that does one thing after the other, as the Windows tray's own does.
internal sealed class HostContext : SynchronizationContext, IDisposable
{
    readonly BlockingCollection<(SendOrPostCallback, object?)> queue = new();
    public override void Post(SendOrPostCallback callback, object? state)
    {
        try { queue.Add((callback, state)); }
        catch (InvalidOperationException) { }
    }
    public void Run()
    {
        foreach (var (callback, state) in queue.GetConsumingEnumerable()) callback(state);
    }
    public void Complete() => queue.CompleteAdding();
    public void Dispose() => queue.Dispose();

    /// Runs `work` on this thread until it is over. Only one backend at a time keeps the data folder.
    public static void Host(Func<Task> work)
    {
        // FileShare.None locks the same private state directory for all launch paths.
        StoreSecurity.Harden(DockSettings.Dir);
        using var lease = new FileStream(Path.Combine(DockSettings.Dir, "backend.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var context = new HostContext();
        SetSynchronizationContext(context);
        var task = work();
        task.ContinueWith(_ => context.Complete(), TaskScheduler.Default);
        context.Run();
        task.GetAwaiter().GetResult();
    }
}
