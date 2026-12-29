using System.Drawing;
using System.Windows.Forms;
using Shiftbar.Fly;
namespace Shiftbar;

/// Auto-switch for the other CLIs (Codex, Grok, Antigravity) and the step across CLIs: when every account of one is out,
/// its interrupted work can carry on in the next one with room, from hand-off notes. Nothing here closes, restarts or
/// types into a running session: a switch moves only the login new sessions read, and a continue opens a new terminal.
public sealed partial class TrayApp
{
    /// The CLIs auto-switch covers, in fallback order (the one setting).
    List<string> Providers => ProviderSwitch.Order(_settings.ProviderOrder);
    readonly Dictionary<string, DateTime> _refused = []; // CLI → until when it counts as out, after a reopened session stopped again at once
    readonly List<DateTime> _launched = []; // when windows were opened by themselves
    readonly HashSet<string> _providerOut = []; // CLIs already reported as out of accounts, until one has room again
    readonly Dictionary<string, string> _providerError = []; // CLI → the engine error last shown for it

    Snapshot? SnapOf(string provider) => provider == ProviderSwitch.Claude ? _snap : _others.GetValueOrDefault(provider).Snap;

    /// The automatic line of a CLI's active login, from its own burn rate, as Claude's.
    double LineOf(string provider) => provider == ProviderSwitch.Claude ? Threshold
        : SnapOf(provider)?.Accounts.FirstOrDefault(a => a.Active) is { } on ? _line.For(on, null) : SwitchLine.Unknown;

    /// Where work stopped in `from` can carry on: the next CLI in the order whose active login has room.
    /// An offer is made once per stop, and remembered across restarts: the tray no longer re-announces the day's old stops
    /// every time it starts. Stops older than `OfferWindow` are not worth offering at all.
    static readonly TimeSpan OfferWindow = TimeSpan.FromHours(3);

    bool Offer(string key, DateTimeOffset stoppedAt)
    {
        if (DateTimeOffset.UtcNow - stoppedAt > OfferWindow) return false;
        var k = $"offered:{key}!{stoppedAt.UtcTicks}";
        if (_resumed.ContainsKey(k)) return false;
        var now = DateTime.UtcNow;
        _resumed[k] = now;
        ResumeStopped.SaveMoves(MovesPath, _resumed, now);
        return true;
    }

    /// Whether open sessions of this CLI take a switch by themselves (Codex with live swap on).
    bool Follows(string p) => p == "codex" && _settings.CodexLiveSwap;

    bool Refused(string p) => _refused.TryGetValue(p, out var until) && until > DateTime.UtcNow;

    /// The account work in `p` can start on, or null: none has room, or the CLI just refused work its meters said it could take.
    Account? RoomOnFor(string p, double roomLine) => Refused(p) ? null : ProviderSwitch.RoomOn(SnapOf(p), roomLine);

    string? FallbackFrom(string from) => ProviderSwitch.Fallback(from, Providers, p => !Refused(p) && ProviderSwitch.HasRoom(SnapOf(p), LineOf(p)));

    /// With auto-switch on, after the other CLIs are listed: each one whose active login reads at its line is checked. An
    /// account with room: the engine moves the login (its rule, its exclusions, its hold on a hand-picked account). None:
    /// said once, with the next CLI that has room.
    async Task OthersAutoAsync()
    {
        var hysteresis = _engineHysteresis ?? 10;
        foreach (var p in Providers.Where(p => p != ProviderSwitch.Claude))
        {
            if (_others.GetValueOrDefault(p).Snap is not { } snap) continue;
            var line = LineOf(p);
            switch (ProviderSwitch.Check(snap, line, hysteresis))
            {
                case ProviderState.Room:
                    _providerOut.Remove(p);
                    _providerError.Remove(p);
                    break;
                case ProviderState.Out:
                    TellProviderOut(p, snap, line - hysteresis);
                    break;
                case ProviderState.Ask:
                    await ProviderAutoAsync(p, line, hysteresis);
                    break;
            }
        }
    }

