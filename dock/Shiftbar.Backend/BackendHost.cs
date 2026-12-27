using System.Text.Json;
using Shiftbar.Runs;

namespace Shiftbar;

/// JSON lines are private stdio between the native menu and the shared account upkeep.
/// Requests run concurrently, so a long one (a prime) never blocks the input reader.
internal sealed class BackendHost
{
    readonly Engine engine = Engine.Locate();
    readonly DockSettings settings = DockSettings.Load();
    readonly CancellationTokenSource stopping = new();
    readonly List<Task> requests = [];
    bool refreshing;
    double listed; // when the listing of the accounts it has began, in seconds since 1970: a change after that is not in it
    string? told; // the failure last told: the same one again is no news
    Snapshot? accounts;
    BackendUpkeep upkeep = null!;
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
            (title, body) => Write(new { @event = "notify", title, body }), async () => { await RefreshAsync(); });
        setup = new BackendSetup(engine, settings, () => [.. (accounts?.Accounts ?? []).Concat(upkeep.Others.SelectMany(o => o.Value.Accounts.Select(a => a with { Provider = o.Key }))).Select(SetupAccount.Of)],
            () => accounts == null ? told : null, () => computers, TurnFromSetup, () => _ = RefreshAsync(), () => { Write(new { @event = "computers" }); WatchAgain(); }, Write);
        Write(new { @event = "ready", schemaVersion = 1 });
        var poll = PollAsync();
        var maintenance = MaintainAsync();
        WatchAgents();
        if (settings.TakeTurns || settings.CodexLiveSwap) _ = KeepTakingTurnsAsync();
        // Console.In is a synchronized TextReader whose async methods may block
        // synchronously. Read the actual pipe so request continuations keep
        // running while stdin is idle.
        using var input = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var line = await input.ReadLineAsync(stopping.Token);
                if (line == null) break;
                requests.RemoveAll(t => t.IsCompleted);
                requests.Add(DispatchAsync(line));
            }
        }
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

    async Task DispatchAsync(string line)
    {
        JsonElement? id = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var value)) id = value.Clone();
            var method = root.GetProperty("method").GetString();
            var args = root.TryGetProperty("params", out var p) ? p : JsonSerializer.SerializeToElement(new { });
            object? result = method switch
            {
                "status" => Status(),
                "refresh" => await RefreshAsync(),
                "windows" => await upkeep.ClaudeWindowsAsync(),
                "continue" => await upkeep.ContinueWindowAsync(args.GetProperty("session").GetString()!, args.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Number ? account.GetInt32() : null),
                "keep" => await upkeep.KeepAsync(args.GetProperty("session").GetString()!),
                "reconnect" => new { result = await upkeep.ReconnectAsync(args.GetProperty("session").GetString()!) },
                "providerSwitch" => await upkeep.SwitchOtherAsync(args.GetProperty("provider").GetString()!, args.GetProperty("number").GetInt32()),
                "settings" => SaveSettings(args),
                "codexLiveSwap" => await CodexLiveSwapAsync(args.GetProperty("on").GetBoolean()),
                "switchDelay" => await SwitchDelayAsync(args.GetProperty("seconds").GetInt32()),
                "look" => Look(args.GetProperty("on").GetBoolean()),
                "takeTurns" => await TakeTurnsAsync(args.GetProperty("on").GetBoolean()),
                "watchAgain" => WatchAgain(),
                "setup" => setup.Press(args.GetProperty("press").GetString()!),
                "prime" => await upkeep.PrimeNowAsync(),
                "browserProfiles" => BrowserInfo(settings, accounts),
                "quit" => Quit(),
                _ => throw new EngineException("Unknown backend method: " + method),
            };
            Write(new { id, result });
        }
        catch (Exception e)
        {
            Program.Log(e);
            Write(new { id, error = new { message = Engine.Redact(e.Message) } });
        }
    }

    object Status()
    {
        List<(string Cli, IReadOnlyList<Account> Accounts)> clis = [(ProviderSwitch.Claude, accounts?.Accounts ?? []), .. upkeep.Others.Select(o => (o.Key, (IReadOnlyList<Account>)(o.Value.Accounts ?? [])))];
        return new
        {
            schemaVersion = 1, listed, config = settings, switchDelay = upkeep.SwitchDelay, accounts, providers = upkeep.Others.ToDictionary(o => o.Key, o => o.Value.Accounts), primeStatus = upkeep.PrimeStatus(),
            panel = AgentsReport.Accounts(clis, DateTimeOffset.Now, ProjectMap.Load()),
            headline = Summary.HeaderAll([.. clis.SelectMany(c => c.Accounts.Select(a => a with { Provider = c.Cli }))], Summary.DefaultLine, DateTimeOffset.Now),
        };
    }

    /// Open Codex sessions follow a switch (the engine edits ~/.codex/config.toml); `reason` says why turning it on was refused.
    async Task<object> CodexLiveSwapAsync(bool on)
    {
        var (now, reason) = await engine.CodexLiveSwapAsync(on ? "on" : "off");
        settings.CodexLiveSwap = now;
        settings.Save();
        return new { on = now, reason };
    }

    /// How long an automatic switch may wait, at most: the engine keeps it, for its own command line has it too.
    async Task<object> SwitchDelayAsync(int seconds)
    {
        await engine.CommandAsync("config", "set", "autoswitch.switchBufferSeconds", Math.Clamp(seconds, 0, 300).ToString(System.Globalization.CultureInfo.InvariantCulture));
        upkeep.ApplyEngineConfig(await engine.ConfigAsync());
        return new { switchDelay = upkeep.SwitchDelay };
    }

    object SaveSettings(JsonElement args)
    {
        Apply(settings, args.TryGetProperty("values", out var v) ? v : args);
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
            Write(new { @event = "agents", view = (object?)null });
            return;
        }
        line?.Dispose();
        line = null;
        if (agents != null) return;
        agentsSaid = null;
        IEnumerable<IReadOnlyList<string>> feeds = settings.RunFeeds;
        if (Turns.HasComputers(Turns.Folder(StoreSecurity.UserProfile))) feeds = feeds.Append([engine.Exe, .. Engine.PrefixArgs, "machines", "watch"]);
        RunsWatch? mine = null;
        mine = agents = new(() => ResumeStopped.LiveSessions(ResumeStopped.ConfigDirs(accounts?.ActiveAccountNumber)), view =>
        {
            if (agents == mine) computers = [.. view.Machines.Where(m => m.Id != LocalMachine.Id).Select(m => (m.Name, ""))];
            var said = JsonSerializer.Serialize(AgentsReport.Of(view), Json.Options);
            if (agents != mine || said == agentsSaid) return;
            agentsSaid = said;
            Write(new { @event = "agents", view = JsonDocument.Parse(said).RootElement });
        }, feeds, Program.Log) { Looking = looking };
        agents.Start();
    }

    /// Whether the panel is open: only then is it looked at every second and a half.
    object Look(bool on)
    {
        looking = on;
        if (agents != null) agents.Looking = on;
        return new { on };
    }

    /// The computers were changed.
    object WatchAgain()
    {
        lock (watching)
        {
            agents?.Dispose();
            agents = null;
            Watch();
        }
        return new { };
    }

    async Task<object> TakeTurnsAsync(bool on)
    {
        var (files, left) = await engine.TakeTurnsAsync(on);
        settings.TakeTurns = on;
        settings.Save();
        if (left.Count > 0) Write(new { @event = "notify", title = "Some instructions were left alone", body = string.Join("\n", left) });
        return new { on, files, left };
    }

    /// A switch of the first start, set as the menu's settings set it.
    void TurnFromSetup(string key, bool on)
    {
        if (key == "turns") { _ = TakeTurnsFromSetupAsync(on); return; }
        SaveSettings(JsonSerializer.SerializeToElement(on ? new { autoSwitch = true, autoSwitchPolicyAccepted = true } : (object)new { autoSwitch = false }));
    }

    async Task TakeTurnsFromSetupAsync(bool on)
    {
        try { await TakeTurnsAsync(on); }
        catch (Exception e) { Program.Log(e); Write(new { @event = "notify", title = "Tests do not take turns yet", body = Engine.Redact(e.Message) }); }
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

    internal static void Apply(DockSettings settings, JsonElement values)
    {
        foreach (var property in values.EnumerateObject())
        {
            switch (property.Name)
            {
                case "reconnectRemoteControl": settings.ReconnectRemoteControl = property.Value.GetBoolean(); break;
                case "preserveRemoteControl": settings.PreserveRemoteControl = property.Value.GetBoolean(); break;
                case "quotaNotifications": settings.QuotaNotifications = property.Value.GetBoolean(); break;
                case "showAgents": settings.ShowAgents = property.Value.GetBoolean(); break;
                case "autoSwitch": settings.AutoSwitch = property.Value.GetBoolean(); break;
                case "autoSwitchPolicyAccepted": // the panel asked before the first auto-switch
                    settings.AutoSwitchPolicyAccepted = settings.AutoSwitchAnyCliAccepted = property.Value.GetBoolean();
                    break;
                case "providerOrder": settings.ProviderOrder = ProviderSwitch.Text(ProviderSwitch.Order(property.Value.GetString())); break;
                case "autoPrime": settings.AutoPrime = property.Value.GetBoolean(); break;
                case "autoProjectAccount": settings.AutoProjectAccount = property.Value.GetBoolean(); break;
                case "terminalFolder": settings.TerminalFolder = property.Value.ValueKind == JsonValueKind.Null ? null : Path.GetFullPath(property.Value.GetString()!); break;
                case "refreshSeconds": settings.RefreshSeconds = Math.Clamp(property.Value.GetInt32(), 60, 3600); break;
                case "browserFollowsAccount": settings.BrowserFollowsAccount = property.Value.GetBoolean(); break;
                case "closeOldBrowserWindows": settings.CloseOldBrowserWindows = property.Value.GetBoolean(); break;
                case "arrangement": // {apps, accounts, machines}: what was dragged where
                    settings.Arrangement = property.Value.Deserialize<Arrangement>(Json.Options) ?? new();
                    break;
                case "browser":
                    settings.Browser = BrowserProfiles.Find(property.Value.GetString())?.Id ?? throw new EngineException("Unknown browser: " + property.Value.GetString());
                    break;
                case "browserProfile": // {email, dir}; a null dir goes back to matching by email
                    var email = property.Value.GetProperty("email").GetString();
                    if (string.IsNullOrWhiteSpace(email)) throw new EngineException("browserProfile needs an email");
                    // A new dictionary, never edited in place: the browser step reads it on the thread pool.
                    var picks = new Dictionary<string, string>(settings.BrowserProfiles, StringComparer.OrdinalIgnoreCase);
                    if (property.Value.TryGetProperty("dir", out var dir) && dir.GetString() is { Length: > 0 } d) picks[email] = d;
                    else picks.Remove(email);
                    settings.BrowserProfiles = picks;
                    break;
                default: throw new EngineException("Unsupported desktop setting: " + property.Name);
            }
        }
    }

    /// The menu's browser choices: installed browsers, the chosen one's profiles, and which profile each account resolves to.
    internal static object BrowserInfo(DockSettings settings, Snapshot? accounts,
        Func<string, (IReadOnlyList<BrowserProfile> Profiles, IReadOnlySet<string> LastActive)>? readState = null)
    {
        var (profiles, _) = (readState ?? BrowserProfiles.ReadState)(settings.Browser);
        var resolved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts?.Accounts ?? [])
            resolved[account.Email] = BrowserProfiles.Resolve(account.Email, settings.BrowserProfiles, profiles)?.Dir;
        return new
        {
            browser = settings.Browser,
            installed = BrowserProfiles.Installed().Select(b => new { id = b.Id, name = b.Name }).ToList(),
            profiles = profiles.Select(p => new { dir = p.Dir, name = p.Name, userName = p.UserName }).ToList(),
            resolved,
        };
    }

    async Task<bool> RefreshAsync()
    {
        if (refreshing) return false;
        refreshing = true;
        var began = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        try
        {
            upkeep.ApplyEngineConfig(await engine.ConfigAsync());
            accounts = await ProviderCli.AdoptAsync(engine, settings, ProviderSwitch.Claude, await engine.ListAsync(), false);
            try { await upkeep.RefreshOthersAsync(); } catch (Exception e) { Program.Log(e); } // never costs Claude's accounts their refresh
            listed = began;
            engine.StatsSyncTick(Program.Log);
            told = null;
            return true;
        }
        catch (Exception e)
        {
            Program.Log(e);
            if (told != (told = e.Message)) Write(new { @event = "notify", title = "Account refresh failed", body = Engine.Redact(e.Message) });
            return false;
        }
        finally
        {
            refreshing = false;
            setup.Look(); // also when the accounts could not be read
        }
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

    object Quit() { stopping.Cancel(); return new { quitting = true }; }
    static void Write(object value) => Console.WriteLine(Engine.Redact(JsonSerializer.Serialize(value, Json.Options)));
}
