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

/// Windows' own process list and each process's parameter block, for processes of this user only: nothing is injected,
/// attached to or written. A process that cannot be opened simply has no details.
internal sealed class WindowsProcs : IProcs
{
    readonly Dictionary<int, (DateTime At, string? Cmd, string? Dir, string? Path)> _seen = [];

    public IReadOnlyDictionary<int, Proc> List()
    {
        var all = new Dictionary<int, Proc>();
        var snap = CreateToolhelp32Snapshot(2, 0);
        if (snap == -1) return all;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = Marshal.SizeOf<PROCESSENTRY32>() };
            for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                all[e.th32ProcessID] = new(e.th32ProcessID, e.th32ParentProcessID, e.szExeFile, default);
        }
        finally { CloseHandle(snap); }
        // Claude Code installed with npm (older versions) runs as node.exe.
        foreach (var p in all.Values.Where(p => p.Name.Equals("node.exe", StringComparison.OrdinalIgnoreCase)).ToList())
            if (IsClaudeCode(CommandLine(p.Pid))) all[p.Pid] = p with { Name = "claude.exe" };
        return all;
    }

    internal static bool IsClaudeCode(string? command) => command?.Replace('/', '\\').Contains(@"\@anthropic-ai\claude-code\cli.", StringComparison.OrdinalIgnoreCase) == true;

    /// When the process started; `default` when it cannot be opened.
    public static DateTime Started(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == 0) return default;
        try { return GetProcessTimes(h, out var c, out _, out _, out _) ? DateTime.FromFileTimeUtc(c) : default; }
        finally { CloseHandle(h); }
    }

    public TimeSpan? Used(int pid)
    {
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
        var at = Started(pid);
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32
    {
        public int dwSize, cntUsage, th32ProcessID;
        public nint th32DefaultHeapID;
        public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern nint CreateToolhelp32Snapshot(int flags, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(nint snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(nint snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] static extern nint OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint h);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(nint h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint h, out int code);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(nint h, long at, byte[] into, nint size, out nint read);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint h, int kind, byte[] info, int size, out int got);
}
