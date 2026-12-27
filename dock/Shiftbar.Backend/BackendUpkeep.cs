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
            var notices = alerts.Observe(everyAccount);
            switchLine.Observe(everyAccount, DateTimeOffset.Now);
            if (settings.QuotaNotifications && QuotaAlerts.Balloon(notices) is { } balloon)
                notify(balloon.Title, balloon.Text);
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
            notify("Auto-switch Codex, Grok and Antigravity too?", "Each moves to another of your own accounts near a limit. Say yes in Settings, under Auto-switch.");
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
                notify("Account switched", Format.SwitchNotice(switched.From, switched.To));
                await refresh();
            }
            else if (outcome?.Error is { } error && told.Add(error)) notify("Auto-switch needs attention", error);
            else if (outcome is { NoRoom: true } && told.Add("no-room:" + outcome.Earliest))
                notify("All accounts near their limits", outcome.Earliest is { } reset ? "Earliest reset " + Format.When(reset, DateTimeOffset.Now) : "No reset time known.");
        }
        catch (Exception error) { Program.Log(error); }
    }

    internal async Task ResumeAsync(Snapshot snap)
    {
        var login = ResumeStopped.DefaultLogin();
        var stops = await Task.Run(() => ResumeStopped.Scan(ResumeStopped.ConfigDirs(snap.ActiveAccountNumber), DateTime.UtcNow,
            login.Account == snap.ActiveAccountNumber ? login.ChangedAt : DateTime.MaxValue, includeBusy: true, subagentLimits: subagentLimits));
        if (ResumeStopped.LimitReport(stops, snap.Accounts, DateTimeOffset.UtcNow, reported) is { } report)
            await engine.ImportUsageAsync(report);
        foreach (var stop in stops.DistinctBy(s => s.SessionId))
        {
            if (!settings.AutoSwitch || disposed) return;
            var target = stop.AtLimit ? ResumeStopped.Target(stop, snap.Accounts, n => ResumeStopped.ProfileDir(snap.Accounts.First(a => a.Number == n)) != null,
                EffectiveThreshold, hysteresis, DateTimeOffset.UtcNow, null, limits.RefusedUntil, LiveOrLaunching(), limits.ScopedRefusedUntil,
                line: a => switchLine.For(a, stop.Model), followsLogins: followsLogins) : null;
            if (target is not { } number || !stop.AtLimit) continue;
            // The login moved off the account that refused it: the window carries on where it is (`CarryOnPass` tells it to).
            if (ContinueOn.InPlace(stop, snap.Accounts, EffectiveThreshold) is { } on)
            {
                if (told.Add($"in-place:{stop.SessionId}:{on.Number}"))
                    notify($"{Path.GetFileName(stop.Cwd.TrimEnd('\\', '/'))} stopped at a usage limit",
                        $"The default login is now on {on.ShortName}. Shiftbar tells that window to continue once you're away from the keyboard, or type continue there yourself.");
                continue;
            }
            // Terminal.app can accept an AppleScript request without proving that
            // a replacement Claude session started. Keep the existing session
            // alive and let its owner decide when and how to resume.
            if (told.Add($"manual-move:{stop.SessionId}:{number}"))
                notify("Terminal needs attention", $"A session in {stop.Cwd} is at its limit and account #{number} has room. The session remains open; continue or restart it yourself when ready.");

        }
    }

    async Task AutoAsync(CancellationToken cancellation)
    {
        try
        {
            var (_, events) = await engine.AutoOnceAsync(EffectiveThreshold, cancellation);
            if (disposed || cancellation.IsCancellationRequested) return;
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
            await refresh();
        }
        catch (Exception error) { if (!cancellation.IsCancellationRequested) Program.Log(error); }
    }

    public void Dispose() { disposed = true; autoCancel?.Cancel(); watch.Dispose(); }
}
