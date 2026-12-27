using System.Runtime.InteropServices;
using System.Text;

namespace Shiftbar.Runs;

/// macOS's own process list, for processes of this user only (the system gives no details of others'): nothing is attached
/// to or written. An Apple program's environment is kept from everyone, so a shell's chat is found by its window instead.
internal sealed class MacProcs : IProcs
{
    internal sealed record Seen(DateTime At, string Called, string Name, string? Path, string[] Args);
    readonly Dictionary<int, Seen> _seen = [];
    static readonly double TickNs = Tick();

    public IReadOnlyDictionary<int, Proc> List()
    {
        var all = new Dictionary<int, Proc>();
        var pids = new int[Math.Max(1024, proc_listallpids(null, 0) + 256)];
        var n = proc_listallpids(pids, pids.Length * 4);
        for (var i = 0; i < Math.Min(n, pids.Length); i++)
            if (pids[i] > 0 && Info(pids[i]) is { } b)
            {
                var at = Started(b);
                all[pids[i]] = new(pids[i], BitConverter.ToInt32(b, 16), Look(pids[i], at, b).Name, at);
            }
        lock (_seen) foreach (var gone in _seen.Keys.Where(p => !all.ContainsKey(p)).ToList()) _seen.Remove(gone);
        return all;
    }

    public string? CommandLine(int pid) => Of(pid) is { Args.Length: > 0 } s ? string.Join(' ', s.Args) : null;
    public string? ImagePath(int pid) => Of(pid)?.Path;

    public string? Folder(int pid)
    {
        var b = new byte[2352]; // proc_vnodepathinfo: the current folder's path comes after 152 bytes about it
        return proc_pidinfo(pid, 9, 0, b, b.Length) == b.Length && Text(b, 152, 1024) is { Length: > 0 } dir ? dir : null;
    }

    public IReadOnlyDictionary<string, string> Env(int pid, IReadOnlySet<string> names)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Raw(pid) is not { } raw) return found;
        foreach (var line in Strings(raw).Env)
            if (line.IndexOf('=') is > 0 and var eq && names.Contains(line[..eq])) found[line[..eq]] = line[(eq + 1)..];
        Array.Clear(raw);
        return found;
    }

    public TimeSpan? Used(int pid)
    {
        var b = new byte[96]; // proc_taskinfo: the user and the system time, in the processor's own ticks
        return proc_pidinfo(pid, 4, 0, b, b.Length) == b.Length
            ? TimeSpan.FromMilliseconds((BitConverter.ToUInt64(b, 16) + BitConverter.ToUInt64(b, 24)) * TickNs / 1e6) : null;
    }

    /// macOS tells how a process ended only to the one that started it.
    public IExit? Watch(int pid) => null;

    /// The terminal it runs in ("/dev/ttys003"), by which its tab is found; null: none.
    public static string? Tty(int pid) => Info(pid) is { } b && BitConverter.ToInt32(b, 108) is not (0 or -1) and var dev && devname(dev, 0x2000) is not 0 and var name
        ? "/dev/" + Marshal.PtrToStringUTF8(name) : null;

    /// Its process group, and the group its terminal is with now: the same while it is the program in the foreground, which a
    /// stopped one (Ctrl+Z) is not, its last screen still showing or not.
    public static (int Own, int Front)? Groups(int pid) => Info(pid) is { } b ? (BitConverter.ToInt32(b, 100), BitConverter.ToInt32(b, 112)) : null;

    /// Its arguments, the program first; empty when they cannot be read.
    public static string[] ArgumentsOf(int pid)
    {
        if (!OperatingSystem.IsMacOS() || Raw(pid) is not { } raw) return [];
        var args = Strings(raw).Args;
        Array.Clear(raw); // the environment came with them
        return args;
    }

    // ---- What the system says of one process ----

    static byte[]? Info(int pid)
    {
        var b = new byte[136]; // proc_bsdinfo
        return proc_pidinfo(pid, 3, 0, b, b.Length) == b.Length ? b : null;
    }

    static DateTime Started(byte[] b) => DateTime.UnixEpoch.AddTicks(BitConverter.ToInt64(b, 120) * TimeSpan.TicksPerSecond + BitConverter.ToInt64(b, 128) * 10);

    Seen? Of(int pid) => Info(pid) is { } b ? Look(pid, Started(b), b) : null;

    Seen Look(int pid, DateTime at, byte[] info)
    {
        var called = Text(info, 64, 32) is { Length: > 0 } full ? full : Text(info, 48, 16);
        lock (_seen) if (_seen.TryGetValue(pid, out var s) && s.At == at && s.Called == called && (s.Args.Length > 0 || DateTime.UtcNow - at > TimeSpan.FromSeconds(5))) return s;
        var (path, args, _) = Raw(pid) is { } raw ? Strings(raw) : (null, [], []);
        var seen = new Seen(at, called, Name(called, path, args), path, args);
        lock (_seen) return _seen[pid] = _seen.TryGetValue(pid, out var was) && was.At == at ? Became(was, seen) : seen;
    }

    /// A shell that made way for its only command is still what was seen first: it said what it was asked to run. One that made
    /// way for a CLI (`exec codex`) is that CLI's window.
    internal static Seen Became(Seen was, Seen now) =>
        RunScan.IsShell(was.Name) && !RunScan.IsShell(now.Name) && Agents.CliOf(now.Name + ".") == null ? was with { Called = now.Called } : now;

    /// What a person would call the program. A CLI's file may be named by its version, and one written for Node runs as "node".
    internal static string Name(string called, string? path, string[] args)
    {
        static string Last(string s) => Path.GetFileName(s.TrimEnd('/')).TrimStart('-'); // a login shell is "-zsh"
        foreach (var name in new[] { called, path is null ? "" : Last(path), args.Length > 0 ? Last(args[0]) : "" })
            if (Agents.CliOf(name + ".") != null) return name;
        if (called is "node" or "bun" or "deno" && args.Skip(1).FirstOrDefault(a => !a.StartsWith('-')) is { } script)
        {
            if (Agents.CliOf(Path.GetFileNameWithoutExtension(script) + ".") != null) return Path.GetFileNameWithoutExtension(script);
            if (script.Contains("/claude-code/", StringComparison.Ordinal)) return "claude";
        }
        return called;
    }

    static byte[]? Raw(int pid)
    {
        int[] mib = [1, 49, pid]; // CTL_KERN, KERN_PROCARGS2
        nint size = 0;
        if (sysctl(mib, 3, null, ref size, 0, 0) != 0 || size <= 4) return null;
        var b = new byte[size];
        return sysctl(mib, 3, b, ref size, 0, 0) == 0 && size > 4 ? b[..(int)size] : null;
    }

    /// How many arguments, the program's path, padding, the arguments, then the environment.
    internal static (string? Path, string[] Args, string[] Env) Strings(byte[] raw)
    {
        var count = BitConverter.ToInt32(raw, 0);
        var at = 4;
        string Next()
        {
            var end = Array.IndexOf(raw, (byte)0, at);
            if (end < 0) end = raw.Length;
            var s = Encoding.UTF8.GetString(raw, at, end - at);
            at = Math.Min(raw.Length, end + 1);
            return s;
        }
        var path = Next();
        while (at < raw.Length && raw[at] == 0) at++;
        var args = new List<string>();
        while (args.Count < count && at < raw.Length) args.Add(Next());
        var env = new List<string>();
        while (at < raw.Length && Next() is { Length: > 0 } line) env.Add(line);
        return (path.Length > 0 ? path : null, [.. args], [.. env]);
    }

    static string Text(byte[] b, int at, int most)
    {
        var end = Array.IndexOf(b, (byte)0, at, most);
        return Encoding.UTF8.GetString(b, at, (end < 0 ? at + most : end) - at);
    }

    static double Tick()
    {
        try { return OperatingSystem.IsMacOS() && mach_timebase_info(out var t) == 0 && t.Denom != 0 ? (double)t.Numer / t.Denom : 1; }
        catch (EntryPointNotFoundException) { return 1; }
    }

    [StructLayout(LayoutKind.Sequential)] struct Timebase { public uint Numer, Denom; }

    const string Lib = "/usr/lib/libSystem.B.dylib";
    [DllImport(Lib)] static extern int proc_listallpids(int[]? pids, int bytes);
    [DllImport(Lib)] static extern int proc_pidinfo(int pid, int kind, ulong arg, byte[] into, int size);
    [DllImport(Lib)] static extern int sysctl(int[] name, uint parts, byte[]? into, ref nint size, nint set, nint setSize);
    [DllImport(Lib)] static extern nint devname(int dev, ushort type);
    [DllImport(Lib)] static extern int mach_timebase_info(out Timebase t);
}

