using System.Drawing;
using System.Windows.Forms;
using Shiftbar.Fly;
using System.Globalization;

namespace Shiftbar;

public sealed partial class TrayApp : ApplicationContext
{
    readonly Engine _engine;
    readonly DockSettings _settings = DockSettings.Load();
    readonly NotifyIcon _tray;
    readonly Flyout _dash = new();
    readonly System.Windows.Forms.Timer _timer = new(), _watch = new();
    readonly ContextMenuStrip _menu = new();
    string? _trayIconKey, _trayTip;
    Snapshot? _snap;
    string? _error;
    bool _busy;
    bool? _pending; // a request made during a busy pass: null none, else whether it forces a refresh
    bool _pendingAuto; // whether a request made during a busy pass wants the auto-switch and reopen steps too
    DateTime _dashHiddenAt;
    DateTimeOffset? _lastExhaustedNotice;
    string? _lastBlockedNotice;
    readonly Dictionary<string, DateTime> _resumed = ResumeStopped.LoadMoves(MovesPath); // "session id#account" → when it was last reopened there
    readonly HashSet<string> _told = [], _reported = []; // reported session limits and limits handed to the engine
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Limit> _subagentLimits = []; // session id → a limit error seen in its subagent/workflow files
    readonly LimitWatch _limitWatch;
    readonly LimitSwitch _limits;
    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    int _engineSwitches; // the engine's own auto check or a menu switch is running: a window move must not race it
    readonly SemaphoreSlim _movePass = new(1, 1); // one pass of reopening windows at a time, whoever asks
    bool _watching; // a poll running
    double? _engineThreshold, _engineHysteresis; // the engine's own, so windows move at the line the default login switches at
    int _engineSwitchBuffer; // autoswitch.switchBufferSeconds, for the settings box
    double Threshold => _snap?.Accounts.FirstOrDefault(a => a.Active) is { } on
        ? _line.For(on, null) // the default login's automatic line
        : _engineThreshold ?? 97; // no login listed yet
    readonly SwitchLine _line = new();
    int _switches; // switches the tray made: an account list started before one is older than the state they left

    /// While auto-switch is on, its check runs at least this often, whatever the dashboard refresh is:
    /// a window that hits a limit should not wait out a long refresh before anything happens.
    const int AutoSeconds = 30;
    /// The poll under the file watchers: live windows' transcripts are read from where they were last read, and a nudge
    /// that had to wait is tried again. Local only, no engine call.
    const int WatchMs = 2000;
    int TimerMs => (_settings.AutoSwitch ? Math.Min(_settings.RefreshSeconds, AutoSeconds) : _settings.RefreshSeconds) * 1000;
    QuotaAlerts _quota = new();

    public TrayApp(Engine engine, bool minimized)
    {
        _engine = engine;
        _limits = new(() => _snap, ResumeStopped.DefaultLogin, () => LiveOrLaunching(),
            _engine.ImportUsageAsync, _engine.SwitchNowAsync, _reported, Program.Log, threshold: () => Threshold, hysteresis: () => _engineHysteresis ?? 10);
        _limitWatch = new(hit =>
        {
            try { _ui.Post(_ => _ = OnLimitAsync(hit), null); }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { } // exiting: the UI is gone
        }, Program.Log);
        _tray = new NotifyIcon { Icon = TrayIcons.App, Text = "Shiftbar", Visible = true, ContextMenuStrip = _menu };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleDashboard(); };
        _menu.Opening += (_, _) => BuildMenu();

        _dash.SwitchRequested += a => _ = SwitchAsync(a);
        _dash.TerminalRequested += a => _ = AccountActionAsync(a, "terminal-folder");
        _dash.AccountAction += (a, act) => _ = AccountActionAsync(a, act);
        _dash.BrowserChoices = BrowserChoices;
        _dash.RefreshRequested += () => _ = TickAsync(runAuto: false, refresh: true);
        _dash.SettingsRequested += () => { if (_dash.SettingsOpen) _dash.CloseSettings(); else _ = ShowSettingsAsync(); };
        _dash.AddRequested += () => AddMenu();
        _setup = new Runs.Setup(new SetupHost(this));
        _dash.Setup = _setup;
        _dash.UseBestRequested += () => _ = UseBestAsync();
        _dash.SessionTerminalRequested += OpenSessionTerminal;
        _dash.KeepRequested += ToggleKept;
        _dash.KeptOf = s => _snap is { } snap ? (_kept.StaysOn(s, snap.Accounts), _kept.Move(s, snap.Accounts)) : default;
        _dash.ContinueRequested += s => { if (s.Stop != null) _ = ContinueAsync(s.Stop, s.ContinueOn); };
        _dash.WindowRequested += ShowAgentWindow;
        _dash.Order = _settings.Arrangement;
        _dash.Arranged += () => _settings.Save();
        _dash.VisibleChanged += (_, _) => { if (!_dash.Visible) _dashHiddenAt = DateTime.UtcNow; if (_runs != null) _runs.Looking = _dash.Visible; };
        _dash.DismissStarted += () => _dashHiddenAt = DateTime.UtcNow;
        _dash.PinToggled += pinned => { _settings.Pinned = pinned; SavePinnedPosition(); };
        _dash.Moved += SavePinnedPosition;

