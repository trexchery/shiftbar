// printer.py: colour policy, styled strings, line printers and a few display helpers.
using System.Runtime.InteropServices;

namespace Cswap;

internal static class Printer
{
    private const string Reset = "\x1b[0m", Bold = "\x1b[1m", Dim = "\x1b[2m";

    private sealed class State
    {
        public string Theme = "dark";
        public bool? Enabled;
    }

    private static State Current => Sys.World.Local<State>();

    public static void SetTheme(string name) => Current.Theme = name is "dark" or "light" ? name : "dark";

    public static string Theme => Current.Theme;

    private static string Code(string role) => (Current.Theme, role) switch
    {
        ("light", "accent") => "\x1b[38;2;149;76;42m",
        ("light", "muted") => "\x1b[38;2;99;93;85m",
        ("light", "red") => "\x1b[38;2;173;49;40m",
        ("light", "yellow") => "\x1b[38;2;121;89;17m",
        (_, "accent") => "\x1b[38;5;173m",
        (_, "muted") => "\x1b[38;5;250m",
        (_, "red") => "\x1b[31m",
        _ => "\x1b[33m",
    };

    private static bool Detect()
    {
        if (Sys.HasEnv("NO_COLOR")) return false;
        if (Sys.HasEnv("FORCE_COLOR")) return true;
        if (!Sys.StdoutTty) return false;
        if (Sys.IsWindows) return EnableWindowsVt();
        return Sys.Env("TERM") != "dumb";
    }

    private static bool EnableWindowsVt()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var handle = GetStdHandle(-11);
        return GetConsoleMode(handle, out var mode) && SetConsoleMode(handle, mode | 0x0004);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr handle, uint mode);

    public static bool ColorsEnabled() => Current.Enabled ??= Detect();

    /// <summary>Codes on until disposed (the TUI captures CLI output).</summary>
    public static IDisposable ForceColor()
    {
        var state = Current;
        var saved = state.Enabled;
        state.Enabled = true;
        return new Restore(() => state.Enabled = saved);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    private static string Style(string codes, string text) => ColorsEnabled() ? codes + text + Reset : text;

    public static string Accent(string text) => Style(Code("accent"), text);
    public static string Muted(string text) => Style(Code("muted"), text);
    public static string Dimmed(string text) => Style(Dim, text);
    public static string Bolded(string text) => Style(Bold, text);
    public static string BoldAccent(string text) => Style(Bold + Code("accent"), text);
    public static string Yellowed(string text) => Style(Code("yellow"), text);
    public static string Reddened(string text) => Style(Code("red"), text);

    public static void Error(string message) => Sys.PrintErr(Reddened(message));
    /// <summary>file null: standard output.</summary>
    public static void Warning(string message, TextWriter? file = null) => (file ?? Sys.Out).Write(Yellowed(message) + "\n");

    // ---- display helpers ----------------------------------------------------------------------

    public static string EntrypointLabel(string entry) => entry switch
    {
        "cli" => "CLI", "claude-vscode" => "VS Code", "claude-desktop" => "Desktop", "sdk-cli" => "SDK", "sdk-ts" => "SDK",
        "sdk-py" => "SDK", "mcp" => "MCP", "local-agent" => "Agent", "remote" => "Remote", _ => entry,
    };

    public static string IdeShortName(string name) => name == "Visual Studio Code" ? "VS Code" : name;

    public static string AbbreviatePath(string path)
    {
        var home = Sys.Home;
        if (path == home) return "~";
        foreach (var sep in new[] { "/", "\\" })
            if (path.StartsWith(home + sep, StringComparison.Ordinal))
                return "~" + path[home.Length..];
        return path;
    }

    public static string FormatAge(double startedAtMs)
    {
        var seconds = Math.Max(0, Sys.Time() - startedAtMs / 1000);
        if (seconds < 60) return "just now";
        if (seconds < 3600) return $"{(long)(seconds / 60)}m ago";
        if (seconds < 86400) return $"{(long)(seconds / 3600)}h ago";
        return $"{(long)(seconds / 86400)}d ago";
    }
}
