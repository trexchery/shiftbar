using System.Runtime.InteropServices;

namespace Shiftbar.Runs;

/// One computer's load as its card shows it. Null: not known.
public sealed record Machine(string Id, string Name, bool Up, double? Cpu, double RamUsed, double RamTotal, double DiskFree, double DiskTotal, string? Note = null)
{
    /// How many cores its processor has, as its system counts them; 0: not known.
    public int Cores { get; init; }
    public double? RamPct => RamTotal > 0 ? 100 * RamUsed / RamTotal : null;
    public double? DiskPct => DiskTotal > 0 ? 100 * (DiskTotal - DiskFree) / DiskTotal : null;
}

/// This computer's load, from the system's own counters.
internal sealed class LocalMachine
{
    public const string Id = "here";
    long _idle, _busy;
    readonly MacMachine? _mac = OperatingSystem.IsMacOS() ? new() : null;

    public Machine Read()
    {
        if (_mac != null) return _mac.Read();
        double? cpu = null;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var all = kernel + user; // kernel time includes idle
            if (_busy != 0 && all > _busy) cpu = Math.Clamp(100.0 * (1 - (double)(idle - _idle) / (all - _busy)), 0, 100);
            (_idle, _busy) = (idle, all);
        }
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        var ram = GlobalMemoryStatusEx(ref m);
        double free = 0, total = 0;
        try
        {
            var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            (free, total) = (d.AvailableFreeSpace, d.TotalSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new(Id, "This PC", true, cpu, ram ? m.ullTotalPhys - m.ullAvailPhys : 0, ram ? m.ullTotalPhys : 0, free, total) { Cores = (int)GetActiveProcessorCount(0xFFFF) };
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    /// All of them, whatever share of them this process may use.
    [DllImport("kernel32.dll")] static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
}