    async Task ProviderAutoAsync(string p, double line, double hysteresis)
    {
        List<AutoEvent> events;
        try { events = await _engine.ProviderAutoAsync(p, line, hysteresis); }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception) { Program.Log(e); return; }
        foreach (var e in events)
        {
            switch (e.Event)
            {
                case "switch" when !e.DryRun:
                    _providerOut.Remove(p);
                    _providerError.Remove(p);
                    if (e.To?.Number is { } to) Switched(p, to);
                    if (Follows(p))
                        Notify($"{ProviderCli.Title(p)} switched", ProviderSwitch.Notice(p, e.From, e.To) + "\nOpen Codex sessions take it at their next turn.", ToolTipIcon.None);
                    else if (p == "codex")
                        Notify($"{ProviderCli.Title(p)} switched", ProviderSwitch.Notice(p, e.From, e.To) + "\nNew Codex sessions use it; open ones keep their account.", ToolTipIcon.None,
                            ("Move open sessions too", () => _ = SetCodexLiveSwapAsync(true)));
                    else
                        Notify($"{ProviderCli.Title(p)} switched", ProviderSwitch.Notice(p, e.From, e.To) + $"\nNew {ProviderCli.Title(p)} sessions use it; running ones keep their account.", ToolTipIcon.None);
                    try { _others[p] = (await _engine.ListAsync(false, p), null); }
                    catch (Exception x) when (x is EngineException or IOException or System.Text.Json.JsonException) { Program.Log(x); }
                    break;
                case "all-exhausted" when _others.GetValueOrDefault(p).Snap is { } snap:
                    TellProviderOut(p, snap, line - hysteresis);
                    break;
                case "error" when _providerError.GetValueOrDefault(p) != e.Message:
                    _providerError[p] = e.Message ?? "";
                    Notify($"Auto-switch can't move the {ProviderCli.Title(p)} login", e.Message ?? "engine error", ToolTipIcon.Warning);
                    break;
            }
        }
    }

    /// Once per spell: "All Codex accounts near their limits", when the first frees up, and the CLI to carry on in.
    void TellProviderOut(string p, Snapshot snap, double roomLine)
    {
        if (!_providerOut.Add(p)) return;
        var title = ProviderCli.Title(p);
        var text = ProviderSwitch.NextReset(snap.Accounts, roomLine, DateTimeOffset.Now) is { } t ? $"Earliest reset {Format.When(t, DateTimeOffset.Now)}." : "No reset time known.";
        if (FallbackFrom(p) is { } next)
            Notify($"All {title} accounts near their limits", $"{text} {ProviderCli.Title(next)} has room: continue interrupted {title} work there, in a new terminal.",
                ToolTipIcon.Warning, ($"Continue in {ProviderCli.Title(next)}", () => _ = ContinueInAsync(p, next, null, null)));
        else Notify($"All {title} accounts near their limits", text, ToolTipIcon.Warning);
    }

    static readonly DateTimeOffset TrayStarted = DateTimeOffset.Now;
    static readonly TimeSpan StopGrace = TimeSpan.FromMinutes(10);

    /// With auto-switch on: Codex / Grok / Antigravity sessions stopped at a usage limit carry on by themselves, as Claude's do.
    /// An account of the same CLI with room: the login moves there and a session whose window is gone is reopened on it,
    /// conversation resumed (one still open is offered: two windows on one conversation would collide). No account left in
    /// that CLI: the work continues in the next CLI of the fallback order that has room, from notes of that session.
    /// Nothing here closes or types into a running window. Stops older than the tray are offered, never replayed at once.
    async Task OtherStopsAsync()
    {
        var hysteresis = _engineHysteresis ?? 10;
        foreach (var p in Providers.Where(p => p != ProviderSwitch.Claude && _others.ContainsKey(p)))
        {
            List<ProviderStop> stops;
            try { stops = (await _engine.ProviderStopsAsync(p, TrayStarted - StopGrace)).Stops; }
            catch (Exception e) when (e is EngineException or IOException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception) { Program.Log(e); continue; }
            foreach (var s in stops)
            {
                var key = $"{p}:{s.SessionId}"; // one per session: a reopened session that stops again is not a new stop
                if (_continuingOther.Contains(key)) continue;
                _continuingOther.Add(key);
                try { await HandleOtherStopAsync(p, s, key, hysteresis); }
                finally { _continuingOther.Remove(key); }
            }
        }
    }

    readonly HashSet<string> _continuingOther = [];
    readonly Dictionary<string, DateTime> _notBefore = []; // what failed by itself is left alone for a while

    /// A failure is shown in a box to whoever clicked. What went on by itself says it once, in a notice.
    void Failed(string title, Exception e, bool clicked)
    {
        if (clicked) { Error(title, e); return; }
        Program.Log(e);
        if (_told.Add($"failed:{title}:{e.Message}")) Notify(title, Engine.Redact(e.Message), ToolTipIcon.Warning);
    }

    async Task HandleOtherStopAsync(string p, ProviderStop s, string key, double hysteresis)
    {
        if (_notBefore.TryGetValue(key, out var until) && DateTime.UtcNow < until) return;
        var title = ProviderCli.Title(p);
        var folder = Path.GetFileName(s.Cwd.TrimEnd('\\', '/'));
        switch (ProviderSwitch.Judge(ProviderSwitch.LastActed(_resumed, p, s.SessionId), s.StoppedAt, ProviderSwitch.Spell))
        {
            case ProviderSwitch.StopAct.Skip: return;
            case ProviderSwitch.StopAct.Failed: // what we reopened stopped again at once: the meters were wrong about this CLI
                _refused[p] = DateTime.UtcNow + ProviderSwitch.Spell;
                if (_told.Add($"refused:{p}:{DateTime.UtcNow:yyyyMMddHH}"))
                    Notify($"{title} refused the reopened session", $"It stopped again at once, so {title} is out whatever its meters say (a team workspace can be out of credits). Shiftbar treats {title} as out for 30 minutes.", ToolTipIcon.Warning);
                break;
        }
        var auto = ProviderSwitch.Automatic(s.StoppedAt, TrayStarted, StopGrace) && ProviderSwitch.UnderBudget(_launched, DateTime.UtcNow);
        var on = RoomOnFor(p, LineOf(p) - hysteresis);
        if (on != null)
        {
            if (!auto)
            {
                if (Offer(key, s.StoppedAt))
                    Notify($"{folder} stopped at a {title} limit", $"{on.ShortName} has room: reopen it there, conversation resumed.", ToolTipIcon.Warning,
                        ($"Reopen on {Summary.Name(on, 14)}", () => _ = ReopenOtherAsync(p, s, key, hysteresis, force: true)));
                return;
            }
            await ReopenOtherAsync(p, s, key, hysteresis, force: false);
            return;
        }
        if (FallbackFrom(p) is not { } next)
        {
            if (_others.GetValueOrDefault(p).Snap is { } snap) TellProviderOut(p, snap, LineOf(p) - hysteresis);
            return;
        }
        if (!auto)
        {
            if (Offer(key, s.StoppedAt))
                Notify($"{folder} stopped: every {title} account is out", $"{ProviderCli.Title(next)} has room: continue it there, from notes of this session.",
                    ToolTipIcon.Warning, ($"Continue in {ProviderCli.Title(next)}", () => _ = ContinueOtherAsync(p, next, s, key)));
            return;
        }
        await ContinueOtherAsync(p, next, s, key, clicked: false);
    }

    /// Same CLI, an account with room: the login moves there (when the active one is out), then the session is reopened on it.
    /// `force`: the user clicked, so an open window is no reason to wait.
    async Task ReopenOtherAsync(string p, ProviderStop s, string key, double hysteresis, bool force)
    {
        var title = ProviderCli.Title(p);
        var folder = Path.GetFileName(s.Cwd.TrimEnd('\\', '/'));
        if (await EnsureRoomAsync(p, LineOf(p) - hysteresis, force) is not { } on) { if (!force) _notBefore[key] = DateTime.UtcNow.AddMinutes(10); return; }
        if (!force && !ProviderSwitch.UnderBudget(_launched, DateTime.UtcNow)) return;
        if (s.Live != false && !force)
        {
            // Still open (or cannot tell): the user's window, left alone. New sessions already use the account with room.
            if (Follows(p))
            {
                // Its open window asks for the login every turn: one more message there runs on the account with room.
                if (Offer(key, s.StoppedAt))
                    Notify($"{folder} stopped at a {title} limit", $"{title} is now on {on.ShortName}, and that open window follows it: type continue there to carry on.", ToolTipIcon.Warning);
                return;
            }
            if (Offer(key, s.StoppedAt))
                Notify($"{folder} stopped at a {title} limit", $"{title} is now on {on.ShortName}. That window is still open: close it and reopen here, conversation resumed.",
                    ToolTipIcon.Warning, ($"Reopen on {Summary.Name(on, 14)}", () => _ = ReopenOtherAsync(p, s, key, hysteresis, force: true)));
            return;
        }
        if (!Directory.Exists(s.Cwd)) { Notify("Folder not found", s.Cwd, ToolTipIcon.Warning); _resumed[key] = DateTime.UtcNow; return; }
        try
        {
            var exe = await Task.Run(() => ProviderCli.Find(p)) ?? throw new EngineException($"{title} CLI ({p}) not found on PATH.");
            // Antigravity with one model group out: the session goes on with a model of a group that has room.
            var model = await ProviderCli.ModelArgsAsync(p, exe, on, LineOf(p) - hysteresis);
            Engine.LaunchConsoleWith(exe, $"{title} · {on.ShortName} · resumed", s.Cwd, [.. ProviderCli.Prefix(p), .. ProviderSwitch.ResumeArgs(p, s.SessionId), .. model], ProviderCli.Env(p));
            var now = DateTime.UtcNow;
            _launched.Add(now);
            _resumed[key] = now; // one reopen per stop
            ResumeStopped.SaveMoves(MovesPath, _resumed, now);
            Notify($"{folder} resumed", $"Reopened in {title} on {on.ShortName}, conversation continued.", ToolTipIcon.None);
        }
        catch (Exception e) { if (!force) _notBefore[key] = DateTime.UtcNow.AddMinutes(10); Failed($"Could not reopen {folder}", e, force); }
    }

    async Task ContinueOtherAsync(string source, string target, ProviderStop s, string key, bool clicked = true)
    {
        if (!Directory.Exists(s.Cwd)) { Notify("Folder not found", s.Cwd, ToolTipIcon.Warning); _resumed[key] = DateTime.UtcNow; return; }
        if (!await ContinueInAsync(source, target, s.Cwd, s.Transcript, clicked: clicked)) { if (!clicked) _notBefore[key] = DateTime.UtcNow.AddMinutes(10); return; }
        var now = DateTime.UtcNow;
        _launched.Add(now);
        _resumed[key] = now; // one new session per stop
        ResumeStopped.SaveMoves(MovesPath, _resumed, now);
    }

    /// The account of `p` work should start on, moving that CLI's login first when its active one is out. Null: none has room,
    /// or the switch failed (said).
    async Task<Account?> EnsureRoomAsync(string p, double line, bool clicked)
    {
        if (RoomOnFor(p, line) is not { } on) return null;
        if (on.Active) return on;
        try
        {
            var r = await _engine.SwitchAsync(on.Number, p);
            if (p == ProviderSwitch.Claude) { if (r.Switched) Switched(on.Number); _snap = await _engine.ListAsync(); }
            else _others[p] = (await _engine.ListAsync(false, p), null);
            RenderDash();
            if (r.Switched) Notify($"{ProviderCli.Title(p)} switched", ProviderSwitch.Notice(p, r.From, r.To ?? new AccountRef(on.Number, on.Email)), ToolTipIcon.None);
            return on;
        }
        catch (Exception e) { Failed($"Could not switch {ProviderCli.Title(p)}", e, clicked); return null; }
    }

    /// A new session of `target` in the interrupted work's folder, started with notes the engine builds locally from the
    /// `source` session (`cswap handoff`). Not a resume: only the notes carry over. `folder` null: asked for. The stopped
    /// session, if it still has a window, is left as it is.
    /// `window`: the stopped Claude Code window itself (its pid and session, and the limit it stopped at). With auto-switch on,
    /// the next CLI is first offered that very window (`ConsoleNudge.HandOverAsync`); anything short of that opens a new one.
    async Task<bool> ContinueInAsync(string source, string target, string? folder, string? transcript, (int Pid, string SessionId, DateTimeOffset Stop)? window = null, bool clicked = true)
    {
        folder ??= PickFolder($"Folder of the interrupted {ProviderCli.Title(source)} work", _settings.TerminalFolder ?? StoreSecurity.UserProfile);
        if (folder == null) return false;
        try
        {
            // The target's login moves onto an account with room first when its active one is out.
            var who = await EnsureRoomAsync(target, LineOf(target) - (_engineHysteresis ?? 10), clicked) ?? SnapOf(target)?.Accounts.FirstOrDefault(a => a.Active);
            var exe = target == ProviderSwitch.Claude ? null
                : await Task.Run(() => ProviderCli.Find(target)) ?? throw new EngineException($"{ProviderCli.Title(target)} CLI ({target}) not found on PATH.");
            // The stopped conversation as the target's own session (its resume command), else notes to start from.
            var carried = await _engine.CarryAsync(source, target, folder, transcript, exe == null ? who?.Number : null);
            var args = ProviderSwitch.CarryArgs(target, carried);
            var title = $"{ProviderCli.Title(target)} · continued" + (who == null ? "" : $" · {who.ShortName}");
            // Claude through `cswap run` on the active account (plain claude, the default login); another CLI as itself, on its own login.
            var notice = ProviderSwitch.CarryNotice(Path.GetFileName(folder.TrimEnd('\\', '/')), source, target, carried);
            if (exe == null) _engine.LaunchConsole(title, folder, Launch.Run(who?.Number, _settings.PreserveRemoteControl, args));
            else
            {
                string[] full = [.. ProviderCli.Prefix(target), .. args, .. await ProviderCli.ModelArgsAsync(target, exe, who, LineOf(target) - (_engineHysteresis ?? 10))];
                // The same window first: Claude Code leaves it and its shell starts the next CLI there.
                if (window is { } w && _settings.AutoSwitch && OperatingSystem.IsWindows())
                {
                    var plan = new HandOverPlan(exe, full, folder, w.Stop);
                    var result = await ConsoleNudge.HandOverAsync(Environment.ProcessPath!, w.Pid, w.SessionId, plan);
                    // Right after a stop the window is not quiet yet, or the user is still at the keyboard: it is asked again for a while.
                    for (var i = 0; i < 10 && ConsoleNudge.HandOverWaits(result); i++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30));
                        result = await ConsoleNudge.HandOverAsync(Environment.ProcessPath!, w.Pid, w.SessionId, plan);
                    }
                    Program.Log($"hand-over: {w.SessionId} to {target}: {result}");
                    // The window moved on (someone typed, or it ran again) while it waited: nothing to carry on.
                    if (result == "refused no-stop" && DateTimeOffset.UtcNow - w.Stop > CarryOn.Quiet + TimeSpan.FromMinutes(1)) return false;
                    if (result.StartsWith("sent"))
                    {
                        Notify("Continued in the same window", notice, ToolTipIcon.None);
                        return true;
                    }
                }
                Engine.LaunchConsoleWith(exe, title, folder, full, ProviderCli.Env(target));
            }
            Notify("Continued in another CLI", notice, ToolTipIcon.None);
            return true;
        }
        catch (Exception e) { Failed("Could not continue", e, clicked); return false; }
    }
}
