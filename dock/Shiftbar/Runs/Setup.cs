using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shiftbar.Runs;

/// A button; `Do` is what `Setup.Press` is told.
public sealed record SetupButton(string Text, bool Primary, string Do);

/// One bar of a question. `Icon`: "mac", "pc", "add", "more", "turns", "net", "app"; or `Lead`: a number, "✓", "!" in its place. `Big`, `Under`:
/// what is to be typed elsewhere, and a line under it: such a bar is a tall one.
public sealed record SetupRow(string Key, string Icon, string Text, params SetupButton[] Buttons)
{
    public string? Lead { get; init; }
    public string? Short { get; init; }
    public string? Note { get; init; }
    public string? Big { get; init; }
    public string? Under { get; init; }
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
    /// The CLIs that are installed here, and those with an account in Shiftbar.
    IReadOnlyList<string> Installed { get; }
    IReadOnlyList<string> SignedIn { get; }
    bool Turns { get; }
    void TakeTurns();
    /// Whether it starts with the computer.
    bool Starts { get; set; }
    /// Set up once, and never asked again.
    bool Finished { get; set; }
    void SignIn(string cli);
    void Open(string link);
    void Connected();
}

/// Shiftbar's first minute, and later on "Another computer": one question at a time, in the panel itself. Nothing is looked for
/// before the person said yes; nothing is connected before both computers showed the same number. Both apps draw the same `Now`.
public sealed class Setup(ISetupHost host) : IDisposable
{
    public const string Site = "github.com/trexchery/shiftbar", Allow = "x-apple.systempreferences:com.apple.preference.security?Privacy_LocalNetwork";
    static readonly (string Cli, string Name, string Link)[] Apps =
    [
        ("claude", "Claude Code", "https://claude.com/claude-code"), ("codex", "Codex", "https://github.com/openai/codex"),
        ("grok", "Grok", "https://x.ai"), ("agy", "Antigravity", "https://antigravity.google"),
    ];
    static readonly TimeSpan Nobody = TimeSpan.FromSeconds(5), Shown = TimeSpan.FromSeconds(2.5), Read = TimeSpan.FromSeconds(1);
    const int Few = 4;

    enum Stage { Off, Ask, Find, Turns, Told }
    sealed record Other(string Name, string System, string? Id, string Address)
    {
        public string Key => Id ?? $"near:{System}:{Address}"; // two may have the same name
        public string Icon => System == "macOS" ? "mac" : "pc";
    }

    readonly object _lock = new();
    internal Func<DateTime> Clock = () => DateTime.UtcNow;
    Stage _stage;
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

    /// At a start: asks, unless it has once.
    public void Begin()
    {
        if (!host.Finished) Do(() => { if (_stage == Stage.Off) _stage = Stage.Ask; });
    }

    /// The plus: another computer, whenever.
    public void Another() => Do(() =>
    {
        if (_stage is Stage.Find) return;
        _alone = host.Finished;
        Find();
    });

    /// The panel closed: nobody is left to compare numbers. A question that has no answer yet is asked again when it opens.
    public void Leave() => Do(() =>
    {
        if (_stage == Stage.Find && (_alone || _any)) Next(); // what is still to be asked or told is, when it opens again
        else if (_stage == Stage.Find) { Stop(); _stage = Stage.Ask; }
        else if (_stage == Stage.Told) _stage = Stage.Off;
        _apps = false;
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

    /// The computers were done with: the last question, or the end.
    void Next()
    {
        Stop();
        if (_alone) _stage = Stage.Off;
        else if (!host.Turns && host.Installed.Count > 0) _stage = Stage.Turns;
        else Finish();
    }

    void Finish()
    {
        host.Finished = true;
        var began = host.Starts;
        if (!began) host.Starts = true; // nothing it does goes on while it is closed; that is said, with a way to turn it off
        _stage = began ? Stage.Off : Stage.Told;
    }

    public void Press(string what) => Do(() =>
    {
        var (verb, on) = what.IndexOf(':') is > 0 and var at ? (what[..at], what[(at + 1)..]) : (what, "");
        switch (verb)
        {
            case "yes" when _stage == Stage.Ask: _alone = false; Find(); break;
            case "no" when _stage == Stage.Ask: Next(); break;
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
            case "turns" when _stage == Stage.Turns: if (on == "yes") host.TakeTurns(); Finish(); break;
            case "stay" when _stage == Stage.Told: host.Starts = false; _stage = Stage.Off; break;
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

    /// The CLIs, for as long as none of them has an account here; null: there is nothing to say about them.
    public SetupView? Clis
    {
        get
        {
            if (host.SignedIn.Count > 0) return null;
            var here = Apps.Where(a => host.Installed.Contains(a.Cli)).ToList();
            lock (_lock)
                return new("", "", here.Count > 0 ? [.. here.Select((a, i) => new SetupRow(a.Cli, "app", a.Name, new SetupButton("Sign in", i == 0, "signin:" + a.Cli)) { Note = "not signed in" })]
                    : !_apps ? [new("none", "add", "No AI app here yet", new SetupButton("Get one", true, "apps"))]
                    : [.. Apps.Select(a => new SetupRow(a.Cli, "app", a.Name, new SetupButton("Get", false, "get:" + a.Cli)))]);
        }
    }

    /// Null: nothing is asked.
    public SetupView? Now
    {
        get
        {
            lock (_lock)
                return _stage switch
                {
                    Stage.Ask => new("Use another computer too?", "tests can run on it", [new("ask", "pc", "Mac or PC on this network", new("No", false, "no"), new("Yes", host.SignedIn.Count > 0, "yes"))]),
                    Stage.Find => Finding(),
                    Stage.Turns => new("Let tests take turns?", "adds a note for your agents",
                        [new("turns", "turns", "Big tests wait until there is room", new("No", false, "turns:no"), new("Yes", true, "turns:yes")) { Short = "Big tests wait for room" }], Last: true),
                    Stage.Told => new("", "", [], Foot: new("Turn off", false, "stay"), Says: OperatingSystem.IsMacOS() ? "Starts with this Mac" : "Starts with this PC"),
                    _ => null,
                };
        }
    }

    SetupRow Steps(string key, string icon, string where) => new(key, icon, $"On {where}, open") { Big = Site, Under = "Download it, open it, press Yes. Already there? Press its +." };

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
            rows, Foot: new(_any || _alone ? "Done" : "Skip", _any && !waits, "end")) { Holds = true };
    }

    public void Dispose() { lock (_lock) Stop(); }
}
