using Shiftbar.Runs;

namespace Shiftbar;

/// The shared account upkeep with what the Mac's front end asks of it. `tell`: what it says by itself, on any thread. All of it
/// runs on one `HostContext`, a thread of its own within the app (BackendLink).
internal sealed class BackendCore(Action<BackendEvent> tell)
{
    readonly Engine engine = Engine.Locate();
    readonly DockSettings settings = DockSettings.Load();
    readonly CancellationTokenSource stopping = new();
    bool refreshing;
    double listed; // when the listing of the accounts it has began, in seconds since 1970: a change after that is not in it
    string? told; // the failure last told: the same one again is no news
    Snapshot? accounts;
    /// The accounts as they were last read, shown until the first listing: nothing is decided by them.
    IReadOnlyDictionary<string, Snapshot> seen = LastSeen.Load();
    string seenKey = "";
    BackendUpkeep upkeep = null!;
#if PROOF
    internal void StandIn(Action<StoppedSession, Account, string> opens) => upkeep.OpenWindow = opens;
#endif
    BackendSetup setup = null!;
    volatile IReadOnlyList<(string, string)> computers = []; // the list's, but this one
    RunsWatch? agents;
    FeedCommand? line; // with the agents not shown, connected computers still reach this one
    bool looking;
    readonly object watching = new(); // the setup, a request and the settings may each start it anew
    string? agentsSaid;

