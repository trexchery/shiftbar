using System.Runtime.InteropServices;
using System.Text;

namespace Shiftbar.Runs;

/// One process as the run scan needs it. `StartedUtc` tells a reused pid from the process that had it.
public sealed record Proc(int Pid, int Parent, string Name, DateTime StartedUtc);

/// What the scan asks of the system. Tests hand it a made-up one.
public interface IProcs
{
    /// Every process now, by pid.
    IReadOnlyDictionary<int, Proc> List();
    string? CommandLine(int pid);
    string? Folder(int pid);
    string? ImagePath(int pid);
    /// The named environment variables a process was started with. Only the asked-for names ever leave this call: the rest
    /// of a process's environment (which can hold keys and tokens) is neither kept nor logged.
    IReadOnlyDictionary<string, string> Env(int pid, IReadOnlySet<string> names);
    /// The processor time it has used so far; null when it cannot be read.
    TimeSpan? Used(int pid);
    /// Holds the process so its exit code can be read once it ends; dispose when done with it.
    IExit? Watch(int pid);

    internal static IProcs Here() => OperatingSystem.IsMacOS() ? new MacProcs() : new WindowsProcs();
}

public interface IExit : IDisposable
{
    /// Null while it runs (or when it cannot be read).
    int? Code { get; }
}

/// Windows' own process list, asked for in one go, and each process's parameter block, for processes of this user only: nothing is injected,
/// attached to or written. A process that cannot be opened simply has no details.
internal sealed class WindowsProcs : IProcs
{
    readonly Dictionary<int, (DateTime At, string? Cmd, string? Dir, string? Path)> _seen = [];
    /// The last list, and the processor time each had used by then: asking every process for that by itself is what costs.
    volatile Dictionary<int, (Proc Proc, TimeSpan Used)> _last = [];
    byte[] _buffer = Pinned(1 << 20);

    static byte[] Pinned(int size) => GC.AllocateUninitializedArray<byte>(size, pinned: true); // the names in it are found by address

