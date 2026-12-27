using System.Text.Json;

namespace Shiftbar.Mac;

/// Where the app's files and programs are. `App`: this program; `Data`: its folder; `Env`: an environment variable of its own.
internal sealed record AppPlaces
{
    public required string Home { get; init; }
    public required string Data { get; init; }
    public required string Backup { get; init; }
    public required string App { get; init; }
    public required string Engine { get; init; }
    public required string ClaudeJson { get; init; }
    public Func<string, string?> Env { get; init; } = DockSettings.Env;
    /// The app this program is in (`App`/Contents/MacOS/Shiftbar); of a build outside one, its folder.
    public string Bundle => Path.GetDirectoryName(App) is { } folder && folder.Replace('\\', '/').EndsWith(".app/Contents/MacOS", StringComparison.Ordinal)
        ? Path.GetDirectoryName(Path.GetDirectoryName(folder))! : Path.GetDirectoryName(App)!;
    /// An isolated instance (SHIFTBAR_DATA) never takes the person's own place at a login.
    public bool Isolated => Env("DATA") != null;
}

/// What joins the panel, the menu bar item and the backend (`MenuExtension` and the menu bar's shell before). All of it runs on the
/// main thread; an `await` comes back there, and nothing here waits for a task.
internal sealed partial class Controller
{
    readonly IFront _front;
    readonly IBackend _backend;
    readonly EngineCli _engine;
    readonly AppPlaces _places;
    readonly LaunchAgent _login;
    readonly Func<double> _clock;
    readonly Func<DateTimeOffset> _now;
    readonly Func<TimeSpan, Task> _delay;
    readonly string _settingsFile;
    readonly bool _smoke;
    readonly Action _shows;
    readonly double _since;
    readonly MenuBarSettings _settings;

    BackendStatus? _status;
    PanelBrowser? _browser;
    PanelView? _agents;
    PanelSetup? _setup;
    Computers? _computers; // asked once, and again after a change
    bool _ready, _stopped, _refreshing, _again, _listing;
    double _refreshed = double.NegativeInfinity, _restartAt;
    int _restarts;
    DateTime _loginAt;

    /// What was just set in the panel, until the backend has it too; what an account was just changed to, until a listing that
    /// began after that; accounts being removed; the computer being connected over SSH.
    readonly Dictionary<Key, Said> _said = [];
    readonly Dictionary<Key, (object Value, double Since)> _so = [];
    readonly HashSet<Whose> _leaving = [];
    string? _adding;
    bool _computing;
    int _changes;
    /// What is asked for goes one after the other in three lines: what the backend writes at once, what waits for the engine's
    /// turn, and what the engine changes about an account. A slow one holds up only its own.
    readonly Dictionary<string, Task> _lines = [];
    readonly List<Task> _pending = [];

    readonly record struct Key(string Kind, string Text = "", int Number = 0);
    sealed record Said(object Value);

    public Controller(IFront front, IBackend backend, EngineCli engine, AppPlaces places, LaunchAgent login, bool smoke = false, bool opens = false, PanelPin? pinned = null,
        Func<double>? clock = null, Func<DateTimeOffset>? now = null, Func<TimeSpan, Task>? delay = null, Func<Func<bool>, Updates>? updates = null)
    {
        (_front, _backend, _engine, _places, _login, _smoke) = (front, backend, engine, places, login, smoke);
        _shows = pinned is { On: true } ? () => front.PanelPinned(pinned) : opens ? front.PanelOpen : () => { };
        _clock = clock ?? (() => Environment.TickCount64 / 1000.0);
        _now = now ?? (() => DateTimeOffset.Now);
        _delay = delay ?? Task.Delay;
        _since = _clock();
        _settingsFile = Path.Combine(places.Backup, MenuBarSettings.Name);
        _settings = MenuBarSettings.Load(_settingsFile);
        _loginAt = LoginTime();
        WatchForUpdates(updates);
        front.Attach(State, Act, Menu);
        front.Title(Menubar.Icon);
    }

