using System.Diagnostics;
using System.Text.Json;
using Shiftbar.Runs;

namespace Shiftbar;

public sealed partial class TrayApp
{
    readonly Setup _setup;
    /// The CLIs found here, looked up at each refresh; null: not yet.
    volatile IReadOnlyList<string>? _installed;
    volatile IReadOnlyList<string> _signedIn = [];
    /// The computers in the list but this one.
    volatile IReadOnlyList<(string Name, string System)> _computers = [];

    IReadOnlyList<string> WithAccounts() =>
        [.. (_snap is { Accounts.Count: > 0 } ? new[] { ProviderSwitch.Claude } : []), .. _others.Where(o => o.Value.Snap is { Accounts.Count: > 0 }).Select(o => o.Key)];

    /// After a refresh: what is installed and signed in may be something else.
    async Task LookAtClisAsync()
    {
        _signedIn = WithAccounts();
        _installed = await Task.Run(() => (IReadOnlyList<string>)[.. new[] { ProviderSwitch.Claude }.Concat(ProviderCli.All).Distinct().Where(p => p == ProviderSwitch.Claude ? ClaudeCli.Find() != null : ProviderCli.Find(p) != null)]);
        if (!_settings.SetUp) _setup.Begin();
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
        // Until it is known, nothing is said of it.
        public IReadOnlyList<string> SignedIn => app._installed == null ? [ProviderSwitch.Claude] : app._signedIn;
        public bool Turns => app._settings.TakeTurns;
        public void TakeTurns() => Ui(() => _ = app.SetTakeTurnsAsync(true));
        public bool Starts
        {
            get => Startup.IsEnabled();
            // One that runs beside the person's own never takes its place at a start.
            set { if (DockSettings.Env("DATA") is { Length: > 0 }) return; try { Startup.Set(value); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Program.Log(e); } }
        }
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
