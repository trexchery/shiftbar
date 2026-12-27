using System.Diagnostics;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The menu bar item, the panel, the system's dialogs and other programs, as the app's decisions use them.
internal sealed class MacFront(ILayout layout, Action quitting) : IFront
{
    readonly StatusItem _item = new(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "shiftbar.png")));
    MacPanel _panel = null!;
#if PROOF
    internal MacPanel Shows => _panel;
    internal Func<IReadOnlyList<Entry?>> MenuNow = null!;
#endif

    public void Attach(Func<PanelState> state, Action<string, object?> act, Func<IReadOnlyList<Entry?>> menu)
    {
        _panel = new(layout, state, act);
#if PROOF
        MenuNow = menu;
#endif
        _panel.Attach(_item.Id, () => { _item.Show(menu()); _item.OpenMenu(); });
    }

    public void Title(string title) => _item.Title = title;
    public bool PanelVisible => _panel.Visible;
    public void PanelRefresh() => _panel.Refresh();
    public void PanelOpen()
    {
        if (_panel.Visible) Do(_panel.Window, "makeKeyAndOrderFront:", 0);
        else _panel.Open();
    }
    public async Task Placed()
    {
        for (var i = 0; i < 100 && !_panel.Hangs; i++) await Task.Delay(20); // macOS takes a moment
    }

    public void PanelPinned(PanelPin pin) => _panel.OpenPinned(pin);
    public void PanelSettings() => _panel.Settings();
    public bool PanelRefused(string about, string why) => _panel.Refused(about, why);
    public void PanelHeld(bool held) => _panel.Held = held;

    public bool PanelOpens()
    {
        _panel.Open();
        var shown = _panel.Visible && _panel.Look_ is { Body: true, Foot: true };
        Do(_panel.Window, "displayIfNeeded");
        _panel.Close();
        return shown && !_panel.Visible;
    }

    Menu? _popup;
    public void Popup(IReadOnlyList<Entry?> entries)
    {
        var old = _popup;
        _popup = new(entries);
        old?.End();
        _popup.AtMouse();
    }

    /// macOS writes the app's name over it itself.
    public void Notify(string title, string subtitle, string body)
    {
        Notices.Clicked = PanelOpen;
        if (title == "Shiftbar" && subtitle.Length > 0) Notices.Tell(subtitle, "", body);
        else Notices.Tell(title, subtitle, body);
    }

    /// From the run loop itself, not from what was sent to the main thread: that queue waits for its own work to end, and with it
    /// all that the backend has to tell would wait until someone answers.
    public void Alert(string message) => _ = new NS.Timer(0, false, () =>
    {
        Dialogs.Front();
        Picking(() => Dialogs.Alert("Shiftbar", message));
    });

    public string? Ask(string title, string message, string ok)
    {
        Dialogs.Front();
        return Picking(() => Dialogs.Ask(title, message, ok));
    }

    public string? Folder(string? at) => Picking(() => Dialogs.Folder(at));

    /// A click in one of the system's windows does not close the panel.
    T Picking<T>(Func<T> ask)
    {
        var was = _panel.Picking;
        _panel.Picking = true;
        try { return ask(); }
        finally { _panel.Picking = was; }
    }

    public int Run(string file, string[] args)
    {
        try
        {
            var how = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) how.ArgumentList.Add(a);
            using var p = Process.Start(how)!;
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            return p.WaitForExit(15_000) ? p.ExitCode : -1;
        }
        catch (System.ComponentModel.Win32Exception e) { Program.Log(e); return -1; }
    }

    public void ShowWindow(string? tty, int pid) => Task.Run(() => Terminals.ShowAsync(tty, pid));

    public void Quit()
    {
        _panel.Close();
        quitting();
        Do(Do(Class("NSApplication"), "sharedApplication"), "terminate:", 0);
    }
}
