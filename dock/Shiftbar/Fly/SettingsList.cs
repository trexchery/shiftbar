using System.Windows.Controls;

namespace Shiftbar.Fly;

/// A newer version, as the line over the settings says it. `Percent`: it is being downloaded, so much of it so far.
internal sealed record Newer(string Version, string Own)
{
    /// This copy can put it in its own place; else the download page is offered.
    public bool Installs { get; init; } = true;
    public int? Percent { get; init; }
    /// Downloaded, and only waiting for a switch or a sign-in to be done.
    public bool Waits { get; init; }
    /// Why the last try did not work, or why this copy cannot try.
    public string Says { get; init; } = "";
}

/// The settings as they are.
internal sealed record SettingsNow
{
    public bool Auto { get; init; }
    /// The person has once said yes to it; it is asked before the first time.
    public bool AutoAccepted { get; init; }
    /// The CLIs it covers, in their order.
    public IReadOnlyList<string> Order { get; init; } = [ProviderSwitch.Claude, .. ProviderCli.All];
    /// Seconds.
    public int Delay { get; init; }
    public bool Codex { get; init; }
    public bool Remote { get; init; }
    public bool Prime { get; init; }
    public bool Browser { get; init; }
    /// Those installed here, and the one in use.
    public IReadOnlyList<(string Id, string Name)> Browsers { get; init; } = [];
    public string Which { get; init; } = "";
    public bool Close { get; init; }
    public bool Folders { get; init; }
    public bool Agents { get; init; }
    public bool Tabs { get; init; }
    public bool Turns { get; init; }
    public bool Alerts { get; init; }
    public bool Start { get; init; }
    public bool Updates { get; init; }
    public Newer? Newer { get; init; }
    public IReadOnlyList<Computer> Computers { get; init; } = [];
    /// What the SSH settings name.
    public IReadOnlyList<string> Hosts { get; init; } = [];
}

/// Every setting, a bar each, in the place of the computers and windows. Each acts at once: it changes here first, and goes back when
/// it turns out that it could not be done.
internal sealed class SettingsList
{
    /// Each setting's name, as the panel, the tray menu and the guide call it (macOS uses the same words where it has the setting).
    public static class Names
    {
        public const string Auto = "Auto-switch near a limit", Codex = "Move open Codex windows too", Remote = "Reconnect Remote Control after a switch",
            Prime = "Start each 5-hour limit right away", Browser = "Switch the browser too", Close = "Close the old account's windows", Folders = "Give folders their own account",
            Agents = "Show what every agent runs", Tabs = "Label terminal tabs", Turns = "Run heavy tests in turn", Computers = "Run tests on other computers",
            Alerts = "Alert me about limits", Updates = "Tell me about new versions", Start = "Start with Windows";
    }

    public readonly Sheet Sheet = new();
    public readonly Scroller View;
    /// A setting was given this value: "on", "off", or its own words.
    public event Action<string, string>? Changed;
    /// Another one that has Shiftbar too is connected in the main list.
    public event Action? Connect;
    /// "Update" on the line of a newer version.
    public event Action? Update;
    /// Adds or removes a computer by its SSH name, and gives back what went wrong.
    public Func<string, Task<string?>> Adding = _ => Task.FromResult<string?>(null), Removing = _ => Task.FromResult<string?>(null);

    const int MostHosts = 5; // a long SSH list stays out of the way; the box takes the rest
    SettingsNow _now = new();
    readonly HashSet<string> _open = [];
    /// The setting that waits for a yes; the computer that is about to go; what is going on with one, or went wrong.
    string _asks = "", _leaves = "", _says = "";
    bool _ssh, _busy;
    string? _reveal;

    public SettingsList()
    {
        View = new Scroller(Sheet) { Fades = true, Bare = true };
        Sheet.Pressed += Press;
        Sheet.Settled += () =>
        {
            // What has just unfolded is seen whole, as far as there is room.
            if (_reveal is not { } key || Sheet[key] is not { } bar) return;
            _reveal = null;
            var last = Sheet.Rows.SkipWhile(r => r != bar).TakeWhile(r => r == bar || r.Is.Kind != LineKind.Bar).Last();
            var top = Sheet.TopOf(key);
            View.ScrollIntoView(top, Math.Min(View.ActualHeight, Sheet.TopOf(last.Is.Key) + last.Height - top + 18));
        };
    }

    internal SettingsNow Now => _now;

    public void Show(SettingsNow now, bool animate = true) { _now = now; Lay(animate); }

    /// From the top, nothing unfolded.
    public void Reset()
    {
        _open.Clear();
        (_asks, _leaves, _ssh, _reveal) = ("", "", false, null);
        if (!_busy) _says = "";
        Lay(false);
        View.ResetScroll();
    }

    /// The bar of this one, with its question or what belongs to it.
    public void Reveal(string key, bool ask = false) { if (ask) _asks = key; else _open.Add(key); _reveal = key; Lay(); }

    void Lay(bool animate = true) => Sheet.Show(Lines(), animate, after: 14);

