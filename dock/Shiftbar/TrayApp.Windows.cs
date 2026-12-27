using System.Windows.Forms;

namespace Shiftbar;

/// The tray's side of what is typed into windows: reconnecting Remote Control after a switch (`RcPass`), carrying on after a
/// limit (`CarryOnPass`) and reopening a window kept on its account (`KeptPass`). All three are driven from the watch poll.
public sealed partial class TrayApp
{
    readonly KeptWindows _kept = new(Path.Combine(DockSettings.Dir, "kept-windows.json")) { Failed = Program.Log }; // made at once: also read off the UI thread
    RcPass? _rcPass;
    CarryOnPass? _carryPass;
    KeptPass? _keptPass;

    static string CarriedPath => Path.Combine(DockSettings.Dir, "carried-on.json");

    void Say(string title, string text, bool warning) => Notify(title, text, warning ? ToolTipIcon.Warning : ToolTipIcon.None);

    RcPass Rc => _rcPass ??= new()
    {
        Reconnect = () => _settings.ReconnectRemoteControl,
        Kept = Kept,
        Waits = e => RemoteControl.Ready(ResumeStopped.DefaultDir, e.Pid, e.SessionId, manual: false, anyTurn: true),
        Nudge = (e, manual) => ConsoleNudge.RunAsync(Environment.ProcessPath!, e.Pid, e.SessionId, manual),
        Dropped = RcDropped,
        Log = Program.Log,
        Failed = Program.Log,
        // A fresh name for each terminal tab, from its latest prompts. Nothing waits for it: the reconnect is the bare command.
        Queued = (found, account) => { foreach (var e in found) _ = SessionTitles.RefreshAsync(_engine, account, e.SessionId, e.Transcript); },
    };

    void RcObserve(int? active)
    {
        if (OperatingSystem.IsWindows()) Rc.Observe(active);
    }

    Task RcTickAsync() => Rc.TickAsync();

    void RcDropped(RcReconnect.Entry e, bool left) =>
        Notify($"{e.Folder}: Remote Control dropped after the switch",
            left ? "Its input box did not read as expected after typing, so Enter was not pressed. Check that window."
                : "Type /remote-control in that window, or reconnect it from here.",
            ToolTipIcon.Warning, left ? null : ("Reconnect Remote Control", () => _ = RcManualAsync(e)));

    /// The toast's button: the same helper, without waiting for the user to be away (they just clicked).
    async Task RcManualAsync(RcReconnect.Entry e)
    {
        try
        {
            var (why, connected) = await Rc.AskedAsync(e);
            if (connected) Notify("", $"{e.Folder}: Remote Control is connected.", ToolTipIcon.None);
            else if (why != null) Notify("", $"{e.Folder}: could not type /remote-control ({why}). Type it in that window.", ToolTipIcon.Warning);
        }
        catch (Exception ex) { Program.Log(ex); }
    }

    Task CarryOnTickAsync()
    {
        if (!OperatingSystem.IsWindows() || _limits.Switching) return Task.CompletedTask;
        _carryPass ??= new(CarriedPath)
        {
            AutoSwitch = () => _settings.AutoSwitch,
            Snap = () => _snap,
            Rc = Rc,
            Moving = (s, accounts) => _kept.Move(s, accounts) != null,
            Resumed = () => _resumed,
            Line = _line.For,
            RefusedUntil = _limits.RefusedUntil,
            ScopedRefusedUntil = _limits.ScopedRefusedUntil,
            Waits = s => ResumeStopped.Orphaned(s.Pid) ? "terminal closed" : RemoteControl.Ready(s.ConfigDir, s.Pid, s.SessionId, manual: false),
            Nudge = s => ConsoleNudge.RunAsync(Environment.ProcessPath!, s.Pid, s.SessionId, manual: false, carryOn: true),
            Notify = Say,
            Log = Program.Log,
            Failed = Program.Log,
        };
        return _carryPass.TickAsync();
    }

    KeptPass Keeping => _keptPass ??= new()
    {
        Windows = _kept,
        Snap = () => _snap,
        Move = MoveAsync,
        Open = (title, cwd, args) => _engine.LaunchConsole(title, cwd, args),
        Notify = Say,
        Log = Program.Log,
        Failed = Program.Log,
    };

    Task KeepTickAsync() => !OperatingSystem.IsWindows() || _limits.Switching ? Task.CompletedTask : Keeping.TickAsync();

    /// The pin was clicked: the window stays on the account it runs on now, or follows the default login again.
    void ToggleKept(LiveSession s)
    {
        if (_snap is not { } snap) return;
        _kept.Toggle(s, snap.Accounts);
        Keeping.Again(s.SessionId);
        _dash.RefreshAgents();
    }

    /// Whether `s` is to be left alone by what follows a switch: its reconnect, its "carry on", its Continue elsewhere.
    bool Kept(LiveSession s) => _snap is { } snap && _kept.StaysOn(s, snap.Accounts) != null;

    /// Ends the window's claude with `/exit` and starts it again at its shell's prompt on `to`, the conversation resumed there.
    async Task<(string Result, HandOverPlan? Plan, string? Title)> MoveAsync(LiveSession s, Account to, Snapshot snap) => await Task.Run(async () =>
    {
        var (wait, plan, title) = KeptWindows.PlanMove(s, to, snap.Accounts, _engine.Exe, _settings.PreserveRemoteControl, pid => KeptWindows.Options(ResumeStopped.ArgumentsOf(pid)), at => _limitWatch.Remember(at));
        return wait != null ? (wait, null, null)
            : (await ConsoleNudge.HandOverAsync(Environment.ProcessPath!, s.Pid, s.SessionId, plan!, manual: true), plan, title);
    });
}
