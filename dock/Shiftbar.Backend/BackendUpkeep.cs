using System.Collections.Concurrent;
using System.Globalization;

namespace Shiftbar;

/// Desktop scheduling only: quota, prime and stopped-window decisions remain in
/// the same classes the Windows tray uses. The host calls this on its context.
internal sealed partial class BackendUpkeep : IDisposable
{
    readonly Engine engine;
    readonly DockSettings settings;
    readonly Func<Snapshot?> snapshot;
    readonly Action<string, string> notify;
    readonly Func<Task> refresh;
    readonly SynchronizationContext context;
    readonly QuotaAlerts alerts = new();
    readonly SwitchLine switchLine = new();
    readonly Primer primer = new(Primer.DefaultPath);
    readonly ConcurrentQueue<LimitHit> hits = new();
    readonly Dictionary<string, Limit> subagentLimits = [];
    readonly HashSet<string> reported = [], told = [];
    readonly Dictionary<string, DateTime> moves;
    readonly string movesPath = Path.Combine(DockSettings.Dir, "resumed.json");
    readonly LimitWatch watch;
    readonly LimitSwitch limits;
    readonly BrowserFollow browser;
    readonly Dictionary<string, MacBrowserHost?> browserHosts = new(StringComparer.OrdinalIgnoreCase);
    DateTimeOffset lastConfig, lastPrime, lastAuto, lastBrowser;
    Task? autoTask, browserTask;
    CancellationTokenSource? autoCancel;
    double? threshold;
    double hysteresis = 10;
    readonly bool followsLogins;
    bool ticking, disposed;

    /// A notification with a button (title, body, the button's words, what it does); null: the words alone.
    internal Action<string, string, string, Action>? Offers { get; init; }
    /// Asks the person for a folder, and tells it on whatever thread they picked it; never, when they give up.
    internal Action<string, Action<string>>? AsksFolder { get; init; }
    /// A setting was turned on from a notification: the panel reads it again.
    internal Action? SettingsSaved { get; init; }
    DateTimeOffset lastStops;

    void TellWith(string title, string body, string? button, Action run)
    {
        if (button != null && Offers != null) Offers(title, body, button, () => context.Post(_ => run(), null));
        else notify(title, body);
    }

    public double EffectiveThreshold => snapshot()?.Accounts.FirstOrDefault(a => a.Active) is { } active
        ? switchLine.For(active, null) : threshold ?? 97;

    /// The longest an automatic switch waits, in seconds; the engine's own setting.
    public int SwitchDelay { get; private set; }

    public void SettingsChanged()
    {
        if (!settings.AutoSwitch) autoCancel?.Cancel();
    }

    public BackendUpkeep(Engine engine, DockSettings settings, Func<Snapshot?> snapshot,
        Action<string, string> notify, Func<Task> refresh, bool? followsLogins = null)
    {
        (this.engine, this.settings, this.snapshot, this.notify, this.refresh) = (engine, settings, snapshot, notify, refresh);
        this.followsLogins = followsLogins ?? !OperatingSystem.IsMacOS(); // as Engine.SwitchNowArgs: macOS switches --exclusive, so a held account is no target
        context = SynchronizationContext.Current ?? throw new InvalidOperationException("Desktop upkeep needs the host context");
        moves = ResumeStopped.LoadMoves(movesPath);
        watch = new(hit =>
        {
            try { context.Post(_ => _ = HandleLimitAsync(hit), null); }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { }
        }, Program.Log);
        limits = new(snapshot, ResumeStopped.DefaultLogin, LiveOrLaunching,
            engine.ImportUsageAsync, engine.SwitchNowAsync, reported, Program.Log,
            threshold: () => EffectiveThreshold, hysteresis: () => hysteresis, followsLogins: this.followsLogins);
        browser = new(() => settings, BrowserHost, () => ResumeStopped.LiveSessions([(ResumeStopped.DefaultDir, null)]),
            () => DateTime.UtcNow, Path.Combine(DockSettings.Dir, "browser_pending.json"), Program.Log,
            tell: says => context.Post(_ => notify("The browser did not switch", says), null));
        UseWindows(new());
        typesByItself = OperatingSystem.IsMacOS(); // elsewhere nothing reaches a window
    }