    /// Esc: what is typed or asked is given up; false: nothing is.
    public bool Leave()
    {
        if (!_ssh && _asks.Length == 0 && _leaves.Length == 0) return false;
        (_ssh, _asks, _leaves) = (false, "", "");
        Lay();
        return true;
    }

    // ---- What it shows ----

    static readonly int[] Delays = [0, 15, 30, 60, 300];
    static string Said(int seconds) => seconds == 0 ? "none" : seconds % 60 == 0 ? $"{seconds / 60} min" : $"{seconds} s";

    /// "Claude, then Codex, then Grok".
    internal static string InOrder(IEnumerable<string> clis) => string.Join(", then ", clis.Select(ProviderCli.Title));

    internal IReadOnlyList<Line> Lines()
    {
        var n = _now;
        List<Line> all = [];
        const double Group = 10;
        void Bar(string key, string name, string note, bool on, bool more = false, double before = 3)
        {
            var open = more && _open.Contains(key);
            if (all.Count > 0 && all[^1].Kind != LineKind.Bar) before += 5;
            all.Add(new(key, LineKind.Bar, name, note, "flip:" + key) { On = on, SideIcon = more ? open ? Ui.Up : Ui.Down : "", Side = more ? "fold:" + key : "", Before = before });
        }
        void Yes(string key, string note, bool open = false) { if (_asks == key || open) all.Add(new("yes" + key, LineKind.Ask, "", note, "") { Choices = [new("yes:" + key, "Turn on")], Before = 0 }); }
        void Sub(string key, string name, bool on, bool dim = false) => all.Add(new(key, LineKind.Sub, name, Do: "flip:" + key) { On = on, Before = 2, Dim = dim });

        if (n.Newer is { } v)
        {
            all.Add(new("newer", LineKind.Ask, v.Percent == null ? $"Shiftbar {v.Version} is out" : $"Updating to Shiftbar {v.Version}",
                v.Percent is { } done ? done < 100 ? $"downloading, {done}%" : v.Waits ? "waits until your switch or sign-in is done" : "starting it…" : $"you have {v.Own}")
            { Choices = v.Percent == null ? [new("update", v.Installs ? "Update" : "Download page")] : [] });
            if (v.Says.Length > 0 && v.Percent == null) all.Add(new("newersays", LineKind.Ask, "", v.Says) { Tall = 24, Before = 0 });
        }

        Bar("auto", Names.Auto, InOrder(n.Order), n.Auto, true, before: n.Newer != null ? Group : 3);
        Yes("auto", "Moves only between your own accounts. Keep to each provider's terms.", open: n.Auto && !n.AutoAccepted); // on since it was Claude's alone: the others wait for a yes
        if (_open.Contains("auto"))
        {
            all.Add(new("order", LineKind.Choices, "Order")
            {
                Order = "order:", Before = 4, Dim = !n.Auto,
                Choices = [.. n.Order.Select(c => new Choice("cli:" + c, ProviderCli.Title(c), true)), .. ProviderSwitch.Order(null).Except(n.Order).Select(c => new Choice("cli:" + c, ProviderCli.Title(c)))],
            });
            all.Add(new("delay", LineKind.Choices, "Longest wait") { Dim = !n.Auto, Choices = [.. Delays.Append(n.Delay).Distinct().Order().Select(d => new Choice($"delay:{d}", Said(d), d == n.Delay))], Before = 4 });
            Sub("codex", Names.Codex, n.Codex);
            Sub("remote", Names.Remote, n.Remote);
        }
        Bar("prime", Names.Prime, "so the next reset comes sooner", n.Prime);
        Bar("browser", Names.Browser, n.Browsers.Count > 0 ? "opens each account's own profile" : "needs Chrome, Edge or Brave", n.Browser && n.Browsers.Count > 0, n.Browsers.Count > 0);
        if (n.Browsers.Count > 0 && _open.Contains("browser"))
        {
            all.Add(new("which", LineKind.Choices, "Browser") { Dim = !n.Browser, Choices = [.. n.Browsers.Select(b => new Choice("which:" + b.Id, b.Name, b.Id == n.Which))], Before = 4 });
            Sub("close", Names.Close, n.Close, dim: !n.Browser);
        }
        Bar("folders", Names.Folders, "choose folders under each account", n.Folders);

        Bar("agents", Names.Agents, "stays on this computer", n.Agents, before: Group);
        Bar("tabs", Names.Tabs, "b1, c2, as in this panel", n.Tabs);
        Bar("turns", Names.Turns, "so agents don't slow this computer", n.Turns);
        Yes("turns", "Adds a short note to each CLI's own instructions file. Off takes it out again.");
        var others = _open.Contains("computers");
        all.Add(new("computers", LineKind.Bar, Names.Computers, n.Computers.Count switch { 0 => "none connected", 1 => $"{n.Computers[0].Name} connected", var k => $"{k} connected" }, "fold:computers")
            { Icon = "\uE7F4", SideIcon = others ? Ui.Up : Ui.Down, Side = "fold:computers" });
        if (others)
        {
            foreach (var c in n.Computers)
                all.Add(_leaves == c.Host
                    ? new("leave" + c.Host, LineKind.Ask, $"Disconnect {c.Name}?", "Tests no longer run on it.") { Loud = true, Choices = [new("gone:" + c.Host, "Disconnect"), new("stay", "Keep")] }
                    : new("pc" + c.Host, LineKind.Sub, c.Name, c.Cores > 0 ? $"{c.Cores} cores" : "") { Icon = "\uE7F4", SideIcon = Ui.Close, Side = "leave:" + c.Host, Before = 2 });
            all.Add(new("connect", LineKind.Sub, "Connect a computer", Do: "connect") { Icon = Ui.Add, Before = 2 });
            if (!_ssh) all.Add(new("ssh", LineKind.Sub, "Connect over SSH", Do: "ssh") { Icon = Ui.Add, Before = 2 });
            else
            {
                all.Add(new("host", LineKind.Field, "", "name or user@address") { Icon = Ui.Add, Tall = 38, Choices = [new("add:", "Connect")] });
                foreach (var h in n.Hosts.Except(n.Computers.Select(c => c.Host)).Take(MostHosts)) all.Add(new("h" + h, LineKind.Sub, h, "from your SSH settings", "add:" + h) { Icon = Ui.Add, Before = 2 });
            }
            if (_says.Length > 0) all.Add(new("says", LineKind.Ask, "", _says) { Tall = 36, Before = 0 });
        }

        Bar("alerts", Names.Alerts, $"at {Palette.WarnPct:0}%, when one is reached, when it resets", n.Alerts, before: Group);
        Bar("updates", Names.Updates, "asks GitHub once a day", n.Updates);
        Bar("start", Names.Start, "opens in the tray when you sign in", n.Start);
        return all;
    }

