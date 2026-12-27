using System.Diagnostics;
using System.Runtime.InteropServices;
using Shiftbar.Mac;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar;

internal static partial class Program
{
    /// What draws the panel.
    static ILayout Layout() => new PanelLayout(NS.Width);

    static int Main(string[] args)
    {
#if PROOF
        if (args is ["--proof", not "app", ..]) return Proof.Run(args[1..]);
#endif
        if (args is ["--version"]) { Console.WriteLine($"Shiftbar {typeof(Program).Assembly.GetName().Version!.ToString(3)}"); return 0; }
        if (args is ["--engine", ..]) return AsEngine(args[1..]); // an older version's terminals and login items
        if (args is ["--accounts"]) return AsEngine(["tui"]);
        if (args is ["rc-nudge", ..]) return MacWindows.Command(args[1..]);
        if (args is ["--agents"]) { AgentsReport.Print(); return 0; } // what every agent runs now
        if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("Shiftbar: this is the macOS app."); return 1; }
        var smoke = args.Contains("--native-smoke");
        if (smoke && !Isolated())
        {
            Console.Error.WriteLine("Shiftbar: Native smoke requires an explicitly isolated HOME and SHIFTBAR_DATA.");
            return 1;
        }
        var home = StoreSecurity.UserProfile;
        var program = Environment.ProcessPath!;
        // A copy made for development or a test (SHIFTBAR_DATA), or a build outside a bundle, leaves the shell's PATH alone.
        var bundled = program.Contains(".app/Contents/MacOS/") && DockSettings.Env("DATA") == null;
        if (args is ["--add-account"] or ["--add-provider", _])
        {
            if (bundled) UsePath(home, ShellPath.Ask());
            else UsePath(home, "");
            return SignIn.Run(args is ["--add-provider", var cli] ? cli : null, () =>
            {
                NS.Load();
                NS.Pool(() => Signals.Post(Instance.Name("added", DockSettings.Dir))); // the menu bar lists them again now
            });
        }
        Run(() => Open(smoke, home, program, bundled));
        return 0;
    }

    static FileStream? _only;
    static Controller? _controller;
    static PosixSignalRegistration? _ended; // one that nothing holds is collected, and the signal then kills

    /// The menu bar app itself, on the main thread.
    static void Open(bool smoke, string home, string program, bool bundled)
    {
        try
        {
            var data = DockSettings.Dir;
            var user = getuid();
            var args = Environment.GetCommandLineArgs()[1..];
            MacFront front = null!;
            if ((_only = Instance.Take(data)) == null)
            {
                Signals.Post(Instance.Name("show", data));
                Terminate();
                return;
            }
            // An older Shiftbar keeps the backend's lock, and has no app.lock: two must never manage the same accounts.
            if (Migration.Held(Path.Combine(data, "backend.lock"))) throw new EngineException("Shiftbar is already running. Quit it (menu bar, Quit), then open it again.");
            var app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
            // An update that did not come to its end is put right before anything is looked at or run.
            if (!smoke && Updates.IsBundle(app) && MacHandover.Undone(app, args, () => _only?.Dispose(), Program.Log)) { Terminate(); return; }
            Report.Normalize = MacFront.Normalized;
            var login = new LaunchAgent(home, program, user, (file, a) => front.Run(file, a));
            // The new version takes the lock this one gives up; a sign that another has it is a sign that one runs.
            front = new MacFront(Layout(), () => _only?.Dispose(), next =>
            {
                _only?.Dispose();
                return Task.Run(() => MacHandover.Go(next, args, () =>
                {
                    using var other = Instance.Take(data);
                    return other == null;
                }, Program.Log));
            });
            // After the smoke guard: an isolated instance never carries over.
            if (DockSettings.Env("DATA") == null) Migration.FromPatchGoblins(home, old => Running("Patch Goblins") || Migration.Held(Path.Combine(old, "backend.lock")), login);
            _ = Task.Run(() => SignIn.Sweep(ClaudeCli.EnrollRoot, SignIn.Forget));
            var engine = Engine.Locate();
            // A notification with a button goes straight to the system: the button is the backend's own.
            BackendLink link = new(e =>
            {
                if (e is NotifyEvent { Offer: { } offer } n && !smoke)
                {
                    Notices.Clicked = () => front.PanelOpen();
                    Notices.Tell(n.Title, "", n.Body, offer);
                }
                else _controller?.Heard(e);
            }, NS.OnMain);
            var claude = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            Func<Func<bool>, Updates>? updates = null;
#if PROOF
            updates = Proof.Updates(data);
#endif
            var controller = _controller = new Controller(front, link, EngineCli.Of(engine), new AppPlaces
            {
                Home = home, Data = data, Backup = StoreSecurity.BackupRoot, App = program, Engine = engine.Exe,
                ClaudeJson = Path.Combine(claude is { Length: > 0 } ? claude : home, ".claude.json"),
            }, login, smoke, // At login it only takes its place in the menu bar, unless the panel was pinned.
                opens: !smoke && !args.Contains("menubar"), pinned: smoke ? null : PanelPin.Of(DockSettings.Load()), updates: updates);
            Signals.On(Instance.Name("show", data), front.PanelOpen);
            Signals.On(Instance.Name("added", data), controller.AccountsChanged);
            Reopen.On(front.PanelOpen);
            _ended = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; NS.OnMain(controller.Quit); });
            controller.Start(async () =>
            {
                var said = bundled ? await Task.Run(ShellPath.Ask) : "";
                UsePath(home, said);
            });
