using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Shiftbar;

/// What a window shows just now. `Attrs`: each row's cell attributes, where the terminal tells them. `CursorRow`: null when it
/// does not. `Raw`: its text as the terminal gave it, for a terminal that compares before it types.
public sealed record ScreenText(IReadOnlyList<string> Rows, IReadOnlyList<ushort[]?>? Attrs, int Width, int? CursorRow, string? Raw = null);

/// A window that can be read and typed into: a Windows console (`ConsoleNudge.Attached`), or on macOS a tab of Terminal or iTerm
/// or a tmux pane.
public interface ITypedWindow
{
    ScreenText? Look();
    /// False: what is typed is entered with it (Terminal.app), so only `Send` is used.
    bool Holds => true;
    /// Types `text` without entering it. Null: nothing went in; false: only a part did, or nobody can say.
    bool? Type(string text);
    bool Enter();
    void Erase(int count);
    /// Keys nobody has read yet.
    bool Pending() => false;
    /// For a window that does not `Holds`: types `line` and Return, only if the screen is still `seen`. False: it was not, and
    /// nothing went in; null: nobody can say.
    bool? Send(ScreenText seen, string line) => false;
}

/// What a hand-over types into the shell once Claude Code has left the window: the next CLI, in the stopped session's
/// folder. Written by the tray (`HandOverAsync`) to a file under Shiftbar's own folder; the helper never takes it from its
/// command line. `Stop`: the limit error the window was stopped at, so a window that moved on since is left alone; null: the
/// window is no stopped one, only an idle one its owner wants elsewhere. `CopyTo`: the config folder its conversation is to be
/// resumed in, copied there once Claude Code has written the last of it.
public sealed record HandOverPlan(string Exe, string[] Args, string Cwd, DateTimeOffset? Stop, string? CopyTo = null);

/// The rules for typing into a Claude Code window, the same on Windows and macOS: what its input box is, when it is empty, and
/// the steps from there to Enter. Reaching the window is each system's own (`ITypedWindow`).
public static partial class ConsoleNudge
{
    public const string Command = "/remote-control";
    /// Input rows a box may span, and non-blank rows allowed under an empty one (status line, hints): more is a menu or a dialog.
    const int MaxInputRows = 12, MaxBelow = 6;

    public enum BoxState { Empty, Text, Unrecognised }

    /// What the screen shows: `Text` is what follows the prompt marker (continuation rows joined by '\n'), `Chars` its
    /// non-blank characters; `Why` describes the box's shape without any of its text.
    public sealed record Box(BoxState State, string Why, string Text = "", int Chars = 0);

    /// Under the box: a running turn's hint, a dialog or a menu. Above it only the spinner's hint counts: those rows are
    /// usually the end of the last reply, whose words prove nothing.
    static readonly Regex Busy = new(@"esc to interrupt|esc to cancel|do you want|❯\s*\d+\.", RegexOptions.IgnoreCase),
        Running = new(@"esc to interrupt|esc to cancel", RegexOptions.IgnoreCase),
        Dialog = new(@"esc to cancel|do you want|❯\s*\d+\.", RegexOptions.IgnoreCase);

