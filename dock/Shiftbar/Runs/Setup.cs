using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shiftbar.Runs;

/// A button; `Do` is what `Setup.Press` is told.
public sealed record SetupButton(string Text, bool Primary, string Do);

/// How an account's usage was read; `Offline`: the network was not there; `Expired`: it has to be signed in again.
public enum SetupRead { Read, Offline, Expired, Other }

/// An account in Shiftbar, as far as the setup cares.
public sealed record SetupAccount(string Cli, string Email, SetupRead Read = SetupRead.Read)
{
    public static SetupAccount Of(Account a) => new(a.Provider, a.Email, a.Disabled ? SetupRead.Other : a.UsageStatus switch
    {
        "ok" => SetupRead.Read,
        "relogin_required" or "no_credentials" => SetupRead.Expired,
        "token_expired" when a.Provider == "agy" => SetupRead.Expired, // the others renew it by themselves
        "unavailable" when a.UsageError == "network" => SetupRead.Offline, // one slow answer is not that
        _ => SetupRead.Other,
    });
}

/// One bar of a question. `Icon`: "mac", "pc", "add", "more", "turns", "net", "app", "ok"; or `Lead`: a number, "✓", "!" in its place. `Big`, `Under`:
/// what is to be typed elsewhere, and a line under it: such a bar is a tall one.
public sealed record SetupRow(string Key, string Icon, string Text, params SetupButton[] Buttons)
{
    public string? Lead { get; init; }
    public string? Short { get; init; }
    public string? Note { get; init; }
    public string? Big { get; init; }
    public string? Under { get; init; }
    /// A switch, and how it stands; its button says the same for a panel that draws none.
    public bool? On { get; init; }
    /// It counts only later; it can be set before.
    public bool Dim { get; init; }
    /// Its buttons are choices side by side, the bright one chosen; `Text` names them.
    public bool Strip { get; init; }
}

/// `Title`: one question, "" for bars alone; `Last`: it stands under this computer, not over the computers. `Foot`: at the right of the
/// panel's foot, with `Says` before it.
public sealed record SetupView(string Title, string Note, IReadOnlyList<SetupRow> Rows, bool Last = false, SetupButton? Foot = null, string? Says = null)
{
    /// The person is at the other computer, or about to be: the panel stays open meanwhile.
    public bool Holds { get; init; }
}

/// What the setup does to the computer; each may be called on any thread and must not wait.
public interface ISetupHost
{
    /// Starts connecting (`cswap machines connect`): what to tell it, and how to give it up.
    (Action<JsonObject> Tell, Action GiveUp) Connect(Action<JsonElement> heard);
    /// Looks for computers until it is given up; `refused`: this computer does not let Shiftbar look.
    Action Look(Action<IReadOnlyList<NearComputer>> heard, Action refused);
    /// The computers that are connected already.
    IReadOnlyList<(string Name, string System)> Known { get; }
    /// The CLIs that are installed here.
    IReadOnlyList<string> Installed { get; }
    /// The accounts in Shiftbar; null: not looked yet.
    IReadOnlyList<SetupAccount>? Accounts { get; }
    /// Why they could not be read; null: they were.
    string? Failed { get; }
    /// Reads them again.
    void Retry();
    /// The browser's switch as it stands for these Claude accounts, and picking one of its browsers.
    BrowserRow Browser(IReadOnlyList<string> emails);
    void Pick(string browser);
    /// A switch of Settings, "auto", "browser", "turns" or "start": how it stands, and setting it, the same way Settings does.
    bool IsOn(string key);
    void Turn(string key, bool on);
    /// Set up once, and never asked again.
    bool Finished { get; set; }
    void SignIn(string cli);
    void Open(string link);
    void Connected();
}

/// Shiftbar's first start (what was found here, and the few things only the person can say), the line for whatever is missing or
/// broken, and "Another computer": all in the panel itself. Nothing is looked for
/// before the person said yes; nothing is connected before both computers showed the same number. Both apps draw the same `Now`.
public sealed class Setup(ISetupHost host) : IDisposable
{
    /// What the switches are called and what they say before they go on: the same in Settings.
    public const string AutoName = "Auto-switch near a limit", TurnsName = "Run heavy tests in turn", BrowserName = "Switch the browser too", ComputersName = "Run tests on other computers",
        AutoWarns = "Moves only between your own accounts. Keep to each provider's terms.", TurnsWarns = "Adds a short note to each CLI's own instructions file. Off takes it out again.";
    public static string StartName => OperatingSystem.IsMacOS() ? "Start at login" : "Start with Windows";

