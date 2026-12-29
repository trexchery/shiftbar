namespace Shiftbar;

/// Codex, Grok and Antigravity on the desktop backend: the same rules as the Windows tray (TrayApp.Providers.cs), with
/// Terminal.app for the sessions it opens and notifications, with a button where one answers them. A switch moves only
/// the login new sessions read; a reopen or a continue starts a new terminal; nothing closes or types into a running window.
internal sealed partial class BackendUpkeep
{
    static readonly DateTimeOffset Started = DateTimeOffset.Now;
    static readonly TimeSpan StopGrace = TimeSpan.FromMinutes(10);

    // Replaced as a whole, never edited in place: the host's status reads it from another thread.
    volatile IReadOnlyDictionary<string, Snapshot> others = new Dictionary<string, Snapshot>();
    readonly HashSet<string> providerOut = [], continuing = [];
    readonly Dictionary<string, DateTime> refused = []; // CLI → until when it counts as out, after a reopened session stopped again at once
    readonly List<DateTime> launched = []; // when windows were opened by themselves
    readonly Dictionary<string, string> providerError = [];
    DateTimeOffset lastOthers;

    /// The other CLIs' accounts, each CLI in use under its name; what the menu lists.
    public IReadOnlyDictionary<string, Snapshot> Others => others;

    List<string> Providers => ProviderSwitch.Order(settings.ProviderOrder);

    Snapshot? SnapOf(string provider) => provider == ProviderSwitch.Claude ? snapshot() : others.GetValueOrDefault(provider);

    double LineOf(string provider) => provider == ProviderSwitch.Claude ? EffectiveThreshold
        : SnapOf(provider)?.Accounts.FirstOrDefault(a => a.Active) is { } on ? switchLine.For(on, null) : SwitchLine.Unknown;

    /// An offer is made once per stop, and remembered across restarts. Stops older than three hours are not worth offering.
    bool Offer(string key, DateTimeOffset stoppedAt)
    {
        if (DateTimeOffset.UtcNow - stoppedAt > TimeSpan.FromHours(3)) return false;
        var k = $"offered:{key}!{stoppedAt.UtcTicks}";
        if (moves.ContainsKey(k)) return false;
        var now = DateTime.UtcNow;
        moves[k] = now;
        ResumeStopped.SaveMoves(movesPath, moves, now);
        return true;
    }

    bool Refused(string p) => refused.TryGetValue(p, out var until) && until > DateTime.UtcNow;

    Account? RoomOnFor(string p) => Refused(p) ? null : ProviderSwitch.RoomOn(SnapOf(p), LineOf(p) - hysteresis);

    string? FallbackFrom(string from) => ProviderSwitch.Fallback(from, Providers, p => !Refused(p) && ProviderSwitch.HasRoom(SnapOf(p), LineOf(p)));

    /// Lists every installed CLI that has accounts. A CLI that fails to list keeps its last reading.
    public async Task RefreshOthersAsync(bool refresh = false)
    {
        var next = new Dictionary<string, Snapshot>();
        foreach (var p in ProviderCli.All)
        {
            if (!await Task.Run(() => ProviderCli.Present(p))) continue;
            try { next[p] = await ProviderCli.AdoptAsync(engine, settings, p, await engine.ListAsync(refresh, p), refresh); }
            catch (Exception e) when (e is EngineException or IOException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
            {
                Program.Log(e);
                if (others.TryGetValue(p, out var old)) next[p] = old;
            }
        }
        others = next;
    }

    /// Moves one CLI's login to the account with room (or to `number`, the user's pick) and lists it again.
    public async Task<SwitchResult> SwitchOtherAsync(string provider, int number)
    {
        if (!ProviderCli.All.Contains(provider)) throw new EngineException("Unknown CLI: " + provider);
        var result = await engine.SwitchAsync(number, provider);
        await RefreshOthersAsync();
        await refresh();
        return result;
    }

    /// With auto-switch on: each other CLI whose active login reads at its line is checked. An account with room: the
    /// engine moves the login. None: said once, with the next CLI that has room.
    internal async Task OthersAutoAsync()
    {
        foreach (var p in Providers.Where(p => p != ProviderSwitch.Claude))
        {
            if (others.GetValueOrDefault(p) is not { } snap) continue;
            var line = LineOf(p);
            switch (ProviderSwitch.Check(snap, line, hysteresis))
            {
                case ProviderState.Room:
                    providerOut.Remove(p);
                    providerError.Remove(p);
                    break;
                case ProviderState.Out:
                    TellProviderOut(p, snap, line - hysteresis);
                    break;
                case ProviderState.Ask:
                    await ProviderAutoAsync(p, line);
                    break;
            }
        }
    }

    async Task ProviderAutoAsync(string p, double line)
    {
        List<AutoEvent> events;
        try { events = await engine.ProviderAutoAsync(p, line, hysteresis); }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception) { Program.Log(e); return; }
        foreach (var e in events)
        {
            switch (e.Event)
            {
                case "switch" when !e.DryRun:
                    providerOut.Remove(p);
                    providerError.Remove(p);
                    await RefreshOthersAsync();
                    await refresh(); // the panel shows it first
                    var (switched, moved) = ($"{ProviderCli.Title(p)} switched", ProviderSwitch.Notice(p, e.From, e.To));
                    if (p == "codex" && settings.CodexLiveSwap) notify(switched, moved + "\nOpen Codex sessions take it at their next turn.");
                    else if (p == "codex") TellWith(switched, moved + "\nNew Codex sessions use it; open ones keep their account.", "Move open sessions too", () => _ = MoveOpenCodexAsync());
                    else notify(switched, moved + $"\nNew {ProviderCli.Title(p)} sessions use it; running ones keep their account.");
                    break;
                case "all-exhausted" when others.GetValueOrDefault(p) is { } snap:
                    TellProviderOut(p, snap, line - hysteresis);
                    break;
                case "error" when providerError.GetValueOrDefault(p) != e.Message:
                    providerError[p] = e.Message ?? "";
                    notify($"Auto-switch can't move the {ProviderCli.Title(p)} login", e.Message ?? "engine error");
                    break;
            }
        }
    }