    /// Finds Claude Code's input box, the bottom-most '─' rule directly above a prompt line, and reads it. `attrs` (each row's
    /// cell attributes) may prove the text after the marker is a dimmed placeholder; without that proof any text is text.
    /// `typed`: read after our typing, when an autocomplete list may sit under the box. `cursorRow` (the console cursor's row
    /// in `rows`): a box above it on screen is the frame being drawn only when the cursor is at or under its top rule.
    /// `anyTurn`: a running turn is no reason to refuse (the `/remote-control` nudge: Claude Code takes it in the box at any
    /// time); menus and dialogs still are.
    public static Box Parse(IReadOnlyList<string> rows, int width, IReadOnlyList<ushort[]?>? attrs = null, bool typed = false, int? cursorRow = null, bool anyTurn = false)
    {
        var raw = rows.Select(r => r.Replace('\0', ' ')).ToList();
        var r = raw.Select(x => x.TrimEnd()).ToList();
        if (r.Count == 0 || width <= 0) return new(BoxState.Unrecognised, "empty screen");
        var top = -1;
        for (var i = r.Count - 1; i >= 1 && top < 0; i--) if (MarkerAt(r[i]) >= 0 && IsRule(r[i - 1], width)) top = i - 1;
        if (top < 0) return new(BoxState.Unrecognised, $"no rule followed by a prompt line in {r.Count} rows (width {width})");
        if (cursorRow is { } c && (c < top || c >= r.Count))
            return new(BoxState.Unrecognised, $"cursor row {c + 1} is not at or under the box at row {top + 1} of {r.Count} (an old frame?)");
        var prompt = top + 1;
        var end = -1;
        for (var j = prompt + 1; j < Math.Min(r.Count, prompt + 1 + MaxInputRows) && end < 0; j++) if (IsRule(r[j], width)) end = j;
        if (end < 0) return new(BoxState.Unrecognised, $"prompt line at row {prompt + 1} of {r.Count} has no closing rule");
        var above = r.Skip(Math.Max(0, top - 3)).Take(Math.Min(3, top));
        var under = r.Skip(end + 1).ToList();
        if (!anyTurn && above.Any(Running.IsMatch) || !typed && under.Any((anyTurn ? Dialog : Busy).IsMatch)) return new(BoxState.Unrecognised, "a running turn, menu or dialog is showing");
        var below = under.Count(x => x.Trim().Length > 0);
        if (!typed && below > MaxBelow) return new(BoxState.Unrecognised, $"{below} rows below the box (a menu?)");
        var marker = MarkerAt(r[prompt]);
        var lines = new[] { r[prompt][(marker + 1)..] }.Concat(r.Skip(prompt + 1).Take(end - prompt - 1)).Select(x => x.Trim()).ToList();
        while (lines.Count > 1 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var text = string.Join('\n', lines);
        var chars = text.EnumerateRunes().Count(c => !Rune.IsWhiteSpace(c));
        var shape = $"prompt-line found at row {prompt + 1} of {r.Count} (width {width}), marker U+{(int)r[prompt][marker]:X4}, {end - prompt - 1} input row(s), " +
                    $"{chars} chars after marker, {below} row(s) below the box";
        if (chars == 0) return new(BoxState.Empty, shape);
        if (!typed && Placeholder(raw[prompt], attrs?.ElementAtOrDefault(prompt), marker, width, lines.Count))
            return new(BoxState.Empty, shape + ", a dimmed placeholder");
        return new(BoxState.Text, shape + (attrs?.ElementAtOrDefault(prompt) is { } a && a.Length > marker + 2 ? $", attr 0x{a[marker + 2]:X4} after marker" : ""), text, chars);
    }

    /// A placeholder is only proven when it fills one row of narrow characters (cells and characters line up) and every cell
    /// of it but the first (Claude Code's drawn cursor) is dark grey on the default background.
    static bool Placeholder(string row, ushort[]? attrs, int marker, int width, int rows)
    {
        if (attrs == null || rows != 1 || row.Length != width || attrs.Length != width || row.Any(char.IsSurrogate)) return false;
        var cells = Enumerable.Range(marker + 1, width - marker - 1).Where(i => row[i] != ' ').Skip(1).ToList();
        return cells.Count > 0 && cells.All(i => (attrs[i] & 0xFF) == 0x08);
    }

    /// Where a prompt line's marker is ('>' or '❯' after at most two spaces, then a space or nothing), else -1. Claude Code
    /// 2.1.317+ draws a no-break space (U+00A0) after the marker once the box holds text, a plain space while it is empty.
    static int MarkerAt(string row)
    {
        var i = 0;
        while (i < row.Length && i < 2 && row[i] == ' ') i++;
        return i < row.Length && (row[i] is '>' or '❯') && (i + 1 == row.Length || row[i + 1] is ' ' or '\u00A0') ? i : -1;
    }

    /// A full-width '─' rule. Claude Code 2.1.317 labels the box's top rule near its right end ("───…─── auto-mode ─"), so a
    /// rule may carry a label in its last quarter, after an unbroken run of '─' over three quarters of the width, and must
    /// end with '─'. A rule broken earlier (or a row that merely contains dashes) is no rule.
    static bool IsRule(string row, int width)
    {
        var t = row.Trim();
        var lead = t.TakeWhile(c => c == '─').Count();
        return t.Length >= Math.Max(8, width / 2) && t[^1] == '─' && (lead == t.Length || lead >= Math.Max(8, width * 3 / 4));
    }

    /// The probe's redacted outline of the last 20 drawn rows: R rule, P prompt line, t anything else, . blank.
    public static string Shape(IReadOnlyList<string> rows, int width)
    {
        var s = string.Concat(rows.Select(x => x.Replace('\0', ' ').TrimEnd()).Select(x => x.Length == 0 ? '.' : IsRule(x, width) ? 'R' : MarkerAt(x) >= 0 ? 'P' : 't')).TrimEnd('.');
        return s[Math.Max(0, s.Length - 20)..];
    }

    /// Types `/remote-control`, or for a carry-on the line `line` words, into a window that passed `ready` (null: it may be
    /// typed into now) once. Results as `ConsoleNudge`'s.
    internal static string Nudge(ITypedWindow con, Func<string?> ready, bool carryOn, Func<int, string?>? line = null)
    {
        if (con.Look() is not { } s) return "refused unreadable";
        if (!carryOn && IsStaleDialog(s.Rows)) return Dismiss(con); // it replaces the input box: nothing could be typed under it
        var box = Parse(s.Rows, s.Width, s.Attrs, cursorRow: s.CursorRow, anyTurn: !carryOn);
        if (box.State != BoxState.Empty) return "refused " + (box.State == BoxState.Text ? "not-empty" : "unrecognised");
        // The bare command, no title: a line that wrapped could not be read back as typed.
        var cmd = carryOn ? line?.Invoke(s.Width - 8) : Command;
        if (cmd == null || cmd.Length + 8 > s.Width) return "refused too-narrow";
        if (Submit(con, cmd, ready, !carryOn) is var result && result != "sent") return result;
        // Typed before Claude Code had turned the old connection off, it answers with its "isn't connected" dialog a moment
        // later: closed again here, and the tray types the command once more after `RcReconnect.DismissWait`.
        if (!carryOn)
            for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 3000; Thread.Sleep(200))
                if (con.Look() is { } z && IsStaleDialog(z.Rows)) return Dismiss(con);
        return "sent";
    }

