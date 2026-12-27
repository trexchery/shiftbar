using System.Text.Json;
using Shiftbar.Runs;

namespace Shiftbar;

/// What every agent runs, as the macOS panel reads it. Commands themselves stay out: only the names they are shown by.
internal static class AgentsReport
{
    /// The accounts, each CLI's under its name, with every word the panel shows of them.
    /// `folders`: those that were given an account of their own.
    public static object Accounts(IEnumerable<(string Cli, IReadOnlyList<Account> Accounts)> clis, DateTimeOffset now, IReadOnlyList<ProjectMapping>? folders = null) =>
        clis.Where(c => c.Accounts.Count > 0).Select(c => new
        {
            c.Cli,
            accounts = c.Accounts.OrderByDescending(a => a.Active).ThenBy(a => a.Number).Select(x =>
            {
                var a = x with { Provider = c.Cli };
                var meters = AccountFacts.Meters(a, now);
                var limits = AccountFacts.LimitsOf(a);
                var (name, from) = AccountFacts.Address(a);
                return new
                {
                    a.Number, a.Active, a.Disabled, stale = a.Usage == null, odd = !AccountFacts.Meta(a).Plain, meta = AccountFacts.Meta(a).Text, wrong = AccountFacts.Wrong(a), hot = AccountFacts.Hidden(a), name, from,
                    meters = meters.Select((m, i) => new { m.Kind, m.Pct, m.Left, until = Until(limits[i].ResetsAt, now) }),
                    under = AccountFacts.Under(a, meters), // the whole of it, then ever shorter
                    a.Email, a.Alias, hotUntil = Until(HotWindow(a)?.ResetsAt, now), more = More(a, now),
                    folders = a.Provider == ProviderSwitch.Claude ? (folders ?? []).Where(f => f.Matches(a)).Select(f => f.Folder) : [],
                };
            }),
        });

    /// The time a limit starts anew: "14:05", "Mon 14:50", or the day when that is over a week away. Empty once it has come.
    internal static string Until(DateTimeOffset? at, DateTimeOffset now) => at is not { } t || t <= now ? ""
        : t.ToOffset(now.Offset).ToString(t.ToOffset(now.Offset).Date == now.Date ? "HH:mm" : t - now < TimeSpan.FromDays(6.5) ? "ddd HH:mm" : "d MMM", System.Globalization.CultureInfo.InvariantCulture);

    /// The limit that `AccountFacts.Hidden` tells of.
    static Window? HotWindow(Account a) => AccountFacts.Hidden(a) == null ? null : a.ShownUsage?.Scoped?.MaxBy(w => w.Pct);

    /// What an account's row has no place for: its other limits, extra usage, what is the matter with its login, its plan.
    internal static List<string> More(Account a, DateTimeOffset now)
    {
        var usage = a.ShownUsage;
        var shown = AccountFacts.LimitsOf(a);
        var more = (usage?.Scoped ?? []).Where(w => w != HotWindow(a) && (usage!.FiveHour != null || usage.SevenDay != null || !shown.Contains((AccountFacts.KindOf(w.Name), w.Pct, w.ResetsAt))))
            .Select(w => $"{(w.Name ?? "limit").Replace(" models", "").Replace(" weekly", "")} {w.Pct:0}%" + (Until(w.ResetsAt, now) is { Length: > 0 } t ? $" resets {t}" : "")).ToList();
        if (usage?.Spend is { } s) more.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"extra usage {s.Used:0.00} of {s.Limit:0.00} {s.Currency}"));
        if (a.StatusNote is { } note) more.Add(note);
        else if (a.Usage == null && a.LastGoodUsage != null) more.Add("last known usage");
        if (a.LoginExpiresAt is { } end && end - now < TimeSpan.FromDays(5)) more.Add(end > now ? "login expires " + Until(end, now) : "login expired");
        if (a.PlanLabel is { } plan) more.Add(plan);
        return more;
    }

    static double? At(DateTime? t) => t is { } at && at != default ? Math.Round((at - DateTime.UnixEpoch).TotalSeconds, 1) : null;

    public static object Of(RunsView v) => new
    {
        machines = v.Machines.Select(m => new { m.Id, m.Name, m.Up, m.Note, m.Cores, cpu = m.Cpu is { } c ? Math.Round(c) : (double?)null, ramUsed = Rough(m.RamUsed), m.RamTotal, diskFree = Rough(m.DiskFree), m.DiskTotal }),
        windows = v.Windows.Select(w => new
        {
            w.Window.Cli, w.Window.Pid, w.Window.Session, w.Window.Tag, w.Window.Name, w.Window.Folder, w.Window.Status, started = At(w.Window.StartedUtc), since = At(w.Window.SinceUtc),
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
