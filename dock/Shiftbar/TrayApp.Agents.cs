using System.Windows.Forms;
using Shiftbar.Runs;

namespace Shiftbar;

/// What every agent is running, kept up to date for the flyout's agents column.
public sealed partial class TrayApp
{
    RunsWatch? _runs;

    /// Starts or stops the watch to match the setting.
    void WatchAgents()
    {
        if (!_settings.ShowAgents)
        {
            _runs?.Dispose();
            _runs = null;
            _dash.ShowAgents(null);
            return;
        }
        if (_runs != null) return;
        RunsWatch? mine = null;
        mine = _runs = new(LiveWithStops, view =>
        {
            try { _ui.Post(_ => { if (_runs == mine) _dash.ShowAgents(view); }, null); }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { } // exiting
        }, _settings.RunFeeds, Program.Log) { Looking = _dash.Visible };
        _runs.Start();
    }

    /// The Claude windows as they are this moment, with the stops the last refresh found laid over those still stopped.
    IReadOnlyList<LiveSession> LiveWithStops()
    {
        var known = _sessions;
        var live = ResumeStopped.LiveSessions(ResumeStopped.ConfigDirs(_snap?.ActiveAccountNumber));
        return [.. live.Select(l => l.Status is not "busy" && known.FirstOrDefault(k => k.Pid == l.Pid && k.SessionId == l.SessionId) is { Stop: not null } k
            ? l with { Stop = k.Stop, ContinueOn = k.ContinueOn, ContinueIn = k.ContinueIn } : l)];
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
            var files = await _engine.TakeTurnsAsync(on);
            _settings.TakeTurns = on;
            _settings.Save();
            if (on) Notify("Your agents take turns now", files.Count > 0 ? "Changed: " + string.Join(", ", files.Select(Path.GetFileName)) + ". New sessions follow it." : "Their instructions already said so.", ToolTipIcon.None);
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
