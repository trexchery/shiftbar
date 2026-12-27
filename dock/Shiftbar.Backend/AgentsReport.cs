using System.Text.Json;
using Shiftbar.Runs;

namespace Shiftbar;

/// What every agent runs, as the macOS panel reads it. Commands themselves stay out: only the names they are shown by.
internal static class AgentsReport
{
    /// The accounts, each CLI's under its name, with every word the panel shows of them.
    /// `folders`: those that were given an account of their own.
    public static List<PanelGroup> Accounts(IEnumerable<(string Cli, IReadOnlyList<Account> Accounts)> clis, DateTimeOffset now, IReadOnlyList<ProjectMapping>? folders = null) =>
        [.. clis.Where(c => c.Accounts.Count > 0).Select(c => new PanelGroup(c.Cli,
            [.. c.Accounts.OrderByDescending(a => a.Active).ThenBy(a => a.Number).Select(x =>
            {
                var a = x with { Provider = c.Cli };
                var meters = AccountFacts.Meters(a, now);
                var limits = AccountFacts.LimitsOf(a);
                var (name, from) = AccountFacts.Address(a);
                return new PanelAccount
                {
                    Number = a.Number, Active = a.Active, Disabled = a.Disabled, Stale = a.Usage == null, Odd = !AccountFacts.Meta(a).Plain, Meta = AccountFacts.Meta(a).Text,
                    Wrong = AccountFacts.Wrong(a), Hot = AccountFacts.Hidden(a), Name = name, From = from,
                    Meters = [.. meters.Select((m, i) => new PanelMeter(m.Kind, m.Pct, m.Left, Until(limits[i].ResetsAt, now)))],
                    Under = AccountFacts.Under(a, meters), // the whole of it, then ever shorter
                    Email = a.Email, Alias = a.Alias, HotUntil = Until(HotWindow(a)?.ResetsAt, now), More = More(a, now),
                    Folders = a.Provider == ProviderSwitch.Claude ? [.. (folders ?? []).Where(f => f.Matches(a)).Select(f => f.Folder)] : [],
                };
            })]))];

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

    public static PanelView Of(RunsView v) => new()
    {
        Machines = [.. v.Machines.Select(m => new PanelMachine
        {
            Id = m.Id, Name = m.Name, Up = m.Up, Note = m.Note, Cores = m.Cores, Cpu = m.Cpu is { } c ? Math.Round(c) : null,
            RamUsed = Rough(m.RamUsed), RamTotal = m.RamTotal, DiskFree = Rough(m.DiskFree), DiskTotal = m.DiskTotal,
        })],
        Windows = [.. v.Windows.Select(w => new PanelWindow
        {
            Cli = w.Window.Cli, Pid = w.Window.Pid, Session = w.Window.Session, Tag = w.Window.Tag, Name = w.Window.Name, Folder = w.Window.Folder, Status = w.Window.Status,
            Started = At(w.Window.StartedUtc), Since = At(w.Window.SinceUtc),
            Tty = w.Window.Pid > 0 && OperatingSystem.IsMacOS() ? MacProcs.Tty(w.Window.Pid) : null,
            Account = w.Claude?.Account,
            Stopped = w.Claude is { AtLimit: true } s ? new(s.Stop?.Limit?.ResetsAt is { } r ? At(r.UtcDateTime) : null) : null,
            Runs = [.. w.Runs.Select(r => new PanelRun
            {
                Id = r.Id, Label = r.Label, Machine = r.Machine, Started = At(r.StartedUtc) ?? 0, Estimate = r.Estimate, Workers = r.Workers, Cores = r.Cores, Measured = r.Measured,
                Phase = r.Phase, Waiting = r.Waiting, Task = r.Task,
            })],
        })],
        Last = v.Last is { } l ? new(l.Text, l.Ok, l.Sure, At(l.AtUtc), l.Window, l.Cli) : null,
        Ended = v.Ended,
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
        Console.WriteLine(Engine.Redact(Json.Write(Of(view), new(PanelTold.Options) { WriteIndented = true })));
        Console.Error.WriteLine(scan.Took);
    }
}