#if PROOF
            Proof.Drive(front, link);
            Proof.DriveUpdate(controller);
#endif
            _ = new NS.Timer(smoke ? 0.5 : Controller.Every, true, controller.Tick);
        }
        catch (Exception e) when (e is EngineException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // Opened from Finder there is no terminal to say it in.
            Console.Error.WriteLine("Shiftbar: " + e.Message);
            if (!smoke)
            {
                Dialogs.Front();
                Dialogs.Alert("Shiftbar", e.Message);
            }
            Environment.Exit(smoke ? 1 : 0); // the person was told: started at login, launchd would start it again after a 1
        }
    }

    /// Finder and launchd leave out Homebrew and Claude Code's own folder; all that is started from here inherits this.
    static void UsePath(string home, string shell) =>
        Environment.SetEnvironmentVariable("PATH", ShellPath.Join(home, Environment.GetEnvironmentVariable("PATH"), shell));

    static bool Running(string name) => Process.GetProcessesByName(name).Length > 0;

    static void Terminate() => Do(Do(Class("NSApplication"), "sharedApplication"), "terminate:", 0);

    [DllImport("libc")] static extern uint getuid();

    /// The app, until it is quit: in the menu bar alone, with no icon in the Dock.
    internal static void Run(Action start)
    {
        NS.Load();
        var app = Do(Class("NSApplication"), "sharedApplication");
        Do(app, "setActivationPolicy:", 1); // accessory
        SynchronizationContext.SetSynchronizationContext(new NS.MainContext());
        NS.Pool(() => Safely(start));
        Do(app, "run");
    }

    /// The smoke test never sees anyone's own logins or data.
    static bool Isolated()
    {
        var (home, data) = (DockSettings.Env("SMOKE_HOME"), DockSettings.Env("DATA"));
        if (string.IsNullOrEmpty(home) || string.IsNullOrEmpty(data) || Path.GetFullPath(home) != Path.GetFullPath(Environment.GetEnvironmentVariable("HOME") ?? "/")
            || !Path.GetFullPath(data).StartsWith(Path.GetFullPath(home) + "/", StringComparison.Ordinal)) return false;
        var profile = Path.Combine(home, "claude-smoke");
        Directory.CreateDirectory(profile);
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", profile);
        Environment.SetEnvironmentVariable("CLAUDE_SECURESTORAGE_CONFIG_DIR", profile);
        return true;
    }

    [DllImport("libc", SetLastError = true)] static extern int execv([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint[] argv);

    /// Becomes the engine, with its terminal and its answer.
    static int AsEngine(string[] args)
    {
        var engine = Path.Combine(AppContext.BaseDirectory, "cswap");
        nint[] argv = [.. new[] { engine }.Concat(args).Select(Marshal.StringToCoTaskMemUTF8), 0];
        execv(engine, argv);
        Console.Error.WriteLine("Shiftbar: the engine could not be started.");
        return 1;
    }
}
