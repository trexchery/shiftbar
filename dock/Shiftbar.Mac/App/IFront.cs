namespace Shiftbar.Mac;

/// All of macOS that the app's decisions use (`MacFront`): the menu bar item, the panel, the system's dialogs, other programs.
internal interface IFront
{
    /// The panel asks `state` before each drawing and tells `act` what a click asks for; a right click opens `menu`.
    void Attach(Func<PanelState> state, Action<string, object?> act, Func<IReadOnlyList<Entry?>> menu);
    void Title(string title);
    bool PanelVisible { get; }
    void PanelRefresh();
    void PanelOpen();
    void PanelSettings();
    /// The settings, with this one's question open.
    void PanelAsk(string setting);
    /// Opens where it was pinned, without a click.
    void PanelPinned(PanelPin pin);
    /// The menu bar item has its place, where the panel hangs.
    Task Placed();
    bool PanelRefused(string about, string why);
    void PanelHeld(bool held);
    /// The smoke's look at the panel: it opens with this very snapshot, draws and closes.
    bool PanelOpens();
    /// A menu where the pointer is, once the click is through.
    void Popup(IReadOnlyList<Entry?> entries);
    void Notify(string title, string subtitle, string body);
    void Alert(string message);
    /// Asks for a line of text; null: given up.
    string? Ask(string title, string message, string ok);
    /// The folder picked, beginning at `at`; null: none.
    string? Folder(string? at, string? message = null);
    int Run(string file, string[] args);
    void ShowWindow(string? tty, int pid);
    void Quit();
    /// A notice of a new version: a click on it opens the settings.
    void NotifyUpdate(string title, string body);
    /// Onto the clipboard; false: that did not work.
    bool Copy(string text);
    /// What this person and this computer are called, which a report must not say.
    IReadOnlyList<string?> Names();
    /// The menu bar item goes, the staged app takes this one's place and is started, and this process ends.
    Task HandOver(Staged next);
}