    /// Once per spell: "All Codex accounts near their limits", when the first frees up, and the CLI work carries on in.
    void TellProviderOut(string p, Snapshot snap, double roomLine)
    {
        if (!providerOut.Add(p)) return;
        var title = ProviderCli.Title(p);
        var text = ProviderSwitch.NextReset(snap.Accounts, roomLine, DateTimeOffset.Now) is { } t ? $"Earliest reset {Format.When(t, DateTimeOffset.Now)}." : "No reset time known.";
        var heading = $"All {title} accounts near their limits";
        if (FallbackFrom(p) is not { } next) { notify(heading, text); return; }
        var on = ProviderCli.Title(next);
        TellWith(heading, $"{text} {on} has room: continue interrupted {title} work there, in a new terminal.", AsksFolder == null ? null : $"Continue in {on}",
            () => AsksFolder!($"Folder of the interrupted {title} work", folder => context.Post(_ => _ = ContinueInAsync(p, next, folder, null), null)));
    }

    /// With auto-switch on: sessions stopped at a usage limit carry on by themselves, as Claude's do on Windows. Same CLI with
    /// room: its login moves and a session whose terminal is gone reopens on it, conversation resumed (one still open is
    /// told, never touched). No account left there: a new session in the next CLI with room, from notes of the stopped one.
    /// Stops older than the app are told about, never replayed at once.
    async Task OtherStopsAsync()
    {
        foreach (var p in Providers.Where(p => p != ProviderSwitch.Claude && others.ContainsKey(p)))
        {
            List<ProviderStop> stops;
            try { stops = (await engine.ProviderStopsAsync(p, Started - StopGrace)).Stops; }
            catch (Exception e) when (e is EngineException or IOException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception) { Program.Log(e); continue; }
            foreach (var s in stops)
            {
                if (!settings.AutoSwitch || disposed) return;
                var key = $"{p}:{s.SessionId}"; // one per session: a reopened session that stops again is not a new stop
                if (!continuing.Add(key)) continue;
                try { await HandleOtherStopAsync(p, s, key); }
                catch (Exception e) { Program.Log(e); }
                finally { continuing.Remove(key); }
            }
        }
    }

