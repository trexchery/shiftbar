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
    /// The process's group and the one its terminal is with (`MacProcs.Groups`).
    public Func<int, (int Own, int Front)?> Groups { get; init; } = pid => OperatingSystem.IsMacOS() ? MacProcs.Groups(pid) : null;
    /// The tmux server the process runs under (its `TMUX`), or null for the default one.
    public Func<int, string?> Socket { get; init; } = SocketOf;
    /// How long since the person touched the keyboard or mouse; null: unknown, which is not away.
    public Func<TimeSpan?> Idle { get; init; } = SinceInput;
    public Func<string?> Tmux { get; init; } = TmuxPath;
    public Func<string> Folder { get; init; } = () => ResumeStopped.DefaultDir;
    /// Terminal and iTerm too. Off until a person has seen it work there with a real window: their scripts have only been compiled
    /// or read, and what is typed wrongly there may run as a command.
    public bool Apps { get; init; } = Environment.GetEnvironmentVariable("SHIFTBAR_TYPE_IN_TERMINAL") == "1";

    /// Apps whose question ("Shiftbar wants to control…") was left unanswered, and since when: by itself Shiftbar asks again
    /// only after `AskAgain`.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> unanswered = new();
    static readonly TimeSpan AskAgain = TimeSpan.FromHours(1);

    /// What the terminal is with now is `pid` itself, still in the terminal it was found in. Otherwise the keys would go to a
    /// shell or another program, even with Claude Code's box still on the screen above (Ctrl+Z).
    bool InFront(int pid, string tty) => Tty(pid) == tty && Foreground(pid);
    bool Foreground(int pid) => Groups(pid) is { Own: > 0 } g && g.Own == g.Front;

    /// The window process `pid` runs in; else why it cannot be reached ("cannot terminal", "cannot not-allowed"). `asked`: the
    /// person just did, so macOS may put its question to them again.
    public (IMacWindow? Window, string? Why) Find(int pid, bool asked = false)
    {
        if (Tty(pid) is not { } tty) return (null, "cannot terminal");
        if (Tmux() is { } tmux)
        {
            string[] server = Socket(pid) is { } socket ? ["-S", socket] : [];
            var (code, listed, _) = Run(tmux, [.. server, "list-panes", "-a", "-F", "#{pane_tty} #{pane_id} #{?pane_dead,dead,live}"]);
            // A dead pane still names the terminal it had, which may be another window's by now.
            if (code == 0 && listed.Split('\n').Select(l => l.Trim().Split(' ')).FirstOrDefault(p => p is [var at, _, "live"] && at == tty) is { } pane)
                return (new TmuxPane(this, tmux, server, pane[1]), null);
        }
        if (!Apps) return (null, "cannot terminal");
        var refused = false;
        foreach (var app in new[] { App.Terminal, App.ITerm })
        {
            if (!asked && unanswered.TryGetValue(app.Id, out var since) && DateTime.UtcNow - since < AskAgain) { refused = true; continue; }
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

    const string Timeout = "timeout";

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
            if (!p.WaitForExit(60_000)) { p.Kill(); return (-1, "", Timeout); }
            return (p.ExitCode, said.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { return (-1, "", e.GetType().Name); }
    }

    static TimeSpan? SinceInput() =>
        OperatingSystem.IsMacOS() && CGEventSourceSecondsSinceLastEventType(0, uint.MaxValue) is >= 0 and < 1e9 and var s ? TimeSpan.FromSeconds(s) : null;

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
            // A placeholder has Claude Code's own cursor on its first letter, or is grey throughout: a plain first letter was typed.
            for (var i = 0; i < rows.Count; i++)
                if (Typed().Match(rows[i]) is { Success: true } m && attrs[i]?[m.Groups[1].Index] == 0x07) attrs[i] = null;
            return new(rows, attrs, width, row);
        }

        public string? Held(bool manual)
        {
            var (code, said, _) = Say("display-message", "-p", "-t", pane, "#{pane_in_mode} #{pane_synchronized}");
            var f = said.Trim().Split(' ');
            if (code != 0 || f.Length != 2) return "unreadable";
            if (f[0] != "0") return "scrolled"; // copy mode: the keys would not reach Claude Code
            if (f[1] != "0") return "synced"; // they would reach every pane
            if (manual) return null;
            // Every client, and the pane it is at: the pane may be in more than one session.
            var (listed, clients, _) = Say("list-clients", "-F", "#{client_activity} #{pane_id}");
            if (listed != 0) return "unreadable";
            var typing = clients.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().Split(' '))
                .Any(c => c.Length != 2 || c[1] == pane && !(long.TryParse(c[0], out var at) && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(at) >= RemoteControl.Away));
            return typing ? "user-active" : null;
        }

        /// tmux takes a ";" that ends an argument for the end of the command.
        public bool? Type(string text) => Say("send-keys", "-t", pane, "-l", "--", text.EndsWith(';') ? text[..^1] + "\\;" : text) is var (code, _, error)
            && code == 0 ? true : error == Timeout ? false : null;
        public bool Enter() => Say("send-keys", "-t", pane, "Enter").Code == 0;
        public void Erase(int count) => Say("send-keys", "-t", pane, "-N", count.ToString(), "BSpace");
    }

    /// `capture-pane -e` as rows and cell attributes: dimmed or grey-black text as Windows' dark grey (0x08), by which a
    /// placeholder is known; reversed (Claude Code's drawn cursor) as 0x70; everything else as plain. Rows are filled to `width`; one with wide characters proves nothing.
    internal static (List<string> Rows, List<ushort[]?> Attrs) Styled(string text, int width)
    {
        var (rows, attrs) = (new List<string>(), new List<ushort[]?>());
        var (dim, grey, filled, turned) = (false, false, false, false);
        var lines = text.Split('\n');
        foreach (var line in text.EndsWith('\n') ? lines[..^1] : lines)
        {
            var (row, cells) = (new StringBuilder(), new List<ushort>());
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] != '\u001b') { row.Append(line[i]); cells.Add((ushort)(turned ? 0x70 : (dim || grey) && !filled ? 0x08 : 0x07)); continue; }
                if (Sgr().Match(line, i) is not { Success: true } m) continue;
                var codes = m.Groups[1].Value.Split(';').Select(c => int.TryParse(c.Split(':')[0], out var n) ? n : 0).ToArray(); // "4:3": a kind of underline
                for (var k = 0; k < codes.Length; k++)
                    switch (codes[k])
                    {
                        case 0: (dim, grey, filled, turned) = (false, false, false, false); break;
                        case 2: dim = true; break;
                        case 22: dim = false; break;
                        case 7: turned = true; break;
                        case 27: turned = false; break;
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

    [GeneratedRegex("\\G\u001b\\[([0-9;:]*)m")]
    private static partial Regex Sgr();

    [GeneratedRegex("^ {0,2}[>❯][ \u00A0]+([^ \u00A0])")]
    private static partial Regex Typed();

    // ---- Terminal and iTerm ----

    /// `Tabs`: the loop over a window's (`w`) sessions, each one then `T`.
    internal sealed record App(string Kind, string Id, string Tabs, string T, string Columns, string Front, string Send, bool Holds)
    {
        public static readonly App Terminal = new("terminal", "com.apple.Terminal", "repeat with i from 1 to count of tabs of w", "tab i of w", "number of columns of tab i of w",
            "(frontmost and (index of w is 1) and (selected of tab i of w))", "do script (item 3 of argv) in tab i of w", false);
        public static readonly App ITerm = new("iterm", "com.googlecode.iterm2", "repeat with i from 1 to count of tabs of w\nrepeat with j from 1 to count of sessions of tab i of w",
            "session j of tab i of w", "columns of session j of tab i of w", "(frontmost and (id of current session of current window is id of session j of tab i of w))",
            "tell session j of tab i of w to write text (item 2 of argv) newline no", true);

        string Each(string act) => $"{Tabs}\nif tty of {T} is item 1 of argv then\n{act}\nend if\nend repeat\n{(Tabs.Contains('\n') ? "end repeat\n" : "")}";

        /// The script that acts on the one session on the terminal `item 1 of argv`, if the app is running at all. Two that name
        /// the same terminal (a finished one keeps its name) are none: nobody can say which is meant. A window without tabs is
        /// passed over.
        public string On(string act) =>
            $"on run argv\nif application id \"{Id}\" is not running then return \"none\"\ntell application id \"{Id}\"\nset n to 0\nrepeat with v in windows\ntry\n" +
            $"set w to window id (id of v)\n{Each("set n to n + 1\nset hit to id of v")}end try\nend repeat\nif n is not 1 then return \"none\"\nset w to window id hit\n{Each(act)}" +
            "end tell\nreturn \"none\"\nend run";

        public string LookScript => On($"set f to {Front}\nreturn \"found \" & ({Columns}) & \" \" & f & linefeed & (contents of {T})");
        /// Terminal enters what it types, so it types only if the screen is still the one that was read.
        public string SendScript => On(Holds ? $"{Send}\nreturn \"sent\""
            : $"considering case\nif (contents of {T}) is not (item 2 of argv) then return \"changed\"\nend considering\n{Send}\nreturn \"sent\"");
    }

    sealed class AppTab(MacWindows mac, App app, string tty) : IMacWindow
    {
        bool _front;
        ScreenText? _last;
        /// macOS was told no, or has had no answer to its question.
        public bool Refused { get; private set; }
        public string Kind => app.Kind;
        public bool Holds => app.Holds;

        /// `Failed`: it broke off, so nobody can say how far it came.
        (string? Said, bool Failed) Ask(string script, params string[] args)
        {
            var (code, said, error) = mac.Run("/usr/bin/osascript", ["-e", script, tty, .. args]);
            if (error == Timeout) mac.unanswered[app.Id] = DateTime.UtcNow; else mac.unanswered.TryRemove(app.Id, out _);
            if (code == 0) return (said.EndsWith('\n') ? said[..^1] : said, false); // osascript ends its answer with a line of its own
            var no = error.Contains("-1743", StringComparison.Ordinal);
            Refused |= no || error == Timeout;
            return (null, !no);
        }

        public ScreenText? Look()
        {
            if (Ask(app.LookScript).Said is not { } said || said.Split('\n', 2) is not [var head, var text]
                || head.Split(' ') is not ["found", var columns, var front] || !int.TryParse(columns, out var width)) return null;
            _front = front != "false";
            return _last = new([.. text.Split('\n').Select(r => r.TrimEnd('\r'))], null, width, null, text);
        }

        public string? Held(bool manual) => Look() == null ? Refused ? "not-allowed" : "unreadable"
            : !manual && _front && !(mac.Idle() >= RemoteControl.Away) ? "user-active" : null;

        public bool? Type(string text) => !Holds ? null : Ask(app.SendScript, text) switch { ("sent", _) => true, (_, true) => false, _ => null };
        public bool? Send(ScreenText seen, string line) => Holds ? false : Ask(app.SendScript, seen.Raw ?? "", line) switch { ("sent", _) => true, (_, true) => null, _ => false };
        public bool Enter() => Holds ? Type("\r") == true : _last != null && Send(_last, "") == true;
        public void Erase(int count)
        {
            if (Holds) Ask(app.SendScript, new string('\u007f', count));
        }
    }
}