    public const string Site = "github.com/trexchery/shiftbar", Allow = "x-apple.systempreferences:com.apple.preference.security?Privacy_LocalNetwork";
    static readonly (string Cli, string Name, string Link)[] Apps =
    [
        ("claude", "Claude Code", "https://claude.com/claude-code"), ("codex", "Codex", "https://github.com/openai/codex"),
        ("grok", "Grok", "https://x.ai"), ("agy", "Antigravity", "https://antigravity.google"),
    ];
    static readonly TimeSpan Nobody = TimeSpan.FromSeconds(5), Shown = TimeSpan.FromSeconds(2.5), Read = TimeSpan.FromSeconds(1);
    const int Few = 4;

    enum Stage { Off, First, Find }
    sealed record Other(string Name, string System, string? Id, string Address)
    {
        public string Key => Id ?? $"near:{System}:{Address}"; // two may have the same name
        public string Icon => System == "macOS" ? "mac" : "pc";
    }

    readonly object _lock = new();
    internal Func<DateTime> Clock = () => DateTime.UtcNow;
    Stage _stage;
    string _asks = ""; // the switch that waits for a yes
    readonly Dictionary<string, bool> _chosen = []; // what was said, until it is so
    string? _picked; // the browser that was just picked, until it is so
    bool _alone; // one more computer, long after the first minute
    bool _any; // one was connected
    bool _all, _apps, _refused;
    string? _open; // whose steps show
    (Action<JsonObject> Tell, Action GiveUp)? _link;
    Action? _stopLooking;
    Timer? _tick;
    DateTime _began, _doneAt;
    readonly List<Other> _order = []; // as they came: a row never moves
    List<Other> _found = [], _near = [];
    HashSet<string> _theirs = []; // the ids and addresses of the computers that are connected
    (string Id, string Name)? _asked; // Connect was pressed
    (string Number, string Name, bool Said, DateTime At)? _number;
    (string Name, bool Git)? _done;
    (string Name, string Why)? _failed;

    /// It is another one than before.
    public event Action? Changed;

    static string Plain(string name) => new([.. name.ToLowerInvariant().Where(char.IsLetterOrDigit)]);

    void Do(Action what)
    {
        lock (_lock) what();
        Tell();
    }

    // ---- What it does ----

    /// At a start: the first start shows, unless it was ended once.
    public void Begin()
    {
        if (!host.Finished) Do(() => { if (_stage == Stage.Off) _stage = Stage.First; });
    }

    /// The first start stands: the panel shows it in place of what usually is there.
    public bool Welcome => _stage == Stage.First;

    /// The settings are what was said by now, or could not be.
    public void Refresh() => Do(() => { _chosen.Clear(); _picked = null; });

    /// The plus: another computer, whenever.
    public void Another() => Do(() =>
    {
        if (_stage is Stage.Find) return;
        _alone = host.Finished;
        Find();
    });

    /// The panel closed: nobody is left to compare numbers. The first start stays until it is ended.
    public void Leave() => Do(() =>
    {
        if (_stage == Stage.Find) Next();
        (_apps, _asks) = (false, "");
    });

    void Find()
    {
        _stage = Stage.Find;
        (_any, _all, _refused, _open, _began, _done, _failed) = (false, false, false, null, Clock(), null, null);
        _order.Clear();
        (_found, _near) = ([], []);
        Dial();
        _stopLooking = host.Look(x => Do(() => { if (_stage == Stage.Find) { _near = [.. x.Select(c => new Other(c.Name, c.System, null, c.Address))]; Arrange(); } }), () => Do(() => _refused = true));
        _tick ??= new Timer(_ => Tick(), null, 500, 500);
    }

