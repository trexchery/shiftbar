using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Shiftbar.Runs;

namespace Shiftbar;

/// A Claude Code window on macOS that Shiftbar can read and type into.
internal interface IMacWindow : ITypedWindow
{
    /// "tmux", "terminal" or "iterm".
    string Kind { get; }
    /// Why nothing may be typed here just now, or null. `manual`: the person asked for it, so their being there is no reason.
    string? Held(bool manual);
}

/// How a window is reached on macOS: a tmux pane through `tmux`, a tab of Terminal or iTerm through their own scripting, each
/// found by the terminal the process runs in. No Accessibility permission, no synthetic keys. macOS asks the person once
/// whether Shiftbar may control the app; no is an ordinary answer. Any other terminal cannot be read, so nothing is typed.
/// The rules of what is typed and when are the ones Windows follows (`ConsoleNudge`, `RemoteControl`, `CarryOn`).
internal sealed partial class MacWindows
{
    public Func<string, string[], (int Code, string Out, string Error)> Run { get; init; } = Ran;
    public Func<int, string?> Tty { get; init; } = pid => OperatingSystem.IsMacOS() ? MacProcs.Tty(pid) : null;
    /// The tmux server the process runs under (its `TMUX`), or null for the default one.
    public Func<int, string?> Socket { get; init; } = SocketOf;
    /// How long since the person touched the keyboard or mouse; null: unknown, which is not away.
    public Func<TimeSpan?> Idle { get; init; } = SinceInput;
    public Func<string?> Tmux { get; init; } = TmuxPath;
    public Func<string> Folder { get; init; } = () => ResumeStopped.DefaultDir;

    /// The window process `pid` runs in; else why it cannot be reached ("cannot terminal", "cannot not-allowed").
    public (IMacWindow? Window, string? Why) Find(int pid)
    {
        if (Tty(pid) is not { } tty) return (null, "cannot terminal");
        if (Tmux() is { } tmux)
        {
            string[] server = Socket(pid) is { } socket ? ["-S", socket] : [];
            var (code, listed, _) = Run(tmux, [.. server, "list-panes", "-a", "-F", "#{pane_tty} #{pane_id}"]);
            if (code == 0 && listed.Split('\n').Select(l => l.Trim().Split(' ')).FirstOrDefault(p => p.Length == 2 && p[0] == tty) is { } pane)
                return (new TmuxPane(this, tmux, server, pane[1]), null);
        }
        var refused = false;
        foreach (var app in new[] { App.Terminal, App.ITerm })
        {
            var tab = new AppTab(this, app, tty);
            if (tab.Look() != null) return (tab, null);
            refused |= tab.Refused;
        }
        return (null, refused ? "cannot not-allowed" : "cannot terminal");
    }

    static readonly string[] TmuxPlaces = ["/opt/homebrew/bin/tmux", "/usr/local/bin/tmux", "/usr/bin/tmux"];

    static string? TmuxPath() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
        .Select(d => Path.Combine(d, "tmux")).Concat(TmuxPlaces).FirstOrDefault(File.Exists);

    static string? SocketOf(int pid) => OperatingSystem.IsMacOS()
        && new MacProcs().Env(pid, new HashSet<string> { "TMUX" }).GetValueOrDefault("TMUX")?.Split(',')[0] is { Length: > 0 } s ? s : null;

    /// Runs a tool and gives what it said; -1 when it could not be run or took too long (macOS's question, left unanswered).
    static (int, string, string) Ran(string exe, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["LANG"] = psi.Environment["LC_CTYPE"] = "en_US.UTF-8"; // or tmux draws the box's lines as "_"
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("not started");
            var (said, error) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
            if (!p.WaitForExit(60_000)) { p.Kill(); return (-1, "", "timeout"); }
            return (p.ExitCode, said.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return (-1, "", e.GetType().Name); }
    }

