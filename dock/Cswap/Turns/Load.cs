// What the shares of `cswap check` go by: how busy the computer is, whether someone is at it, and what a check really uses.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>This computer now. Every answer may be null (unknown): the shares then go by the checks alone.</summary>
internal static partial class Load
{
    /// <summary>Someone who touched mouse or keyboard this recently is at the computer (seconds).</summary>
    public const double Away = 5 * 60;

    private sealed class Last
    {
        public double Idle, All;
        public long At;
        public double? Busy;
    }

    /// <summary>The cores in use since the last call, by everything that runs. The first call only begins to count.</summary>
    public static double? Busy()
    {
        var hooks = TurnsHooks.Now;
        if (hooks.Busy is { } given) return given();
        if (hooks.Inside) return null;
        var last = Sys.World.Local<Last>();
        var now = Environment.TickCount64;
        if (last.All > 0 && now - last.At < 150) return last.Busy; // too short to say anything new
        if (Ticks() is not { } t) return null;
        if (last.All > 0 && t.All > last.All) last.Busy = Turns.CpuCount() * Math.Clamp(1 - (t.Idle - last.Idle) / (t.All - last.All), 0, 1);
        (last.Idle, last.All, last.At) = (t.Idle, t.All, now);
        return last.Busy;
    }

    private static (double Idle, double All)? Ticks()
    {
        if (OperatingSystem.IsWindows())
            return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, (double)kernel + user) : null; // kernel time holds the idle time
        if (!OperatingSystem.IsMacOS()) return null;
        var ticks = new uint[4]; // user, system, idle, nice
        var n = 4;
        return host_statistics(mach_host_self(), 3, ticks, ref n) == 0 ? (ticks[2], (double)ticks[0] + ticks[1] + ticks[2] + ticks[3]) : null;
    }

    /// <summary>Seconds since someone touched mouse or keyboard.</summary>
    public static double? Idle()
    {
        var hooks = TurnsHooks.Now;
        if (hooks.Idle is { } given) return given();
        if (hooks.Inside) return null;
        if (OperatingSystem.IsWindows())
        {
            if (Process.GetCurrentProcess().SessionId == 0) return null; // a service or an ssh login sees nobody's mouse
            var last = new LastInput { Size = 8 };
            return GetLastInputInfo(ref last) ? unchecked((uint)Environment.TickCount - last.At) / 1000.0 : null;
        }
        return OperatingSystem.IsMacOS() ? CGEventSourceSecondsSinceLastEventType(0, uint.MaxValue) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size, At;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput into);
    [DllImport("libc")] private static extern uint mach_host_self();
    [DllImport("libc")] private static extern int host_statistics(uint host, int kind, uint[] into, ref int count);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static extern double CGEventSourceSecondsSinceLastEventType(int source, uint kind);
}

/// <summary>What a command took the last times: the figures of the run with the most workers, for that says most about its appetite.</summary>
internal sealed record Known(double Seconds, double? Cores = null, double Workers = 0, double? Mb = null)
{
    /// <summary>More workers make it faster: it kept most of those it had busy.</summary>
    public bool Scales => Cores is { } cores && Workers > 0 && cores >= 0.6 * Workers;

    /// <summary>How much there is to do, in core seconds; null: nobody measured it.</summary>
    public double? Work => Cores * Seconds;

    /// <summary>The cores it will keep busy with so many workers.</summary>
    public int Holds(int workers) =>
        Cores is not { } cores || Workers <= 0 ? workers : Math.Clamp(Load.Whole(Scales ? cores / Workers * workers : Math.Min(cores, workers)), 1, workers);

    /// <summary>Its memory with so many workers: grows more slowly than they do.</summary>
    public double? Needs(int workers) => Mb is { } mb ? mb * Math.Sqrt(workers / Math.Max(1, Workers)) : null;

    /// <summary>How long with so many workers: more of them help less and less, but with fewer than it kept busy all of the work is left to those.</summary>
    public double Lasts(int workers) =>
        Seconds * (!Scales || workers <= 0 ? 1 : workers < Cores ? Cores!.Value / workers : Math.Clamp(Math.Sqrt(Workers / workers), 0.6, 1));
}

internal static partial class Load
{
    /// <summary>Cores to count for a measured use: a fifth on top, but one busy core is one.</summary>
    public static int Whole(double cores) => Math.Max(1, (int)Math.Ceiling(cores * 1.2 - 0.25));
}

/// <summary>
/// Looks every few seconds at what the running command and all it started use, and says so in the check's record, where the
/// other checks read it. Whatever goes wrong here, the command goes on.
/// </summary>
internal sealed class Meter : IDisposable
{
    private const int Every = 5000, Kept = 6; // the busiest of the last half minute counts: a quiet moment frees nothing
    private readonly Queue _queue;
    private readonly JsonObject _record;
    private readonly ManualResetEventSlim _over = new();
    private readonly Thread? _thread;
    private readonly double _began = Sys.Time();
    private readonly (double Cpu, double Mb)? _first;
    private readonly double _ended;
    private double _peak;
    private bool _capped;