    // Cached so the Accessibility hint is logged once per browser, not once per tick; a browser not installed yet is looked up again.
    MacBrowserHost? BrowserHost(string id)
    {
        if (browserHosts.TryGetValue(id, out var host)) return host;
        host = OperatingSystem.IsMacOS() && BrowserProfiles.Find(id) is { } kind && kind.ExePath() is { } app ? new MacBrowserHost(kind, app, Program.Log) : null;
        if (host is not null) browserHosts[id] = host;
        return host;
    }

    /// The default login's email, mapped through the snapshot; unreadable, never switched or not listed yet: null (unknown).
    internal static string? LoginEmail((int? Account, DateTime ChangedAt) login, Snapshot snap) =>
        login.Account is { } n ? snap.Accounts.FirstOrDefault(a => a.Number == n)?.Email : null;

    /// Never awaited: osascript can take up to a minute, and the limit watcher and auto-switch must not wait on it.
    void BrowserStep(Snapshot snap)
    {
        if (browserTask is { IsCompleted: false }) return;
        var login = ResumeStopped.DefaultLogin();
        var email = LoginEmail(login, snap);
        var due = DateTimeOffset.Now - lastBrowser >= TimeSpan.FromSeconds(10);
        if (due) lastBrowser = DateTimeOffset.Now;
        browserTask = Task.Run(() => { browser.Observe(email, login.ChangedAt); if (due) browser.Tick(email); });
    }

    HashSet<int> LiveOrLaunching()
    {
        var live = ResumeStopped.LiveProfiles(ResumeStopped.ConfigDirs(null));
        live.UnionWith(ResumeStopped.Launching(moves, DateTime.UtcNow));
        return live;
    }

    public async Task TickAsync()
    {
        if (disposed || ticking || snapshot() is not { } snap) return;
        ticking = true;
        try
        {
            SettingsChanged();
            var everyAccount = snap.Accounts.Concat(others.Values.SelectMany(o => o.Accounts)).ToList();
            // Claude's alerts carry the switch offer.
            var mine = alerts.Observe(snap.Accounts);
            var notices = mine.Concat(alerts.Observe(others.Values.SelectMany(o => o.Accounts))).ToList();
            switchLine.Observe(everyAccount, DateTimeOffset.Now);
            if (settings.QuotaNotifications && QuotaAlerts.Balloon(notices) is { } balloon)
            {
                var offer = Summary.SwitchOffer(mine, snap.Accounts, settings.AutoSwitch);
                TellWith(balloon.Title, balloon.Text, offer == null ? null : $"Switch to {Summary.Name(offer, 14)}", () => _ = SwitchFromNoticeAsync(offer!));
            }
            BrowserStep(snap);
            WindowStep();
            var now = DateTimeOffset.Now;
            if ((settings.AutoSwitch || settings.AutoPrime) && now - lastConfig > TimeSpan.FromMinutes(3))
                await ReadConfigAsync();
            if (settings.AutoSwitch && threshold != null && (autoTask == null || autoTask.IsCompleted)
                && now - lastAuto >= TimeSpan.FromSeconds(30))
            {
                lastAuto = now;
                autoCancel?.Dispose();
                autoCancel = new CancellationTokenSource();
                autoTask = AutoAsync(autoCancel.Token); // buffering never blocks the API-error watcher
            }
            if (settings.AutoPrime && !priming)
            {
                if (primer.Observe(snap.Accounts, now)) primer.Save();
                if (primer.WantsReread(now)) { await engine.ListAsync(refresh: true); await refresh(); primer.Reread(now); }
                // Overnight too; the 30-minute guard and the current login's reserve apply.
                if (threshold != null && now - lastPrime >= TimeSpan.FromMinutes(30)
                    && !(snap.Accounts.FirstOrDefault(a => a.Active) is { } login && ResumeStopped.Peak(login) >= EffectiveThreshold - hysteresis)
                    && primer.Ready(snap.Accounts, now) is { Count: > 0 } ready)
                {
                    lastPrime = now;
                    await PrimeCandidatesAsync(ready, () => settings.AutoPrime);
                }
            }
            if (settings.AutoSwitch && !disposed && now - lastOthers >= TimeSpan.FromSeconds(30))
            {
                lastOthers = now;
                if (OtherClisAllowed())
                {
                    await OthersAutoAsync();
                    await OtherStopsAsync();
                }
                await ClaudeStopsAsync();
            }
            // With auto-switch off a stop is still told of; with it on, `ResumeAsync` does.
            if (!settings.AutoSwitch && !disposed && now - lastStops >= TimeSpan.FromSeconds(30))
            {
                lastStops = now;
                var at = snapshot() ?? snap;
                TellStops(at, await Task.Run(() => Stops(at)));
            }
            if (!settings.AutoSwitch || threshold == null || disposed) return;
            var dirs = ResumeStopped.ConfigDirs(snap.ActiveAccountNumber);
            watch.Sync(dirs.Select(d => d.Dir));
            await Task.Run(() => watch.Poll(ResumeStopped.LiveTranscripts(dirs, DateTime.UtcNow)));
            while (hits.TryDequeue(out var hit)) await HandleLimitAsync(hit);
            await ResumeAsync(snapshot() ?? snap);
        }
        catch (Exception error) { Program.Log(error); }
        finally { ticking = false; }
    }