    static TimeSpan? SinceInput() =>
        OperatingSystem.IsMacOS() ? TimeSpan.FromSeconds(CGEventSourceSecondsSinceLastEventType(0, uint.MaxValue)) : null;

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    static extern double CGEventSourceSecondsSinceLastEventType(int state, uint type);

    // ---- tmux ----

    sealed class TmuxPane(MacWindows mac, string tmux, string[] server, string pane) : IMacWindow
    {
        public string Kind => "tmux";

        (int Code, string Out, string Error) Say(params string[] args) => mac.Run(tmux, [.. server, .. args]);

        public ScreenText? Look()
        {
            var at = Say("display-message", "-p", "-t", pane, "#{pane_width} #{cursor_y}");
            var size = at.Out.Trim().Split(' ');
            if (at.Code != 0 || size.Length != 2 || !int.TryParse(size[0], out var width) || !int.TryParse(size[1], out var row)) return null;
            var (code, text, _) = Say("capture-pane", "-p", "-e", "-t", pane);
            if (code != 0) return null;
            var (rows, attrs) = Styled(text, width);
            return new(rows, attrs, width, row);
        }

        public string? Held(bool manual)
        {
            var (code, said, _) = Say("display-message", "-p", "-t", pane, "#{pane_in_mode} #{pane_synchronized} #{pane_active} #{window_active} #{session_name}");
            var f = said.TrimEnd('\n').Split(' ', 5);
            if (code != 0 || f.Length != 5) return "unreadable";
            if (f[0] != "0") return "scrolled"; // copy mode: the keys would not reach Claude Code
            if (f[1] == "1") return "synced"; // they would reach every pane
            if (manual || f[2] != "1" || f[3] != "1") return null;
            var typing = Say("list-clients", "-t", f[4], "-F", "#{client_activity}").Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Any(l => long.TryParse(l.Trim(), out var at) && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(at) < RemoteControl.Away);
            return typing ? "user-active" : null;
        }

        public bool? Type(string text) => Say("send-keys", "-t", pane, "-l", "--", text).Code == 0 ? true : null;
        public bool Enter() => Say("send-keys", "-t", pane, "Enter").Code == 0;
        public void Erase(int count) => Say("send-keys", "-t", pane, "-N", count.ToString(), "BSpace");
    }

