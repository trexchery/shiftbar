using System.Diagnostics;
using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The menu bar item, the panel, the system's dialogs and other programs, as the app's decisions use them.
internal sealed class MacFront(ILayout layout, Action quitting, Func<Staged, Task> takesOver) : IFront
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
    bool _gone;
    public void PanelOpen()
    {
        if (_gone) return;
        if (_panel.Visible) Do(_panel.Window, "makeKeyAndOrderFront:", 0);
        else _panel.Open();
    }
    public async Task Placed()
    {
        for (var i = 0; i < 100 && !_panel.Hangs; i++) await Task.Delay(20); // macOS takes a moment
    }

    public void PanelPinned(PanelPin pin) => _panel.OpenPinned(pin);
    public void PanelSettings() => _panel.Settings();
    public void PanelAsk(string setting)
    {
        _panel.Settings();
        if (_panel.Shown.Asking != setting) _panel.Clicked("ask", setting);
    }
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
#if PROOF
        if (Environment.GetEnvironmentVariable("SHIFTBAR_PROOF_UPDATE") != null) { Program.Log($"Proof: notice: {title} | {subtitle} | {body}"); return; }
#endif
        Notices.Clicked = PanelOpen;
        if (title == "Shiftbar" && subtitle.Length > 0) Notices.Tell(subtitle, "", body);
        else Notices.Tell(title, subtitle, body);
    }

    public void NotifyUpdate(string title, string body)
    {
#if PROOF
        if (Environment.GetEnvironmentVariable("SHIFTBAR_PROOF_UPDATE") != null) { Program.Log("Proof: notice: " + title); return; } // never a question on the screen
#endif
        Notices.Clicked = PanelSettings;
        Notices.Tell(title, "", body);
    }

    /// NSString's own forms of a text, for the report (`Report.Normalize`).
    public static string Normalized(string text, System.Text.NormalizationForm form) => NS.Text(Do(NS.Str(text), form switch
    {
        System.Text.NormalizationForm.FormD => "decomposedStringWithCanonicalMapping",
        System.Text.NormalizationForm.FormKC => "precomposedStringWithCompatibilityMapping",
        System.Text.NormalizationForm.FormKD => "decomposedStringWithCompatibilityMapping",
        _ => "precomposedStringWithCanonicalMapping",
    })) ?? text;

    public bool Copy(string text)
    {
#if PROOF
        if (Environment.GetEnvironmentVariable("SHIFTBAR_PROOF_REPORT") != null) return true; // a shared Mac's clipboard is left alone
#endif
        var board = Do(Class("NSPasteboard"), "generalPasteboard");
        Do(board, "clearContents");
        return Is(board, "setString:forType:", NS.Str(text), NS.Str("public.utf8-plain-text"));
    }

    [DllImport("/System/Library/Frameworks/Foundation.framework/Foundation")] static extern nint NSFullUserName();
    [DllImport("/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration")] static extern nint SCDynamicStoreCopyComputerName(nint store, nint encoding);
    [DllImport("/System/Library/Frameworks/SystemConfiguration.framework/SystemConfiguration")] static extern nint SCDynamicStoreCopyLocalHostName(nint store);

    /// The account's short and full name, and the computer's: as it calls itself on the network and as a person named it.
    public IReadOnlyList<string?> Names()
    {
        static string? Its(nint text) => text == 0 ? null : NS.Text(text); // a CFString is an NSString
        return [Environment.UserName, Environment.MachineName, Environment.UserDomainName, System.Net.Dns.GetHostName(), Its(NSFullUserName()),
            Its(SCDynamicStoreCopyComputerName(0, 0)), Its(SCDynamicStoreCopyLocalHostName(0))];
    }

    public async Task HandOver(Staged next)
    {
        _gone = true;
        _panel.Close();
        _item.Hide();
        await takesOver(next);
        Quit();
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

    public string? Folder(string? at, string? message = null) => Picking(() => Dialogs.Folder(at, message ?? "Choose a folder"));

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
