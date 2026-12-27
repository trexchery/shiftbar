namespace Shiftbar;

/// A Claude Code window as the panel needs it. `ContinueOn`: stopped at a limit, the account a new window can carry it on
/// (the "Continue on" button). `InPlace`: the default login moved to this account, so the window carries on where it is.
/// `ContinueIn`: no Claude account has room, but this other CLI has. `StaysOn`: the account it is kept on whatever the others do
/// (the pin is in). `MovingTo`: it is to be reopened there.
public sealed record ClaudeWindow(int Pid, string Session, string Folder, int? Account, bool AtLimit, int? ContinueOn, int? InPlace, int? StaysOn, int? MovingTo, bool Reconnect,
    string? ContinueIn = null)
{
    /// How the list of sessions says it, where the agents are not shown.
    public PanelSession? Row { get; init; }
}

/// `Result`: "started"; "changed" (another account has the most room now: offer `Account`); "in-place" (type continue in that
/// window, it runs on `Account`); "gone" (not stopped any more); "continued" (a window was opened already); "no-room";
/// "other" (it went to another CLI, or could not: the person has been told).
public sealed record ContinueAnswer(string Result, int? Account);

/// `Cannot`: why Shiftbar cannot type into that window ("terminal", "not-allowed"), so the pin cannot move it.
public sealed record KeepAnswer(int? StaysOn, string? Cannot);

/// The windows: Continue, keeping one on its account, reconnecting Remote Control after a switch and carrying on in place.
/// The decisions are the shared ones (`RcPass`, `CarryOnPass`, `KeptPass`, `ContinueOn`); `MacWindows` reaches the window.
internal sealed partial class BackendUpkeep
{
    readonly SemaphoreSlim typing = new(1); // one window is typed into at a time
    internal bool Typing => typing.CurrentCount == 0;
    internal readonly Dictionary<string, RcReconnect.Entry> dropped = []; // given up on: what "reconnect" is for
    MacWindows mac = null!;
    KeptWindows keeps = null!;
    RcPass rc = null!;
    CarryOnPass carry = null!;
    KeptPass kept = null!;
    Task? windowTask;
    bool typesByItself;

    /// The tests' own windows and folders.
    internal void UseWindows(MacWindows windows, Func<string?>? uuid = null, Func<int?, List<(string Dir, int? Account)>>? folders = null,
        Func<(int? Account, DateTime ChangedAt)>? login = null)
    {
        mac = windows;
        folders ??= ResumeStopped.ConfigDirs;
        login ??= ResumeStopped.DefaultLogin;
        (dirsOf, loginOf, typesByItself) = (folders, login, true);
        OpenWindow = (stop, target, dir) => ContinueOn.Start(engine, stop, target, dir, settings.PreserveRemoteControl, at => watch.Remember(at));
        keeps = new(Path.Combine(DockSettings.Dir, "kept-windows.json")) { Failed = Program.Log };
        rc = new()
        {
            Reconnect = () => settings.ReconnectRemoteControl,
            Kept = Kept,
            // The files are read first: the terminal is asked only about a window they say is ready.
            Waits = e => RemoteControl.Ready(mac.Folder(), e.Pid, e.SessionId, manual: false, anyTurn: true),
            Nudge = (e, manual) => TypeAsync(() => mac.Nudge(e.Pid, e.SessionId, manual, carryOn: false)),
            Dropped = (e, left) =>
            {
                if (!left) dropped[e.SessionId] = e;
                TellWith($"{e.Folder}: Remote Control dropped after the switch",
                    left ? "Its input box did not read as expected after typing, so Enter was not pressed. Check that window." : "Type /remote-control in that window, or reconnect it from here.",
                    left ? null : "Reconnect Remote Control", () => _ = ReconnectFromNoticeAsync(e.SessionId, e.Folder));
            },
            Log = Program.Log,
            Failed = Program.Log,
            Folder = mac.Folder,
            Uuid = uuid ?? (() => RemoteControl.LoginUuid()),
        };
        carry = new(Path.Combine(DockSettings.Dir, "carried-on.json"))
        {
            AutoSwitch = () => settings.AutoSwitch,
            Snap = snapshot,
            Rc = rc,
            Moving = (s, accounts) => keeps.Move(s, accounts) != null,
            Resumed = () => moves,
            Line = switchLine.For,
            RefusedUntil = limits.RefusedUntil,
            ScopedRefusedUntil = limits.ScopedRefusedUntil,
            Waits = s => RemoteControl.Ready(s.ConfigDir, s.Pid, s.SessionId, manual: false, sinceInput: mac.Idle),
            Nudge = s => TypeAsync(() => mac.Nudge(s.Pid, s.SessionId, manual: false, carryOn: true, () => folders(snapshot()?.ActiveAccountNumber))),
            Notify = (title, text, _) => notify(title, text),
            Log = Program.Log,
            Failed = Program.Log,
            Folders = folders,
            Login = login,
        };
        kept = new()
        {
            Windows = keeps,
            Snap = snapshot,
            Move = MoveAsync,
            Open = (title, cwd, args) => engine.LaunchConsole(title, cwd, args),
            Notify = (title, text, _) => notify(title, text),
            Log = Program.Log,
            Failed = Program.Log,
            Folders = folders,
        };
    }

