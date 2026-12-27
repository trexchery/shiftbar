using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Shiftbar;

/// What is done in a window: the macOS side of `ConsoleNudge`'s `rc-nudge` and hand-over, with the same answers.
internal sealed partial class MacWindows
{
    /// As `shiftbar rc-nudge` on Windows: for a person to see whether their terminal can be reached, or to try it on one window.
    public static int Command(string[] args)
    {
        string said;
        if (args is ["--probe", var probed] && int.TryParse(probed, out var at)) { Console.WriteLine(new MacWindows().Probe(at)); return 0; }
        if (args is [var named, var sid, .. var more] && int.TryParse(named, out var pid) && more.All(a => a is "--manual" or "--carry-on"))
            said = new MacWindows().Nudge(pid, sid, more.Contains("--manual"), more.Contains("--carry-on"));
        else said = "error usage: rc-nudge <pid> <session-id> [--manual] [--carry-on] | rc-nudge --probe <pid>";
        Console.WriteLine(said);
        return said == "sent" ? 0 : 1;
    }

    /// Types `/remote-control` (or, `carryOn`, `CarryOn.Line`) into the window of `pid`, only when that is provably harmless.
    /// `dirs`: the config folders a carry-on's window may be in.
    public string Nudge(int pid, string sid, bool manual, bool carryOn, Func<IEnumerable<(string Dir, int? Account)>>? dirs = null)
    {
        var live = carryOn ? ResumeStopped.LiveSessions(dirs?.Invoke() ?? ResumeStopped.ConfigDirs(null)).FirstOrDefault(l => l.Pid == pid && l.SessionId == sid) : null;
        if (carryOn && live == null) return "refused no-session";
        var dir = live?.ConfigDir ?? Folder();
        var tty = Tty(pid);
        var (window, why) = Find(pid, asked: manual);
        if (window == null) return why!;
        // A terminal that enters what it types (Terminal.app) cannot take it back, so it gets it only into an idle window:
        // nothing may come up there by itself between the last look and Return. For `/remote-control` that means no turn and no
        // background agents; the carry-on line's own rule (`CarryOn.StopOf`) already knows that nothing in the window works.
        var idle = carryOn || !window.Holds;
        AgentStop? stop = null;
        string? Ready()
        {
            if (window.Held(manual) is { } held) return held;
            if (RemoteControl.Ready(dir, pid, sid, manual || !carryOn, anyTurn: !idle, Idle) is { } gate) return gate;
            if (!window.Holds && !carryOn && ResumeStopped.LiveSessions([(dir, null)]).Any(l => l.Pid == pid && l.Status == "busy")) return "busy";
            if (VimKeys(dir, window)) return "vim-keys";
            if (live != null)
            {
                var standing = CarryOn.StopOf(live, DateTime.UtcNow);
                if (standing == null || stop != null && standing.Limit.At != stop.Limit.At) return "no-stop";
                stop = standing;
            }
            return InFront(pid, tty!) ? null : "not-in-front"; // last, with nothing slow after it
        }
        if (Ready() is { } busy) return "refused " + busy;
        using var underway = Underway.Begin(); // no update in the middle of a line on its way
        return ConsoleNudge.Nudge(window, Ready, carryOn, width => stop == null ? null : CarryOn.Line(stop, width));
    }

    /// Whether the window of `pid` can be read, and its box's shape, never its text.
    public string Probe(int pid)
    {
        var (window, why) = Find(pid);
        if (window?.Look() is not { } s) return "probe not-recognised: " + (why ?? "unreadable");
        var box = ConsoleNudge.Parse(s.Rows, s.Width, s.Attrs, cursorRow: s.CursorRow);
        var state = box.State switch { ConsoleNudge.BoxState.Empty => "empty", ConsoleNudge.BoxState.Text => "not-empty", _ => "not-recognised" };
        return $"probe {state} ({window.Kind}): {box.Why}; idle {Idle()?.TotalSeconds:0} s; held {window.Held(manual: false) ?? "no"}; shape {ConsoleNudge.Shape(s.Rows, s.Width)}";
    }

    /// Ends the window's claude with `/exit` and types `plan`'s command at its shell's prompt. `exited <why>`: Claude Code
    /// left but the line was not entered, so the caller opens a new window instead.
    public string HandOver(LiveSession s, HandOverPlan plan, IReadOnlyList<string> prefix, Func<int, bool>? waitForExit = null, int promptMs = 10_000)
    {
        using var underway = Underway.Begin();
        var tty = Tty(s.Pid);
        var (window, why) = Find(s.Pid);
        if (window == null) return why!;
        string? Ready() => window.Held(manual: false) ?? RemoteControl.Ready(s.ConfigDir, s.Pid, s.SessionId, manual: true)
            ?? (VimKeys(s.ConfigDir, window) ? "vim-keys" : null)
            ?? (ResumeStopped.LiveSessions([(s.ConfigDir, null)]).Any(l => l.Pid == s.Pid && l.SessionId == s.SessionId && l.Status == "idle") ? null : "busy")
            ?? (InFront(s.Pid, tty!) ? null : "not-in-front");
        if (Ready() is { } busy) return "refused " + busy;
        if (ShellOf(s.Pid) is not { } shell) return "refused no-shell";
        if (Line(plan, prefix, NameOf(shell)?.TrimStart('-')) is not { } line) return "refused unquotable";
        if (window.Look() is not { } screen) return "refused unreadable";
        if (ConsoleNudge.Parse(screen.Rows, screen.Width, screen.Attrs, cursorRow: screen.CursorRow).State != ConsoleNudge.BoxState.Empty) return "refused not-empty";
        // Copied once before anything is typed: a folder that cannot be written changes nothing.
        if (plan.CopyTo != null && !Copied(s, plan.CopyTo)) return "refused copy-failed";
        if (ConsoleNudge.Submit(window, "/exit", Ready) is var exit && exit != "sent") return exit;
        if (!(waitForExit ?? Gone)(s.Pid)) return "left still-running";
        if (plan.CopyTo != null) Copied(s, plan.CopyTo); // with what it wrote on its way out
        return Prompted(window, shell, promptMs) is { } prompt ? TypeLine(window, prompt, line) : "exited no-prompt";
    }