/// This Mac's load, from the system's own counters.
internal sealed class MacMachine
{
    ulong _idle, _all;

    public Machine Read()
    {
        double? cpu = null;
        var ticks = new uint[4]; // user, system, idle, nice
        var n = 4;
        if (host_statistics(Host, 3, ticks, ref n) == 0)
        {
            ulong idle = ticks[2], all = (ulong)ticks[0] + ticks[1] + ticks[2] + ticks[3];
            if (_all != 0 && all > _all && idle >= _idle) cpu = Math.Clamp(100.0 * (1 - (double)(idle - _idle) / (all - _all)), 0, 100);
            (_idle, _all) = (idle, all);
        }
        double total = Number("hw.memsize"), left = Number("kern.memorystatus_level"); // the share still to be had, as Activity Monitor's pressure sees it
        double free = 0, size = 0;
        try
        {
            var d = new DriveInfo("/System/Volumes/Data");
            (free, size) = (d.AvailableFreeSpace, d.TotalSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new(LocalMachine.Id, "This Mac", true, cpu, left > 0 ? total * (100 - left) / 100 : 0, left > 0 ? total : 0, free, size) { Cores = (int)Number("hw.logicalcpu") };
    }

    static readonly uint Host = OperatingSystem.IsMacOS() ? mach_host_self() : 0;

    static double Number(string name)
    {
        var b = new byte[8];
        nint size = 8;
        return sysctlbyname(name, b, ref size, 0, 0) != 0 ? 0 : size == 4 ? BitConverter.ToInt32(b) : BitConverter.ToInt64(b);
    }

    const string Lib = "/usr/lib/libSystem.B.dylib";
    [DllImport(Lib)] static extern uint mach_host_self();
    [DllImport(Lib)] static extern int host_statistics(uint host, int kind, uint[] into, ref int count);
    [DllImport(Lib)] static extern int sysctlbyname(string name, byte[] into, ref nint size, nint set, nint setSize);
}
