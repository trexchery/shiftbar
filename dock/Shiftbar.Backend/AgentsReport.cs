using System.Text.Json;
using Shiftbar.Runs;

namespace Shiftbar;

/// What every agent runs, as the macOS panel reads it. Commands themselves stay out: only the names they are shown by.
internal static class AgentsReport
{
    /// The accounts, each CLI's under its name, with every word the panel shows of them.
    public static object Accounts(IEnumerable<(string Cli, IReadOnlyList<Account> Accounts)> clis, DateTimeOffset now) =>
        clis.Where(c => c.Accounts.Count > 0).Select(c => new
        {
            c.Cli,
            columns = AccountFacts.Columns(c.Accounts).Select(k => new { kind = k, word = (AccountFacts.Word(k) + " used").TrimStart() }),
            accounts = c.Accounts.OrderByDescending(a => a.Active).ThenBy(a => a.Number).Select(x =>
            {
                var a = x with { Provider = c.Cli };
                var meters = AccountFacts.Meters(a, now);
                var (name, from) = AccountFacts.Address(a);
                return new
                {
                    a.Number, a.Active, a.Disabled, stale = a.Usage == null, name, from,
                    meters = meters.Select(m => new { m.Kind, m.Pct, m.Left }),
                    under = new[] { true, false }.Select(fits => AccountFacts.Under(a, meters, _ => fits)).Distinct(), // the long one, then the short
                };
            }),
        });

    static double? At(DateTime? t) => t is { } at && at != default ? Math.Round((at - DateTime.UnixEpoch).TotalSeconds, 1) : null;

    public static object Of(RunsView v) => new
    {
        machines = v.Machines.Select(m => new { m.Id, m.Name, m.Up, m.Note, m.Cores, cpu = m.Cpu is { } c ? Math.Round(c) : (double?)null, ramUsed = Rough(m.RamUsed), m.RamTotal, diskFree = Rough(m.DiskFree), m.DiskTotal }),
        windows = v.Windows.Select(w => new
        {
            w.Window.Cli, w.Window.Pid, w.Window.Session, w.Window.Name, w.Window.Folder, w.Window.Status, started = At(w.Window.StartedUtc), since = At(w.Window.SinceUtc),
            tty = w.Window.Pid > 0 && OperatingSystem.IsMacOS() ? MacProcs.Tty(w.Window.Pid) : null,
            account = w.Claude?.Account,
            stopped = w.Claude is { AtLimit: true } s ? new { resets = s.Stop?.Limit?.ResetsAt is { } r ? At(r.UtcDateTime) : null } : null,
            runs = w.Runs.Select(r => new { r.Id, r.Label, r.Machine, started = At(r.StartedUtc), r.Estimate, r.Workers, r.Cores, r.Measured, r.Phase, r.Waiting, r.Task }),
        }),
        last = v.Last is { } l ? new { l.Text, l.Ok, l.Sure, at = At(l.AtUtc), l.Window, l.Cli } : null,
        v.Ended,
    };

    /// A tenth of a gigabyte is as fine as the panel shows; finer would be news every second.
    static double Rough(double bytes) => Math.Round(bytes / 1e8) * 1e8;

    /// One look, for a person or a test to read.
    public static void Print()
    {
        var home = StoreSecurity.UserProfile;
        var scan = new RunScan(home, IProcs.Here(), new(Path.Combine(Path.GetTempPath(), "shiftbar-look.json")));
        var here = new LocalMachine();
        RunsView view = RunsView.Empty;
        for (var i = 0; i < 3; i++) // a command shows once it has run three seconds, and how busy it is takes two looks
        {
            if (i > 0) Thread.Sleep(2000);
            view = scan.Scan(ResumeStopped.LiveSessions(ResumeStopped.ConfigDirs(null)), Turns.Read(Turns.Folder(home), Turns.Alive) is { } f ? [f] : [], here.Read(), DateTime.UtcNow);
        }
        Console.WriteLine(Engine.Redact(JsonSerializer.Serialize(Of(view), new JsonSerializerOptions(Json.Options) { WriteIndented = true })));
        Console.Error.WriteLine(scan.Took);
    }
}