    /// Auto-switch moves the other CLIs' logins only once the person said yes to that, in the settings. It is said once a run that
    /// this waits for them; Claude's own auto-switch goes on meanwhile.
    internal bool OtherClisAllowed()
    {
        if (settings.AutoSwitchAnyCliAccepted) return true;
        if (others.Values.Any(o => o.Accounts.Count > 0) && told.Add("other-clis"))
            TellWith("Auto-switch Codex, Grok and Antigravity too?", "Each moves to another of your own accounts near a limit. Keep to each provider's terms.", "Turn on", () =>
            {
                settings.AutoSwitchAnyCliAccepted = true;
                settings.Save();
                SettingsSaved?.Invoke();
            });
        return false;
    }

    async Task ReadConfigAsync()
    {
        var config = await engine.ConfigAsync();
        ApplyEngineConfig(config);
    }

    public void ApplyEngineConfig(IReadOnlyDictionary<string, string?> config)
    {
        if (!double.TryParse(config.GetValueOrDefault("autoswitch.threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out var line)) return;
        threshold = line;
        if (double.TryParse(config.GetValueOrDefault("autoswitch.hysteresisPct"), NumberStyles.Float, CultureInfo.InvariantCulture, out var h)) hysteresis = h;
        if (int.TryParse(config.GetValueOrDefault("autoswitch.switchBufferSeconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wait)) SwitchDelay = wait;
        ResumeStopped.Models = (config.GetValueOrDefault("autoswitch.model") ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lastConfig = DateTimeOffset.Now;
    }

    async Task HandleLimitAsync(LimitHit hit)
    {
        if (!settings.AutoSwitch || disposed) return;
        if (snapshot() == null || threshold == null) { hits.Enqueue(hit); return; }
        try
        {
            if (ResumeStopped.SubagentSession(hit.ConfigDir, hit.File) is { } parent) subagentLimits[parent] = hit.Limit;
            var outcome = await limits.OnLimitAsync(hit); // immediate, never queued behind an auto-switch buffer
            if (outcome?.Switched is { Switched: true } switched)
            {
                await refresh(); // the panel shows it first
                notify("Account switched", Format.SwitchNotice(switched.From, switched.To));
            }
            else if (outcome?.Error is { } error && told.Add(error)) notify("Auto-switch needs attention", error);
            else if (outcome is { NoRoom: true } && told.Add("no-room:" + outcome.Earliest))
                notify("All accounts near their limits", outcome.Earliest is { } reset ? "Earliest reset " + Format.When(reset, DateTimeOffset.Now) : "No reset time known.");
        }
        catch (Exception error) { Program.Log(error); }
    }

    internal async Task ResumeAsync(Snapshot snap)
    {
        var stops = await Task.Run(() => Stops(snap));
        if (ResumeStopped.LimitReport(stops, snap.Accounts, DateTimeOffset.UtcNow, reported) is { } report)
            await engine.ImportUsageAsync(report);
        TellStops(snap, stops);
    }

    /// Once per stop, under the same conditions and in the same words as the Windows tray (`ContinueOn.Tell`).
    void TellStops(Snapshot snap, IReadOnlyList<StoppedSession> found)
    {
        foreach (var stop in found.Where(s => s.AtLimit).DistinctBy(s => s.SessionId))
        {
            if (disposed || ContinueOn.Continued(stop, moves)) continue;
            var key = $"stop:{stop.SessionId}@{stop.Limit?.ResetsAt ?? stop.Limit?.At}";
            if (told.Contains(key)) continue;
            var kept = keeps[stop.SessionId] is { Home: not null };
            var inPlace = kept ? null : ContinueOn.InPlace(stop, snap.Accounts, EffectiveThreshold);
            var target = kept || inPlace != null || ContinueTarget(stop, snap) is not { } n ? null : snap.Accounts.FirstOrDefault(a => a.Number == n);
            var next = kept || inPlace != null || target != null ? null : FallbackFrom(ProviderSwitch.Claude);
            // It carries on in the next CLI by itself (`ClaudeStopsAsync`), which says so.
            if (next != null && settings.AutoSwitch && stop.Limit?.At is { } at && ProviderSwitch.Automatic(at, Started, StopGrace) && ProviderSwitch.UnderBudget(launched, DateTime.UtcNow)) continue;
            told.Add(key);
            var says = ContinueOn.Tell(stop, snap.Accounts.FirstOrDefault(a => a.Number == stop.Account), kept, target, inPlace,
                settings.AutoSwitch && typesByItself, next == null ? null : ProviderCli.Title(next));
            var (session, number) = (stop.SessionId, target?.Number);
            TellWith(says.Title, says.Body, says.Button, () => _ = ContinueFromNoticeAsync(session, Path.GetFileName(stop.Cwd.TrimEnd('\\', '/')), number));
        }
    }

    /// The notification's Continue button: the panel's own, and what came of it told as the tray tells it.
    async Task ContinueFromNoticeAsync(string session, string folder, int? offered)
    {
        try
        {
            var answer = await ContinueWindowAsync(session, offered);
            var name = snapshot()?.Accounts.FirstOrDefault(a => a.Number == answer.Account)?.ShortName ?? "";
            if (answer.Result == "started") notify("Shiftbar", $"{folder} continues on {name}. Close the stopped window when you like.");
            else if (answer.Result == "changed" && answer.Account is { } n)
                TellWith("Shiftbar", $"{name} now has the most room for {folder}.", $"Continue on {name}", () => _ = ContinueFromNoticeAsync(session, folder, n));
            else if (answer.Result == "in-place") notify("Shiftbar", settings.AutoSwitch && typesByItself
                ? $"The default login is now on {name}. Shiftbar tells the {folder} window to continue once you're away from the keyboard, or type continue there yourself."
                : $"The default login is now on {name}: type continue in the {folder} window to carry on.");
            else if (answer.Result is "gone" or "continued") notify("Shiftbar", $"{folder} is no longer stopped at its limit: nothing to continue.");
            else if (answer.Result == "no-room") notify("No account with room", $"{folder} cannot continue anywhere yet.");
        }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception)
        {
            Program.Log(e);
            notify("Could not continue the session", Engine.Redact(e.Message));
        }
    }

    async Task SwitchFromNoticeAsync(Account to)
    {
        try
        {
            var r = await engine.SwitchAsync(to.Number);
            if (r.Switched)
            {
                await refresh();
                notify($"Switched to {to.ShortName}", Summary.SwitchedText(to.ShortName, r.Warnings));
            }
            else notify("No switch", r.Message ?? r.Reason ?? "Already active");
        }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception)
        {
            Program.Log(e);
            notify("Switch failed", Engine.Redact(e.Message));
        }
    }

    async Task AutoAsync(CancellationToken cancellation)
    {
        try
        {
            var (_, events) = await engine.AutoOnceAsync(EffectiveThreshold, cancellation);
            if (disposed || cancellation.IsCancellationRequested) return;
            var switched = events.Any(e => e is { Event: "switch", DryRun: false });
            if (switched) await refresh(); // the panel shows it first
            foreach (var ev in events)
            {
                if (ev is { Event: "switch", DryRun: false })
                    notify("Account switched", Format.SwitchNotice(ev.From, ev.To));
                else if (ev.Event is "account-quarantined" or "all-exhausted" or "config-warning" or "error")
                {
                    var text = ev.Message ?? ev.Detail ?? ev.Reason ?? ev.Event;
                    if (told.Add(ev.Event + ":" + text)) notify("Auto-switch", text);
                }
            }
            if (!switched) await refresh();
        }
        catch (Exception error) { if (!cancellation.IsCancellationRequested) Program.Log(error); }
    }

    public void Dispose() { disposed = true; autoCancel?.Cancel(); watch.Dispose(); }
}