    /// `path`: finds the PATH of the person's terminals first, for the backend and everything started from here inherit it.
    public async void Start(Func<Task>? path = null)
    {
        try
        {
            if (!_places.Isolated) _login.Follow();
            if (MacHandover.Said() is { } said) _front.Notify("Shiftbar was not updated", "", _updateSays = said);
            var ready = path?.Invoke() ?? Task.CompletedTask;
            await _front.Placed();
            _shows();
            await ready;
        }
        catch (Exception e) { Program.Log(e); }
        _backend.Start();
    }

    public void Quit()
    {
        _backend.Stop();
        _front.Quit();
    }

    /// Everything asked for so far has been carried out. For the tests.
    internal async Task Idle()
    {
        while (_pending.Find(t => !t.IsCompleted) is { } next) await next;
        _pending.Clear();
    }

    void Track(Task task)
    {
        _pending.RemoveAll(t => t.IsCompleted);
        if (!task.IsCompleted) _pending.Add(task);
    }

    // ---- The clock ----

    public const double Every = 3;

    public void Tick()
    {
        if (_handing) return;
        AskWhenDue();
        if (_smoke && _clock() - _since > 20) Smoked(false);
        if (_stopped && _restarts < 3 && _clock() >= _restartAt)
        {
            _restarts++;
            Restart();
        }
        var at = LoginTime();
        if (at != _loginAt) // `claude` may have been signed in elsewhere
        {
            _loginAt = at;
            if (Menubar.SignedIn(_places.ClaudeJson) is { } now && now != _status?.Accounts?.Accounts.FirstOrDefault(a => a.Active)?.Email) AccountsChanged();
        }
        ShowTitle();
        // The backend says when the accounts were read; only an open panel has more to ask, the times in its head.
        if (_smoke || _front.PanelVisible && _clock() - _refreshed > 15) Refresh();
    }

