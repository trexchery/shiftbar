using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Shiftbar;

/// What a hand-over types into the shell once Claude Code has left the window: the next CLI, in the stopped session's
/// folder. Written by the tray (`HandOverAsync`) to a file under Shiftbar's own folder; the helper never takes it from its
/// command line. `Stop`: the limit error the window was stopped at, so a window that moved on since is left alone; null: the
/// window is no stopped one, only an idle one its owner wants elsewhere. `CopyTo`: the config folder its conversation is to be
/// resumed in, copied there once Claude Code has written the last of it.
public sealed record HandOverPlan(string Exe, string[] Args, string Cwd, DateTimeOffset? Stop, string? CopyTo = null);

/// `shiftbar rc-nudge --hand-over <pid> <session> <plan>`: carries a Claude Code window that stopped at a usage limit, with
/// every Claude account out, on in the next CLI in the same window. Every doubt before Claude Code exits changes nothing:
/// 1. the window's own turn stopped at that limit and nobody typed since (`CarryOn.StopOf`, `Own`, at `Stop`), it is idle,
///    and the user is away (`RemoteControl.Ready`);
/// 2. Claude Code runs under an interactive shell of the same console (PowerShell or cmd), which gets the window back when
///    it exits: without one the tab would close, so the tray opens a new window instead;
/// 3. `/exit` goes in as `/remote-control` does (empty box, read back exactly before Enter); then, once Claude Code has gone
///    and the shell shows its prompt with nothing typed, the next CLI's command line is typed, read back, and entered.
/// Results as `rc-nudge`'s, plus `exited <why>`: Claude Code left, but the command line was not entered (the tray then opens
/// the next CLI in a new window, as it would have anyway).
public static partial class ConsoleNudge
{
    static readonly string[] Shells = ["pwsh", "powershell", "cmd"];

    static string HandOver(int pid, string sid, string planPath, bool manual = false)
    {
        if (ReadPlan(planPath) is not { } plan) return "refused no-plan";
        var live = ResumeStopped.LiveSessions(ResumeStopped.ConfigDirs(null)).FirstOrDefault(l => l.Pid == pid && l.SessionId == sid);
        if (live == null) return "refused no-session";
        string? Ready() => RemoteControl.Ready(live.ConfigDir, pid, sid, manual)
            ?? (plan.Stop == null ? StillIdle(live) ? null : "busy" : CarryOn.StopOf(live, DateTime.UtcNow) is { Own: true } s && s.Limit.At == plan.Stop ? null : "no-stop");
        if (Ready() is { } busy) return "refused " + busy;
        using var con = Attached.Open(pid, out var why);
        if (con == null) return "refused " + why;
        var console = ConsoleProcesses();
        if (ShellOf(pid, console, ResumeStopped.ParentOf, ResumeStopped.NameOf) is not { } shell) return "refused no-shell";
        if (Line(ResumeStopped.NameOf(shell)!, plan) is not { } line) return "refused unquotable";
        if (con.Read() is not { } s) return "refused unreadable";
        if (Parse(s.Rows, s.Width, s.Attrs, cursorRow: s.CursorRow).State != BoxState.Empty) return "refused not-empty";
        // Copied once before anything is typed: a folder that cannot be written changes nothing.
        if (plan.CopyTo != null && !Copied(live, plan.CopyTo)) return "refused copy-failed";
        const string exit = "/exit";
        if (Ready() is { } late) return "refused " + late;
        // Something else in the box is the person's, typed at the same moment: nothing is taken away.
        if (con.Type(exit) != exit.Length * 2 || WaitFor(con, b => b.Text == exit)?.Text != exit) return "left mismatch";
        if (Ready() is { } changed) return Remove(con, exit, changed);
        if (con.Read() is not { } last || Parse(last.Rows, last.Width, typed: true).Text != exit) return "left mismatch";
        if (!con.Key('\r', 0x0D)) return Remove(con, exit, "enter-failed");
        try { using var claude = Process.GetProcessById(pid); if (!claude.WaitForExit(20_000)) return "left still-running"; }
        catch (ArgumentException) { } // already gone
        if (plan.CopyTo != null) Copied(live, plan.CopyTo); // with what it wrote on its way out
        return Prompted(con) is { } prompt ? TypeLine(con, prompt, line) : "exited no-prompt";
    }

    /// Idle by its own record, read now: a shell command or an agent still going in the background says otherwise.
    static bool StillIdle(LiveSession s) =>
        ResumeStopped.LiveSessions([(s.ConfigDir, null)]).Any(l => l.Pid == s.Pid && l.SessionId == s.SessionId && l.Status == "idle");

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