    /// Puts `cmd` into the empty input box and enters it, only once the box reads exactly `cmd` and `ready` still holds.
    internal static string Submit(ITypedWindow con, string cmd, Func<string?> ready, bool anyTurn = false)
    {
        if (ready() is { } late) return "refused " + late; // right before typing
        if (!con.Holds) return SendWhole(con, cmd, ready);
        var written = con.Type(cmd);
        if (written == null) return "refused write-failed";
        var after = WaitFor(con, b => b.Text == cmd, anyTurn);
        if (written != true || after?.Text != cmd)
            return after?.State == BoxState.Empty && con.Pending() ? "left pending-input"
                : "left " + (after == null ? "unreadable" : after.Text.StartsWith(cmd) ? "mismatch-after-command" : "mismatch");
        if (ready() is { } changed) return Remove(con, cmd, changed, anyTurn);
        // `ready` reads files for a while: the box is read once more, with nothing slow between this and Enter.
        if (con.Look() is not { } last) return "left unreadable";
        if (Parse(last.Rows, last.Width, typed: true, anyTurn: anyTurn).Text != cmd) return "left mismatch";
        if (!con.Enter()) return Remove(con, cmd, "enter-failed", anyTurn);
        return "sent";
    }

    /// For a terminal that can only type with Return (Terminal.app): the box is read again and must be empty, and the terminal
    /// types only if its screen is still that very one. Claude Code may take the two as a paste and keep the line in its box:
    /// then it is entered once it reads exactly so, as everywhere else. What may have gone in is never typed again ("left").
    static string SendWhole(ITypedWindow con, string cmd, Func<string?> ready)
    {
        if (con.Look() is not { } s) return "refused unreadable";
        if (Parse(s.Rows, s.Width, s.Attrs, cursorRow: s.CursorRow).State != BoxState.Empty) return "refused not-empty";
        if (con.Send(s, cmd) is not { } went) return "left unknown";
        if (!went) return "refused changed";
        Thread.Sleep(300); // Claude Code draws what it took a moment later: the box would still read as empty
        var after = WaitFor(con, b => b.State == BoxState.Empty || b.Text == cmd, true);
        if (after == null) return "left unreadable";
        // No box: it was entered, and Claude Code left (`/exit`) or shows a dialog of its own, which the caller looks for.
        if (after.State != BoxState.Text) return "sent";
        if (after.Text != cmd) return "left mismatch";
        if (ready() is { } changed) return "left " + changed;
        if (con.Look() is not { } last || Parse(last.Rows, last.Width, typed: true, anyTurn: true).Text != cmd) return "left mismatch";
        return con.Send(last, "") == true ? "sent" : "left enter-failed";
    }