    public IReadOnlyDictionary<int, Proc> List()
    {
        var all = new Dictionary<int, Proc>(_last.Count + 16);
        var last = new Dictionary<int, (Proc, TimeSpan)>(_last.Count + 16);
        lock (_seen)
        {
            int state;
            while ((state = NtQuerySystemInformation(5 /* every process */, _buffer, _buffer.Length, out var size)) == TooSmall)
                _buffer = Pinned(Math.Max(size, _buffer.Length) + (1 << 18));
            if (state != 0) return all;
            for (var at = Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, 0); ; at += Marshal.ReadInt32(at))
            {
                var (pid, parent) = ((int)Marshal.ReadInt64(at, 80), (int)Marshal.ReadInt64(at, 88));
                var started = Marshal.ReadInt64(at, 32) is > 0 and var t ? DateTime.FromFileTimeUtc(t) : default;
                var p = _last.TryGetValue(pid, out var old) && old.Proc.StartedUtc == started && old.Proc.Parent == parent ? old.Proc
                    : new(pid, parent, Marshal.ReadIntPtr(at, 64) is not 0 and var name ? Marshal.PtrToStringUni(name, (ushort)Marshal.ReadInt16(at, 56) / 2) : "", started);
                all[pid] = p;
                last[pid] = (p, TimeSpan.FromTicks(Marshal.ReadInt64(at, 40) + Marshal.ReadInt64(at, 48)));
                if (Marshal.ReadInt32(at) == 0) break;
            }
        }
        _last = last;
        // Claude Code installed with npm (older versions) runs as node.exe.
        foreach (var p in last.Values.Where(p => p.Item1.Name.Equals("node.exe", StringComparison.OrdinalIgnoreCase)))
            if (IsClaudeCode(CommandLine(p.Item1.Pid))) all[p.Item1.Pid] = p.Item1 with { Name = "claude.exe" };
        return all;
    }

    const int TooSmall = unchecked((int)0xC0000004);

    internal static bool IsClaudeCode(string? command) => command?.Replace('/', '\\').Contains(@"\@anthropic-ai\claude-code\cli.", StringComparison.OrdinalIgnoreCase) == true;

    /// When the process started; `default` when it cannot be opened.
    public static DateTime Started(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == 0) return default;
        try { return GetProcessTimes(h, out var c, out _, out _, out _) ? DateTime.FromFileTimeUtc(c) : default; }
        finally { CloseHandle(h); }
    }

    /// As of the last list.
    public TimeSpan? Used(int pid)
    {
        if (_last.TryGetValue(pid, out var l)) return l.Used;
        var h = OpenProcess(0x1000, false, pid);
        if (h == 0) return null;
        try { return GetProcessTimes(h, out _, out _, out var k, out var u) ? TimeSpan.FromTicks(k + u) : null; }
        finally { CloseHandle(h); }
    }

    public string? CommandLine(int pid) => Read(pid)?.Cmd;
    public string? Folder(int pid) => Read(pid)?.Dir?.TrimEnd('\\');
    public string? ImagePath(int pid) => Read(pid)?.Path;

    (DateTime At, string? Cmd, string? Dir, string? Path)? Read(int pid)
    {
        var at = _last.TryGetValue(pid, out var l) ? l.Proc.StartedUtc : Started(pid);
        if (at == default) return null;
        lock (_seen)
        {
            if (_seen.TryGetValue(pid, out var s) && s.At == at) return s;
            if (_seen.Count > 4000) _seen.Clear();
        }
        string? cmd = null, dir = null, path = null;
        WithParams(pid, (h, p) =>
        {
            dir = Text(h, p + 0x38);
            path = Text(h, p + 0x60);
            cmd = Text(h, p + 0x70);
        });
        // One only just begun may not have its own written down yet: it is asked again.
        if (cmd == null && DateTime.UtcNow - at < TimeSpan.FromSeconds(10)) return (at, cmd, dir, path);
        lock (_seen) return _seen[pid] = (at, cmd, dir, path);
    }

    public IReadOnlyDictionary<string, string> Env(int pid, IReadOnlySet<string> names)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        WithParams(pid, (h, p) =>
        {
            var env = Pointer(h, p + 0x80);
            var size = Pointer(h, p + 0x3F0);
            if (env == 0 || size is <= 0 or > 1 << 20) return;
            var raw = new byte[size];
            if (!ReadProcessMemory(h, env, raw, (nint)size, out _)) return;
            var block = MemoryMarshal.Cast<byte, char>(raw);
            while (block.Length > 0)
            {
                var end = block.IndexOf('\0');
                if (end <= 0) break;
                var line = block[..end];
                var eq = line.IndexOf('=');
                if (eq > 0 && names.Contains(line[..eq].ToString())) found[line[..eq].ToString()] = line[(eq + 1)..].ToString();
                block = block[(end + 1)..];
            }
            Array.Clear(raw);
        });
        return found;
    }

    public IExit? Watch(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        return h == 0 ? null : new Held(h);
    }

    sealed class Held(nint handle) : IExit
    {
        nint _h = handle;
        public int? Code => _h != 0 && GetExitCodeProcess(_h, out var c) && c != 259 ? c : null;
        public void Dispose() { if (_h != 0) CloseHandle(_h); _h = 0; }
    }

    // ---- The process parameter block (64-bit layout; a 32-bit process has a 64-bit one too) ----

    static void WithParams(int pid, Action<nint, long> read)
    {
        var h = OpenProcess(0x0410, false, pid); // query, read memory
        if (h == 0) return;
        try
        {
            var info = new byte[48];
            if (NtQueryInformationProcess(h, 0, info, info.Length, out _) != 0) return;
            var peb = BitConverter.ToInt64(info, 8);
            var p = peb == 0 ? 0 : Pointer(h, peb + 0x20);
            if (p != 0) read(h, p);
        }
        catch (Exception e) when (e is ArgumentException or OverflowException) { }
        finally { CloseHandle(h); }
    }

    static long Pointer(nint h, long at)
    {
        var b = new byte[8];
        return ReadProcessMemory(h, at, b, 8, out _) ? BitConverter.ToInt64(b) : 0;
    }

    /// A UNICODE_STRING at `at`.
    static string? Text(nint h, long at)
    {
        var head = new byte[16];
        if (!ReadProcessMemory(h, at, head, 16, out _)) return null;
        int len = BitConverter.ToUInt16(head, 0);
        var ptr = BitConverter.ToInt64(head, 8);
        if (len == 0 || ptr == 0) return null;
        var b = new byte[len];
        return ReadProcessMemory(h, ptr, b, len, out _) ? Encoding.Unicode.GetString(b) : null;
    }

    [DllImport("kernel32.dll")] static extern nint OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(nint h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint h, out int code);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(nint h, long at, byte[] into, nint size, out nint read);
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int kind, byte[] info, int size, out int got);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint h, int kind, byte[] info, int size, out int got);
}
