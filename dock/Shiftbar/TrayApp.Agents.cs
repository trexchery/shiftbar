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

    void ShowAgentWindow(AgentWindow w) => _ = Task.Run(() =>
    {
        try { TerminalTabs.Show(w, new WindowsProcs()); }
        catch (Exception e) { Program.Log(e); }
    });
}