    static bool Gone(int pid)
    {
        try { using var claude = Process.GetProcessById(pid); return claude.WaitForExit(20_000); }
        catch (ArgumentException) { return true; }
    }

    static bool Copied(LiveSession s, string dir)
    {
        try
        {
            if (ResumeStopped.TranscriptOf(s.ConfigDir, s.SessionId, s.Cwd) is not { } transcript) return false;
            ResumeStopped.CopyTranscript(new(s.Pid, s.SessionId, s.Cwd, s.ConfigDir, s.Account, transcript), dir);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public Func<int, int?> ParentOf { get; init; } = ResumeStopped.ParentOf;
    public Func<int, string?> NameOf { get; init; } = ResumeStopped.NameOf;
    static readonly string[] Shells = ["zsh", "bash", "fish", "sh", "dash", "ksh", "tcsh"];

    /// The nearest shell above Claude Code that a person types into: what gets the window back when it exits. It is in the same
    /// terminal, and gave Claude Code a process group of its own; the shell of a script that started it did not, and what such
    /// a script does or asks next is not known.
    int? ShellOf(int pid)
    {
        if (Tty(pid) is not { } tty || Groups(pid) is not { } own) return null;
        for (var (p, n) = (ParentOf(pid), 0); p is { } id && n < 6 && Tty(id) == tty; p = ParentOf(id), n++)
            if (NameOf(id) is { } name && Shells.Contains(name.TrimStart('-')) && Groups(id) is { } g && g.Own != own.Own) return id;
        return null;
    }

    /// Whether Claude Code's vim keys are on and its box is not taking text ("-- INSERT --" is not on the screen): letters
    /// would be commands there.
    static bool VimKeys(string dir, IMacWindow window)
    {
        string[] files = [Path.Combine(dir, "settings.json"), Path.Combine(dir, ".claude.json"), .. dir == ResumeStopped.DefaultDir ? [Path.Combine(StoreSecurity.UserProfile, ".claude.json")] : Array.Empty<string>()];
        var on = files.Any(f =>
        {
            try { return File.Exists(f) && VimMode().IsMatch(File.ReadAllText(f)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        });
        return on && window.Look()?.Rows.Any(r => r.Contains("-- INSERT --", StringComparison.Ordinal)) != true;
    }

    [GeneratedRegex("\"editorMode\"\\s*:\\s*\"vim\"")]
    private static partial Regex VimMode();

    /// The command line for `shell`: into the folder, then the CLI. Null: it holds a character that cannot be typed there.
    internal static string? Line(HandOverPlan plan, IReadOnlyList<string> prefix, string? shell = null)
    {
        string[] all = [plan.Cwd, plan.Exe, .. prefix, .. plan.Args];
        if (all.Any(a => a.Any(char.IsControl))) return null;
        if (shell == "tcsh" && all.Any(a => a.Contains('!'))) return null; // it recalls old lines even inside quotes
        // Inside quotes fish alone reads a backslash: a name ending in one would end the quote too late.
        string Q(string a) => "'" + (shell == "fish" ? a.Replace("\\", "\\\\") : a).Replace("'", "'\\''") + "'";
        return $"cd -- {Q(plan.Cwd)} && {string.Join(' ', all.Skip(1).Select(Q))}";
    }

    /// Whether the last drawn row is a shell's bare prompt: it ends in one of the usual marks, with nothing typed after it.
    /// A prompt that ends otherwise is not known for one.
    internal static int? PromptRow(IReadOnlyList<string> rows)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            var row = rows[i].TrimEnd();
            if (row.Length > 0) return row[^1] is '%' or '$' or '#' or '>' or '❯' ? i : null;
        }
        return null;
    }

    /// Waits for the shell's prompt, the same on two looks running, while the shell is what the terminal waits for: not a
    /// command of its own.
    (ScreenText Screen, int Row)? Prompted(IMacWindow window, int shell, int ms)
    {
        string? before = null;
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < ms; Thread.Sleep(200))
        {
            if (window.Look() is not { } s || PromptRow(s.Rows) is not { } row || s.CursorRow is { } at && at != row || !Foreground(shell)) { before = null; continue; }
            var now = string.Join('\n', s.Rows);
            if (now == before) return (s, row);
            before = now;
        }
        return null;
    }

    static string TypeLine(IMacWindow window, (ScreenText Screen, int Row) prompt, string line)
    {
        if (!window.Holds) return window.Send(prompt.Screen, line) switch { true => "sent", false => "exited changed", _ => "left unknown" };
        if (window.Type(line) != true) return "exited write-failed";
        // A long line wraps: blanks are left out of the comparison, and a dimmed suggestion may follow what was typed.
        static string Solid(string t) => string.Concat(t.Where(c => !char.IsWhiteSpace(c)));
        var want = Solid(prompt.Screen.Rows[prompt.Row] + line);
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 3000; Thread.Sleep(100))
            if (window.Look() is { } s && Solid(string.Concat(s.Rows.Skip(prompt.Row))).StartsWith(want, StringComparison.Ordinal))
                return window.Enter() ? "sent" : "left enter-failed"; // it may run: no second window is opened
        window.Erase(line.Length);
        return "exited mismatch";
    }
}