    Func<int?, List<(string Dir, int? Account)>> dirsOf = ResumeStopped.ConfigDirs;
    Func<(int? Account, DateTime ChangedAt)> loginOf = ResumeStopped.DefaultLogin;

    /// Opens the new window of a Continue (the tests say what stands in its place).
    internal Action<StoppedSession, Account, string> OpenWindow { get; set; } = null!;

    async Task<string> TypeAsync(Func<string> act)
    {
        await typing.WaitAsync();
        try
        {
            var result = await Task.Run(act);
            if (result.EndsWith("not-allowed") && told.Add("automation"))
                notify("Shiftbar may not control your terminal", "Allow it in System Settings, Privacy & Security, Automation. Until then nothing is typed into its windows.");
            return result;
        }
        finally { typing.Release(); }
    }

    async Task ReconnectFromNoticeAsync(string session, string folder)
    {
        var said = await ReconnectAsync(session);
        if (said == "connected") notify("", $"{folder}: Remote Control is connected.");
        else if (said is not ("sent" or "not-owed")) notify("", $"{folder}: could not type /remote-control ({said}). Type it in that window.");
    }

    bool Kept(LiveSession s) => snapshot() is { } snap && keeps.StaysOn(s, snap.Accounts) != null;

    async Task<(string Result, HandOverPlan? Plan, string? Title)> MoveAsync(LiveSession s, Account to, Snapshot snap)
    {
        var (wait, plan, title) = await Task.Run(() => KeptWindows.PlanMove(s, to, snap.Accounts, engine.Exe, settings.PreserveRemoteControl,
            pid => KeptWindows.Options(Runs.MacProcs.ArgumentsOf(pid)), at => watch.Remember(at)));
        if (wait != null) return (wait, null, null);
        return (await TypeAsync(() => mac.HandOver(s, plan!, Engine.PrefixArgs)), plan, title);
    }

    /// From the tick, on its own: macOS may hold its question open for a minute, and nothing else waits for that.
    void WindowStep()
    {
        if (!typesByItself || windowTask is { IsCompleted: false }) return;
        windowTask = WindowStepAsync();
    }

    /// The order the Windows tray keeps: a kept window first, then Remote Control, then the line that carries work on.
    internal async Task WindowStepAsync()
    {
        try
        {
            rc.Observe(loginOf().Account);
            if (!limits.Switching) await kept.TickAsync();
            await rc.TickAsync();
            if (!limits.Switching) await carry.TickAsync();
        }
        catch (Exception e) { Program.Log(e); }
    }

    /// The windows found stopped at the last look, for the list of the agents.
    volatile IReadOnlyList<StoppedSession> stopped = [];

    /// `live` with the known stops laid over those still stopped.
    internal IReadOnlyList<LiveSession> WithStops(IReadOnlyList<LiveSession> live)
    {
        var known = stopped;
        return known.Count == 0 ? live : [.. live.Select(l => l.Status is not "busy" && known.FirstOrDefault(s => s.Pid == l.Pid && s.SessionId == l.SessionId) is { } s ? l with { Stop = s, Account = s.Account } : l)];
    }

    /// Every live Claude Code window with what can be done with it. Reads files only: no window is looked at.
    public async Task<IReadOnlyList<ClaudeWindow>> ClaudeWindowsAsync()
    {
        if (snapshot() is not { } snap) return [];
        var (live, stops) = await Task.Run(() => (ResumeStopped.LiveSessions(dirsOf(snap.ActiveAccountNumber)), Stops(snap)));
        stopped = stops;
        var now = DateTimeOffset.Now;
        Account? Of(int? n) => n is { } k ? snap.Accounts.FirstOrDefault(a => a.Number == k) : null;
        return [.. Sessions.Order(Sessions.Merge(live, stops)).Select(s =>
        {
            var stop = stops.FirstOrDefault(x => x.Pid == s.Pid && x.SessionId == s.SessionId && x.AtLimit);
            var open = stop != null && !ContinueOn.Continued(stop, moves);
            var inPlace = open ? ContinueOn.InPlace(stop!, snap.Accounts, EffectiveThreshold) : null;
            var free = open && inPlace == null && keeps[s.SessionId] is not { Home: not null }; // one its owner keeps on its account waits for the reset
            var on = free ? ContinueTarget(stop!, snap) : null;
            var next = free && on == null ? FallbackFrom(ProviderSwitch.Claude) : null;
            var row = s with { Account = s.Stop?.Account ?? s.Account, ContinueIn = next };
            var (account, stoppedOn) = (Of(row.Account), Of(row.Stop?.Account));
            var named = row.AtLimit ? stoppedOn : account;
            return new ClaudeWindow(s.Pid, s.SessionId, Path.GetFileName(s.Cwd.TrimEnd('/', '\\')), stop?.Account ?? s.Account, stop != null, on, inPlace?.Number,
                keeps.StaysOn(s, snap.Accounts)?.Number, keeps.Move(s, snap.Accounts)?.Number, dropped.ContainsKey(s.SessionId),
                next)
            {
                Row = new(s.Cwd, Sessions.ShortFolder(s.Cwd, StoreSecurity.UserProfile), Sessions.Meta(row, account, stoppedOn, now), row.AtLimit,
                    named?.ShownUsage != null ? ResumeStopped.Peak(named) : null, Sessions.TerminalTip(account), Sessions.Continue(row, Of(on))),
            };
        })];
    }