    /// With auto-switch on: a Claude Code session stopped at its limit with no Claude account left that has room carries on in
    /// the next CLI of the fallback order with room, from notes of that session, as on Windows. Once per stop (the moves
    /// record, `<session>#in-<cli>`); a stop older than the app is told about, never replayed at once; a Claude account with
    /// room means the work stays in Claude (the login moves, the window carries on there).
    async Task ClaudeStopsAsync()
    {
        if (snapshot() is not { } claude) return;
        List<StoppedSession> stops;
        try { stops = await Task.Run(() => ResumeStopped.Scan(ResumeStopped.ConfigDirs(claude.ActiveAccountNumber), DateTime.UtcNow)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Program.Log(e); return; }
        foreach (var s in stops)
        {
            if (!settings.AutoSwitch || disposed) return;
            var claudeRoom = ProviderSwitch.RoomOn(claude, LineOf(ProviderSwitch.Claude) - hysteresis) != null;
            if (CarryTarget(s, moves, claudeRoom, claudeRoom ? null : FallbackFrom(ProviderSwitch.Claude)) is not { } next || s.Limit?.At is not { } at) continue;
            var key = $"claude:{s.SessionId}";
            if (!continuing.Add(key)) continue;
            try
            {
                if (!ProviderSwitch.Automatic(at, Started, StopGrace) || !ProviderSwitch.UnderBudget(launched, DateTime.UtcNow))
                {
                    continue; // told of by `TellStops`, with its button
                }
                if (!Directory.Exists(s.Cwd) || !await Task.Run(() => ResumeStopped.StillStopped(s))) continue;
                if (await ContinueInAsync(ProviderSwitch.Claude, next, s.Cwd, s.Transcript)) Done($"{s.SessionId}#in-{next}"); // one new session per stop
            }
            catch (Exception e) { Program.Log(e); }
            finally { continuing.Remove(key); }
        }
    }

    /// Where a stopped Claude session carries on, or null: it is not stopped at a limit, it already carried on since that
    /// stop (`moves`: "session#…" → when), a Claude account still has room (`claudeRoom`: the work stays in Claude), or no
    /// CLI has room (`next` null).
    internal static string? CarryTarget(StoppedSession s, IReadOnlyDictionary<string, DateTime> moves, bool claudeRoom, string? next) =>
        !s.AtLimit || s.Limit?.At is not { } at || claudeRoom || next == null
        || moves.Any(m => m.Key.StartsWith(s.SessionId + "#", StringComparison.Ordinal) && m.Value >= at.UtcDateTime) ? null : next;

    async Task HandleOtherStopAsync(string p, ProviderStop s, string key)
    {
        var title = ProviderCli.Title(p);
        var folder = Path.GetFileName(s.Cwd.TrimEnd('\\', '/'));
        switch (ProviderSwitch.Judge(ProviderSwitch.LastActed(moves, p, s.SessionId), s.StoppedAt, ProviderSwitch.Spell))
        {
            case ProviderSwitch.StopAct.Skip: return;
            case ProviderSwitch.StopAct.Failed: // what we reopened stopped again at once: the meters were wrong about this CLI
                refused[p] = DateTime.UtcNow + ProviderSwitch.Spell;
                if (told.Add($"refused:{p}:{DateTime.UtcNow:yyyyMMddHH}"))
                    notify($"{title} refused the reopened session", $"It stopped again at once, so {title} is out whatever its meters say (a team workspace can be out of credits). Shiftbar treats {title} as out for 30 minutes.");
                break;
        }
        var auto = ProviderSwitch.Automatic(s.StoppedAt, Started, StopGrace) && ProviderSwitch.UnderBudget(launched, DateTime.UtcNow);
        if (RoomOnFor(p) != null)
        {
            if (await EnsureRoomAsync(p) is not { } on) return;
            var reopen = $"Reopen on {Summary.Name(on, 14)}";
            if (!auto)
            {
                // Older than the app: only offered.
                if (Offer(key, s.StoppedAt))
                    TellWith($"{folder} stopped at a {title} limit", $"{on.ShortName} has room: reopen it there, conversation resumed.", reopen, () => _ = ReopenOtherAsync(p, s, key, on));
                return;
            }
            if (s.Live != false)
            {
                // Still open (or cannot tell): the user's window, left alone.
                if (!Offer(key, s.StoppedAt)) return;
                if (p == "codex" && settings.CodexLiveSwap)
                    notify($"{folder} stopped at a {title} limit", $"{title} is now on {on.ShortName}, and that open window follows it: type continue there to carry on.");
                else
                    TellWith($"{folder} stopped at a {title} limit", $"{title} is now on {on.ShortName}. That window is still open: close it and reopen here, conversation resumed.",
                        reopen, () => _ = ReopenOtherAsync(p, s, key, on));
                return;
            }
            await ReopenOtherAsync(p, s, key, on);
            return;
        }
        if (FallbackFrom(p) is not { } next)
        {
            if (others.GetValueOrDefault(p) is { } snap) TellProviderOut(p, snap, LineOf(p) - hysteresis);
            return;
        }
        if (!auto)
        {
            if (Offer(key, s.StoppedAt))
                TellWith($"{folder} stopped: every {title} account is out", $"{ProviderCli.Title(next)} has room: continue it there, from notes of this session.",
                    $"Continue in {ProviderCli.Title(next)}", () => _ = ContinueOtherAsync(p, next, s, key));
            return;
        }
        await ContinueOtherAsync(p, next, s, key);
    }

    /// The same CLI, an account with room: the session is reopened on it, its conversation resumed.
    async Task ReopenOtherAsync(string p, ProviderStop s, string key, Account on)
    {
        var (title, folder) = (ProviderCli.Title(p), Path.GetFileName(s.Cwd.TrimEnd('\\', '/')));
        if (!Directory.Exists(s.Cwd)) { notify("Folder not found", s.Cwd); Done(key); return; }
        try
        {
            var exe = await Task.Run(() => ProviderCli.Find(p)) ?? throw new EngineException($"{title} CLI ({p}) not found on PATH.");
            var model = await ProviderCli.ModelArgsAsync(p, exe, on, LineOf(p) - hysteresis); // Antigravity: a model of a group with room
            Engine.LaunchConsoleWith(exe, $"{title} · {on.ShortName} · resumed", s.Cwd, [.. ProviderSwitch.ResumeArgs(p, s.SessionId), .. model]);
            Done(key); // one reopen per stop
            notify($"{folder} resumed", $"Reopened in {title} on {on.ShortName}, conversation continued.");
        }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception)
        {
            Program.Log(e);
            notify($"Could not reopen {folder}", Engine.Redact(e.Message));
        }
    }