    void Dial()
    {
        (_asked, _number, _found) = (null, null, []);
        try
        {
            (Action<JsonObject> Tell, Action GiveUp)? mine = null;
            var early = new List<JsonElement>();
            mine = host.Connect(e => { lock (_lock) { if (mine == null) { early.Add(e); return; } if (_link?.Tell != mine.Value.Tell) return; Hear(e); } Tell(); });
            _link = mine;
            foreach (var e in early) Hear(e);
        }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception) { _failed = ("", e.Message); }
    }

    void HangUp()
    {
        if (_link is not { } l) return;
        _link = null;
        l.GiveUp();
    }

    void Stop()
    {
        HangUp();
        _stopLooking?.Invoke();
        _tick?.Dispose();
        (_stopLooking, _tick) = (null, null);
    }

    /// The computers were done with: back to the first start, or the end.
    void Next()
    {
        Stop();
        _stage = _alone || host.Finished ? Stage.Off : Stage.First;
    }

    bool IsOn(string key) => _chosen.TryGetValue(key, out var said) ? said : host.IsOn(key);

    void Turn(string key, bool on)
    {
        (_asks, _chosen[key]) = ("", on);
        host.Turn(key, on);
    }

    public void Press(string what) => Do(() =>
    {
        var (verb, on) = what.IndexOf(':') is > 0 and var at ? (what[..at], what[(at + 1)..]) : (what, "");
        switch (verb)
        {
            case "flip" when _stage == Stage.First:
                var to = !IsOn(on);
                // What is written elsewhere, or needs the person's word, asks first; a second click takes the question back.
                if (to && on is "auto" or "turns") _asks = _asks == on ? "" : on;
                else Turn(on, to);
                break;
            case "which" when _stage == Stage.First: _picked = on; host.Pick(on); break;
            case "yes" when _stage == Stage.First && _asks == on: Turn(on, true); break;
            case "computers" when _stage == Stage.First: (_alone, _asks) = (false, ""); Find(); break;
            case "done" when _stage == Stage.First: host.Finished = true; (_stage, _asks) = (Stage.Off, ""); break;
            case "retry": host.Retry(); break;
            case "connect" when _order.FirstOrDefault(o => o.Id == on) is { } o:
                if (_link == null) { _done = null; Dial(); } // the last one ended with its computer, or its failure
                if (_link == null) break;
                (_asked, _failed, _open) = ((on, o.Name), null, null);
                _link?.Tell(new JsonObject { ["pick"] = on });
                break;
            case "open": _open = on; break;
            case "shut": _open = null; break;
            case "all": _all = true; break;
            // To this number, not to one that came since; and not by a click that was meant for what stood there a moment ago.
            case "same" when _number is { Said: false } n && on == n.Number && Clock() - n.At >= Read: _number = n with { Said = true }; _link?.Tell(new JsonObject { ["yes"] = true, ["number"] = n.Number }); break;
            case "other" when _number is { } n && on == n.Number: _link?.Tell(new JsonObject { ["yes"] = false, ["number"] = n.Number }); break;
            case "stop" when _number is { Said: true }: HangUp(); Dial(); break; // said yes, and thought better of it
            case "again" when _stage == Stage.Find: _failed = null; HangUp(); Dial(); break;
            case "allow": host.Open(Allow); break;
            case "end" when _stage == Stage.Find: Next(); break;
            case "apps": _apps = true; break;
            case "get" when Apps.FirstOrDefault(a => a.Cli == on) is { Link: { } link }: host.Open(link); break;
            case "signin": host.SignIn(on); break;
        }
    });

    // ---- What it hears ----

    void Hear(JsonElement e)
    {
        static string Of(JsonElement x, string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        if (e.TryGetProperty("looking", out var here))
        {
            if (here.TryGetProperty("known", out var k) && k.ValueKind == JsonValueKind.Array)
            {
                _theirs = [.. k.EnumerateArray().Select(x => x.GetString() ?? "")];
                Arrange();
            }
        }
        else if (e.TryGetProperty("found", out var found)) { _found = [.. found.EnumerateArray().Select(c => new Other(Of(c, "name"), Of(c, "system"), Of(c, "id"), Of(c, "at")))]; Arrange(); }
        else if (e.TryGetProperty("number", out _)) (_number, _failed, _open) = ((Of(e, "number"), Of(e, "name"), false, Clock()), null, null);
        else if (e.TryGetProperty("waiting", out _)) { if (_number is { } n) _number = n with { Said = true }; }
        else if (e.TryGetProperty("done", out var done))
        {
            _done = (Of(done, "name"), !done.TryGetProperty("git", out var g) || g.ValueKind != JsonValueKind.False);
            (_any, _doneAt, _number, _asked) = (true, Clock(), null, null);
            HangUp();
            _order.RemoveAll(o => o.Id == Of(done, "id") || Plain(o.Name) == Plain(_done.Value.Name));
            host.Connected();
        }
        else if (Of(e, "failed") is { Length: > 0 } why)
        {
            var who = _number?.Name ?? _asked?.Name ?? "";
            why = why.Replace(" Try again.", "").TrimEnd('.'); // there is a button for that
            _failed = (who, why == "The other computer stopped" && who.Length > 0 ? $"{who} did not connect" : why); // it said no, was closed or went away
            (_number, _asked) = (null, null);
            HangUp();
        }
    }

    /// The computers that are looking for this one, and those that are merely there, each once, in the order they came.
    void Arrange()
    {
        // Those that look for this one go by their ids: a name can be anyone's.
        bool Same(Other a, Other b) => a.Id != null && b.Id != null ? a.Id == b.Id : a.Address.Length > 0 && a.Address == b.Address || Plain(a.Name) == Plain(b.Name);
        // One that is connected may have another name here than on the network ("Mac mini", "Ada's Mac mini").
        bool Connected(Other o) => _theirs.Contains(o.Address) || _done is { } d && Plain(d.Name) == Plain(o.Name)
            || host.Known.Any(k => Plain(k.Name) is { Length: > 0 } n && (Plain(o.Name) == n || n.Length >= 5 && (k.System.Length == 0 || k.System == o.System) && Plain(o.Name).Contains(n)));
        // By its id alone: one that was set up anew answers from the old address, and is to be connected again.
        List<Other> all = [.. _found.Where(f => !_theirs.Contains(f.Id!)), .. _near.Where(n => !_found.Any(f => Same(f, n)) && !Connected(n))];
        for (var i = _order.Count - 1; i >= 0; i--)
            if ((all.FirstOrDefault(o => o.Id != null && o.Id == _order[i].Id) ?? all.FirstOrDefault(o => o.Address == _order[i].Address && Same(o, _order[i])) ?? all.FirstOrDefault(o => Same(o, _order[i]))) is { } now)
            {
                all.Remove(now);
                if (_open == _order[i].Key) _open = now.Id != null ? null : now.Key;
                _order[i] = now;
            }
            else _order.RemoveAt(i);
        _order.AddRange(all);
    }

    internal void Tick()
    {
        lock (_lock)
        {
            if (_stage != Stage.Find) return;
            if (_done is { } d && Clock() - _doneAt >= (d.Git ? Shown : 4 * Shown))
            {
                _done = null;
                if (_alone && _open == null && _order.All(o => o.Id == null)) Next();
                else Dial(); // the next one
            }
        }
        // Time alone changes what it shows, too: compared with what was last told, not with what it was a moment ago.
        if (_told != Json.Write(Now)) Tell();
    }

    string? _told;
    void Tell() { _told = Json.Write(Now); Changed?.Invoke(); }

    // ---- What it shows ----

    /// Over everything else: at the first start what was found here; later the one thing that is missing or broken.
    /// Null: all is well.
    public SetupView? Clis
    {
        get
        {
            lock (_lock)
                return _stage switch { Stage.Find => null, Stage.First => Found(), _ => Wrong() };
        }
    }

    static string NameOf(string cli) => Apps.FirstOrDefault(a => a.Cli == cli).Name ?? cli;

    /// No CLI here and no account: where to get one.
    IReadOnlyList<SetupRow> NoApp() => !_apps ? [new("none", "add", "No AI app here yet", new SetupButton("Get one", true, "apps"))]
        : [.. Apps.Select(a => new SetupRow(a.Cli, "app", a.Name, new SetupButton("Get", false, "get:" + a.Cli)))];

    /// The CLIs that are installed or have an account, and each one's accounts.
    List<(string Cli, List<SetupAccount> Mine)> Here(IReadOnlyList<SetupAccount> accounts) =>
        [.. Apps.Select(a => (a.Cli, Mine: accounts.Where(x => x.Cli == a.Cli).ToList())).Where(a => a.Mine.Count > 0 || host.Installed.Contains(a.Cli))];

    SetupView Found()
    {
        var title = OperatingSystem.IsMacOS() ? "On this Mac" : "On this PC";
        if (host.Accounts is not { } accounts) return new(title, "looking…", []);
        if (host.Failed is { } why) return new(title, "", [Unread(why)]);
        var here = Here(accounts);
        if (here.Count == 0) return new(title, "", NoApp());
        List<SetupRow> rows = [];
        var bright = accounts.Count == 0; // one bright button
        foreach (var (cli, mine) in here)
        {
            var expired = mine.Any(a => a.Read == SetupRead.Expired);
            SetupButton[] sign = mine.Count == 0 || expired ? [new("Sign in", bright, "signin:" + cli)] : [];
            if (sign.Length > 0) bright = false;
            rows.Add(new(cli, mine.Count > 0 && !expired ? "ok" : "app", NameOf(cli), sign)
            {
                Note = mine.Count == 0 ? "not signed in" : string.Join(", ", mine.Select(a => a.Read == SetupRead.Expired ? a.Email + " (sign-in expired)" : a.Email)),
            });
        }
        // Switching needs two of one CLI: with none anywhere, that is the next thing to do.
        if (accounts.Count > 0 && !here.Any(a => a.Mine.Count > 1) && here.FirstOrDefault(a => a.Mine.Count == 1 && host.Installed.Contains(a.Cli)).Cli is { } first)
            rows.Add(new("second", "add", $"Add a second {NameOf(first)} account", new SetupButton("Add", true, "signin:" + first)));
        return new(title, Offline(accounts) ? "no network" : "", rows);
    }

    static SetupRow Unread(string why) => new("failed", "", "Can't read your accounts", new SetupButton("Try again", true, "retry")) { Lead = "!", Note = why };

    static bool Offline(IReadOnlyList<SetupAccount> accounts) => accounts.Any(a => a.Read == SetupRead.Offline) && accounts.All(a => a.Read != SetupRead.Read);

    SetupView? Wrong()
    {
        if (host.Accounts is not { } accounts) return null; // until it is known, nothing is said of it
        if (host.Failed is { } why) return new("", "", [Unread(why)]);
        if (accounts.Count == 0)
        {
            var here = Here(accounts);
            return new("", "", here.Count == 0 ? NoApp()
                : [.. here.Select((a, i) => new SetupRow(a.Cli, "app", NameOf(a.Cli), new SetupButton("Sign in", i == 0, "signin:" + a.Cli)) { Note = "not signed in" })]);
        }
        if (Offline(accounts)) return new("", "", [new("offline", "", "Can't reach the network", new SetupButton("Try again", true, "retry")) { Lead = "!", Note = "usage is as last read" }]);
        if (accounts.FirstOrDefault(a => a.Read == SetupRead.Expired) is { } out_)
            return new("", "", [new("expired", "", "Sign-in expired", new SetupButton("Sign in", true, "signin:" + out_.Cli)) { Lead = "!", Note = out_.Email }]);
        return null;
    }

    /// The few things only the person can say, each off until they do, and each the switch Settings has.
    SetupView Choose()
    {
        var accounts = host.Accounts ?? [];
        List<SetupRow> rows = [];
        void Switch(string key, string name, string note, string? warns = null, bool dim = false)
        {
            var on = IsOn(key);
            rows.Add(new(key, "", name, new SetupButton(on ? "Turn off" : "Turn on", false, "flip:" + key)) { On = on, Note = note, Dim = dim });
            if (_asks == key && warns != null) rows.Add(new("yes" + key, "", "", new SetupButton("Turn on", true, "yes:" + key)) { Note = warns });
        }
        if (host.Installed.Count > 0 || accounts.Count > 0)
        {
            var spare = accounts.Count > 1;
            Switch("auto", AutoName, spare ? "moves to your account with room" : "needs a second account", AutoWarns, !spare);
            Browser([.. accounts.Where(a => a.Cli == "claude").Select(a => a.Email)]);
            Switch("turns", TurnsName, "so agents don't slow this computer", TurnsWarns);
        }
        // Only where it can matter: a second Claude account, and a browser to open.
        void Browser(string[] emails)
        {
            if (emails.Length < 2 || host.Browser(emails) is not { Installed.Count: > 0 } b) return;
            Switch("browser", BrowserName, "opens each account's own profile");
            if (!IsOn("browser")) return;
            if (b.Installed.Count > 1)
                rows.Add(new("which", "", "Browser", [.. b.Installed.Select(k => new SetupButton(k.Short, k.Id == (_picked ?? b.Id), "which:" + k.Id))]) { Strip = true });
            if (b.Says.Length > 0) rows.Add(new("browsersays", "", "") { Note = b.Says });
        }
        var known = host.Known;
        rows.Add(new("computers", "pc", ComputersName, new SetupButton("Connect", false, "computers"))
        {
            Note = known.Count switch { 0 => "a Mac or PC on your network", 1 => $"{known[0].Name} connected", var k => $"{k} connected" },
        });
        Switch("start", StartName, OperatingSystem.IsMacOS() ? "opens in the menu bar" : "opens in the tray when you sign in");
        var bright = !rows.Concat(Found().Rows).Any(r => !r.Strip && r.Buttons.Any(b => b.Primary)); // one bright button
        return new("", "", rows, Foot: new("Done", bright, "done"));
    }

    /// Null: nothing is asked.
    public SetupView? Now
    {
        get
        {
            lock (_lock)
                return _stage switch { Stage.First => Choose(), Stage.Find => Finding(), _ => null };
        }
    }

    SetupRow Steps(string key, string icon, string where) => new(key, icon, $"On {where}, open") { Big = Site, Under = "Download it, open it, press Connect. Already there? Press its +." };

    SetupView Finding()
    {
        var rows = new List<SetupRow>();
        SetupRow? special = _number is { } n
            ? n.Said ? new("this", "", $"Now press Yes on {n.Name}", new SetupButton("Cancel", false, "stop")) { Lead = n.Number, Short = "Now press Yes there" }
                : new("this", "", $"Same on {n.Name}?", new("No", false, "other:" + n.Number), new("Yes", true, "same:" + n.Number)) { Lead = n.Number, Short = "Same number there?" }
            : _failed is { } f ? new("this", "", f.Why, new SetupButton("Try again", true, "again")) { Lead = "!" }
            : _done is { } d ? new("this", "", $"{d.Name} connected") { Lead = "✓", Note = d.Git ? null : "install Git there to run tests" } : null;
        var about = _number?.Name ?? _failed?.Name ?? _done?.Name;
        var few = _all ? _order : [.. _order.Where(o => o.Id != null).Concat(_order.Where(o => o.Id == null)).Take(_order.Count == Few + 1 ? Few + 1 : Few)];
        foreach (var o in _order.Where(few.Contains))
            if (special != null && about is { Length: > 0 } && Plain(about) == Plain(o.Name)) { rows.Add(special); special = null; }
            else if (o.Id != null) rows.Add(new(o.Key, o.Icon, o.Name, _asked?.Id == o.Id ? [] : [new SetupButton("Connect", _number == null && _asked == null, "connect:" + o.Id)]) { Note = _asked?.Id == o.Id ? "one moment" : null });
            else rows.Add(_open == o.Key ? Steps(o.Key, o.Icon, o.Name) with { Buttons = [new("Cancel", false, "shut")] } : new(o.Key, o.Icon, o.Name, new SetupButton("Set up", false, "open:" + o.Key)));
        if (special != null) rows.Insert(0, special);
        var nobody = !_any && _order.Count == 0 && special == null && !rows.Any(r => r.Lead != null);
        var late = Clock() - _began >= Nobody;
        if (_order.Count > few.Count) rows.Add(new("more", "more", $"{_order.Count - few.Count} more", new SetupButton("Show", false, "all")));
        if (_refused) rows.Add(new("net", "net", "Shiftbar may not look on this network", new SetupButton("Allow", true, "allow")) { Short = "May not look on this network" });
        if (nobody && (late || _refused)) rows.Add(Steps("other", "add", "the other computer"));
        else if (_any || _order.Count > 0 || late) rows.Add(_open == "other" ? Steps("other", "add", "the other computer") with { Buttons = [new("Cancel", false, "shut")] } : new("other", "add", _order.Count > 0 ? "Not listed?" : "Another Mac or PC", new SetupButton("Set up", false, "open:other")));
        var waits = _open != null || _number != null || _asked != null || _failed != null || _order.Any(o => o.Id != null);
        return new(nobody ? "Another computer?" : _any && _number == null ? "Any others?" : "Which are yours?",
            _number != null ? "each can run commands on the other" : _refused ? "" : _open != null && _order.FirstOrDefault(o => o.Key == _open) is { } w ? $"waiting for {w.Name}" : "looking on your network",
            rows, Foot: new(_any || _alone ? "Done" : "Back", _any && !waits, "end")) { Holds = true };
    }

    public void Dispose() { lock (_lock) Stop(); }
}