    public async Task RunAsync()
    {
        upkeep = new BackendUpkeep(engine, settings, () => accounts,
            (title, body) => tell(new NotifyEvent(title, body)), async () => { await RefreshAsync(); })
        {
            Offers = (title, body, label, run) => tell(new NotifyEvent(title, body, (label, run))),
            SettingsSaved = () => tell(new AccountsEvent()),
            AsksFolder = (message, picked) => tell(new FolderEvent(message, picked)),
        };
        setup = new BackendSetup(engine, settings, () => [.. (accounts?.Accounts ?? []).Concat(upkeep.Others.SelectMany(o => o.Value.Accounts.Select(a => a with { Provider = o.Key }))).Select(SetupAccount.Of)],
            () => accounts == null ? told : null, () => computers, TurnFromSetup, () => _ = RefreshAsync(), () => { tell(new ComputersEvent()); WatchAgain(); }, tell);
        tell(new ReadyEvent(1));
        setup.Begin(); // a first start says at once that it is looking
        var poll = PollAsync();
        var maintenance = MaintainAsync();
        WatchAgents();
        if (settings.TakeTurns || settings.CodexLiveSwap) _ = KeepTakingTurnsAsync();
        try { await Task.Delay(Timeout.Infinite, stopping.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            stopping.Cancel();
            agents?.Dispose();
            line?.Dispose();
            setup.Dispose();
            upkeep.Dispose();
            try { await poll; } catch (OperationCanceledException) { }
            try { await maintenance; } catch (OperationCanceledException) { }
        }
    }

    public BackendStatus Status()
    {
        List<(string Cli, IReadOnlyList<Account> Accounts)> clis = [(ProviderSwitch.Claude, (accounts ?? seen.GetValueOrDefault(ProviderSwitch.Claude))?.Accounts ?? []),
            .. upkeep.Others.Select(o => (o.Key, (IReadOnlyList<Account>)(o.Value.Accounts ?? [])))];
        clis.AddRange(seen.Where(s => s.Key != ProviderSwitch.Claude && !upkeep.Others.ContainsKey(s.Key)).Select(s => (s.Key, (IReadOnlyList<Account>)s.Value.Accounts)));
        return new BackendStatus(1, listed, settings, upkeep.SwitchDelay, accounts, upkeep.Others.ToDictionary(o => o.Key, o => o.Value.Accounts), upkeep.PrimeStatus(),
            AgentsReport.Accounts(clis, DateTimeOffset.Now, ProjectMap.Load()),
            Summary.HeaderAll([.. clis.SelectMany(c => c.Accounts.Select(a => a with { Provider = c.Cli }))], Summary.DefaultLine, DateTimeOffset.Now))
            { PrimeReady = upkeep.PrimeReady() };
    }

    public Task<SwitchResult> SwitchOtherAsync(string provider, int number) => upkeep.SwitchOtherAsync(provider, number);
    /// Every live Claude Code window with what can be done with it: Continue, the pin, Reconnect.
    public Task<IReadOnlyList<ClaudeWindow>> WindowsAsync() => upkeep.ClaudeWindowsAsync();
    public Task<ContinueAnswer> ContinueAsync(string session, int? offered) => upkeep.ContinueWindowAsync(session, offered);
    public Task<KeepAnswer> KeepAsync(string session) => upkeep.KeepAsync(session);
    public Task<string> ReconnectAsync(string session) => upkeep.ReconnectAsync(session);
    public bool Typing => upkeep.Typing;
    public Task<IReadOnlyList<string>> PrimeNowAsync() => upkeep.PrimeNowAsync();
    public void Press(string what) => setup.Press(what);
    /// What the setup asked the app itself to do is done.
    public void Settled() => setup.Settled();
    public PanelBrowser BrowserInfo() => BrowserInfo(settings, accounts);
    public void Quit() => stopping.Cancel();

    /// Open Codex sessions follow a switch (the engine edits ~/.codex/config.toml); `reason` says why turning it on was refused.
    public async Task<TurnedOn> CodexLiveSwapAsync(bool on)
    {
        var (now, reason) = await engine.CodexLiveSwapAsync(on ? "on" : "off");
        settings.CodexLiveSwap = now;
        settings.Save();
        return new(now, reason);
    }

    /// How long an automatic switch may wait, at most: the engine keeps it, for its own command line has it too.
    public async Task<DelaySet> SwitchDelayAsync(int seconds)
    {
        await engine.CommandAsync("config", "set", "autoswitch.switchBufferSeconds", Math.Clamp(seconds, 0, 300).ToString(System.Globalization.CultureInfo.InvariantCulture));
        upkeep.ApplyEngineConfig(await engine.ConfigAsync());
        return new(upkeep.SwitchDelay);
    }

    /// Settings of the desktop app by their names in the file, as `Apply` knows them; gives them all.
    public DockSettings SaveSettings(IEnumerable<(string Name, object? Value)> values)
    {
        foreach (var (name, value) in values) Apply(settings, name, value);
        settings.Save();
        setup?.Settled();
        upkeep.SettingsChanged();
        WatchAgents();
        return settings;
    }

    /// What every agent runs goes to the menu as an event, whenever it is another than before.
    void WatchAgents() { lock (watching) Watch(); }

    void Watch()
    {
        if (!settings.ShowAgents)
        {
            if (line == null && Turns.HasComputers(Turns.Folder(StoreSecurity.UserProfile))) (line = new(engine.Exe, [.. Engine.PrefixArgs, "machines", "watch"], Program.Log)).Start();
            if (agents == null) return;
            agents.Dispose();
            agents = null;
            tell(new AgentsEvent(null));
            return;
        }
        line?.Dispose();
        line = null;
        if (agents != null) return;
        agentsSaid = null;
        IEnumerable<IReadOnlyList<string>> feeds = settings.RunFeeds;
        if (Turns.HasComputers(Turns.Folder(StoreSecurity.UserProfile))) feeds = feeds.Append([engine.Exe, .. Engine.PrefixArgs, "machines", "watch"]);
        RunsWatch? mine = null;
        mine = agents = new(() => upkeep.WithStops(ResumeStopped.LiveSessions(ResumeStopped.ConfigDirs(accounts?.ActiveAccountNumber))), view =>
        {
            if (agents == mine) computers = [.. view.Machines.Where(m => m.Id != LocalMachine.Id).Select(m => (m.Name, ""))];
            var of = AgentsReport.Of(view);
            var said = PanelTold.Write(of);
            if (agents != mine || said == agentsSaid) return;
            agentsSaid = said;
            tell(new AgentsEvent(of));
        }, feeds, Program.Log) { Looking = looking };
        agents.Start();
    }

    /// Whether the panel is open: only then is it looked at every second and a half.
    public void Look(bool on)
    {
        looking = on;
        if (agents != null) agents.Looking = on;
    }

    /// The computers were changed.
    public void WatchAgain()
    {
        lock (watching)
        {
            agents?.Dispose();
            agents = null;
            Watch();
        }
    }

    public async Task<TurnsTaken> TakeTurnsAsync(bool on)
    {
        var (files, left) = await engine.TakeTurnsAsync(on);
        settings.TakeTurns = on;
        settings.Save();
        if (left.Count > 0) tell(new NotifyEvent("Some instructions were left alone", string.Join("\n", left)));
        return new(on, files, left);
    }

    /// A switch of the first start, set as the menu's settings set it.
    void TurnFromSetup(string key, bool on)
    {
        if (key == "turns") { _ = TakeTurnsFromSetupAsync(on); return; }
        if (key.StartsWith("which:", StringComparison.Ordinal)) { SaveSettings([("browser", key["which:".Length..])]); return; }
        if (key == "browser") { SaveSettings([("browserFollowsAccount", on)]); return; }
        SaveSettings(on ? [("autoSwitch", true), ("autoSwitchPolicyAccepted", true)] : [("autoSwitch", false)]);
    }

    async Task TakeTurnsFromSetupAsync(bool on)
    {
        try { await TakeTurnsAsync(on); }
        catch (Exception e) { Program.Log(e); tell(new NotifyEvent("Tests do not take turns yet", Engine.Redact(e.Message))); }
        setup.Settled();
    }

    /// The instructions name this copy of the engine by its full path, and a CLI may have been installed since.
    async Task KeepTakingTurnsAsync()
    {
        try
        {
            if (settings.CodexLiveSwap) await engine.CodexLiveSwapAsync("on"); // Codex asks this very copy for its login, too
            if (settings.TakeTurns) await engine.TakeTurnsAsync(true);
        }
        catch (Exception e) { Program.Log(e); }
    }

    /// One setting: a yes or no, a text, a whole number, an `Arrangement` or a `ProfilePick`.
    internal static void Apply(DockSettings settings, string name, object? value)
    {
        bool On() => value is bool b ? b : throw new EngineException(name + " is on or off");
        switch (name)
        {
            case "reconnectRemoteControl": settings.ReconnectRemoteControl = On(); break;
            case "preserveRemoteControl": settings.PreserveRemoteControl = On(); break;
            case "quotaNotifications": settings.QuotaNotifications = On(); break;
            case "showAgents": settings.ShowAgents = On(); break;
            case "checkForUpdates": settings.CheckForUpdates = On(); break;
            case "updateTold": settings.UpdateTold = value as string; break;
            case "autoSwitch": settings.AutoSwitch = On(); break;
            case "autoSwitchPolicyAccepted": // the panel asked before the first auto-switch
                settings.AutoSwitchPolicyAccepted = settings.AutoSwitchAnyCliAccepted = On();
                break;
            case "providerOrder": settings.ProviderOrder = ProviderSwitch.Text(ProviderSwitch.Order(value as string)); break;
            case "autoPrime": settings.AutoPrime = On(); break;
            case "autoProjectAccount": settings.AutoProjectAccount = On(); break;
            case "terminalFolder": settings.TerminalFolder = value is string folder ? Path.GetFullPath(folder) : null; break;
            case "refreshSeconds": settings.RefreshSeconds = Math.Clamp(value is int s ? s : throw new EngineException(name + " is a number"), 60, 3600); break;
            case "browserFollowsAccount": settings.BrowserFollowsAccount = On(); break;
            case "closeOldBrowserWindows": settings.CloseOldBrowserWindows = On(); break;
            case "openBrowserMinimized": settings.OpenBrowserMinimized = On(); break;
            case "arrangement": settings.Arrangement = value as Arrangement ?? new(); break; // what was dragged where
            case "pinned": // the panel: how it stands and where
                if (value is not PanelPin pin) throw new EngineException(name + " needs a place");
                (settings.Pinned, settings.PinnedOnTop) = (pin.On, pin.On && pin.OnTop);
                if (pin.On) (settings.PinnedX, settings.PinnedY, settings.PinnedTo) = (pin.X, pin.Y, pin.To);
                break;
            case "browser": BrowserProfiles.Pick(settings, BrowserProfiles.Find(value as string)?.Id ?? throw new EngineException("Unknown browser: " + value)); break;
            case "browserProfile": // no folder goes back to matching by e-mail
                if (value is not ProfilePick { Email: { } email } pick || string.IsNullOrWhiteSpace(email)) throw new EngineException("browserProfile needs an email");
                // A new dictionary, never edited in place: the browser step reads it on the thread pool.
                var picks = new Dictionary<string, string>(settings.BrowserProfiles, StringComparer.OrdinalIgnoreCase);
                if (pick.Dir is { Length: > 0 } d) picks[email] = d;
                else picks.Remove(email);
                settings.BrowserProfiles = picks;
                // A profile's folder means something only in the browser it was picked in.
                if (pick.Dir is { Length: > 0 } && BrowserProfiles.Chosen(settings) is { Length: > 0 } browser) BrowserProfiles.Pick(settings, browser);
                break;
            default: throw new EngineException("Unsupported desktop setting: " + name);
        }
    }

    /// The menu's browser choices: installed browsers, the chosen one's profiles, and which profile each account resolves to.
    internal static PanelBrowser BrowserInfo(DockSettings settings, Snapshot? accounts,
        Func<string, (IReadOnlyList<BrowserProfile> Profiles, IReadOnlySet<string> LastActive)>? readState = null, Func<BrowserPlace>? place = null)
    {
        var here = (place ?? BrowserProfiles.Here)();
        var id = BrowserProfiles.Chosen(settings, () => here);
        var (profiles, _) = (readState ?? BrowserProfiles.ReadState)(id);
        var resolved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts?.Accounts ?? [])
            resolved[account.Email] = BrowserProfiles.Resolve(account.Email, settings.BrowserProfiles, profiles)?.Dir;
        return new()
        {
            Browser = id,
            Says = BrowserProfiles.Row(settings, (accounts?.Accounts ?? []).Select(a => a.Email), () => here, _ => profiles).Says,
            Installed = [.. here.Installed.Select(b => new PanelBrowserName(b.Id, b.Name))],
            Profiles = [.. profiles.Select(p => new PanelProfile(p.Dir, p.Name, p.UserName))],
            Resolved = resolved,
        };
    }