    DateTime LoginTime()
    {
        try { return File.GetLastWriteTimeUtc(_places.ClaudeJson); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
    }

    void ShowTitle() => _front.Title(Menubar.TitleOf(_status, _settings, _now()));

    // ---- What the backend says ----

    public void Refresh() => Track(RefreshNow());

    async Task RefreshNow()
    {
        if (_refreshing || _stopped || !_ready)
        {
            _again = _refreshing;
            return;
        }
        (_refreshing, _again) = (true, false);
        try
        {
            await ReadStatus();
            _computers ??= await ComputersNow();
            _refreshed = _clock();
            _restarts = 0;
            if (_status?.Config.AutoSwitch is { } auto && _settings.AutoSwitchEnabled != auto)
            {
                _settings.AutoSwitchEnabled = auto;
                SaveMine();
            }
            ShowTitle();
            if (_front.PanelVisible)
            {
                _front.PanelRefresh();
                LookAtWindows();
            }
            if (_smoke && _status is { SchemaVersion: 1, Accounts: not null }) Smoked(_front.PanelOpens());
        }
        catch (Exception e) { Program.Log(e); }
        finally
        {
            _refreshing = false;
            if (_again) Refresh();
        }
    }

    /// How things are, as the backend has them. An answer to a question from before a change is asked for again.
    async Task ReadStatus()
    {
        while (true)
        {
            var changes = _changes;
            var status = await _backend.Status();
            PanelBrowser? browser = null;
            try { browser = await _backend.Browser(); }
            catch (Exception e) { Program.Log(e); } // the accounts still work without browser choices
            if (changes != _changes) continue;
            (_status, _browser) = (status, browser);
            foreach (var key in _so.Where(s => s.Value.Since <= status.Listed).Select(s => s.Key).ToList()) _so.Remove(key);
            return;
        }
    }

    async Task<Computers> ComputersNow()
    {
        try
        {
            var said = await _engine.Ask(["machines", "list"], 90);
            List<Computer> mine = [];
            List<string> found = [];
            if (said.TryGetProperty("machines", out var m))
                foreach (var one in m.EnumerateArray())
                    mine.Add(new(one.GetProperty("host").GetString()!, one.GetProperty("name").GetString()!, one.TryGetProperty("cores", out var c) && c.TryGetInt32(out var cores) ? cores : null));
            if (said.TryGetProperty("found", out var f))
                foreach (var one in f.EnumerateArray()) found.Add(one.GetString()!);
            return new() { Machines = mine, Found = found };
        }
        catch (Exception e) { Program.Log(e); return new(); }
    }

    public void Heard(BackendEvent e)
    {
        switch (e)
        {
            case AgentsEvent a:
                _agents = a.View;
                WindowsMoved();
                if (_front.PanelVisible) _front.PanelRefresh();
                break;
            case SetupEvent s:
                _setup = s.View;
                _front.PanelHeld(s.View?.Now?.Holds == true);
                if (_front.PanelVisible) _front.PanelRefresh();
                break;
            case NotifyEvent n: if (!_smoke) _front.Notify("Shiftbar", n.Title, n.Body); break;
            case SignInEvent s: SignInTo(s.Cli); break;
            case ListingEvent l:
                _listing = l.On;
                if (_front.PanelVisible) _front.PanelRefresh();
                break;
            case FolderEvent f:
                if (ChooseFolder(f.Message) is { } picked) f.Picked(picked);
                break;
            case StartupEvent s:
                // The setup's: a copy that runs beside the person's own never takes its place at a login.
                if (!_places.Isolated) Guard(() => _login.Set(s.On));
                Track(Quietly(_backend.Settled()));
                break;
            case ComputersEvent:
                _computers = null;
                Refresh();
                break;
            case StoppedEvent when _handing: break;
            case StoppedEvent:
                (_stopped, _ready, _agents, _setup, _windows, _listing) = (true, false, null, null, [], false);
                _front.PanelHeld(false);
                _restartAt = _clock() + 3;
                if (!_smoke) _front.Notify("Backend stopped", "", "Auto-switch and quota alerts pause until it restarts.");
                if (_front.PanelVisible) _front.PanelRefresh();
                break;
            case ReadyEvent:
                Guard(() => Proven());
                (_ready, _stopped) = (true, false);
                if (_front.PanelVisible) Track(Quietly(_backend.Look(true))); // a restarted backend does not know the panel is open
                Refresh();
                break;
            default: Refresh(); break;
        }
    }

    void Restart()
    {
        _backend.Stop();
        _refreshing = false;
        _stopped = false;
        _backend.Start(); // its ReadyEvent reads how things are
    }

    // ---- What the panel shows ----

    public PanelState State()
    {
        var config = _status == null ? new PanelConfig { LaunchAtLogin = _login.On } : PanelConfig.Of(_status.Config, _login.On);
        var delay = _status?.SwitchDelay;
        var browser = _browser;
        Dictionary<string, string> picks = new(config.BrowserProfiles ?? [], StringComparer.OrdinalIgnoreCase);
        var picked = false;
        foreach (var (key, value) in Now())
        {
            if (key.Kind == "profile")
            {
                if (value is string { Length: > 0 } dir) picks[key.Text] = dir;
                else picks.Remove(key.Text);
                picked = true;
            }
            if (key.Kind != "set") continue;
            if (key.Text == "switchDelay") delay = (int)value;
            else if (key.Text == "browser") browser = (browser ?? new()) with { Browser = (string)value };
            else if (key.Text == "providerOrder") config = config with { ProviderOrder = (string)value };
            else if (value is bool on) config = config.With(key.Text, on);
            if (key.Text == "autoSwitch" && value is true) config = config with { AutoSwitchPolicyAccepted = true, AutoSwitchAnyCliAccepted = true }; // only turned on with a yes
        }
        if (picked) config = config with { BrowserProfiles = picks };
        var said = Now().ToDictionary(p => p.Key, p => p.Value);
        return new()
        {
            Accounts = [.. (_status?.Panel ?? []).Select(g => g with { Accounts = [.. g.Accounts.Select(a => AsChanged(g.Cli, a, said))] })],
            Headline = _stopped ? "Paused: the backend stopped" : _status?.Headline ?? "", View = _agents, Setup = _setup, Windows = _windows,
            Better = _status?.Accounts is { } accounts && Summary.Best(accounts.Accounts) != null,
            Order = _status?.Config.Arrangement, Config = config, SwitchDelay = delay, Browser = browser, Computers = _computers, Adding = _adding, Refreshing = _listing, Listed = _status?.Listed ?? 0,
            Leaving = _leaving.Concat(said.Keys.Where(k => k.Kind == "leaving").Select(k => new Whose(k.Text, k.Number))).ToHashSet(),
            Newer = NewerNow(), Problem = _problem,
        };
    }

    IEnumerable<KeyValuePair<Key, object>> Now()
    {
        foreach (var (key, so) in _so) yield return new(key, so.Value);
        foreach (var (key, said) in _said) yield return new(key, said.Value);
    }

    /// An account as it was listed, with what it was changed to since.
    static PanelAccount AsChanged(string cli, PanelAccount a, Dictionary<Key, object> said)
    {
        a = a with { Included = said.TryGetValue(new("include", cli, a.Number), out var on) ? (bool)on : !a.Disabled };
        if (cli != "claude") return a;
        if (said.TryGetValue(new("alias", "", a.Number), out var renamed))
        {
            var (name, email) = ((string)renamed, a.Email ?? "");
            var at = email.IndexOf('@');
            var local = at < 0 ? email : email[..at];
            var own = name.Length > 0 && !name.Equals(local, StringComparison.OrdinalIgnoreCase); // said as the backend says it
            a = a with { Alias = name.Length > 0 ? name : null, Name = own ? name : local, From = own ? "  " + email : at < 0 ? "" : email[at..] };
        }
        var folders = said.Where(s => s.Key.Kind == "folder" && s.Key.Number == a.Number).ToDictionary(s => s.Key.Text, s => (bool)s.Value);
        if (folders.Count == 0) return a;
        List<string> all = [];
        foreach (var f in a.Folders)
            if (!folders.Remove(f, out var there) || there) all.Add(f);
        all.AddRange(folders.Where(f => f.Value).Select(f => f.Key));
        return a with { Folders = all };
    }

    // ---- What is asked for ----

    /// It did not work: said where it was asked for, or else as a notice.
    void Refused(string about, Whose? whose, string why)
    {
        if (_front.PanelRefused(about, why)) return;
        var title = whose is { } w
            ? _status?.Panel.FirstOrDefault(g => g.Cli == w.Cli)?.Accounts.FirstOrDefault(a => a.Number == w.Number)?.Email ?? ""
            : SettingName(about);
        _front.Notify("Shiftbar", title, why);
    }

    internal static string SettingName(string key) => key switch
    {
        "autoPrime" => Fly.SettingsList.Names.Prime, "browserFollowsAccount" => Fly.SettingsList.Names.Browser, "autoProjectAccount" => Fly.SettingsList.Names.Folders,
        "showAgents" => Fly.SettingsList.Names.Agents, "takeTurns" => Fly.SettingsList.Names.Turns, "computers" => Fly.SettingsList.Names.Computers,
        "quotaNotifications" => Fly.SettingsList.Names.Alerts, "launchAtLogin" => "Start at login", "codexLiveSwap" => Fly.SettingsList.Names.Codex,
        "checkForUpdates" => Fly.SettingsList.Names.Updates, "reconnectRemoteControl" => Fly.SettingsList.Names.Remote, "closeOldBrowserWindows" => Fly.SettingsList.Names.Close, "openBrowserMinimized" => Fly.SettingsList.Names.Behind, "browser" => "Browser",
        _ => Fly.SettingsList.Names.Auto,
    };

    static bool Expected(Exception e) => e is EngineException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
        or JsonException or InvalidOperationException or TimeoutException;

    const string Failed = "The action failed. Check the backend status and try again.";

    /// Does it; why it could not be done is told where it was asked for. `line`: after all that was asked for in that line before it.
    void Try(string about, Func<Task> act, Whose? whose = null, string? line = null)
    {
        async Task Go(Task before)
        {
            await before;
            try { await act(); }
            catch (Exception e) when (Expected(e)) { Refused(about, whose, Engine.Redact(e.Message)); }
            catch (Exception e)
            {
                Program.Log(e);
                _front.Alert(Failed);
            }
            await RefreshNow();
        }
        var going = Go(line != null && _lines.TryGetValue(line, out var last) ? last : Task.CompletedTask);
        if (line != null) _lines[line] = going;
        Track(going);
    }

    void TryAccount(Whose whose, Func<Task> act, string? line = null) => Try(Shown.Of(whose), act, whose, line);

    /// It shows at once, and goes back if it is refused. Of several clicks only the last is carried out.
    void Set(Key key, object value, string about, Whose? whose, Func<Task> act, string line)
    {
        var mine = _said[key] = new Said(value);
        Try(about, async () =>
        {
            try
            {
                if (ReferenceEquals(_said.GetValueOrDefault(key), mine)) await act();
            }
            finally
            {
                if (ReferenceEquals(_said.GetValueOrDefault(key), mine)) _said.Remove(key);
            }
        }, whose, line);
    }

    /// The backend has just changed something: how it is now.
    async Task Latest()
    {
        _changes++;
        try { await ReadStatus(); }
        catch (Exception e) { Program.Log(e); } // the change itself was made
    }

    void ChangeSetting(string key, object value)
    {
        var at = new Key("set", key);
        if (key == "launchAtLogin") Set(at, value, key, null, () => { _login.Set((bool)value); return Task.CompletedTask; }, "settings");
        else if (key is "takeTurns" or "codexLiveSwap" or "switchDelay") Set(at, value, key, null, () => Turn(key, value), "gate");
        else
            Set(at, value, key, null, async () =>
            {
                if (key == "autoSwitch" && value is true) await _backend.Save(key, value, "autoSwitchPolicyAccepted", true); // it was asked for in the panel
                else await _backend.Save(key, value);
                await Latest();
                if (key == "checkForUpdates" && value is true) Track(Quietly(AskForUpdate()));
            }, "settings");
    }

    /// This version runs: there is no way back from here. Then what an update left is taken away.
    void Proven()
    {
        var app = _places.Bundle;
        if (!Updates.IsBundle(app)) return;
        MacHandover.Up(app);
        if (_percent == null) _updates.Sweep(app); // a backend that started again must not take away what is being downloaded
    }

    /// What the engine writes down, which waits for its turn and may not be possible.
    async Task Turn(string key, object value)
    {
        if (key == "switchDelay")
        {
            await _backend.SwitchDelay((int)value);
            await Latest();
            return;
        }
        var on = (bool)value;
        var (now, why) = key == "takeTurns" ? ((await _backend.TakeTurns(on)).On, (string?)null)
            : await _backend.CodexLiveSwap(on) is var said ? (said.On, said.Reason) : default;
        await Latest();
        if (on && !now)
            throw new EngineException(why?.StartsWith("own-provider:") == true
                ? $"Your Codex config already picks its own model provider ({why["own-provider:".Length..]}), so Shiftbar leaves it alone."
                : "Codex's config could not be changed.");
    }

    /// An account is no longer as it was listed. Until a listing that began after this, what is known of it holds; the listing
    /// waits for the engine's turn, and nothing else waits for the listing.
    void Changed(Key key, object value)
    {
        _changes++;
        _so[key] = (value, _now().ToUnixTimeMilliseconds() / 1000.0);
        Track(ListAgain());
    }

    async Task ListAgain()
    {
        try
        {
            foreach (var wait in new[] { 1, 2, 4, 8, 16, 32, 64 })
            {
                if (await _backend.Refresh()) break;
                await _delay(TimeSpan.FromSeconds(wait)); // it was listing already, perhaps from before the change
            }
        }
        catch (Exception e) { Program.Log(e); }
        await RefreshNow();
    }

    /// An account was switched, added or removed here: the backend lists them again now, not at its next look.
    public void AccountsChanged() => Track(Look());

    async Task Look(bool looked = false)
    {
        try
        {
            for (var i = 0; i < 5 && !await _backend.Refresh(looked); i++) await _delay(TimeSpan.FromSeconds(1));
        }
        catch (Exception e) { Program.Log(e); }
        await RefreshNow();
    }

    string[] EngineArgs(string cli, params string[] args) => cli == "claude" ? args : [cli, .. args, "--json"];

    void Include(string cli, int number, bool on)
    {
        var whose = new Whose(cli, number);
        var key = new Key("include", cli, number);
        Set(key, on, Shown.Of(whose), whose, async () =>
        {
            await _engine.Call(EngineArgs(cli, on ? "enable" : "disable", $"{number}"));
            Changed(key, on);
        }, "accounts");
    }

    /// A change to a Claude account, asked of the engine; it shows once that is done, not once it is listed.
    void EngineDoes(Key key, object value, int number, params string[] args) =>
        TryAccount(new("claude", number), async () =>
        {
            await _engine.Call(args);
            Changed(key, value);
        }, "accounts");

    void Remove(string cli, int number)
    {
        var whose = new Whose(cli, number);
        _leaving.Add(whose);
        TryAccount(whose, async () =>
        {
            try
            {
                await _engine.Call(EngineArgs(cli, "remove", $"{number}"), cli == "claude" ? "y\n" : null); // asked in the panel
                Changed(new("leaving", cli, number), true);
            }
            finally { _leaving.Remove(whose); }
        }, "accounts");
    }

    /// Another computer is added or taken away, one at a time; the one that is added answers within a minute or two.
    void Computer(string verb, string host)
    {
        if (_computing) return;
        (_computing, _adding) = (true, verb == "add" ? host : null);
        Try("computers", async () =>
        {
            try
            {
                await _engine.Call(["machines", verb, "--", host], seconds: 90);
                await _backend.WatchAgain();
            }
            finally
            {
                (_computers, _adding, _computing) = (null, null, false);
            }
        });
    }

    string? ChooseFolder(string? message = null)
    {
        var initial = _status?.Config.TerminalFolder; // where one was picked last
        var folder = _front.Folder(initial, message);
        if (folder != null && folder != initial) Track(Quietly(_backend.Save("terminalFolder", folder)));
        return folder;
    }

    /// Opens a command in the person's Terminal.
    void Terminal(IReadOnlyList<string> argv, string? cwd = null)
    {
        List<(string, string)> env = [("PATH", Environment.GetEnvironmentVariable("PATH") ?? "")];
        // Only what the launcher is told, never a credential.
        var own = _places.Env("ENGINE") != null || _places.Env("ENGINE_ARGS") != null;
        if (!own) env.AddRange([("SHIFTBAR_ENGINE", _places.Engine), ("SHIFTBAR_ENGINE_ARGS", "[]")]);
        foreach (var name in own ? new[] { "ENGINE", "ENGINE_ARGS", "DATA" } : ["DATA"])
            if (_places.Env(name) is { } value) env.Add(("SHIFTBAR_" + name, value));
        var path = TerminalScript.Write(_places.Data, TerminalScript.Text(argv, cwd == null ? null : Path.GetFullPath(cwd), env));
        if (_front.Run("/usr/bin/open", ["-a", "Terminal", path]) != 0) throw new EngineException("Terminal could not be opened.");
    }

    string[] EngineCommand(params string[] args) => [_places.Engine, .. Shiftbar.Engine.PrefixArgs, .. args];

    public void SignInTo(string cli) => Guard(() => Terminal(cli == "claude" ? [_places.App, "--add-account"] : [_places.App, "--add-provider", cli]));

    void ClaudeTerminal(int number) => Guard(() =>
    {
        if (ChooseFolder() is not { } folder) return;
        var config = _status?.Config;
        var mapped = config?.AutoProjectAccount == true
            && ProjectMap.AccountFor(folder, _status?.Accounts?.Accounts ?? [], ProjectMap.Load(Path.Combine(_places.Backup, "mappings.json"))) != null;
        Terminal(EngineCommand(Launch.Run(mapped ? null : number, config?.PreserveRemoteControl ?? true)), folder);
    });

    /// The CLI itself for the account in use, `cswap … run` for another, which stays with that account.
    void ProviderTerminal(string cli, int number)
    {
        if (ChooseFolder() is not { } folder) return;
        TryAccount(new(cli, number), async () =>
        {
            await ReadStatus(); // another may be in use since the panel was drawn
            var active = _status?.Panel.FirstOrDefault(g => g.Cli == cli)?.Accounts.Any(a => a.Number == number && a.Active) == true;
            string[] argv = active && ProviderCli.Find(cli) is { } exe
                // As on Windows: a key in the environment outranks the account, and Codex's shared server keeps the login it began with.
                ? cli == "codex" ? ["/usr/bin/env", "CODEX_API_KEY=", exe, .. ProviderCli.Prefix(cli)] : [exe]
                : EngineCommand(cli, "run", $"{number}");
            Terminal(argv, folder);
        });
    }

    void FolderTerminal(int number, string folder) => TryAccount(new("claude", number), () =>
    {
        if (!Directory.Exists(folder)) throw new EngineException($"{folder} is not there any more.");
        Terminal(EngineCommand(Launch.Run(number, _status?.Config.PreserveRemoteControl ?? true)), folder);
        return Task.CompletedTask;
    });

    void Guard(Action act)
    {
        try { act(); }
        catch (Exception e) when (Expected(e)) { _front.Alert(Engine.Redact(e.Message)); }
    }

    static async Task Quietly(Task task)
    {
        try { await task; }
        catch (Exception e) { Program.Log(e); } // a stopped backend is told of in the panel itself
    }

    /// In the panel, which stays open meanwhile: the person is at the other computer.
    void ConnectComputer()
    {
        if (!_front.PanelVisible) _front.PanelOpen();
        Track(Quietly(_backend.Press("another")));
    }

    /// The "+": an account of one of the CLIs, or another computer. The same words as on Windows.
    internal IReadOnlyList<Entry?> AddEntries()
    {
        var installed = ProviderCli.All.Where(p => _status?.Providers.ContainsKey(p) == true).ToList();
        List<Entry?> all = [new("Claude Code account\u2026", installed.Count > 0 || ClaudeCli.Find() != null ? () => SignInTo("claude") : NoCli)];
        foreach (var p in installed) all.Add(new($"{ProviderCli.Title(p)} account\u2026", () => SignInTo(p)));
        all.AddRange([null, new("Another computer", ConnectComputer)]);
        return all;
    }

    void NoCli() => _front.Alert("No coding CLI was found on this computer. Install the one you use, then click + again:\n\n" +
        "Claude Code: https://claude.com/claude-code\nCodex: https://github.com/openai/codex\nGrok: https://x.ai\nAntigravity: https://antigravity.google");

    /// What a click in the panel asks for.
    public void Act(string what, object? about)
    {
        switch (what)
        {
            case "open":
                var open = (bool)about!;
                if (!open) _problem = null;
                if (_ready) Track(Quietly(_backend.Look(open)));
                if (open) Refresh();
                if (open && _ready) Track(Look(looked: true));
                else if (_ready) Track(Quietly(_backend.Press("leave"))); // nobody is left to compare numbers
                break;
            case "plus": _front.Popup(AddEntries()); break;
            case "setup": Track(Quietly(_backend.Press((string)about!))); break;
            case "refresh": Track(Look(looked: true)); break;
            case "arranged" when about is Arrangement to: Track(Quietly(_backend.Save("arrangement", to))); break;
            case "pinned" when about is PanelPin pin: Track(Quietly(_backend.Save("pinned", pin))); break;
            case "best": Switch("--strategy", "best"); break;
            case "update": Track(Update()); break;
            case "report-close": _problem = null; Redraw(); break;
            case "report-go":
                _problem = null;
                Redraw();
                _front.Run("/usr/bin/open", [Report.NewIssue]);
                break;
            case "sessionterminal" when about is string id:
                if (WindowOf(id) is { Row: { } row } its) TerminalLike(its, row.Cwd);
                break;
            case "sessioncontinue" when about is string id: Track(Continue(id, WindowOf(id)?.ContinueOn)); break;
            case "window" when about is PanelWindow w: _front.ShowWindow(w.Tty, w.Pid); break;
            case "menu" when about is PanelWindow w: if (WindowMenu(w) is { Count: > 0 } menu) _front.Popup(menu); break;
            case "continue" when about is PanelWindow { Session: { } session } w: Track(Continue(session, WindowOf(w)?.ContinueOn)); break;
            case "keep" when about is PanelWindow { Session: { } session }: Track(Keep(session)); break;
            case "reconnect" when about is PanelWindow { Session: { } session }: Track(Reconnect(session)); break;
            case "set" when about is SetTo s: ChangeSetting(s.Key, s.Value!); break;
            case "include" when about is Include i: Include(i.Cli, i.Number, i.On); break;
            case "terminal" when about is Whose t:
                if (t.Cli == "claude") ClaudeTerminal(t.Number);
                else ProviderTerminal(t.Cli, t.Number);
                break;
            case "folder" when about is FolderOf f: FolderTerminal(f.Number, f.Folder); break;
            case "addfolder" when about is int n:
                if (ChooseFolder() is { } folder) EngineDoes(new("folder", folder, n), true, n, "map", $"{n}", folder);
                break;
            case "unmap" when about is FolderOf u: EngineDoes(new("folder", u.Folder, u.Number), false, u.Number, "unmap", u.Folder); break;
            case "profile" when about is Picked { Email: not null } p:
                var mine = new Whose("claude", p.Number);
                Set(new("profile", p.Email.ToLowerInvariant()), p.Dir ?? "", Shown.Of(mine), mine,
                    async () => { await _backend.Save("browserProfile", new ProfilePick(p.Email, p.Dir)); await Latest(); }, "settings");
                break;
            case "rename" when about is Renamed r:
                EngineDoes(new("alias", "", r.Whose.Number), r.Name, r.Whose.Number,
                    r.Name.Length > 0 ? ["alias", $"{r.Whose.Number}", "--", r.Name] : ["alias", $"{r.Whose.Number}", "--unset"]); // a name may begin with a dash
                break;
            case "signin" when about is Whose s: SignInTo(s.Cli); break;
            case "remove" when about is Whose gone: Remove(gone.Cli, gone.Number); break;
            case "connect": ConnectComputer(); break;
            case "addhost": Computer("add", (string)about!); break;
            case "unhost": Computer("remove", (string)about!); break;
            case "account" when about is Whose a:
                if (_status?.Panel.FirstOrDefault(g => g.Cli == a.Cli)?.Accounts.Any(x => x.Number == a.Number && !x.Active) != true) break;
                if (a.Cli == "claude") Switch($"{a.Number}");
                else
                    TryAccount(a, async () => await _backend.SwitchOther(a.Cli, a.Number));
                break;
        }
    }

    // ---- The smoke test ----

    bool _smoked;

    void Smoked(bool passed)
    {
        if (_smoked) return;
        _smoked = true;
        Passed = passed;
        if (passed)
        {
            Console.WriteLine("Native menu bar, backend bridge and bundled credential engine: passed");
            Quit();
        }
        else
        {
            Console.Error.WriteLine("Native menu/backend smoke failed to obtain an account snapshot");
            _backend.Stop();
            Environment.Exit(1); // testing only, an isolated HOME verified before any native startup
        }
    }

    internal bool? Passed { get; private set; }
}
