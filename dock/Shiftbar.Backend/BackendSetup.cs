using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shiftbar.Runs;

namespace Shiftbar;

/// The setup for the menu, which only draws it: `SetupEvent` whenever it asks something else. What only the menu can do,
/// a sign-in in Terminal or starting with the Mac, goes to it as an event too.
internal sealed class BackendSetup : IDisposable
{
    readonly Setup setup;
    readonly Host host;
    readonly Action<BackendEvent> tell;
    readonly object telling = new();
    string? told;

    public BackendSetup(Engine engine, DockSettings settings, Func<IReadOnlyList<string>> signedIn, Func<IReadOnlyList<(string, string)>> known,
        Action takeTurns, Action connected, Action<BackendEvent> tell)
    {
        this.tell = tell;
        host = new Host(engine, settings, signedIn, known, takeTurns, connected, tell);
        setup = new Setup(host);
        setup.Changed += Tell;
    }

    /// After a refresh: what is installed and signed in may be something else.
    public void Look()
    {
        host.Installed = [.. new[] { ProviderSwitch.Claude }.Where(_ => ClaudeCli.Find() != null), .. ProviderCli.All.Where(p => ProviderCli.Find(p) != null)];
        host.Looked = true;
        setup.Begin();
        Tell();
    }

    public void Press(string what)
    {
        if (what == "another") setup.Another();
        else if (what == "leave") setup.Leave();
        else setup.Press(what);
    }

    void Tell()
    {
        lock (telling)
        {
            var view = new PanelSetup(setup.Clis, setup.Now);
            var said = PanelTold.Write(view);
            if (said == told) return;
            told = said;
            tell(new SetupEvent(view));
        }
    }

    public void Dispose() => setup.Dispose();

    sealed class Host(Engine engine, DockSettings settings, Func<IReadOnlyList<string>> signedIn, Func<IReadOnlyList<(string, string)>> known,
        Action takeTurns, Action connected, Action<BackendEvent> tell) : ISetupHost
    {
        public volatile bool Looked;
        volatile IReadOnlyList<string> installed = [];

        public (Action<JsonObject> Tell, Action GiveUp) Connect(Action<JsonElement> heard)
        {
            var c = engine.ConnectComputer(heard);
            return (c.Tell, c.Dispose);
        }

        public Action Look(Action<IReadOnlyList<NearComputer>> heard, Action refused) => Near.Start(heard, refused);
        public IReadOnlyList<(string Name, string System)> Known => known();
        public IReadOnlyList<string> Installed { get => installed; set => installed = value; }
        public IReadOnlyList<string> SignedIn => Looked ? signedIn() : [ProviderSwitch.Claude]; // until it is known, nothing is said of it
        public bool Turns => settings.TakeTurns;
        public void TakeTurns() => takeTurns();
        public bool Starts
        {
            get => File.Exists(Path.Combine(StoreSecurity.UserProfile, "Library", "LaunchAgents", "com.shiftbar.app.plist"));
            set => tell(new StartupEvent(value));
        }
        public bool Finished { get => settings.SetUp; set { settings.SetUp = value; settings.Save(); } }
        public void SignIn(string cli) => tell(new SignInEvent(cli));
        public void Open(string link)
        {
            var open = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
            open.ArgumentList.Add(link);
            try { Process.Start(open)?.Dispose(); } catch (System.ComponentModel.Win32Exception e) { Program.Log(e); }
        }
        public void Connected() => connected();
    }
}
