using System.Windows.Forms;
using Shiftbar.Runs;

namespace Shiftbar;

/// What every agent is running, kept up to date for the flyout.
public sealed partial class TrayApp
{
    RunsWatch? _runs;
    TabTags? _tabs;

    /// Starts or stops the watch to match the setting.
    void WatchAgents()
    {
        if (!_settings.ShowAgents)
        {
            _runs?.Dispose();
            _runs = null;
            _dash.ShowAgents(null);
            Tag(null);
            return;
        }
        if (_runs != null) return;
        // The other computers tell how busy they are only when there are any.
        IEnumerable<IReadOnlyList<string>> feeds = _settings.RunFeeds;
        if (Turns.HasComputers(Turns.Folder(StoreSecurity.UserProfile))) feeds = feeds.Append([_engine.Exe, .. Engine.PrefixArgs, "machines", "watch"]);
        RunsWatch? mine = null;
        mine = _runs = new(LiveWithStops, view =>
        {
            try { _ui.Post(_ => { if (_runs == mine) Show(view); }, null); }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { } // exiting
        }, feeds, Program.Log) { Looking = _dash.Visible };
        _runs.Start();
    }

    string? _fault;

    /// Comes by itself every second or so: a fault in one is for the log, once, and never a box in the person's way. The next one draws it all again.
    void Show(RunsView view)
    {
        try { _dash.ShowAgents(view); Tag(view); }
        catch (Exception e)
        {
            if (_fault != (_fault = e.ToString())) Program.Log(e);
        }
    }

    /// Only by the tray that has the person's own data: another one would write over it.
    void Tag(RunsView? view)
    {
        if (view != null && _settings.TabTags && DockSettings.Env("DATA") is not { Length: > 0 } && Environment.ProcessPath is { } exe)
            (_tabs ??= new(exe)).Update(view.Windows.Select(w => w.Window));
        else { _tabs?.Dispose(); _tabs = null; }
    }

    /// The Claude windows as they are this moment, with the stops the last refresh found laid over those still stopped.
    IReadOnlyList<LiveSession> LiveWithStops()
    {
        var known = _sessions;
        var live = ResumeStopped.LiveSessions(ResumeStopped.ConfigDirs(_snap?.ActiveAccountNumber));
        return [.. live.Select(l => l.Status is not "busy" && known.FirstOrDefault(k => k.Pid == l.Pid && k.SessionId == l.SessionId) is { Stop: not null } k
            ? l with { Stop = k.Stop, ContinueOn = k.ContinueOn, ContinueIn = k.ContinueIn } : l)];
    }

    /// The settings' list of other computers: read anew, and each click done at once.
    void Bind(Fly.ComputerList list)
    {
        async Task Read()
        {
            try { var (mine, found) = await _engine.ComputersAsync(); list.Show(mine, found); }
            catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or OperationCanceledException) { Program.Log(e); }
        }
        async Task<string?> Do(Func<Task<string?>> what)
        {
            string? said;
            try { said = await what(); }
            catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception or OperationCanceledException) { return e.Message; }
            _runs?.Dispose();
            _runs = null;
            WatchAgents();
            await Read();
            return said;
        }
        list.Reading = Read;
        list.Adding = host => Do(async () => { await _engine.AddComputerAsync(host); return null; });
        list.Removing = host => Do(() => _engine.RemoveComputerAsync(host));
    }

    /// Changes the CLIs' instructions files, so it says which and asks before the first change.
    async Task SetTakeTurnsAsync(bool on)
    {
        if (on && MessageBox.Show(
                "Shiftbar adds a short part to the instructions file of each CLI installed here (CLAUDE.md, AGENTS.md or GEMINI.md in its folder). It tells the agent to run tests, " +
                "builds and other heavy commands through Shiftbar, where they wait for each other and share the processor.\n\n" +
                "The rest of each file stays as it is, and switching this off takes the part out again. Sessions started from now on follow it.",
                "Shiftbar — " + Fly.SettingsPanel.Names.TakeTurns, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        try
        {
            var (files, left) = await _engine.TakeTurnsAsync(on);
            _settings.TakeTurns = on;
            _settings.Save();
            if (on && files.Count > 0) Notify("Your agents take turns now", "Changed: " + string.Join(", ", files.Select(Path.GetFileName)) + ". New sessions follow it.");
            if (left.Count > 0) Notify("Some instructions were left alone", string.Join("\n", left), ToolTipIcon.Warning);
            else if (on && files.Count == 0) Notify("Your agents take turns now", "Every CLI installed here is already told, or none is installed yet: one you add later is told when Shiftbar starts.");
        }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception) { Error("Could not change the agents' instructions", e); }
    }

    /// The instructions name this copy of the engine by its full path, and a CLI may have been installed since: put right at each start.
    void KeepTakingTurns()
    {
        if (!_settings.TakeTurns) return;
        _ = Task.Run(async () =>
        {
            try { await _engine.TakeTurnsAsync(true); }
            catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception) { Program.Log(e); }
        });
    }

    void ShowAgentWindow(AgentWindow w) => _ = Task.Run(() =>
    {
        try { TerminalTabs.Show(w, new WindowsProcs()); }
        catch (Exception e) { Program.Log(e); }
    });
}