        _ = Task.Run(HardenStores); // the first run after a move re-permissions every file under the data folder: minutes, never on the UI thread
        _timer.Interval = TimerMs;
        _timer.Tick += (_, _) => _ = TickAsync(runAuto: true);
        _timer.Start();
        _watch.Interval = WatchMs;
        _watch.Tick += (_, _) => _ = WatchAsync();
        _watch.Start();
        _ = TickAsync(runAuto: true);
        WatchAgents();
        KeepTakingTurns();
        if (_settings.Pinned)
        {
            _dash.SetPinned(true);
            RenderDash();
            _dash.ShowPinnedAt(_settings.PinnedX, _settings.PinnedY, _settings.PinnedTo);
        }
        else if (!minimized) _dash.ShowNearTray();
        else if (_lastSeen.Count > 0) _dash.BeginInvoke(() => { RenderDash(); _dash.Prewarm(); WarmSettingsSoon(); }); // the first click finds everything ready
    }

    void HardenStores()
    {
        foreach (var dir in new[] { StoreSecurity.BackupRoot, DockSettings.Dir })
        {
            try { if (!Directory.Exists(dir) || !StoreSecurity.IsHardened(dir)) StoreSecurity.Harden(dir); }
            catch (Exception e) { _ui.Post(_ => Notify("Could not restrict folder permissions", $"{dir}: {e.Message}", ToolTipIcon.Warning), null); }
        }
        ClaudeCli.PurgeEnrollLeftovers(ClaudeCli.EnrollRoot);
    }

    void ToggleDashboard()
    {
        if (_dash.Visible && _dash.Pinned) { _dash.Activate(); return; }
        if (_dash.Visible && !_dash.IsClosing) { _dash.Dismiss(); return; }
        // A click on the tray first deactivates (hides) the flyout; don't reopen it.
        if ((DateTime.UtcNow - _dashHiddenAt).TotalMilliseconds < 300) return;
        ShowDashboard();
    }

    /// Shiftbar was started once more: its panel opens.
    public void ShowFromOutside() => _ui.Post(_ => { if (!_dash.Visible || _dash.IsClosing) ShowDashboard(); else _dash.Activate(); }, null);

    void ShowDashboard()
    {
        // Show the pre-warmed flyout immediately with zero engine spawn or row rebuild blocking frame 1;
        // refresh once the entrance glide settles.
        RenderDash(); // nothing when unchanged; else the opening shows what is true now, not the last hidden picture
        if (_dash.Pinned)
        {
            _dash.ShowPinnedAt(_settings.PinnedX, _settings.PinnedY, _settings.PinnedTo);
            _dash.Activate();
            RenderDash();
            _ = TickAsync(runAuto: false, refresh: true);
            WarmSettingsSoon();
        }
        else
        {
            _dash.ShowNearTray(() => { _ = TickAsync(runAuto: false, refresh: true); WarmSettingsSoon(); });
        }
    }

    void SavePinnedPosition()
    {
        if (_dash.Pinned) (_settings.PinnedX, _settings.PinnedY, _settings.PinnedTo) = (_dash.PinnedLeft, _dash.PinnedTop, _dash.StuckTo);
        _settings.Save();
    }

    async Task TickAsync(bool runAuto, bool refresh = false)
    {
        if (_busy)
        {
            _pending = refresh || _pending == true; // one re-run right after the current pass
            _pendingAuto |= runAuto;
            return;
        }
        _busy = true;
        _dash.SetStatus(Flyout.Updating);
        Snapshot? fresh = null; // this pass's reading only; a failed poll never feeds the quota alerts
        try
        {
            if (runAuto && _settings.AutoSwitch)
            {
                await ReportLimitsAsync(); // the engine learns of a limit the API just gave before it decides
                await AutoTickAsync();
            }
            var reread = _settings.AutoPrime && Prime.WantsReread(DateTimeOffset.Now);
            var switches = _switches;
            var listed = await ProviderCli.AdoptAsync(_engine, _settings, ProviderSwitch.Claude, await _engine.ListAsync(refresh || reread), refresh);
            if (switches == _switches || _snap == null) _snap = listed;
            else (_pending, _pendingAuto) = (refresh || _pending == true, _pendingAuto | runAuto); // listed before a switch the tray made: listed again
            _line.Observe(listed.Accounts, DateTimeOffset.Now); // the automatic line's burn rates
            if (reread) Prime.Reread(DateTimeOffset.Now); // spent only on a reading that came back
            if (_settings.AutoPrime && Prime.Observe(_snap.Accounts, DateTimeOffset.Now)) Prime.Save();
            if (_settings.AutoPrime && Prime.Problem != _primeProblem && (_primeProblem = Prime.Problem) != null)
                Notify("Auto-Prime paused", _primeProblem, ToolTipIcon.Warning);
            fresh = _snap;
            RcObserve(_snap.ActiveAccountNumber); // a login change drops Remote Control in default-login windows
            BrowserObserve(); // and opens the new account's browser profile
            _engine.StatsSyncTick(Program.Log);
            await ResumeStoppedAsync(_snap, recover: runAuto && _settings.AutoSwitch); // the Sessions list and stop notices always; orphan recovery with auto-switch
            _error = null;
            _dash.SetStatus($"{DateTime.Now:HH:mm}");
        }
        catch (Exception e)
        {
            _error = Engine.Redact(e.Message);
            _dash.SetStatus(Flyout.Offline);
        }
        finally
        {
            _busy = false;
        }
        // Pre-warm the hidden flyout (handle + rows) so clicking the tray icon opens instantaneously without cold creation.
        if (_snap != null) { RenderDash(); _dash.Prewarm(); } // Claude's accounts now; the other CLIs' reading and scans below can take seconds
        var others = await PollOthersAsync(refresh);
        KeepSeen();
        await LookAtClisAsync();
        if (runAuto && _settings.AutoSwitch && ProviderCli.All.Any(_others.ContainsKey) && OtherClisAllowed())
        {
            await OthersAutoAsync();
            await OtherStopsAsync(); // their sessions stopped at a limit carry on, as Claude's do
        }
        AutoPrimeTick();
        if (_settings.QuotaNotifications)
        {
            // Claude's alerts carry the switch offer; the other CLIs' (this pass's readings only) join the same card.
            var alerts = fresh != null ? _quota.Observe(fresh.Accounts) : [];
            var all = alerts.Concat(_quota.Observe(others)).ToList();
            if (QuotaAlerts.Balloon(all) is { } balloon)
                Notify(balloon.Title, balloon.Text, action: fresh != null && Summary.SwitchOffer(alerts, fresh.Accounts, _settings.AutoSwitch) is { } offer
                    ? ($"Switch to {Summary.Name(offer, 14)}", () => _ = SwitchAsync(offer)) : null);
        }
        var active = _snap?.Accounts.FirstOrDefault(a => a.Active) ?? ProviderCli.All.Where(_others.ContainsKey).SelectMany(p => _others[p].Snap?.Accounts ?? []).FirstOrDefault(a => a.Active);
        var peak = active?.ShownUsage == null ? (double?)null : Format.Peak(active);
        var iconKey = $"{(peak is { } pv ? Palette.ForPct(pv).ToArgb() : 0)}|{_settings.AutoSwitch}|{peak.HasValue}";
        if (iconKey != _trayIconKey)
        {
            _trayIconKey = iconKey;
            var old = _tray.Icon;
            _tray.Icon = TrayIcons.WithDot(peak, _settings.AutoSwitch);
            if (old != TrayIcons.App) old?.Dispose();
        }
        var tip = Summary.TooltipAll([.. _snap?.Accounts ?? [], .. ProviderCli.All.Where(_others.ContainsKey).SelectMany(p => _others[p].Snap?.Accounts ?? [])], _settings.AutoSwitch, Threshold);
        if (tip != _trayTip) { _trayTip = tip; _tray.Text = tip; }
        if (_snap != null) RenderDash();
        if (_pending is { } again)
        {
            var auto = _pendingAuto;
            (_pending, _pendingAuto) = (null, false);
            _ = TickAsync(runAuto: auto, refresh: again);
        }
    }

    /// The live login, as listed; a default-login stop is charged to it only while the engine's record agrees (an in-app /login, or a switch not listed yet, parts them).
    /// Accounts with a `cswap run` window, and those a window was just reopened on (its marker appears a few seconds later).
    HashSet<int> LiveOrLaunching()
    {
        var live = ResumeStopped.LiveProfiles(ResumeStopped.ConfigDirs(null));
        live.UnionWith(ResumeStopped.Launching(_resumed, DateTime.UtcNow)); // the UI thread's, as is every writer of it
        return live;
    }

    List<StoppedSession> ScanStops(Snapshot? snap, bool includeBusy = false)
    {
        var (recorded, changed) = ResumeStopped.DefaultLogin();
        var live = snap?.ActiveAccountNumber;
        foreach (var (id, l) in _subagentLimits) if (l.ResetsAt?.UtcDateTime <= DateTime.UtcNow) _subagentLimits.TryRemove(id, out _); // reset: no longer a stop
        return ResumeStopped.Scan(ResumeStopped.ConfigDirs(live), DateTime.UtcNow, recorded == live ? changed : DateTime.MaxValue, includeBusy, _subagentLimits);
    }

    /// The net under the file watchers, every couple of seconds: watchers are (re)started, live windows' files are read from
    /// where they were last read (a missed event, or an overflow, costs nothing).
    async Task WatchAsync()
    {
        if (_watching) return;
        _watching = true;
        try
        {
            await Task.Run(() =>
            {
                var dirs = ResumeStopped.ConfigDirs(null);
                _limitWatch.Sync(dirs.Select(d => d.Dir));
                _limitWatch.Poll(ResumeStopped.LiveTranscripts(dirs, DateTime.UtcNow));
            });
            _ = KeepTickAsync(); // a window kept on its account is reopened there; what is below leaves such a window alone
            await RcTickAsync();
            await CarryOnTickAsync(); // a window whose background agents a limit stopped is told to carry on
            BrowserTick();
        }
        catch (Exception e) { Program.Log(e); }
        finally { _watching = false; }
    }

    /// A usage-limit error was just written (any window, Claude Code subagent or workflow): the default login leaves the refused
    /// account within a second or two, from the latest reading, then windows stopped at the limit are reopened. Nothing
    /// waits for a refresh, a tray pass or a quiet spell.
    async Task OnLimitAsync(LimitHit hit)
    {
        try
        {
            // A hit in a subagent or workflow file stops its window too: mark the session for the move pass.
            if (ResumeStopped.SubagentSession(hit.ConfigDir, hit.File) is { } sessionOf) _subagentLimits[sessionOf] = hit.Limit;
            if (_snap == null) { _ = TickAsync(runAuto: true); return; } // no reading yet: the tray pass lists, then looks at the windows
            if (!_settings.AutoSwitch) { await ResumeStoppedAsync(_snap, recover: false); if (_dash.Visible) RenderDash(); return; } // only the stop notice, with its Continue
            var o = await _limits.OnLimitAsync(hit); // null: seen before; the windows are still looked at
            if (o?.Switched is { Switched: true } sw)
            {
                _lastBlockedNotice = null;
                Notify("", Format.SwitchNotice(sw.From, sw.To), ToolTipIcon.None);
                // The list is re-read at the next pass; until then the reopened windows must see where the default login is.
                if (sw.To?.Number is { } to) Switched(to);
            }
            else if (o is { NoRoom: true } && o.Earliest != _lastExhaustedNotice)
            {
                _lastExhaustedNotice = o.Earliest;
                Notify("All accounts near their limits", o.Earliest is { } t ? $"Earliest reset {Format.When(t, DateTimeOffset.Now)}." : "No reset time known.", ToolTipIcon.Warning);
            }
            else if (o?.Error != null)
            {
                if (o.Error != _lastBlockedNotice) // once, not per refusal: every window keeps hitting it until the login moves
                {
                    _lastBlockedNotice = o.Error;
                    Notify("Auto-switch can't move the default login", o.Error, ToolTipIcon.Warning);
                }
                _ = TickAsync(runAuto: true); // the engine's own check, with its usage fetch; a burst coalesces into one re-run
            }
            if (_snap != null) await ResumeStoppedAsync(_snap, recover: true);
            if (_dash.Visible) RenderDash();
        }
        catch (Exception e) { Program.Log(e); _ = TickAsync(runAuto: true); }
    }

    /// Hands the engine the limits the API gave stopped windows (`cswap import-usage -`), so its next check sees the
    /// account full and switches at once instead of waiting for its own usage reading.
    async Task ReportLimitsAsync()
    {
        if (_snap == null) return;
        try
        {
            var stops = await Task.Run(() => ScanStops(_snap));
            if (ResumeStopped.LimitReport(stops, _snap.Accounts, DateTimeOffset.UtcNow, _reported) is { } doc)
                await _engine.CommandWithInputAsync(doc, "import-usage", "-");
        }
        catch (Exception e) when (e is EngineException or IOException) { Program.Log(e); }
    }

    IReadOnlyDictionary<string, Snapshot> _lastSeen = LastSeen.Load();
    string _seenKey = "";

    /// Kept for the next start, when something changed. What was kept before has had its time.
    void KeepSeen()
    {
        List<(string, Snapshot)> read = [.. ProviderCli.All.Where(p => _others.GetValueOrDefault(p).Snap != null).Select(p => (p, _others[p].Snap!))];
        if (_snap is { } claude) read.Add((ProviderSwitch.Claude, claude));
        _lastSeen = new Dictionary<string, Snapshot>();
        var key = string.Join('|', read.SelectMany(r => r.Item2.Accounts).Select(a => $"{a.Provider}{a.Number}{a.Email}{a.Active}{a.Usage}"));
        if (read.Count == 0 || key == _seenKey) return;
        _seenKey = key;
        _ = Task.Run(() => LastSeen.Save(read));
    }

    void RenderDash()
    {
        // Until an app's accounts are read for the first time, as they were at the last reading.
        _dash.Others = ProviderCli.All.Where(p => _others.ContainsKey(p) || _lastSeen.ContainsKey(p))
            .Select(p => _others.TryGetValue(p, out var o) && (o.Snap ?? _lastSeen.GetValueOrDefault(p)) is var s ? (p, s, o.Error) : (p, _lastSeen.GetValueOrDefault(p), null)).ToList();
        _dash.Render(_snap ?? _lastSeen.GetValueOrDefault(ProviderSwitch.Claude), _error, ProjectMap.Load(), _sessions, Threshold);
    }

    /// Codex / Grok / Antigravity accounts, polled on the same tick; only CLIs in use. Each failure stays in its own section.
    readonly Dictionary<string, (Snapshot? Snap, string? Error)> _others = [];

    /// Returns the accounts read in this pass (a failed poll's older reading feeds no alert).
    async Task<List<Account>> PollOthersAsync(bool refresh)
    {
        var read = new List<Account>();
        foreach (var p in ProviderCli.All)
        {
            if (!await Task.Run(() => ProviderCli.Present(p))) { _others.Remove(p); continue; }
            try
            {
                var snap = await ProviderCli.AdoptAsync(_engine, _settings, p, await _engine.ListAsync(refresh, p), refresh);
                _others[p] = (snap, null);
                _line.Observe(snap.Accounts, DateTimeOffset.Now); // each login's own automatic line
                read.AddRange(snap.Accounts);
            }
            catch (Exception e) { _others[p] = (_others.GetValueOrDefault(p).Snap, Engine.Redact(e.Message)); }
        }
        return read;
    }

    async Task AutoTickAsync()
    {
        // Counted before it waits: a move not yet at its check drops itself, one past it finishes its launch before the engine may pick that account.
        Interlocked.Increment(ref _engineSwitches);
        List<AutoEvent> events;
        try
        {
            await _movePass.WaitAsync();
            _movePass.Release();
            (_, events) = await _engine.AutoOnceAsync(Threshold);
        }
        finally { Interlocked.Decrement(ref _engineSwitches); }
        foreach (var e in events)
        {
            switch (e.Event)
            {
                case "switch" when !e.DryRun:
                    _lastBlockedNotice = null;
                    Notify("", Format.SwitchNotice(e.From, e.To), ToolTipIcon.None);
                    break;
                case "account-quarantined":
                    Notify("Account needs re-enrollment", $"{e.Email}: {e.Reason}", ToolTipIcon.Warning);
                    break;
                // The engine never moves the default login onto an account a pinned terminal is using
                // (two copies of one rotating login). Say so once, rather than leave a silent stall.
                case "no-switch" when e.Reason == "no-viable-target" && _lastBlockedNotice != e.Reason:
                case "error" when _lastBlockedNotice != e.Message:
                    _lastBlockedNotice = e.Event == "error" ? e.Message : e.Reason;
                    Notify("Auto-switch can't move the default login",
                        e.Event == "error" ? e.Message ?? "engine error"
                            : LimitSwitch.HeldText,
                        ToolTipIcon.Warning);
                    break;
                case "all-exhausted" when e.EarliestResetAt != _lastExhaustedNotice:
                    _lastExhaustedNotice = e.EarliestResetAt;
                    Notify("All accounts near their limits",
                        e.EarliestResetAt is { } t ? $"Earliest reset {Format.When(t, DateTimeOffset.Now)}." : "No reset time known.",
                        ToolTipIcon.Warning);
                    break;
            }
        }
    }

    /// Reads the live windows and reports stopped ones without interrupting them: a terminal may contain unsaved shell
    /// state or other tabs. `recover`: also reopen orphans (auto-switch on), the one automatic close.
    async Task ResumeStoppedAsync(Snapshot snap, bool recover)
    {
        await _movePass.WaitAsync();
        try { await MovePassAsync(_snap ?? snap, recover); }
        finally { _movePass.Release(); }
    }

    static readonly TimeSpan OrphanGrace = TimeSpan.FromSeconds(90);
    readonly Dictionary<string, DateTime> _orphanSince = []; // session id → first scan that saw it orphaned

    /// The one automatic close: a window whose terminal died (a hung Terminal force-closed) leaves a claude no one can reach.
    /// Orphaned for `OrphanGrace`, quiet, and unchanged since the scan, it is ended and reopened with `--resume` (a stopped turn is
    /// told to carry on) on an account with room. Nothing with a live window is ever touched: `Orphaned` needs a dead console host.
    async Task RecoverOrphansAsync(Snapshot snap, List<StoppedSession> orphans)
    {
        var now = DateTime.UtcNow;
        foreach (var k in _orphanSince.Keys.Where(k => orphans.All(o => o.SessionId != k)).ToList()) _orphanSince.Remove(k);
        var load = new Dictionary<int, int>();
        foreach (var s in orphans)
        {
            if (!s.Movable || !ResumeStopped.BusyPast(_orphanSince, s.SessionId, now, OrphanGrace)) continue;
            // Reopened a moment ago and orphaned again: leave it, a loop of reopens helps no one.
            if (_resumed.Any(m => m.Key.StartsWith(s.SessionId + "#") && now - m.Value < TimeSpan.FromMinutes(10))) continue;
            // As a stop at a limit for the choice: its own account when it has room, else the one with the most. An own account
            // with no profile folder (the login moved on) cannot be reopened on: choose again without it.
            int? Pick(StoppedSession x) => ResumeStopped.Target(x, snap.Accounts, n => ResumeStopped.ProfileDir(snap.Accounts.First(a => a.Number == n)) != null, Threshold, _engineHysteresis ?? 10,
                DateTimeOffset.UtcNow, load, _limits.RefusedUntil, scopedRefused: _limits.ScopedRefusedUntil);
            string? DirOf(int n) => snap.Accounts.First(a => a.Number == n) is { Active: false } a ? ResumeStopped.ProfileDir(a) : ResumeStopped.DefaultDir;
            var asStop = s with { AtLimit = true };
            if (Pick(asStop) is not { } n) continue;
            if (DirOf(n) == null) { if (Pick(asStop with { Account = null }) is { } m) n = m; else continue; }
            if (DirOf(n) is not { } dir) continue;
            // Right before the close: still the process that wrote the record, still quiet, still unreachable, and not run twice.
            if (!ResumeStopped.Unchanged(s) || ResumeStopped.Activity(s.Transcript, s.SessionId) != s.Seen || !ResumeStopped.Orphaned(s.Pid)
                || ResumeStopped.HasLiveTwin(s)) continue;
            if (!await ResumeStopped.CloseAsync(s.Pid, s.Record)) continue;
            try
            {
                ResumeStopped.CopyTranscript(s, dir);
                _engine.LaunchConsole(RemoteControl.TitleOf(s.Transcript) ?? $"Claude · #{n} · resumed", s.Cwd, Launch.Run(n, _settings.PreserveRemoteControl, RemoteControl.WithRc(ResumeStopped.ResumeArgs(s), s.Transcript, _settings.PreserveRemoteControl)));
            }
            catch (Exception e)
            {
                Program.Log(e); // its claude is already ended: say so, the transcript is intact for `--resume`
                Notify("Could not reopen a session", $"{Path.GetFileName(s.Cwd.TrimEnd('\\', '/'))} lost its terminal and could not be reopened. Resume {s.SessionId} by hand.", ToolTipIcon.Warning);
                continue;
            }
            _resumed[$"{s.SessionId}#{n}"] = now;
            ResumeStopped.SaveMoves(MovesPath, _resumed, now);
            load[n] = load.GetValueOrDefault(n) + 1;
            Program.Log($"orphan {s.SessionId} (its terminal died) reopened on #{n}");
        }
    }

    /// The tray just moved the default login to `n`: the listed state says so at once, and no list started before it replaces it.
    void Switched(int n)
    {
        _switches++;
        if (_snap is { } s) _snap = s with { ActiveAccountNumber = n, Accounts = [.. s.Accounts.Select(a => a with { Active = a.Number == n })] };
        RcObserve(n);
        BrowserObserve();
    }

    static string MovesPath => Path.Combine(DockSettings.Dir, "resumed.json");

    /// A small card at the bottom right (not Windows' balloon); a click opens the flyout. `action`: one primary button.
    void Notify(string title, string text, ToolTipIcon icon = ToolTipIcon.Info, (string Label, Action Run)? action = null)
    {
        Toast.Show(title, Engine.Redact(text), icon switch { ToolTipIcon.Warning => Palette.Warn, ToolTipIcon.Error => Palette.Critical, _ => null }, ShowDashboard, action);
    }

    void BuildMenu()
    {
        _menu.Items.Clear();
        _menu.Items.Add("Open dashboard", null, (_, _) => ShowDashboard());

        MenuHeader("Team");
        var sw = new ToolStripMenuItem("Switch to");
        foreach (var a in _snap?.Accounts ?? [])
        {
            var label = $"#{a.Number} {(string.IsNullOrEmpty(a.Alias) ? a.Email : a.Alias)}";
            sw.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => _ = SwitchAsync(a)) { Checked = a.Active, Enabled = !a.Active });
        }
        foreach (var p in ProviderCli.All.Where(_others.ContainsKey))
            foreach (var a in _others[p].Snap?.Accounts ?? [])
                sw.DropDownItems.Add(new ToolStripMenuItem($"{ProviderCli.Title(p)} #{a.Number} {a.ShortName}", null, (_, _) => _ = SwitchAsync(a)) { Checked = a.Active, Enabled = !a.Active });
        sw.Enabled = sw.DropDownItems.Count > 0;
        _menu.Items.Add(sw);
        _menu.Items.Add("Add Claude account…", null, (_, _) => _ = EnrollAsync(null));
        foreach (var p in ProviderCli.All.Where(p => ProviderCli.Find(p) != null))
            _menu.Items.Add($"Add {ProviderCli.Title(p)} account…", null, (_, _) => _ = EnrollOtherAsync(p));

        MenuHeader("Terminals");
        // The folder's assigned account if it has one, else the default login: the dashboard's Terminal path.
        _menu.Items.Add("Open terminal", null, (_, _) => OpenFolderTerminal());
        var proj = new ToolStripMenuItem("Project terminals");
        foreach (var m in ProjectMap.Load())
            proj.DropDownItems.Add(new ToolStripMenuItem($"{m.Leaf} · {m.Email}", null, (_, _) => OpenProjectTerminal(m)) { ToolTipText = m.Folder });
        if (proj.HasDropDownItems) _menu.Items.Add(proj);

        MenuHeader("Upkeep");
        _menu.Items.Add(new ToolStripMenuItem(SettingsPanel.Names.AutoSwitch, null, (_, _) => SetAutoSwitch(!_settings.AutoSwitch)) { Checked = _settings.AutoSwitch });
        if (_settings.AutoPrime && _snap != null) AddPrimeItems(_snap.Accounts);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Refresh now", null, (_, _) => _ = TickAsync(runAuto: false, refresh: true));
        _menu.Items.Add("Settings…", null, (_, _) => _ = ShowSettingsAsync());
        _menu.Items.Add("Exit", null, (_, _) => ExitThread());
        MenuRenderer.Apply(_menu);
    }

    /// A quiet group name between separators.
    void MenuHeader(string title)
    {
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem(title.ToUpperInvariant()) { Enabled = false, Font = Ui.Font(7.5f, semibold: true) });
    }

    Primer? _primer;
    Primer Prime => _primer ??= new(Primer.DefaultPath);
    bool _priming;
    string? _primeProblem;

    /// One click primes every fresh window; the status lines say what happened and what's next.
    void AddPrimeItems(IReadOnlyList<Account> accounts)
    {
        var now = DateTimeOffset.Now;
        var ready = Prime.Ready(accounts, now);
        if (ready.Count > 0)
            _menu.Items.Add(new ToolStripMenuItem($"Prime {ready.Count} fresh 5-hour window{(ready.Count == 1 ? "" : "s")}", null, (_, _) => _ = PrimeAsync(ready))
            {
                Enabled = !_priming,
                ToolTipText = string.Join(", ", ready.Select(a => $"#{a.Number} {a.ShortName}")),
            });
        var status = new ToolStripMenuItem("Auto-Prime");
        foreach (var line in Prime.Status(accounts, now).DefaultIfEmpty("No fresh 5-hour windows right now"))
            status.DropDownItems.Add(new ToolStripMenuItem(line) { Enabled = false });
        _menu.Items.Add(status);
    }

    DateTimeOffset _lastAutoPrime;

    /// With Auto-Prime on, every tick starts fresh 5-hour windows early (overnight too), so they also reset early.
    /// The ledger stops a window being primed twice; this only paces the attempts.
    void AutoPrimeTick()
    {
        if (!_settings.AutoPrime || _snap == null || _priming || DateTimeOffset.Now - _lastAutoPrime < TimeSpan.FromMinutes(30)) return;
        // The default login near its line: a prime would make the account it switches to (a fresh one) a live profile meanwhile.
        if (_snap.Accounts.FirstOrDefault(a => a.Active) is { } login && ResumeStopped.Peak(login) >= Threshold - (_engineHysteresis ?? 10)) return;
        if (Prime.Ready(_snap.Accounts, DateTimeOffset.Now) is not { Count: > 0 } ready) return;
        _lastAutoPrime = DateTimeOffset.Now;
        _ = PrimeAsync(ready);
    }

    /// Silent: no window, no transcript, no notification unless something needs the owner.
    async Task PrimeAsync(List<Account> shown)
    {
        if (_priming) return;
        _priming = true;
        var failed = new List<string>();
        try
        {
            // Eligibility from a reading taken now, not the menu's: a window may have started or a limit moved since.
            var snap = await _engine.ListAsync(refresh: true);
            var now = DateTimeOffset.Now;
            if (Prime.Observe(snap.Accounts, now)) Prime.Save();
            foreach (var a in Prime.Ready(snap.Accounts, now, Primer.SendReadingAge).Where(a => shown.Any(s => Primer.Same(s, a))))
            {
                if (!Prime.Begin(a, DateTimeOffset.Now)) break; // unrecorded, a send could prime this window twice
                var (result, detail) = await _engine.PrimeAsync(a);
                Prime.Finish(a, result, detail);
                if (result == PrimeResult.Refused) failed.Add($"#{a.Number} {a.ShortName}: {detail}");
                if (result == PrimeResult.Unknown) failed.Add($"#{a.Number} {a.ShortName}: {detail} (it may have gone out, so not again for this window)");
            }
            if (Prime.Problem != null) failed.Add(Prime.Problem);
        }
        catch (Exception e) { failed.Add(e.Message); } // e.g. no fresh reading: nothing sent
        finally { _priming = false; }
        if (failed.Count > 0) Notify("Auto-Prime", "Could not prime " + string.Join("; ", failed), ToolTipIcon.Warning);
        _ = TickAsync(runAuto: false);
    }

    /// No confirmation: a switch never stops a running session. A toast says where new windows go.
    Task SwitchAsync(Account a) => a.Provider != "claude" ? OtherSwitchAsync(a) : RunSwitchAsync(() => _engine.SwitchAsync(a.Number));

    /// A Codex / Grok / Antigravity switch: the engine swaps that CLI's stored login; sessions already running keep theirs.
    async Task OtherSwitchAsync(Account a)
    {
        try
        {
            var r = await _engine.SwitchAsync(a.Number, a.Provider);
            var title = ProviderCli.Title(a.Provider);
            Notify(r.Switched ? $"Switched {title} to {a.ShortName}" : "No switch",
                r.Switched ? (a.Provider == "codex"
                    ? "Codex windows opened from Shiftbar use this account. A plain `codex` may keep the old one: run `codex --no-daemon`."
                    : $"New {title} sessions use this account.") : r.Message ?? r.Reason ?? "Already active", ToolTipIcon.None);
        }
        catch (Exception e) { Error("Switch failed", e); }
        await TickAsync(runAuto: false);
    }

    /// The header's "Use best": the engine's own `--strategy best`, which stays put unless another account is provably better.
    Task UseBestAsync() => RunSwitchAsync(_engine.SwitchBestAsync);

    async Task RunSwitchAsync(Func<Task<SwitchResult>> run)
    {
        try
        {
            Interlocked.Increment(ref _engineSwitches);
            SwitchResult r;
            try { r = await run(); }
            finally { Interlocked.Decrement(ref _engineSwitches); }
            if (r.Switched && r.To?.Number is { } n)
            {
                var name = _snap?.Accounts.FirstOrDefault(x => x.Number == n)?.ShortName ?? r.To.Email;
                Switched(n);
                Notify($"Switched to {name}", Summary.SwitchedText(name, r.Warnings), ToolTipIcon.None);
            }
            else Notify("No switch", r.Message ?? r.Reason ?? "Already active");
        }
        catch (Exception e) { Error("Switch failed", e); }
        await TickAsync(runAuto: false);
    }

    void OpenTerminal(Account a, string? folder)
    {
        if (a.Provider != "claude")
        {
            try
            {
                var title = $"{ProviderCli.Title(a.Provider)} · {a.ShortName}";
                // The active login: its own CLI. Another account: `cswap <provider> run N`, isolated to that account.
                if (a.Active && ProviderCli.Find(a.Provider) is { } cli) Engine.LaunchConsoleWith(cli, title, folder, ProviderCli.Prefix(a.Provider), ProviderCli.Env(a.Provider));
                else _engine.LaunchConsole(title, folder, a.Provider, "run", a.Number.ToString());
            }
            catch (Exception e) { Error("Could not open terminal", e); }
            return;
        }
        try
        {
            // `cswap run N` pins this console to account N via an isolated profile; global switches
            // and auto-switch never touch it. When N is the active login, the engine runs plain `claude`
            // instead (no second copy of the refresh token), which follows later switches.
            _engine.LaunchConsole($"Claude · {a.ShortName}", folder, Launch.Run(a.Number, _settings.PreserveRemoteControl));
        }
        catch (Exception e) { Error("Could not open terminal", e); }
    }

    /// The tray menu's terminal: in the picked folder, its assigned account, else the default login as it is at launch
    /// (`cswap run` with no account), never one read when the menu opened.
    void OpenFolderTerminal()
    {
        if (PickFolder("Open a terminal in…", _settings.TerminalFolder ?? StoreSecurity.UserProfile) is not { } f) return;
        if (MappedAccount(f) is { } mapped) { OpenTerminal(mapped, f); return; }
        // A mapped folder with "Use a folder's assigned account" off: `cswap run` alone would take the mapping, so the login is named.
        if (!_settings.AutoProjectAccount && ProjectMap.AccountFor(f, _snap?.Accounts ?? [], ProjectMap.Load()) != null
            && _snap?.Accounts.FirstOrDefault(a => a.Active) is { } active) { OpenTerminal(active, f); return; }
        try { _engine.LaunchConsole("Claude · default login", f, Launch.Run(null, _settings.PreserveRemoteControl)); }
        catch (Exception e) { Error("Could not open terminal", e); }
    }

    /// With "Use a folder's assigned account", the account assigned to `folder` (else null).
    Account? MappedAccount(string folder) =>
        _settings.AutoProjectAccount ? ProjectMap.AccountFor(folder, _snap?.Accounts ?? [], ProjectMap.Load()) : null;

    /// `cswap run` with no account in the folder: the engine resolves the assignment itself.
    void OpenProjectTerminal(ProjectMapping m)
    {
        if (!Directory.Exists(m.Folder)) { Notify("Folder not found", m.Folder, ToolTipIcon.Warning); return; }
        try { _engine.LaunchConsole($"Claude · {m.Leaf} · {m.Email}", m.Folder, Launch.Run(null, _settings.PreserveRemoteControl)); }
        catch (Exception e) { Error("Could not open terminal", e); }
    }

    async Task AccountActionAsync(Account a, string action)
    {
        try
        {
            switch (action)
            {
                case "terminal-folder" when a.Provider != "claude":
                    if (PickFolder($"Open {ProviderCli.Title(a.Provider)} as {a.ShortName} in…", _settings.TerminalFolder ?? StoreSecurity.UserProfile) is { } cf) OpenTerminal(a, cf);
                    return;
                case "reenroll" when a.Provider != "claude":
                    await EnrollOtherAsync(a.Provider);
                    return;
                case "remove" when a.Provider != "claude":
                    if (MessageBox.Show($"Remove {ProviderCli.Title(a.Provider)} #{a.Number} {a.Email} from Shiftbar?\n\nIts stored backup is deleted. " +
                                        $"Your current {ProviderCli.Title(a.Provider)} login is not logged out.",
                            "Shiftbar", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                    await _engine.CommandAsync(a.Provider, "remove", a.Number.ToString(), "--json");
                    break;
                case "enable" or "disable" when a.Provider != "claude":
                    await _engine.CommandAsync(a.Provider, action, a.Number.ToString(), "--json");
                    _others[a.Provider] = (await _engine.ListAsync(false, a.Provider), null); // shown at once, not after the next full pass
                    if (_dash.Visible) RenderDash();
                    break;
                case not null when a.Provider != "claude":
                    return; // the rest are Claude-engine features
                case "terminal-folder":
                    if (PickFolder($"Open a terminal as #{a.Number} in…", _settings.TerminalFolder ?? StoreSecurity.UserProfile) is { } f)
                        OpenTerminal(MappedAccount(f) ?? a, f);
                    return;
                case "map":
                    if (PickFolder($"Project folder for #{a.Number} (`cswap run` there uses this account)") is not { } m) return;
                    Notify("Project folder assigned", await _engine.CommandAsync("map", a.Number.ToString(), m));
                    break;
                case not null when action.StartsWith("project-open:"):
                    var dir = action["project-open:".Length..];
                    if (Directory.Exists(dir)) OpenTerminal(a, dir);
                    else Notify("Folder not found", dir, ToolTipIcon.Warning);
                    return;
                case not null when action.StartsWith("project-remove:"):
                    Notify("Project folder removed", await _engine.CommandAsync("unmap", action["project-remove:".Length..]));
                    break;
                case not null when action.StartsWith("browser-profile:"):
                    SetBrowserProfile(a, action["browser-profile:".Length..]);
                    return;
                case "enable" or "disable":
                    await _engine.CommandAsync(action, a.Number.ToString());
                    _snap = await _engine.ListAsync(); // shown at once, not after the next full pass
                    if (_dash.Visible) RenderDash();
                    break;
                case "alias":
                    var alias = Prompt.Show("Set alias", $"Short name for {a.Email} (blank removes it):", a.Alias ?? "");
                    if (alias == null) return;
                    await _engine.CommandAsync(alias.Length == 0
                        ? ["alias", a.Number.ToString(), "--unset"]
                        : ["alias", a.Number.ToString(), alias]);
                    break;
                case "reenroll":
                    await EnrollAsync(a);
                    return;
                case "remove":
                    if (MessageBox.Show($"Remove #{a.Number} {a.Email} from Shiftbar?\n\nIts stored login is deleted; its conversations stay. " +
                                        "Your current Claude Code login is not logged out.",
                            "Shiftbar", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                    await _engine.CommandWithInputAsync("y\n", "remove", a.Number.ToString());
                    break;
            }
        }
        catch (Exception e) { Error("Action failed", e); }
        await TickAsync(runAuto: false);
    }

    async Task EnrollAsync(Account? existing)
    {
        if (ClaudeCli.Find() == null)
        {
            MessageBox.Show(ProviderCli.Missing(ProviderSwitch.Claude), "Shiftbar", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(
                (existing == null ? "Add a Claude account.\n\n" : $"Log in again as {existing.Email}.\n\n") +
                "A console opens with the official Claude Code login (`claude auth login`).\n\n" +
                "1. Open the login link in a private browser window, so you don't approve the account you're already signed in with.\n" +
                "2. Sign in and authorize.\n" +
                "3. If a code is shown, paste it into the console and press Enter. Nothing appears while you paste; that is normal.\n\n" +
                "The console closes when done. Your password is only ever entered in the browser, never in the console.\n\n" +
                "This uses a separate, temporary profile: your current login and running sessions are not affected.",
                "Shiftbar", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        try
        {
            // First run: keep the login already on this machine as an account too.
            if (_snap is { Accounts.Count: 0 })
            {
                var status = await _engine.RunAsync(["status", "--json"]);
                using var doc = System.Text.Json.JsonDocument.Parse(status.Stdout);
                if (doc.RootElement.TryGetProperty("active", out var act) && act.ValueKind == System.Text.Json.JsonValueKind.Object
                    && act.TryGetProperty("managed", out var managed) && managed.ValueKind == System.Text.Json.JsonValueKind.False)
                    await _engine.CommandAsync("add");
            }
            var msg = await ClaudeCli.EnrollAsync(_engine);
            Notify("Account enrolled", msg);
        }
        catch (Exception e) { Error("Enrollment failed", e); }
        await TickAsync(runAuto: false);
    }

    /// The "+": an account of one of the CLIs installed here, or another computer.
    void AddMenu()
    {
        var installed = ProviderCli.All.Where(ProviderCli.Present).ToList();
        var claude = installed.Count > 0 || ClaudeCli.Find() != null;
        var menu = BuildAddMenu(installed, claude ? () => _ = EnrollAsync(null) : NoCli, p => _ = EnrollOtherAsync(p), ConnectComputer);
        Flyout.TrackMenu(menu);
        menu.Show(Cursor.Position);
    }

    static void NoCli() =>
        MessageBox.Show("No coding CLI was found on this computer. Install the one you use, then click + again:\n\n" +
            "Claude Code: https://claude.com/claude-code\nCodex: https://github.com/openai/codex\nGrok: https://x.ai\nAntigravity: https://antigravity.google",
            "Shiftbar", MessageBoxButtons.OK, MessageBoxIcon.Information);

    internal static ContextMenuStrip BuildAddMenu(IReadOnlyList<string> installed, Action onClaude, Action<string> onOther, Action onComputer)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Claude Code account…", null, (_, _) => onClaude());
        foreach (var p in installed) menu.Items.Add($"{ProviderCli.Title(p)} account…", null, (_, _) => onOther(p));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Another computer", null, (_, _) => onComputer());
        MenuRenderer.Apply(menu);
        MenuRenderer.DisposeOnClose(menu);
        return menu;
    }

    /// The account to switch back to after enrolling: the one that was live before, if enrolling moved the live login.
    internal static int? LoginToRestore(int? before, int? after) => before is int b && after != b ? b : null;

    async Task EnrollOtherAsync(string provider)
    {
        if (MessageBox.Show(
                $"Add a {ProviderCli.Title(provider)} account.\n\nA console opens with the official login (`{(provider == "agy" ? "agy" : provider + " login")}`). Sign in in the browser " +
                "(a private window, so you don't approve the account you're already signed in with), then the console closes.\n\n" + (provider == "agy" ? "Antigravity stays open after you sign in: quit it (/exit or Ctrl+C) to finish.\n\n" : "") +
                $"This uses a separate, temporary profile: your current {ProviderCli.Title(provider)} login and running sessions are not affected.",
                "Shiftbar", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        try
        {
            // First run: keep the login already on this machine as an account too.
            if (_others.GetValueOrDefault(provider).Snap is not { Accounts.Count: > 0 })
                try { await _engine.CommandAsync(provider, "add-current", "--json"); } catch (EngineException) { }
            int? before = null;
            try { before = (await _engine.ListAsync(provider: provider)).ActiveAccountNumber; } catch (EngineException) { }
            Notify($"{ProviderCli.Title(provider)} account enrolled", await ProviderCli.EnrollAsync(_engine, provider));
            // The official login can land in the live session despite the temporary profile (Antigravity's running
            // instance takes the browser callback), which moves every open window to the new account. Put it back.
            int? after = null;
            try { after = (await _engine.ListAsync(provider: provider)).ActiveAccountNumber; } catch (EngineException) { }
            if (LoginToRestore(before, after) is int back)
                try { await _engine.SwitchAsync(back, provider); }
                catch (EngineException e) { Error($"Your {ProviderCli.Title(provider)} login changed to the new account and could not be switched back", e); }
        }
        catch (Exception e) { Error("Enrollment failed", e); }
        await TickAsync(runAuto: false);
    }

    /// The consent shown before auto-switch first runs, and again before it first spans the other CLIs.
    static bool AskAutoSwitchConsent() => MessageBox.Show(
        "Auto-switch moves each coding CLI you use (Claude Code, Codex, Grok, Antigravity) to another of your own accounts " +
        "when the active one nears its limit, and carries a stopped session on in the next CLI with room.\n\n" +
        "• You are responsible for following each provider's terms for the accounts you add: Anthropic's Consumer Terms and Usage Policy, " +
        "OpenAI's, xAI's and Google's terms of use (a team or work account is also bound by your organisation's rules), " +
        "including any rules on multiple accounts and usage limits. Use only accounts that are yours.\n" +
        "• It never bypasses a limit: an exhausted account stays exhausted until it resets.\n" +
        "• Excluded accounts, accounts whose login has expired, and API-key accounts are never chosen.\n" +
        "• Automatic switches can happen while sessions are open, and they can change the login an open session uses. " +
        "A window you can see is never closed. A session whose terminal has already died may be reopened with its own resume command.\n" +
        "• When no Claude account has room and you are away, a Claude window that stopped at its limit is left with /exit, and the next CLI carries the work on in that same window.\n" +
        "• Moving work to another CLI starts that CLI with a short prompt that points at the stopped session's notes; nothing leaves this PC except the CLIs' own requests.\n" +
        "• Polling is conservative: usage checks are spaced out per account.\n\n" +
        "Shiftbar is an independent project, not affiliated with or endorsed by Anthropic, OpenAI, xAI or Google.\n\nEnable auto-switch?",
        "Shiftbar — auto-switch", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes;

    bool _crossAsked;

    /// Auto-switch across the other CLIs runs only once the consent above was accepted, including by an install that accepted
    /// the older Claude-only text: it is asked once per run, and a "No" leaves the other CLIs alone until the next start.
    bool OtherClisAllowed()
    {
        if (_settings.AutoSwitchAnyCliAccepted) return true;
        if (_crossAsked) return false;
        _crossAsked = true;
        if (!AskAutoSwitchConsent()) return false;
        _settings.AutoSwitchAnyCliAccepted = true;
        _settings.Save();
        return true;
    }

    /// Open Codex sessions follow a switch (or stop following): the engine edits ~/.codex/config.toml, and says why not.
    async Task SetCodexLiveSwapAsync(bool on)
    {
        try
        {
            var (now, reason) = await _engine.CodexLiveSwapAsync(on ? "on" : "off");
            _settings.CodexLiveSwap = now;
            _settings.Save();
            if (on && !now)
                Notify("Open Codex sessions can't follow a switch", reason?.StartsWith("own-provider:") == true
                    ? $"Your Codex config already picks its own model provider ({reason["own-provider:".Length..]}), so Shiftbar leaves it alone."
                    : "Codex's config could not be changed.", ToolTipIcon.Warning);
            else if (on) Notify("", "Open Codex sessions now take a switch at their next turn. New Codex sessions pick this up too.", ToolTipIcon.None);
        }
        catch (Exception e) when (e is EngineException or IOException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            Error("Could not change Codex's config", e);
        }
    }

    void SetAutoSwitch(bool on)
    {
        if (on && !_settings.AutoSwitchPolicyAccepted)
        {
            if (!AskAutoSwitchConsent()) return;
            _settings.AutoSwitchPolicyAccepted = true;
            _settings.AutoSwitchAnyCliAccepted = true;
        }
        _settings.AutoSwitch = on;
        _settings.Save();
        _timer.Interval = TimerMs;
        _ = TickAsync(runAuto: true);
    }

    SettingsPanel? _settingsPanel;

    /// One settings panel, built once (and again after a theme change) and kept warm in the flyout.
    SettingsPanel SettingsPanelNow()
    {
        if (_settingsPanel is { } p && p.BuiltDark == Palette.Current.IsDark) return p;
        var f = new SettingsPanel();
        f.CancelClicked += _dash.CloseSettings;
        f.SaveClicked += () => _ = SaveSettingsAsync(f);
        Bind(f.Computers);
        return _settingsPanel = f;
    }

    /// After the flyout lands, when nothing is moving: building settings then costs the click nothing.
    void WarmSettingsSoon() => _dash.BeginInvoke(() => { if (!_dash.IsDisposed && !_dash.SettingsOpen) _dash.WarmSettings(SettingsPanelNow()); });

    async Task ShowSettingsAsync()
    {
        var f = SettingsPanelNow();
        f.Reset();
        // The engine's settings as the tray already read them: asking the engine again starts its process, a second's wait on every open.
        if (_engineThreshold == null) await ReadEngineThresholdAsync();
        if (_engineThreshold == null) { Error("Could not read engine settings", new EngineException("cswap config did not answer")); return; }
        f.SwitchBuffer.Value = Math.Clamp(_engineSwitchBuffer, (int)f.SwitchBuffer.Minimum, (int)f.SwitchBuffer.Maximum);
        f.AutoSwitch.Checked = _settings.AutoSwitch;
        f.Startup.Checked = Startup.IsEnabled();
        f.AutoProject.Checked = _settings.AutoProjectAccount;
        f.TerminalFolder.Text = _settings.TerminalFolder ?? "";
        f.QuotaNotify.Checked = _settings.QuotaNotifications;
        f.AutoPrime.Checked = _settings.AutoPrime;
        f.ShowAgents.Checked = _settings.ShowAgents;
        f.TabTags.Checked = _settings.TabTags;
        f.TakeTurns.Checked = _settings.TakeTurns;
        _ = f.Computers.Reading();
        f.ProviderOrder.Value = ProviderSwitch.Text(Providers);
        f.ReconnectRc.Checked = _settings.ReconnectRemoteControl;
        f.BrowserFollows.Checked = _settings.BrowserFollowsAccount;
        f.CloseOldWindows.Checked = _settings.CloseOldBrowserWindows;
        f.CodexLive.Checked = _settings.CodexLiveSwap;
        f.Browser.IsEnabled = true;
        f.Browser.Items.Clear();
        foreach (var b in BrowserProfiles.Installed()) f.Browser.Items.Add(b);
        f.Browser.SelectedItem = BrowserProfiles.Find(_settings.Browser);
        if (f.Browser.Items.Count == 0) // as on macOS; a plain string is never saved as the browser
        {
            f.Browser.Items.Add("No supported browser found");
            f.Browser.SelectedIndex = 0;
            f.Browser.IsEnabled = false;
        }
        if (!_dash.Visible) ShowDashboard();
        _dash.WarmSettings(f); // already warm: nothing; built just now (first open, theme changed): kept for next time
        _dash.ShowSettings(f);
    }

    async Task SaveSettingsAsync(SettingsPanel f)
    {
        try
        {
            Startup.Set(f.Startup.Checked);
            _settings.AutoProjectAccount = f.AutoProject.Checked;
            _settings.TerminalFolder = f.TerminalFolder.Text.Trim() is { Length: > 0 } tf ? tf : null;
            if (f.QuotaNotify.Checked != _settings.QuotaNotifications) _quota = new(); // switching on starts from a fresh, silent baseline
            _settings.QuotaNotifications = f.QuotaNotify.Checked;
            _settings.AutoPrime = f.AutoPrime.Checked;
            _settings.ShowAgents = f.ShowAgents.Checked;
            _settings.TabTags = f.TabTags.Checked;
            _settings.ProviderOrder = ProviderSwitch.Text(ProviderSwitch.Order(f.ProviderOrder.Value)); // the list always keeps one CLI included
            _settings.ReconnectRemoteControl = f.ReconnectRc.Checked;
            _settings.BrowserFollowsAccount = f.BrowserFollows.Checked;
            _settings.CloseOldBrowserWindows = f.CloseOldWindows.Checked;
            if (f.Browser.SelectedItem is BrowserKind browser) _settings.Browser = browser.Id;
            _settings.Save();
            _timer.Interval = TimerMs;
            var autoSwitch = f.AutoSwitch.Checked;
            var codexLive = f.CodexLive.Checked;
            var takeTurns = f.TakeTurns.Checked;
            var buffer = (int)f.SwitchBuffer.Value; // now: the panel is reused, and a reopen refills it
            _dash.CloseSettings(); // every control is read: the flyout goes back now, the engine is told after
            WatchAgents();
            if (takeTurns != _settings.TakeTurns) await SetTakeTurnsAsync(takeTurns);
            if (codexLive != _settings.CodexLiveSwap) await SetCodexLiveSwapAsync(codexLive);
            if (autoSwitch != _settings.AutoSwitch) SetAutoSwitch(autoSwitch); // asks for the owner's yes first when switching on
            if (buffer != _engineSwitchBuffer)
            {
                await _engine.CommandAsync("config", "set", "autoswitch.switchBufferSeconds", buffer.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await ReadEngineThresholdAsync();
            }
        }
        catch (Exception e) { _dash.CloseSettings(); Error("Could not save settings", e); }
    }

    /// Window moves use the engine's own auto-switch threshold, so both agree on "near the limit".
    async Task ReadEngineThresholdAsync()
    {
        try
        {
            var cfg = await _engine.ConfigAsync();
            if (double.TryParse(cfg.GetValueOrDefault("autoswitch.threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                _engineThreshold = t;
            if (double.TryParse(cfg.GetValueOrDefault("autoswitch.hysteresisPct"), NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
                _engineHysteresis = h;
            if (int.TryParse(cfg.GetValueOrDefault("autoswitch.switchBufferSeconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
                _engineSwitchBuffer = b;
            ResumeStopped.Models = (cfg.GetValueOrDefault("autoswitch.model") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is EngineException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException
            or System.ComponentModel.Win32Exception or IOException) { Program.Log(e); } // never faulted: every tick awaits it
    }

    static string? PickFolder(string description, string? start = null)
    {
        using var d = new FolderBrowserDialog { Description = description, UseDescriptionForTitle = true };
        if (Directory.Exists(start)) d.InitialDirectory = start;
        return d.ShowDialog() == DialogResult.OK ? d.SelectedPath : null;
    }

    void Error(string title, Exception e) => // over the panel while it shows: behind it, the panel would seem stuck
        MessageBox.Show(_dash.Visible ? new Over(_dash.Handle) : null, Engine.Redact(e.Message), "Shiftbar — " + title, MessageBoxButtons.OK, MessageBoxIcon.Warning);

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _watch.Stop();
        _limitWatch.Dispose();
        _setup.Dispose();
        _runs?.Dispose();
        _keep?.Dispose();
        _tabs?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _dash.Dispose();
        base.ExitThreadCore();
    }
}

static class Prompt
{
    public static string? Show(string title, string text, string value)
    {
        using var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false, StartPosition = FormStartPosition.CenterScreen, ClientSize = new Size(340, 110), Font = new Font("Segoe UI", 9f) };
        var label = new Label { Text = text, Location = new Point(12, 10), Size = new Size(316, 32) };
        var box = new TextBox { Text = value, Location = new Point(12, 44), Width = 316 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(172, 76) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(253, 76) };
        f.Controls.AddRange([label, box, ok, cancel]);
        f.AcceptButton = ok;
        f.CancelButton = cancel;
        return f.ShowDialog() == DialogResult.OK ? box.Text.Trim() : null;
    }
}
