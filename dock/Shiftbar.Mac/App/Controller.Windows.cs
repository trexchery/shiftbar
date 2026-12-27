namespace Shiftbar.Mac;

/// The Claude Code windows: Continue, the pin that keeps one on its account, Reconnect, and what a right click offers. The words
/// are those of the Windows app.
internal sealed partial class Controller
{
    IReadOnlyList<ClaudeWindow> _windows = [];
    bool _looking, _lookAgain, _seen;
    string _moved = "";

    ClaudeWindow? WindowOf(PanelWindow w) => w.Cli == "claude" ? _windows.FirstOrDefault(x => x.Pid == w.Pid && x.Session == w.Session) : null;
    ClaudeWindow? WindowOf(string session) => _windows.FirstOrDefault(x => x.Session == session);

    /// A window came, went, started or stopped: what can be done with them may be something else.
    void WindowsMoved()
    {
        var now = string.Join('|', (_agents?.Windows ?? []).Where(w => w.Cli == "claude").Select(w => $"{w.Pid} {w.Session} {w.Status} {w.Stopped != null}"));
        if (now == _moved) return;
        _moved = now;
        if (_front.PanelVisible) LookAtWindows();
    }

    /// Only an open panel asks.
    void LookAtWindows()
    {
        if (_looking) { _lookAgain = true; return; }
        Track(LookNow());
    }

    async Task LookNow()
    {
        _looking = true;
        try
        {
            do
            {
                _lookAgain = false;
                var windows = await _backend.Windows();
                if (windows.SequenceEqual(_windows)) continue;
                _windows = windows;
                if (_front.PanelVisible) _front.PanelRefresh();
            }
            while (_lookAgain);
        }
        catch (Exception e) { Program.Log(e); }
        finally { _looking = false; }
    }

    /// What it does is told as a notice: a new window opens elsewhere, or this one goes on by itself.
    async Task Window(Func<Task<(string Title, string Text)?>> act)
    {
        try { if (await act() is { } said) _front.Notify("Shiftbar", said.Title, said.Text); }
        catch (Exception e) when (Expected(e)) { _front.Notify("Shiftbar", "Could not continue the session", Engine.Redact(e.Message)); }
        catch (Exception e)
        {
            Program.Log(e);
            _front.Alert(Failed);
        }
        LookAtWindows();
    }

    Account? AccountOf(int? number) => number is { } n ? _status?.Accounts?.Accounts.FirstOrDefault(a => a.Number == n) : null;

    Task Continue(string session, int? offered) => Window(async () =>
    {
        var folder = WindowOf(session)?.Folder ?? "This window";
        var said = await _backend.Continue(session, offered);
        var name = AccountOf(said.Account)?.ShortName ?? "another account";
        return said.Result switch
        {
            "started" => ("", $"{folder} continues on {name}. Close the stopped window when you like."),
            "in-place" => ("", $"The default login is now on {name}: type continue in the {folder} window to carry on."),
            "changed" => ("", $"{name} now has the most room for {folder}. Click Continue again to carry on there."),
            "no-room" => ("No account with room", $"{folder} cannot continue anywhere yet."),
            "gone" => ("", $"{folder} is no longer stopped at its limit: nothing to continue."),
            _ => null, // one window per stop; or it went to another CLI, which said so itself
        };
    });

    Task Keep(string session) => Window(async () =>
    {
        var folder = WindowOf(session)?.Folder ?? "This window";
        return await _backend.Keep(session) switch
        {
            { Cannot: "terminal" } => ("", $"Shiftbar cannot type into the terminal of {folder}, so it will not move that window by itself."),
            { Cannot: "not-allowed" } => ("Shiftbar may not control your terminal", "Allow it in System Settings, Privacy & Security, Automation. Until then nothing is typed into its windows."),
            _ => null,
        };
    });

    Task Reconnect(string session) => Window(async () =>
    {
        var folder = WindowOf(session)?.Folder ?? "This window";
        return await _backend.Reconnect(session) switch
        {
            "connected" => ("", $"{folder}: Remote Control is connected."),
            "sent" or "not-owed" => null,
            var why => ("", $"{folder}: could not type /remote-control ({why}). Type it in that window."),
        };
    });

    /// A click right on a Claude Code window.
    IReadOnlyList<Entry?> WindowMenu(PanelWindow w)
    {
        if (WindowOf(w) is not { } its) return [];
        List<Entry?> all = [];
        if (w.Folder is { Length: > 0 } folder) all.Add(new("New terminal in this folder", () => TerminalLike(its, folder)));
        all.Add(new(its.StaysOn != null ? "Let it switch again" : "Keep on this account", () => Track(Keep(its.Session))));
        return all;
    }

    /// As the account the window runs on; of one on the default login, that login's.
    void TerminalLike(ClaudeWindow w, string folder) => Guard(() =>
    {
        if (!Directory.Exists(folder)) throw new EngineException($"{folder} is not there any more.");
        Terminal(EngineCommand(Launch.Run(AccountOf(w.Account)?.Number, _status?.Config.PreserveRemoteControl ?? true)), folder);
    });
}
