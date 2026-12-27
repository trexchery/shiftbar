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
        if (args is ["--proof", ..]) return Proof.Run(args[1..]);
#endif
        if (args is ["--version"]) { Console.WriteLine($"Shiftbar {typeof(Program).Assembly.GetName().Version!.ToString(3)}"); return 0; }
        if (args is ["--engine", ..]) return AsEngine(args[1..]); // an older version's terminals and login items
        if (!OperatingSystem.IsMacOS()) { Console.Error.WriteLine("Shiftbar: this is the macOS app."); return 1; }
        var smoke = args.Contains("--native-smoke");
        if (smoke && !Isolated())
        {
            Console.Error.WriteLine("Shiftbar: Native smoke requires an explicitly isolated HOME and SHIFTBAR_DATA.");
            return 1;
        }
        Run(() => new Controller(Layout(), smoke).Start());
        return 0;
    }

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
