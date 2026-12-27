namespace Shiftbar.Mac;

/// What joins the panel, the menu bar item and the backend (`MenuExtension` in app.py and the shell in menubar.py). All of it runs
/// on the main thread; an `await` on the backend comes back there. This is the frame of it: the account list, the panel and the
/// smoke test. What a click asks beyond that, and the whole menu, are still to be ported (docs/mac-native.md).
internal sealed class Controller
{
    const string Icon = "\u21C4";
    readonly BackendLink _backend;
    readonly StatusItem _item;
    readonly MacPanel _panel;
    readonly bool _smoke;
    readonly double _since = Clock.Steady();
    BackendStatus? _status;
    PanelBrowser? _browser;
    PanelView? _agents;
    PanelSetup? _setup;
    bool _stopped, _refreshing, _again;
    double _refreshed = double.NegativeInfinity;

    internal MacPanel Panel_ => _panel;

    public Controller(ILayout layout, bool smoke)
    {
        _smoke = smoke;
        _backend = new(Heard, NS.OnMain);
        _item = new(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "shiftbar.png"))) { Title = Icon };
        _panel = new(layout, State, Act);
        _panel.Attach(_item.Id, _item.OpenMenu);
        ShowMenu();
        _ = new NS.Timer(1, true, Tick);
    }

    public void Start()
    {
        _backend.Start();
    }

    void ShowMenu() => _item.Show([new("Settings\u2026", _panel.Settings), null, new("Quit", Quit)]);

    public void Quit()
    {
        _panel.Close();
        _backend.Stop();
        ObjC.Do(ObjC.Do(ObjC.Class("NSApplication"), "sharedApplication"), "terminate:", 0);
    }

    PanelState State() => new()
    {
        Accounts = _status?.Panel ?? [], Headline = _stopped ? "Paused: the backend stopped" : _status?.Headline ?? "", View = _agents, Setup = _setup,
        Order = _status?.Config.Arrangement, Config = _status == null ? new() : PanelConfig.Of(_status.Config, false), SwitchDelay = _status?.SwitchDelay, Browser = _browser,
    };

    void Tick()
    {
        if (_smoke && Clock.Steady() - _since > 20) Smoked(false);
        else if (Clock.Steady() - _refreshed > (_smoke ? 0.5 : 15)) Refresh();
    }

    async void Refresh()
    {
        if (_refreshing || _stopped)
        {
            _again = _refreshing;
            return;
        }
        (_refreshing, _again) = (true, false);
        try
        {
            _status = await _backend.Status();
            _browser = await _backend.Ask(c => c.BrowserInfo());
            _refreshed = Clock.Steady();
            if (_panel.Visible) _panel.Refresh();
            if (_smoke && _status is { SchemaVersion: 1, Accounts: not null }) Smoked(PanelOpens());
        }
        catch (Exception e) { Program.Log(e); }
        finally
        {
            _refreshing = false;
            if (_again) Refresh();
        }
    }

    void Heard(BackendEvent e)
    {
        switch (e)
        {
            case AgentsEvent a: _agents = a.View; break;
            case SetupEvent s:
                _setup = s.View;
                _panel.Held = s.View?.Now?.Holds == true;
                break;
            case NotifyEvent n when !_smoke: Dialogs.Notify("Shiftbar", n.Title, n.Body); break;
            case ReadyEvent:
                if (_panel.Visible) _ = _backend.Tell(c => c.Look(true));
                Refresh();
                break;
            case StoppedEvent:
                (_stopped, _agents, _setup) = (true, null, null);
                break;
            default: Refresh(); break;
        }
    }

    void Act(string what, object? about)
    {
        switch (what)
        {
            case "open":
                _ = _backend.Tell(c => { c.Look((bool)about!); if (!(bool)about!) c.Press("leave"); });
                break;
            case "setup": _ = _backend.Tell(c => c.Press((string)about!)); break;
            case "refresh": _ = _backend.Ask(c => c.RefreshAsync()); break;
            case "window" when about is PanelWindow w: Task.Run(() => Terminals.ShowAsync(w.Tty, w.Pid)); break;
            case "arranged" when about is Arrangement to: _ = _backend.Ask(c => c.SaveSettings([("arrangement", to)])); break;
        }
    }

    /// The smoke's look at the panel: it opens with this very snapshot, draws and closes.
    bool PanelOpens()
    {
        _panel.Open();
        var shown = _panel.Visible && _panel.Look_ is { Body: true, Foot: true };
        ObjC.Do(_panel.Window, "displayIfNeeded");
        _panel.Close();
        return shown && !_panel.Visible;
    }

    void Smoked(bool passed)
    {
        if (passed)
        {
            Console.WriteLine("Native menu bar, backend bridge and bundled credential engine: passed");
            Quit();
        }
        else
        {
            Console.Error.WriteLine("Native menu/backend smoke failed to obtain an account snapshot");
            _backend.Stop();
            Environment.Exit(1);
        }
    }
}
