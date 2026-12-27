using System.Diagnostics;
using System.Text.Json;
using Shiftbar.Runs;

namespace Shiftbar;

public sealed partial class TrayApp
{
    readonly Setup _setup;
    /// The CLIs found here, looked up at each refresh; null: not yet.
    volatile IReadOnlyList<string>? _installed;
    /// The accounts, looked up at each refresh; null: not yet.
    volatile IReadOnlyList<SetupAccount>? _accounts;
    volatile string? _unread;
    /// The computers in the list but this one.
    volatile IReadOnlyList<(string Name, string System)> _computers = [];


    /// After a refresh: what is installed and signed in may be something else.
    async Task LookAtClisAsync()
    {
        List<SetupAccount> accounts = [.. (_snap?.Accounts ?? []).Concat(ProviderCli.All.Where(_others.ContainsKey).SelectMany(p => _others[p].Snap?.Accounts ?? [])).Select(SetupAccount.Of)];
        var unread = accounts.Count > 0 ? null : _error ?? _others.Values.Select(o => o.Error).FirstOrDefault(e => e != null);
        _installed = await Task.Run(() => (IReadOnlyList<string>)[.. new[] { ProviderSwitch.Claude }.Concat(ProviderCli.All).Distinct().Where(p => p == ProviderSwitch.Claude ? ClaudeCli.Find() != null : ProviderCli.Find(p) != null)]);
        (_accounts, _unread) = (accounts, unread);
        _dash.ShowSetup();
    }

    sealed class SetupHost(TrayApp app) : ISetupHost
    {
        void Ui(Action what) => app._ui.Post(_ => what(), null);

        public (Action<System.Text.Json.Nodes.JsonObject> Tell, Action GiveUp) Connect(Action<JsonElement> heard)
        {
            var c = app._engine.ConnectComputer(heard);
            return (c.Tell, c.Dispose);
        }

        public Action Look(Action<IReadOnlyList<NearComputer>> heard, Action refused) => Near.Start(heard, refused);
        public IReadOnlyList<(string Name, string System)> Known => app._computers;
        public IReadOnlyList<string> Installed => app._installed ?? [];
        public IReadOnlyList<SetupAccount>? Accounts => app._accounts;
        public string? Failed => app._unread;
        public void Retry() => Ui(() => _ = app.TickAsync(runAuto: false, refresh: true));
        public BrowserRow Browser(IReadOnlyList<string> emails) => app.BrowserRow(emails);
        public void Pick(string browser) => Ui(() => _ = app.ChangeAsync("which", browser));
        public bool IsOn(string key) => key switch { "auto" => app._settings.AutoSwitch && app.AutoAccepted, "browser" => app._settings.BrowserFollowsAccount, "turns" => app._settings.TakeTurns, _ => Startup.IsEnabled() };
        // One that runs beside the person's own never takes its place at a start.
        public void Turn(string key, bool on) => Ui(() => { if (key != "start" || DockSettings.Env("DATA") is not { Length: > 0 }) _ = app.ChangeAsync(key, on ? "on" : "off"); });
        public bool Finished
        {
            get => app._settings.SetUp;
            set { app._settings.SetUp = value; app._settings.Save(); }
        }
        public void SignIn(string cli) => Ui(() => _ = cli == ProviderSwitch.Claude ? app.EnrollAsync(null) : app.EnrollOtherAsync(cli));
        public void Open(string link) => Process.Start(new ProcessStartInfo(link) { UseShellExecute = true })?.Dispose();
        public void Connected() => Ui(app.WatchAgain);
    }
}