    // ---- What a click does ----

    void Press(string what)
    {
        var (verb, on) = what.IndexOf(':') is > 0 and var at ? (what[..at], what[(at + 1)..]) : (what, "");
        switch (verb)
        {
            case "flip" when on == "browser" && _now.Browsers.Count == 0: return;
            case "flip":
                var to = !IsOn(on);
                // What is written elsewhere, or needs the person's word, asks first; a second click takes the question back.
                if (to && (on == "turns" || on == "auto" && !_now.AutoAccepted)) { if (_asks == on) { _asks = ""; Lay(); } else Reveal(on, ask: true); return; }
                if (_asks == on) _asks = "";
                Set(on, to ? "on" : "off");
                return;
            case "yes": _asks = ""; Set(on, "on"); return;
            case "fold": if (_open.Remove(on)) { if (on == "computers") (_ssh, _leaves) = (false, ""); Lay(); } else Reveal(on); return;
            case "cli":
                var order = _now.Order.Contains(on) ? _now.Order.Where(c => c != on).ToList() : [.. _now.Order, on];
                if (order.Count > 0) Set("order", ProviderSwitch.Text(order)); // none would mean all of them again
                return;
            case "order" or "delay" or "which": Set(verb, on); return;
            case "connect": Connect?.Invoke(); return;
            case "update": Update?.Invoke(); return;
            case "ssh": _ssh = true; Reveal("computers"); Sheet.Type("host"); return;
            case "leave": _leaves = on; Lay(); return;
            case "stay": _leaves = ""; Lay(); return;
            case "gone": _ = Do($"Disconnecting {_now.Computers.FirstOrDefault(c => c.Host == on)?.Name ?? on}…", () => Removing(on)); return;
            case "add" when on.Length > 0: _ = Do($"Connecting to {on}…", () => Adding(on)); return;
        }
    }

    internal async Task Do(string doing, Func<Task<string?>> what)
    {
        if (_busy) return;
        (_busy, _says, _leaves) = (true, doing, "");
        Lay();
        try { _says = await what() ?? ""; }
        finally { _busy = false; }
        if (_says.Length == 0) _ssh = false;
        Lay();
    }

    bool IsOn(string key) => key switch
    {
        "auto" => _now.Auto, "codex" => _now.Codex, "remote" => _now.Remote, "prime" => _now.Prime, "browser" => _now.Browser, "close" => _now.Close, "folders" => _now.Folders,
        "agents" => _now.Agents, "tabs" => _now.Tabs, "turns" => _now.Turns, "alerts" => _now.Alerts, "updates" => _now.Updates, "start" => _now.Start, _ => false,
    };

    void Set(string key, string value)
    {
        var on = value == "on";
        _now = key switch
        {
            "auto" => _now with { Auto = on, AutoAccepted = _now.AutoAccepted || on }, "order" => _now with { Order = ProviderSwitch.Order(value) }, "delay" => _now with { Delay = int.Parse(value) },
            "codex" => _now with { Codex = on }, "remote" => _now with { Remote = on }, "prime" => _now with { Prime = on }, "browser" => _now with { Browser = on }, "which" => _now with { Which = value },
            "close" => _now with { Close = on }, "folders" => _now with { Folders = on }, "agents" => _now with { Agents = on }, "tabs" => _now with { Tabs = on }, "turns" => _now with { Turns = on },
            "alerts" => _now with { Alerts = on }, "updates" => _now with { Updates = on }, "start" => _now with { Start = on }, _ => _now,
        };
        Lay();
        Changed?.Invoke(key, value);
    }
}
