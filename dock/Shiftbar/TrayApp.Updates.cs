using System.Diagnostics;
using System.Windows.Forms;

namespace Shiftbar;

/// A newer version: asked for once a day, told in the panel and the menu, put in place on a click (Updates.cs).
public sealed partial class TrayApp
{
    const int FirstAskMs = 60_000, AskMs = 24 * 60 * 60 * 1000;
    readonly System.Windows.Forms.Timer _daily = new() { Interval = FirstAskMs };
    readonly Updates _updates = new(DockSettings.Dir, typeof(TrayApp).Assembly.GetName().Version!, mac: false);
    /// The folder this copy runs from, read before anything in it is renamed.
    readonly string _program = Path.GetDirectoryName(Environment.ProcessPath)!;
    bool _swept;
    /// Why this copy cannot update itself; looked at when a version is learned of, and again at the click.
    string? _cannot;
    int? _percent; // an update is under way
    string _updateSays = "";

    void WatchForUpdates(bool now = false)
    {
        if (!now) _daily.Tick += (_, _) => _ = AskForUpdateAsync();
        _daily.Stop();
        _daily.Interval = FirstAskMs;
        _daily.Start();
        if (now && _settings.CheckForUpdates) _ = AskForUpdateAsync();
        else if (now) MarkUpdate();
    }

    async Task AskForUpdateAsync()
    {
        _daily.Interval = AskMs;
        // Not in the first minute: an update that has just restarted may still need what it replaced.
        if (!_swept)
        {
            _swept = true;
            await Task.Run(() => _updates.Sweep(_program));
        }
        if (!_settings.CheckForUpdates) return;
        var found = await _updates.CheckAsync();
        if (found != null) _cannot = Updates.CannotInstall(_program, mac: false);
        MarkUpdate();
        if (found == null || !_settings.CheckForUpdates || _settings.UpdateTold == found.Name) return;
        _settings.UpdateTold = found.Name;
        _settings.Save();
        Notify($"Shiftbar {found.Name} is out", "It is at the top of Shiftbar's settings.", action: ("Show", ShowSettings));
    }

    /// Off: it is not told either, though it was learned before.
    Release? Offered => _settings.CheckForUpdates || _percent != null ? _updates.Found : null;

    Fly.Newer? NewerNow() => Offered is { } r ? new(r.Name, _updates.Own) { Installs = _cannot == null, Percent = _percent, Says = _cannot ?? _updateSays } : null;

    void MarkUpdate()
    {
        _dash.Newer = Offered != null;
        ReshowSettings();
    }

    void AddUpdateItem()
    {
        if (Offered is not { } r) return;
        _menu.Items.Add(_percent != null
            ? new ToolStripMenuItem($"Updating to Shiftbar {r.Name}…") { Enabled = false }
            : new ToolStripMenuItem($"Shiftbar {r.Name} is out · " + (_cannot == null ? "Update" : "Download page"), null,
                (_, _) => { ShowSettings(); _ = UpdateAsync(); }));
    }

    async Task UpdateAsync()
    {
        if (_percent != null || _updates.Found is not { } release) return;
        if ((_cannot = Updates.CannotInstall(_program, mac: false)) != null)
        {
            MarkUpdate();
            try { using var _ = Process.Start(new ProcessStartInfo(Updates.Page) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception e) { Program.Log(e); }
            return;
        }
        (_percent, _updateSays) = (0, "");
        MarkUpdate();
        Action? undo = null; // once the files are swapped
        try
        {
            var staged = await _updates.FetchAsync(release, _program, new Progress<int>(p => { if (_percent != null) { _percent = p; ReshowSettings(); } }));
            await Task.Run(() => TryEngine(Path.Combine(staged.Folder, "engine", "cswap.exe")));
            // Not in the middle of a switch.
            while (_engineSwitches > 0 || _priming || _movePass.CurrentCount == 0) await Task.Delay(500);
            _percent = 100;
            ReshowSettings();
            _timer.Stop();
            _watch.Stop();
            undo = Updates.Swap(staged);
            if (await Program.Relaunch(Path.Combine(_program, "shiftbar.exe")))
            {
                ExitThread();
                return;
            }
            _updateSays = "The new version did not start, so this one is back.";
        }
        catch (UpdateException e) { _updateSays = e.Message; }
        catch (Exception e) // whatever it was, the person is not left with a line that says it is still going
        {
            Program.Log(e);
            _updateSays = "The update did not work, so nothing was changed.";
        }
        undo?.Invoke();
        _percent = null;
        _timer.Start();
        _watch.Start();
        MarkUpdate();
    }

    /// The new engine runs on this computer (a blocked or broken one would not), before anything is replaced.
    static void TryEngine(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p != null && p.WaitForExit(30_000) && p.ExitCode == 0) return;
        }
        catch (System.ComponentModel.Win32Exception e) { Program.Log(e); }
        throw new UpdateException("The new version does not run on this computer, so nothing was changed.");
    }
}
