namespace Shiftbar.Mac;

/// What the app asks of the backend (`BackendLink`): each on the backend's thread, the answer back where it was asked.
internal interface IBackend
{
    void Start();
    void Stop();
    Task<BackendStatus> Status();
    Task<PanelBrowser> Browser();
    /// False: it was listing already, perhaps from before the change.
    /// `looked`: someone is looking, so old readings are read anew.
    Task<bool> Refresh(bool looked = false);
    Task Save(string name, object? value, string? name2 = null, object? value2 = null);
    Task<TurnedOn> CodexLiveSwap(bool on);
    Task<DelaySet> SwitchDelay(int seconds);
    Task<TurnsTaken> TakeTurns(bool on);
    Task SwitchOther(string cli, int number);
    Task<IReadOnlyList<string>> Prime();
    Task Press(string what);
    /// What the setup asked the app itself to do is done.
    Task Settled();
    /// The Claude Code windows and what can be done with each; and that, by the window's session.
    Task<IReadOnlyList<ClaudeWindow>> Windows();
    Task<ContinueAnswer> Continue(string session, int? offered);
    Task<KeepAnswer> Keep(string session);
    Task<string> Reconnect(string session);
    Task Look(bool on);
    Task WatchAgain();
    /// A line is on its way into a window.
    Task<bool> Typing();
}