    static HandOverPlan? ReadPlan(string path)
    {
        try { return JsonSerializer.Deserialize<HandOverPlan>(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
        finally { try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// Waits up to 10 s for the shell's prompt: the cursor on a row ending in '>' (and a space), nothing after it on the
    /// screen. Its row and the column typing starts at.
    static (int Row, int X)? Prompted(Attached con)
    {
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 10_000; Thread.Sleep(200))
            if (con.Read() is { } s && con.Cursor() is { } c && AtPrompt(s.Rows, c.Row, c.X)) return (c.Row, c.X);
        return null;
    }

    static string TypeLine(Attached con, (int Row, int X) prompt, string line)
    {
        if (con.Type(line) != line.Length * 2) return "exited write-failed";
        string? typed = null;
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 3000 && typed?.StartsWith(line) != true; Thread.Sleep(100))
            typed = con.Read() is { } s ? TypedAfter(s.Rows, prompt.Row, prompt.X) : null;
        if (typed?.StartsWith(line) != true)
        {
            con.Backspaces(line.Length);
            return "exited mismatch";
        }
        return con.Key('\r', 0x0D) ? "sent" : "exited enter-failed";
    }

    /// The interactive shell Claude Code `pid` runs under: its nearest ancestor that is PowerShell or cmd and shares the
    /// console (a `cswap run` in between is fine). Null: none, so nothing would get the window back.
    public static int? ShellOf(int pid, IReadOnlyCollection<int> console, Func<int, int?> parentOf, Func<int, string?> nameOf)
    {
        var seen = new HashSet<int> { pid };
        for (var p = parentOf(pid); p is { } id && console.Contains(id) && seen.Add(id); p = parentOf(id))
            if (nameOf(id) is { } name && Shells.Contains(name)) return id;
        return null;
    }

    /// The command line for `shell` ("pwsh", "powershell" or "cmd"): into the folder, then the CLI. Null: not quotable there.
    public static string? Line(string shell, HandOverPlan plan)
    {
        string[] all = [plan.Cwd, plan.Exe, .. plan.Args];
        if (all.Any(a => a.Any(char.IsControl))) return null;
        if (shell is "pwsh" or "powershell")
        {
            static string Q(string a) => "'" + System.Text.RegularExpressions.Regex.Replace(a, "['\u2018\u2019\u201A\u201B]", "$0$0") + "'"; // a curly one ends it too
            return $"Set-Location -LiteralPath {Q(plan.Cwd)}; & {Q(plan.Exe)} {string.Join(' ', plan.Args.Select(Q))}".TrimEnd();
        }
        if (shell != "cmd" || all.Any(a => a.IndexOfAny(['"', '%', '^', '!']) >= 0)) return null;
        return $"cd /d \"{plan.Cwd}\" && \"{plan.Exe}\" {string.Join(' ', plan.Args.Select(a => $"\"{a}\""))}".TrimEnd();
    }

    /// The cursor sits right after a shell prompt ("PS C:\x> ", "C:\x>") with nothing after it on screen.
    public static bool AtPrompt(IReadOnlyList<string> rows, int row, int x)
    {
        if (row < 0 || row >= rows.Count || x <= 0 || x > rows[row].Length) return false;
        var before = rows[row][..x].TrimEnd();
        return before.EndsWith('>') && rows[row][x..].Trim().Length == 0 && rows.Skip(row + 1).All(r => r.Trim().Length == 0);
    }

    /// What follows the prompt: the rest of its row and the rows under it (a long line wraps at the full width), trailing
    /// blanks dropped. A dimmed prediction may follow what was typed, so callers check the start.
    public static string TypedAfter(IReadOnlyList<string> rows, int row, int x) =>
        row < 0 || row >= rows.Count ? "" : string.Concat(rows.Skip(row).Select((r, i) => i == 0 ? (x <= r.Length ? r[x..] : "") : r)).TrimEnd();

    /// A refusal that time may lift: the window not quiet yet (its stop not counted until then), or the user at the keyboard.
    public static bool HandOverWaits(string result) => result is "refused recent-activity" or "refused user-active" or "refused no-stop";

    static int[] ConsoleProcesses()
    {
        var ids = new uint[64];
        var n = GetConsoleProcessList(ids, (uint)ids.Length);
        return [.. ids.Take((int)Math.Min(n, (uint)ids.Length)).Select(i => (int)i)];
    }

    /// Writes the plan, runs the helper (the tray's own exe) and returns its result line; never throws. `manual` (skips the
    /// away check) and `env` are for tests.
    public static async Task<string> HandOverAsync(string exe, int pid, string sessionId, HandOverPlan plan, bool manual = false, IReadOnlyDictionary<string, string>? env = null, string? dir = null)
    {
        using var underway = Underway.Begin();
        try
        {
            dir ??= Path.Combine(DockSettings.Dir, "hand-over");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(plan));
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            foreach (var a in new[] { "rc-nudge", "--hand-over", pid.ToString(), sessionId, path }.Concat(manual ? ["--manual"] : [])) psi.ArgumentList.Add(a);
            foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("not started");
            var read = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            try { await p.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token); }
            catch (OperationCanceledException) { try { p.Kill(); } catch (InvalidOperationException) { } return "error timeout"; }
            try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return (await read).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "error no-output";
        }
        catch (Exception e) { return "error " + e.GetType().Name; }
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern uint GetConsoleProcessList([Out] uint[] ids, uint count);
}