    public Meter(Queue queue, JsonObject record)
    {
        (_queue, _record) = (queue, record);
        _first = Read();
        if (!OperatingSystem.IsWindows()) _ended = Ended();
        if (_first is null) return;
        _thread = new Thread(Watch) { IsBackground = true };
        _thread.Start();
    }

    private static (double Cpu, double Mb)? Read()
    {
        var hooks = TurnsHooks.Now;
        try { return hooks.Meter is { } given ? given() : hooks.Inside ? null : OperatingSystem.IsWindows() ? Turns.JobUse() : Tree(); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError or ProcessTimeout or DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    private void Watch()
    {
        var (cpu, at) = (_first!.Value.Cpu, _began);
        var recent = new Queue<double>();
        (double, double)? told = null; // what the others can read
        while (!_over.Wait(TurnsHooks.Now.MeterEvery ?? Every))
        {
            if (Read() is not { } now) continue;
            var time = Sys.Time();
            if (time - at < 0.05) continue;
            recent.Enqueue(Math.Max(0, now.Cpu - cpu) / (time - at));
            if (recent.Count > Kept) recent.Dequeue();
            (cpu, at, _peak) = (now.Cpu, time, Math.Max(_peak, now.Mb));
            try
            {
                Rein();
                var (uses, mb) = (PyCompat.Round(recent.Max(), 1), PyCompat.Round(now.Mb / 64) * 64);
                if (told == (uses, mb)) continue;
                (_record["uses"], _record["mbNow"]) = (uses, mb);
                _queue.Write(_record);
                told = (uses, mb);
            }
            catch (Exception e) when (e is LockError || Errors.IsOs(e)) { } // only what others go by: the next look says it again
        }
    }

    /// <summary>Someone is at a computer that is all but full: a command that takes more than its workers is held to them until it is not.</summary>
    private void Rein()
    {
        if (!OperatingSystem.IsWindows() || TurnsHooks.Now.Inside || Load.Busy() is not { } busy) return;
        var cores = Turns.CpuCount();
        var cap = busy >= cores * (_capped ? 0.75 : 0.9) && Load.Idle() < Load.Away;
        if (cap != _capped) _capped = Turns.CapJob(cap ? Math.Max(1, _record["workers"].Num() ?? 1) / cores : null) ? cap : _capped;
    }

    /// <summary>The cores it kept busy on average and the most memory it took; null: not measured, or over too soon to tell.</summary>
    public (double Cores, double Mb)? Stop()
    {
        Dispose();
        var took = Sys.Time() - _began;
        if (_first is not { } first || took < 1 || Read() is not { } last) return null;
        var own = TurnsHooks.Now.Meter is null;
        var cpu = own && !OperatingSystem.IsWindows() ? Ended() - _ended : last.Cpu - first.Cpu;
        return (Math.Max(0, cpu) / took, own && OperatingSystem.IsWindows() ? _peak > 0 ? _peak : Turns.JobPeak() : Math.Max(_peak, last.Mb));
    }

    public void Dispose()
    {
        _over.Set();
        _thread?.Join(TimeSpan.FromSeconds(6));
    }

    // ---- a Mac or Linux: no job object, so the processes under this one ----------------------------------------------

    private readonly record struct Row(int Parent, double Mb, double Cpu);

    private static (double Cpu, double Mb)? Tree()
    {
        var done = Sys.World.Processes.Run(new ProcessSpec("ps", "-axo", "pid=,ppid=,rss=,%cpu=") { TimeoutS = 5 });
        var use = Under(done.Stdout, Environment.ProcessId);
        var state = Sys.World.Local<Running>();
        var now = Sys.Time();
        if (state.At > 0) state.Cpu += use.Cores * (now - state.At); // ps tells the cores in use now; the meter wants seconds
        state.At = now;
        return (state.Cpu, use.Mb);
    }

    private sealed class Running
    {
        public double Cpu, At;
    }

    internal static (double Cores, double Mb) Under(string ps, int root)
    {
        var rows = new Dictionary<int, Row>();
        foreach (var line in ps.Split('\n'))
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 4 && PyCompat.TryInt(p[0], out var pid) && PyCompat.TryInt(p[1], out var parent) && PyCompat.TryInt(p[2], out var kib)
                && PyCompat.TryFloat(p[3].Replace(',', '.'), out var percent)) rows[(int)pid] = new((int)parent, kib / 1024.0, percent / 100);
        }
        var below = rows.ToLookup(r => r.Value.Parent, r => r.Key);
        var (cores, mb) = (0.0, 0.0);
        var seen = new HashSet<int> { root };
        var next = new Stack<int>(below[root]);
        while (next.TryPop(out var pid))
        {
            if (!seen.Add(pid)) continue;
            (cores, mb) = (cores + rows[pid].Cpu, mb + rows[pid].Mb);
            foreach (var child in below[pid]) next.Push(child);
        }
        return (cores, mb);
    }

    /// <summary>The processor time of everything under this process that has ended: exact, however short each of them lived.</summary>
    private static double Ended()
    {
        var into = new byte[512];
        if (getrusage(-1, into) != 0) return 0;
        double Time(int at) => BitConverter.ToInt64(into, at) + BitConverter.ToInt32(into, at + 8) / 1e6;
        return Time(0) + Time(16);
    }

    [DllImport("libc")] private static extern int getrusage(int who, byte[] into);
}
