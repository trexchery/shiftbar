using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Shiftbar;

/// `shiftbar rc-nudge <pid> <session> [--manual]`: types `/remote-control` into a Claude Code window, only when that is
/// provably harmless, and prints one result line. Runs as its own short-lived process (the tray starts it), because attaching
/// to another console is per process. Every doubt types nothing:
/// 1. the window is live and not at a permission prompt (`RemoteControl.Ready` with `anyTurn`: busy or idle, the user at the
///    keyboard or not; `/remote-control` takes no turn). A carry-on keeps the strict gates: idle, quiet, the user away;
/// 2. its screen shows Claude Code's input box (a '─' rule, a '>'/'❯' prompt line, a closing rule) with nothing after the marker;
/// 3. the text goes in as one `WriteConsoleInputW`; Enter follows, as its own write, only once the box reads exactly
///    `/remote-control` and the gates still hold. Otherwise our characters are taken out again with backspaces when the box holds
///    exactly them, and left alone when it holds anything else. No Ctrl or Esc is ever sent; the one other key is Enter on the
///    highlighted "Continue" of Claude Code's "Remote Control isn't connected" dialog (`IsStaleDialog`), which has no input box to type in.
/// Results: `sent`, `refused <why>` (nothing typed), `aborted <why>` (typed, then removed), `left <why>` (typed, box not as
/// expected, nothing more done), `error <why>`. `rc-nudge --probe <pid>` reads the box only and prints its shape, never its text
/// (shiftbar.exe is a GUI program: a shell shows its line only when piped, e.g. `shiftbar.exe rc-nudge --probe 1234 | Out-String`).
/// `--carry-on` types the other line Shiftbar knows instead, `CarryOn.Line`, into a window left waiting after a usage limit
/// stopped its background agents: the same steps and results, with `CarryOn.StopOf` (the stop still stands, nobody typed,
/// nothing ran since) checked beside the gates at every look. The text is never taken from the command line.
public static partial class ConsoleNudge
{
    /// The helper process's entry (Program routes `rc-nudge` here before anything else starts). Never throws.
    public static int Run(string[] args)
    {
        var stdout = Console.OpenStandardOutput(); // taken before attaching, so the line reaches the tray's pipe
        string line;
        try
        {
            line = !OperatingSystem.IsWindows() ? "error not-windows" : args switch
            {
                ["--probe", var p] when int.TryParse(p, out var pid) => Probe(pid),
                ["--hand-over", var p, var sid, var plan, .. var more] when int.TryParse(p, out var pid) && more.All(a => a == "--manual") => HandOver(pid, sid, plan, more.Length > 0),
                [var p, var sid, .. var rest] when int.TryParse(p, out var pid) && rest.All(a => a is "--manual" or "--carry-on")
                    => Nudge(pid, sid, rest.Contains("--manual"), rest.Contains("--carry-on")),
                _ => "error usage: rc-nudge <pid> <session-id> [--manual] [--carry-on] | rc-nudge --probe <pid>",
            };
        }
        catch (Exception e) { line = "error " + e.GetType().Name; }
        finally { FreeConsole(); }
        try { stdout.Write(Encoding.UTF8.GetBytes(line + "\n")); stdout.Flush(); } catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException) { }
        return line.StartsWith("sent") || line.StartsWith("probe") ? 0 : 1;
    }

    static string Probe(int pid)
    {
        using var con = Attached.Open(pid, out var why);
        if (con == null) return "probe not-recognised: " + why;
        if (con.Read() is not { } s) return "probe not-recognised: the screen buffer could not be read";
        var box = Parse(s.Rows, s.Width, s.Attrs, cursorRow: s.CursorRow);
        var state = box.State switch { BoxState.Empty => "empty", BoxState.Text => "not-empty", _ => "not-recognised" };
        return $"probe {state}: {box.Why}; window {s.Width}x{s.Rows.Count}, cursor row {s.CursorRow + 1}; shape {Shape(s.Rows, s.Width)}";
    }

    static string Nudge(int pid, string sid, bool manual, bool carryOn = false)
    {
        // A carry-on may be owed to a `cswap run` window too, so its own record says which config dir; `/remote-control` is
        // only ever the default login's.
        var live = carryOn ? ResumeStopped.LiveSessions(ResumeStopped.ConfigDirs(null)).FirstOrDefault(l => l.Pid == pid && l.SessionId == sid) : null;
        if (carryOn && live == null) return "refused no-session";
        var dir = live?.ConfigDir ?? ResumeStopped.DefaultDir;
        AgentStop? stop = null;
        // Every look: the gates, and for a carry-on that the very stop first seen still stands.
        string? Ready()
        {
            if (RemoteControl.Ready(dir, pid, sid, manual, anyTurn: !carryOn) is { } gate) return gate;
            if (live == null) return null;
            var standing = CarryOn.StopOf(live, DateTime.UtcNow);
            if (standing == null || stop != null && standing.Limit.At != stop.Limit.At) return "no-stop";
            stop = standing;
            return null;
        }
        if (Ready() is { } busy) return "refused " + busy;
        using var con = Attached.Open(pid, out var why);
        if (con == null) return "refused " + why;
        return Nudge(con, Ready, carryOn, width => stop == null ? null : CarryOn.Line(stop, width));
    }

    /// Starts the helper (the tray's own exe) and returns its result line; never throws. `env`: extra variables (tests).
    /// `carryOn`: type `CarryOn.Line` instead of `/remote-control`.
    public static async Task<string> RunAsync(string exe, int pid, string sessionId, bool manual, IReadOnlyDictionary<string, string>? env = null, bool carryOn = false)
    {
        using var underway = Underway.Begin();
        try
        {
            // Both streams redirected: once attached, anything the helper (or the .NET runtime, on a crash) writes to an
            // unredirected stream would land on the user's Claude Code window.
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            foreach (var a in new[] { "rc-nudge", pid.ToString(), sessionId }.Concat(manual ? ["--manual"] : []).Concat(carryOn ? ["--carry-on"] : [])) psi.ArgumentList.Add(a);
            foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("not started");
            var read = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync(); // drained so a chatty crash can't block the helper
            try { await p.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token); }
            catch (OperationCanceledException) { try { p.Kill(); } catch (InvalidOperationException) { } return "error timeout"; }
            return (await read).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "error no-output";
        }
        catch (Exception e) { return "error " + e.GetType().Name; }
    }

    /// Another process's console, attached for the life of this object.
    sealed class Attached : IDisposable, ITypedWindow
    {
        ScreenText? ITypedWindow.Look() => Read() is { } s ? new(s.Rows, s.Attrs, s.Width, s.CursorRow) : null;
        bool? ITypedWindow.Type(string text) => Type(text) is var n && n == 0 ? null : n == text.Length * 2;
        bool ITypedWindow.Enter() => Key('\r', 0x0D);
        void ITypedWindow.Erase(int count) => Backspaces(count);
        bool ITypedWindow.Pending() => Pending();

        readonly SafeFileHandle _in, _out;
        Attached(SafeFileHandle i, SafeFileHandle o) => (_in, _out) = (i, o);

        public static Attached? Open(int pid, out string why)
        {
            FreeConsole();
            if (!AttachConsole((uint)pid)) { why = $"attach-failed {Marshal.GetLastWin32Error()}"; return null; }
            var i = CreateFileW("CONIN$", 0xC0000000, 3, 0, 3, 0, 0);
            var o = CreateFileW("CONOUT$", 0xC0000000, 3, 0, 3, 0, 0);
            if (!i.IsInvalid && !o.IsInvalid) { why = ""; return new(i, o); }
            i.Dispose(); o.Dispose(); FreeConsole();
            why = "console-handles-unavailable";
            return null;
        }

        public (List<string> Rows, List<ushort[]?> Attrs, int Width, int CursorRow)? Read()
        {
            if (!GetConsoleScreenBufferInfo(_out, out var info)) return null;
            var w = info.srWindow.Right - info.srWindow.Left + 1;
            if (w <= 0 || info.srWindow.Bottom < info.srWindow.Top) return null;
            var (rows, attrs) = (new List<string>(), new List<ushort[]?>());
            var (chars, cells) = (new char[w], new ushort[w]);
            for (var y = info.srWindow.Top; y <= info.srWindow.Bottom; y++)
            {
                var at = new COORD { X = info.srWindow.Left, Y = y };
                if (!ReadConsoleOutputCharacterW(_out, chars, (uint)w, at, out var n)) return null;
                rows.Add(new string(chars, 0, (int)n));
                attrs.Add(ReadConsoleOutputAttribute(_out, cells, (uint)w, at, out var m) && m == w ? (ushort[])cells.Clone() : null);
            }
            return (rows, attrs, w, info.dwCursorPosition.Y - info.srWindow.Top);
        }

        /// Every character as a key-down and key-up, in one write; the number of records written.
        public int Type(string text)
        {
            var records = text.SelectMany(c => KeyPair(c, VkKeyScanW(c) is var vk and >= 0 ? (ushort)(vk & 0xFF) : (ushort)0)).ToArray();
            return WriteConsoleInputW(_in, records, (uint)records.Length, out var n) ? (int)n : 0;
        }

        public bool Key(char c, ushort vk)
        {
            var records = KeyPair(c, vk);
            return WriteConsoleInputW(_in, records, 2, out var n) && n == 2;
        }

        public void Backspaces(int count)
        {
            var records = Enumerable.Repeat(KeyPair('\b', 0x08), count).SelectMany(x => x).ToArray();
            WriteConsoleInputW(_in, records, (uint)records.Length, out _);
        }

        /// The cursor's column and row in the visible window (rows as `Read` numbers them).
        public (int X, int Row)? Cursor() => GetConsoleScreenBufferInfo(_out, out var i)
            ? (i.dwCursorPosition.X - i.srWindow.Left, i.dwCursorPosition.Y - i.srWindow.Top) : null;

        public bool Pending() => GetNumberOfConsoleInputEvents(_in, out var n) && n > 0;

        static INPUT_RECORD[] KeyPair(char c, ushort vk)
        {
            var scan = (ushort)MapVirtualKeyW(vk, 0);
            INPUT_RECORD R(bool down) => new() { EventType = 1, Key = new KEY_EVENT_RECORD { bKeyDown = down ? 1 : 0, wRepeatCount = 1, wVirtualKeyCode = vk, wVirtualScanCode = scan, UnicodeChar = c } };
            return [R(true), R(false)];
        }

        public void Dispose()
        {
            _in.Dispose();
            _out.Dispose();
            FreeConsole();
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct COORD { public short X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SMALL_RECT { public short Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct CONSOLE_SCREEN_BUFFER_INFO { public COORD dwSize, dwCursorPosition; public ushort wAttributes; public SMALL_RECT srWindow; public COORD dwMaximumWindowSize; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct KEY_EVENT_RECORD { public int bKeyDown; public ushort wRepeatCount, wVirtualKeyCode, wVirtualScanCode; public char UnicodeChar; public uint dwControlKeyState; }
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    struct INPUT_RECORD { [FieldOffset(0)] public ushort EventType; [FieldOffset(4)] public KEY_EVENT_RECORD Key; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetConsoleScreenBufferInfo(SafeFileHandle h, out CONSOLE_SCREEN_BUFFER_INFO info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ReadConsoleOutputCharacterW(SafeFileHandle h, [Out] char[] buf, uint length, COORD at, out uint read);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadConsoleOutputAttribute(SafeFileHandle h, [Out] ushort[] buf, uint length, COORD at, out uint read);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool WriteConsoleInputW(SafeFileHandle h, INPUT_RECORD[] records, uint length, out uint written);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNumberOfConsoleInputEvents(SafeFileHandle h, out uint count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern short VkKeyScanW(char c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint MapVirtualKeyW(uint code, uint mapType);
}