    /// Claude Code's own dialog after a login change while Remote Control was on: "Remote Control isn't connected", with
    /// "Disconnect this session" and "Continue" under it. True only when "Continue" is the highlighted choice, so that Enter
    /// can never pick "Disconnect this session".
    public static bool IsStaleDialog(IReadOnlyList<string> rows)
    {
        var r = rows.Select(x => x.Replace('\0', ' ').Trim()).ToList();
        return r.Any(x => StaleTitle.IsMatch(x)) && r.Any(x => x.StartsWith("Disconnect this session", StringComparison.Ordinal) || x.StartsWith("❯ Disconnect this session", StringComparison.Ordinal))
            && r.Any(x => StaleContinue.IsMatch(x));
    }

    static readonly Regex StaleTitle = new(@"Remote Control isn.t connected", RegexOptions.IgnoreCase),
        StaleContinue = new(@"^❯\s*Continue$");

    /// Presses Enter on the dialog's highlighted "Continue" and waits (3 s) for it to go. `dismissed` when it went.
    static string Dismiss(ITypedWindow con)
    {
        if (!con.Enter()) return "refused stale-dialog";
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 3000; Thread.Sleep(100))
            if (con.Look() is { } s && !IsStaleDialog(s.Rows)) return "dismissed stale-dialog";
        return "refused stale-dialog";
    }

    /// Takes our characters out of a box that holds exactly them.
    static string Remove(ITypedWindow con, string cmd, string why, bool anyTurn = false)
    {
        con.Erase(cmd.Length);
        return WaitFor(con, b => b.State == BoxState.Empty, anyTurn)?.State == BoxState.Empty ? "aborted " + why : "left " + why;
    }

    /// Re-reads the box (as typed) until `done` or 3 s; the last reading, null when unreadable.
    static Box? WaitFor(ITypedWindow con, Func<Box, bool> done, bool anyTurn = false)
    {
        Box? last = null;
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 3000; Thread.Sleep(100))
        {
            if (con.Look() is not { } s) return null;
            last = Parse(s.Rows, s.Width, typed: true, anyTurn: anyTurn);
            if (done(last)) return last;
        }
        return last;
    }
}