    /// The stopped windows, a default-login one charged to the account that refused it (after a switch that is the old one).
    List<StoppedSession> Stops(Snapshot snap)
    {
        var login = loginOf();
        var trusted = login.Account == snap.ActiveAccountNumber ? login : (snap.ActiveAccountNumber, DateTime.MaxValue);
        return [.. ResumeStopped.Scan(dirsOf(snap.ActiveAccountNumber), DateTime.UtcNow, trusted.Item2, includeBusy: true, subagentLimits: subagentLimits)
            .Select(s => s is { AtLimit: true, Limit: { } l } && s.ConfigDir == ResumeStopped.DefaultDir ? s with { Account = ResumeStopped.Refuser(l, null, snap.Accounts, trusted) } : s)];
    }

    int? ContinueTarget(StoppedSession s, Snapshot snap) => ContinueOn.Target(s, snap.Accounts, n => ContinueOn.DirFor(n, snap.Accounts),
        d => ResumeStopped.HoldsSession(d, s.SessionId), DateTimeOffset.UtcNow, limits.RefusedUntil, limits.ScopedRefusedUntil);

    /// The "Continue on" button: a new window in the stopped session's folder on the account with room, the conversation
    /// resumed. The stopped window is left exactly as it is. `offered`: the account the button named.
    public async Task<ContinueAnswer> ContinueWindowAsync(string session, int? offered)
    {
        var key = $"continue:{session}";
        if (snapshot() is not { } snap || !continuing.Add(key)) return new("gone", null);
        try
        {
            if ((await Task.Run(() => Stops(snap))).FirstOrDefault(s => s.SessionId == session && s.AtLimit) is not { } stop) return new("gone", null);
            if (ContinueOn.Continued(stop, moves)) return new("continued", null);
            if (ContinueOn.InPlace(stop, snap.Accounts, EffectiveThreshold) is { } on) return new("in-place", on.Number);
            if (ContinueTarget(stop, snap) is not { } n || snap.Accounts.FirstOrDefault(a => a.Number == n) is not { } target
                || ContinueOn.DirFor(n, snap.Accounts) is not { } dir)
            {
                if (FallbackFrom(ProviderSwitch.Claude) is not { } cli) return new("no-room", null);
                // Every Claude account is out: the work carries on in the next CLI with room.
                if (!await Task.Run(() => ResumeStopped.StillStopped(stop))) return new("gone", null);
                if (await ContinueInAsync(ProviderSwitch.Claude, cli, stop.Cwd, stop.Transcript)) Done($"{session}#in-{cli}"); // one new session per stop
                return new("other", null);
            }
            if (offered is { } o && o != n) return new("changed", n);
            // Right before the launch: still stopped at that limit, by the same claude. Someone may have typed in it since.
            if (!await Task.Run(() => ResumeStopped.StillStopped(stop))) return new("gone", null);
            await Task.Run(() => OpenWindow(stop, target, dir));
            Done($"{session}#{n}"); // the default login does not switch onto it while the new window starts
            limits.Forget(session);
            return new("started", n);
        }
        finally { continuing.Remove(key); }
    }

    /// The pin: the window stays on the account it runs on now, or follows the default login again.
    public async Task<KeepAnswer> KeepAsync(string session)
    {
        if (snapshot() is not { } snap) return new(null, null);
        var live = await Task.Run(() => ResumeStopped.LiveSessions(dirsOf(snap.ActiveAccountNumber)));
        if (live.FirstOrDefault(s => s.SessionId == session) is not { } window) return new(null, null);
        keeps.Toggle(window, snap.Accounts);
        kept.Again(session);
        // Said at once when the pin could not move this window later; this is also where macOS asks its question.
        var cannot = await Task.Run(() => mac.Find(window.Pid, asked: true).Why);
        return new(keeps.StaysOn(window, snap.Accounts)?.Number, cannot?.Split(' ')[^1]);
    }

    /// "Reconnect Remote Control", for a window given up on. "connected", "sent", or why it could not be typed.
    public async Task<string> ReconnectAsync(string session)
    {
        if (!dropped.Remove(session, out var e)) return "not-owed"; // taken at once: a second click types nothing
        string? why = "error";
        try
        {
            (why, var connected) = await rc.AskedAsync(e);
            return why ?? (connected ? "connected" : "sent");
        }
        finally { if (why != null) dropped.TryAdd(session, e); }
    }
}
