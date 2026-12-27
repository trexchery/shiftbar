namespace Shiftbar.Mac;

/// What the app asks of the backend (`BackendLink`): each on the backend's thread, the answer back where it was asked.
internal interface IBackend
{
    void Start();
    void Stop();
    Task<BackendStatus> Status();
    Task<PanelBrowser> Browser();
    /// False: it was listing already, perhaps from before the change.
    Task<bool> Refresh();
    Task Save(string name, object? value, string? name2 = null, object? value2 = null);
    Task<TurnedOn> CodexLiveSwap(bool on);
    Task<DelaySet> SwitchDelay(int seconds);
    Task<TurnsTaken> TakeTurns(bool on);
    Task SwitchOther(string cli, int number);
    Task<IReadOnlyList<string>> Prime();
    Task Press(string what);
    Task Look(bool on);
    Task WatchAgain();
}