    /// `capture-pane -e` as rows and cell attributes: dimmed or grey-black text as Windows' dark grey (0x08), by which a
    /// placeholder is known; everything else as plain. Rows are filled to `width`; one with wide characters proves nothing.
    internal static (List<string> Rows, List<ushort[]?> Attrs) Styled(string text, int width)
    {
        var (rows, attrs) = (new List<string>(), new List<ushort[]?>());
        var (dim, grey, filled) = (false, false, false);
        var lines = text.Split('\n');
        foreach (var line in text.EndsWith('\n') ? lines[..^1] : lines)
        {
            var (row, cells) = (new StringBuilder(), new List<ushort>());
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] != '\u001b') { row.Append(line[i]); cells.Add((ushort)((dim || grey) && !filled ? 0x08 : 0x07)); continue; }
                if (Sgr().Match(line, i) is not { Success: true } m) continue;
                var codes = m.Groups[1].Value.Split(';').Select(c => int.TryParse(c, out var n) ? n : 0).ToArray();
                for (var k = 0; k < codes.Length; k++)
                    switch (codes[k])
                    {
                        case 0: (dim, grey, filled) = (false, false, false); break;
                        case 2: dim = true; break;
                        case 22: dim = false; break;
                        case 90: grey = true; break;
                        case (>= 30 and <= 37) or 39 or (>= 91 and <= 97): grey = false; break;
                        case (>= 40 and <= 47) or (>= 100 and <= 107): filled = true; break;
                        case 49: filled = false; break;
                        case 38 or 48: // a colour of its own: not the grey looked for, and its numbers are no codes
                            if (codes[k] == 38) grey = false; else filled = true;
                            k += k + 1 < codes.Length && codes[k + 1] == 2 ? 4 : 2;
                            break;
                    }
                i += m.Length - 1;
            }
            var wide = row.ToString().Any(c => c >= 'ᄀ' && c is not (>= '─' and <= '╿') and not '❯');
            while (row.Length < width) { row.Append(' '); cells.Add(0x07); }
            rows.Add(row.ToString());
            attrs.Add(wide ? null : [.. cells]);
        }
        return (rows, attrs);
    }

    [GeneratedRegex("\\G\u001b\\[([0-9;]*)m")]
    private static partial Regex Sgr();

    // ---- Terminal and iTerm ----

    internal sealed record App(string Kind, string Id, string Each, string Columns, string Front, string Send, bool Holds)
    {
        public static readonly App Terminal = new("terminal", "com.apple.Terminal", "repeat with t in tabs of w", "number of columns of t",
            "(frontmost and (index of w is 1) and (selected of t))", "do script (item 3 of argv) in t", false);
        public static readonly App ITerm = new("iterm", "com.googlecode.iterm2", "repeat with tb in tabs of w\nrepeat with t in sessions of tb", "columns of t",
            "(frontmost and (id of current session of current window is id of t))", "tell t to write text (item 2 of argv) newline no", true);

        /// The script that acts on the session on the terminal `item 1 of argv`, if the app is running at all.
        public string On(string act) =>
            $"on run argv\nif application id \"{Id}\" is not running then return \"none\"\ntell application id \"{Id}\"\nrepeat with w in windows\n{Each}\n" +
            $"if tty of t is item 1 of argv then\n{act}\nend if\nend repeat\n{(Each.Contains('\n') ? "end repeat\n" : "")}end repeat\nend tell\nreturn \"none\"\nend run";

        public string LookScript => On($"set f to {Front}\nreturn \"found \" & ({Columns}) & \" \" & f & linefeed & (contents of t)");
        /// Terminal enters what it types, so it types only if the screen is still the one that was read.
        public string SendScript => On(Holds ? $"{Send}\nreturn \"sent\""
            : $"considering case\nif (contents of t) is not (item 2 of argv) then return \"changed\"\nend considering\n{Send}\nreturn \"sent\"");
    }

    sealed class AppTab(MacWindows mac, App app, string tty) : IMacWindow
    {
        bool _front;
        ScreenText? _last;
        /// macOS was told no, or has had no answer to its question.
        public bool Refused { get; private set; }
        public string Kind => app.Kind;
        public bool Holds => app.Holds;

        string? Ask(string script, params string[] args)
        {
            var (code, said, error) = mac.Run("/usr/bin/osascript", ["-e", script, tty, .. args]);
            if (code == 0) return said.EndsWith('\n') ? said[..^1] : said; // osascript ends its answer with a line of its own
            Refused |= error.Contains("-1743", StringComparison.Ordinal) || error == "timeout";
            return null;
        }

        public ScreenText? Look()
        {
            if (Ask(app.LookScript) is not { } said || said.Split('\n', 2) is not [var head, var text]
                || head.Split(' ') is not ["found", var columns, var front] || !int.TryParse(columns, out var width)) return null;
            _front = front == "true";
            return _last = new([.. text.Split('\n').Select(r => r.TrimEnd('\r'))], null, width, null, text);
        }

        public string? Held(bool manual) => Look() == null ? Refused ? "not-allowed" : "unreadable"
            : !manual && _front && !(mac.Idle() >= RemoteControl.Away) ? "user-active" : null;

        public bool? Type(string text) => Holds && Ask(app.SendScript, text) == "sent" ? true : null;
        public bool Send(ScreenText seen, string line) => !Holds && Ask(app.SendScript, seen.Raw ?? "", line) == "sent";
        public bool Enter() => Holds ? Ask(app.SendScript, "\r") == "sent" : _last != null && Send(_last, "");
        public void Erase(int count)
        {
            if (Holds) Ask(app.SendScript, new string('\u007f', count));
        }
    }
}