    /// `looked`: someone is looking, so readings that have grown old are read anew, as on Windows.
    public async Task<bool> RefreshAsync(bool looked = false)
    {
        if (refreshing) return false;
        refreshing = true;
        tell(new ListingEvent(true));
        var began = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        try
        {
            upkeep.ApplyEngineConfig(await engine.ConfigAsync());
            accounts = await ProviderCli.AdoptAsync(engine, settings, ProviderSwitch.Claude, await engine.ListAsync(looked), looked);
            try { await upkeep.RefreshOthersAsync(looked); } catch (Exception e) { Program.Log(e); } // never costs Claude's accounts their refresh
            listed = began;
            KeepSeen();
            engine.StatsSyncTick(Program.Log);
            told = null;
            tell(new AccountsEvent());
            if (settings.ShowAgents) _ = LookForStopsAsync();
            return true;
        }
        catch (Exception e)
        {
            Program.Log(e);
            if (told != (told = e.Message)) tell(new NotifyEvent("Account refresh failed", Engine.Redact(e.Message)));
            return false;
        }
        finally
        {
            refreshing = false;
            tell(new ListingEvent(false));
            setup.Look(); // also when the accounts could not be read
        }
    }

    /// Kept for the next start, when something changed. What was kept before has had its time.
    void KeepSeen()
    {
        List<(string, Snapshot)> read = [.. upkeep.Others.Where(o => o.Value.Accounts is { Count: > 0 }).Select(o => (o.Key, o.Value))];
        if (accounts is { } claude) read.Add((ProviderSwitch.Claude, claude));
        seen = new Dictionary<string, Snapshot>();
        var key = string.Join('|', read.SelectMany(r => r.Item2.Accounts).Select(a => $"{a.Provider}{a.Number}{a.Email}{a.Active}{a.Usage}"));
        if (read.Count == 0 || key == seenKey) return;
        seenKey = key;
        _ = Task.Run(() => LastSeen.Save(read));
    }

    /// Which windows are stopped at a limit, for the list of the agents.
    async Task LookForStopsAsync()
    {
        try { await upkeep.ClaudeWindowsAsync(); }
        catch (Exception e) { Program.Log(e); }
    }

    async Task PollAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            await RefreshAsync();
            await Task.Delay(TimeSpan.FromSeconds(settings.RefreshSeconds), stopping.Token);
        }
    }

    async Task MaintainAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            try { await upkeep.TickAsync(); }
            catch (Exception e) { Program.Log(e); }
            await Task.Delay(TimeSpan.FromSeconds(3), stopping.Token);
        }
    }
}

/// The panel's own pin: loose, pinned like a normal window, or over every other one. `X`, `Y`: its top left; `To`: the edges of the
/// screen it lies on, "right bottom".
public sealed record PanelPin(bool On, bool OnTop, int? X = null, int? Y = null, string? To = null)
{
    public static PanelPin Of(DockSettings s) => new(s.Pinned, s.PinnedOnTop, s.PinnedX, s.PinnedY, s.PinnedTo);
}

/// The profile that was picked for an address; no `Dir`: by itself.
public sealed record ProfilePick(string? Email, string? Dir);