    async Task ContinueOtherAsync(string source, string target, ProviderStop s, string key)
    {
        if (!Directory.Exists(s.Cwd)) { notify("Folder not found", s.Cwd); Done(key); return; }
        if (await ContinueInAsync(source, target, s.Cwd, s.Transcript)) Done(key); // one new session per stop
    }

    /// The notification's button: open Codex sessions follow a switch from now on.
    async Task MoveOpenCodexAsync()
    {
        try
        {
            var (now, reason) = await engine.CodexLiveSwapAsync("on");
            settings.CodexLiveSwap = now;
            settings.Save();
            SettingsSaved?.Invoke();
            if (now) notify("", "Open Codex sessions now take a switch at their next turn. New Codex sessions pick this up too.");
            else notify("Open Codex sessions can't follow a switch", reason ?? "");
        }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception)
        {
            Program.Log(e);
            notify("Open Codex sessions can't follow a switch", Engine.Redact(e.Message));
        }
    }

    void Done(string key)
    {
        var now = DateTime.UtcNow;
        launched.Add(now);
        moves[key] = now;
        ResumeStopped.SaveMoves(movesPath, moves, now);
    }

    /// The account of `p` work should start on, moving that CLI's login first when its active one is out. Null: none has room.
    async Task<Account?> EnsureRoomAsync(string p)
    {
        if (RoomOnFor(p) is not { } on) return null;
        if (on.Active) return on;
        var r = await engine.SwitchAsync(on.Number, p);
        if (p != ProviderSwitch.Claude) await RefreshOthersAsync();
        await refresh();
        if (r.Switched) notify($"{ProviderCli.Title(p)} switched", ProviderSwitch.Notice(p, r.From, r.To ?? new AccountRef(on.Number, on.Email)));
        return on;
    }

    /// A new session of `target` in the interrupted work's folder, started with notes the engine builds locally from the
    /// `source` session (`cswap handoff`). Not a resume: only the notes carry over.
    async Task<bool> ContinueInAsync(string source, string target, string folder, string? transcript)
    {
        try
        {
            var who = await EnsureRoomAsync(target) ?? SnapOf(target)?.Accounts.FirstOrDefault(a => a.Active);
            var exe = target == ProviderSwitch.Claude ? null
                : await Task.Run(() => ProviderCli.Find(target)) ?? throw new EngineException($"{ProviderCli.Title(target)} CLI ({target}) not found on PATH.");
            // The stopped conversation as the target's own session (its resume command), else notes to start from.
            var carried = await engine.CarryAsync(source, target, folder, transcript, exe == null ? who?.Number : null);
            var args = ProviderSwitch.CarryArgs(target, carried);
            var title = $"{ProviderCli.Title(target)} · continued" + (who == null ? "" : $" · {who.ShortName}");
            if (exe == null) engine.LaunchConsole(title, folder, Launch.Run(who?.Number, settings.PreserveRemoteControl, args));
            else Engine.LaunchConsoleWith(exe, title, folder, [.. args, .. await ProviderCli.ModelArgsAsync(target, exe, who, LineOf(target) - hysteresis)]);
            notify("Continued in another CLI", ProviderSwitch.CarryNotice(Path.GetFileName(folder.TrimEnd('\\', '/')), source, target, carried));
            return true;
        }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            Program.Log(e);
            notify("Could not continue", Engine.Redact(e.Message));
            return false;
        }
    }
}
