using System.Diagnostics;
using System.Windows.Forms;

namespace Shiftbar;

/// A newer version: asked for once a day, told in the panel and the menu, put in place on a click (Updates.cs).
public sealed partial class TrayApp
{
    const int FirstAskMs = 10_000, AskMs = 24 * 60 * 60 * 1000;
    readonly System.Windows.Forms.Timer _daily = new() { Interval = FirstAskMs };
    Updates? _asker;
    Updates _updates => _asker ??= new(DockSettings.Dir, typeof(TrayApp).Assembly.GetName().Version!, mac: false, () => _settings.CheckForUpdates || _percent != null);
    /// The folder this copy runs from.
    readonly string _program = Path.GetDirectoryName(Environment.ProcessPath)!;
    /// Why this copy cannot update itself; looked at when a version is learned of, and again at the click.
    string? _cannot;
    int? _percent; // an update is under way
    bool _waits; // for what must not be cut short
    string _updateSays = "";
    /// The new version, ready to take this one's place: Program does it once this tray is gone.
    internal Staged? Next { get; private set; }
    /// The lock on the program's files, held from then until it is done.
    internal IDisposable? Files { get; private set; }

    void WatchForUpdates(bool now = false)
    {
        if (!now)
        {
            _daily.Tick += (_, _) => _ = AskForUpdateAsync();
            if (Handover.Said() is { } said) Notify("Shiftbar was not updated", _updateSays = said, ToolTipIcon.Warning);
        }
        _daily.Stop();
        _daily.Interval = FirstAskMs;
        _daily.Start();
        if (now && _settings.CheckForUpdates) _ = AskForUpdateAsync(); // the next one a day later
        else if (now) MarkUpdate();
    }

    async Task AskForUpdateAsync()
    {
        _daily.Interval = AskMs;
        if (_percent != null) return;
        var found = await _updates.CheckAsync();
        if (found != null) _cannot = Updates.CannotInstall(_program, mac: false);
        MarkUpdate();
        if (found == null || _settings.UpdateTold == found.Name) return;
        _settings.UpdateTold = found.Name;
        _settings.Save();
        Notify($"Shiftbar {found.Name} is out", "It is at the top of Shiftbar's settings.", action: ("Show", ShowSettings));
    }

    Fly.Newer? NewerNow() => _updates.Found is { } r ? new(r.Name, _updates.Own) { Installs = _cannot == null, Percent = _percent, Waits = _waits, Says = _cannot ?? _updateSays } : null;

    void MarkUpdate()
    {
        _dash.Newer = _updates.Found != null;
        ReshowSettings();
    }

    void AddUpdateItem()
    {
        if (_updates.Found is not { } r) return;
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
        try
        {
            var staged = await _updates.FetchAsync(release, _program, new Progress<int>(p => { if (_percent != null) { _percent = p; ReshowSettings(); } }));
            await Task.Run(() => TryEngine(Path.Combine(staged.Folder, "engine", "cswap.exe")));
            _percent = 100;
            ReshowSettings();
            // Not in the middle of a switch, a sign-in or a line on its way into a window. Shiftbar goes on as ever meanwhile.
            for (var n = 0; _engineSwitches > 0 || _priming || _movePass.CurrentCount == 0 || Underway.Any; n++)
            {
                if (n == 10) { _waits = true; ReshowSettings(); } // a look at the limits is over sooner
                await Task.Delay(200);
            }
            Files = Install.Alone(Places.Real, TimeSpan.Zero) ?? throw new UpdateException(Install.Busy);
            Next = staged;
            Exit("an update takes over");
            return;
        }
        catch (UpdateException e) { _updateSays = e.Message; }
        catch (Exception e) // whatever it was, the person is not left with a line that says it is still going
        {
            Program.Log(e);
            _updateSays = "The update did not work, so nothing was changed.";
        }
        (_percent, _waits) = (null, false);
        MarkUpdate();
    }

    /// The new engine runs on this computer (a blocked or broken one would not), before anything is replaced.
    static void TryEngine(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p != null && p.WaitForExit(30_000) && p.ExitCode == 0) return;
            if (p is { HasExited: false }) p.Kill();
        }
        catch (System.ComponentModel.Win32Exception e) { Program.Log(e); }
        throw new UpdateException("The new version does not run on this computer, so nothing was changed.");
    }
}
