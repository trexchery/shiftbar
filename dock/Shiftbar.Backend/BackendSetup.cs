using System.Diagnostics;
using System.Text.Json;
using Shiftbar.Runs;

namespace Shiftbar;

/// The setup for the menu, which only draws it: `{"event":"setup"}` whenever it asks something else. What only the menu can do,
/// a sign-in in Terminal or starting with the Mac, goes to it as an event too.
internal sealed class BackendSetup : IDisposable
{
    readonly Setup setup;
    readonly Host host;
    readonly Action<object> write;
    readonly object telling = new();
    string? told;

    public BackendSetup(Engine engine, DockSettings settings, Func<IReadOnlyList<SetupAccount>> accounts, Func<string?> failed, Func<IReadOnlyList<(string, string)>> known,
        Action<string, bool> turn, Action retry, Action connected, Action<object> write)
    {
        this.write = write;
        host = new Host(engine, settings, accounts, failed, known, turn, retry, connected, write);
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

    /// The settings are what was said by now, or could not be.
    public void Settled() => setup.Refresh();

    public object Press(string what)
    {
        if (what == "another") setup.Another();
        else if (what == "leave") setup.Leave();
        else setup.Press(what);
        return new { };
    }

    void Tell()
    {
        lock (telling)
        {
            var view = JsonSerializer.Serialize(new { welcome = setup.Welcome, clis = setup.Clis, now = setup.Now }, Json.Options);
            if (view == told) return;
            told = view;
            write(new { @event = "setup", view = JsonDocument.Parse(view).RootElement });
        }
    }

    public void Dispose() => setup.Dispose();

    sealed class Host(Engine engine, DockSettings settings, Func<IReadOnlyList<SetupAccount>> accounts, Func<string?> failed, Func<IReadOnlyList<(string, string)>> known,
        Action<string, bool> turn, Action retry, Action connected, Action<object> write) : ISetupHost
    {
        public volatile bool Looked;
        volatile IReadOnlyList<string> installed = [];

        public (Action<object> Tell, Action GiveUp) Connect(Action<JsonElement> heard)
        {
            var c = engine.ConnectComputer(heard);
            return (c.Tell, c.Dispose);
        }

        public Action Look(Action<IReadOnlyList<NearComputer>> heard, Action refused) => Near.Start(heard, refused);
        public IReadOnlyList<(string Name, string System)> Known => known();
        public IReadOnlyList<string> Installed { get => installed; set => installed = value; }
        public IReadOnlyList<SetupAccount>? Accounts => Looked ? accounts() : null;
        public string? Failed => failed();
        public void Retry() => retry();
        public bool IsOn(string key) => key switch { "auto" => settings.AutoSwitch && settings.AutoSwitchAnyCliAccepted, "turns" => settings.TakeTurns, _ => Startup.IsEnabled() };
        public void Turn(string key, bool on) { if (key == "start") write(new { @event = "startup", on }); else turn(key, on); }
        public bool Finished { get => settings.SetUp; set { settings.SetUp = value; settings.Save(); } }
        public void SignIn(string cli) => write(new { @event = "signin", cli });
        public void Open(string link)
        {
            var open = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
            open.ArgumentList.Add(link);
            try { Process.Start(open)?.Dispose(); } catch (System.ComponentModel.Win32Exception e) { Program.Log(e); }
        }
        public void Connected() => connected();
    }
}
