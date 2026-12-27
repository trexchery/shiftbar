// process_detection.py: finding live Claude Code sessions and IDE bridges. "Cannot tell" always counts as
// live: an unknown must never turn a running session into "nobody here".
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

internal sealed record ClaudeSession(long Pid, string SessionId, string Cwd, long StartedAt, string Kind, string Entrypoint,
    string? Status = null);

internal sealed record IdeInstance(long Port, long Pid, string IdeName, IReadOnlyList<string> WorkspaceFolders);

/// <summary>What the operating system says about a process id; a test replaces it on the World.</summary>
internal interface IPidProbe
{
    bool IsAlive(long pid);
    /// <summary>Windows: creation time as a FILETIME; null when unknowable or off Windows.</summary>
    long? Created(long pid);
    /// <summary>Seconds since 1970, or null. Only macOS and Linux ask ps.</summary>
    double? StartedAt(long pid);
    bool IsClaude(long pid);
}

internal class NativePidProbe : IPidProbe
{
    public virtual bool IsAlive(long pid)
    {
        if (pid <= 1 || pid > int.MaxValue) return false;
        if (OperatingSystem.IsWindows())
        {
            var handle = OpenProcess(0x1000, false, (int)pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (handle == IntPtr.Zero) return Marshal.GetLastPInvokeError() == 5; // access denied: it exists
            try
            {
                // a handle held elsewhere keeps an exited process openable; its exit code gives it away
                return !GetExitCodeProcess(handle, out var code) || code == 259;
            }
            finally { CloseHandle(handle); }
        }
        return Native.kill((int)pid, 0) == 0 || Marshal.GetLastPInvokeError() == 1; // EPERM
    }

    public virtual long? Created(long pid)
    {
        if (!OperatingSystem.IsWindows() || pid is < 0 or > int.MaxValue) return null;
        var handle = OpenProcess(0x1000, false, (int)pid);
        if (handle == IntPtr.Zero) return null;
        try { return GetProcessTimes(handle, out var created, out _, out _, out _) ? created : null; }
        finally { CloseHandle(handle); }
    }

    private static string? Ps(string columns, long pid)
    {
        if (Sys.IsWindows) return null;
        var env = new Dictionary<string, string>(Sys.World.Env) { ["LC_ALL"] = "C", ["TZ"] = "UTC" };
        var spec = new ProcessSpec("ps", "-o", columns, "-p", pid.ToString(CultureInfo.InvariantCulture)) { Env = env, TimeoutS = 5 };
        try
        {
            var result = Sys.World.Processes.Run(spec);
            var text = result.Stdout.Trim();
            return result.ExitCode == 0 && text.Length > 0 ? text : null;
        }
        catch (Exception e) when (e is ProcessTimeout || Errors.IsOs(e)) { return null; }
    }

    public virtual double? StartedAt(long pid) => Ps("lstart=", pid) is { } text ? ProcessDetection.ParseLstart(text) : null;

    public virtual bool IsClaude(long pid) => Ps("comm=,args=", pid)?.ToLowerInvariant().Contains("claude") ?? true;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr handle, out int code);
    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(IntPtr handle, out long created, out long exited, out long kernel, out long user);
}

internal static class ProcessDetection
{
    public const int PidReuseSlackS = 120;
    private const long FiletimeEpochOffset = 116_444_736_000_000_000; // 100 ns ticks between 1601 and 1970
    private const long TicksPerS = 10_000_000;
    private const int KeySlackS = 2;
    private const long MaxPid = int.MaxValue;

    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    public static bool IsPidAlive(long pid) => pid > 1 && Sys.World.Pids.IsAlive(pid);
    public static long? ProcessCreated(long pid) => Sys.World.Pids.Created(pid);
    public static double? ProcessStartedAt(long pid) => Sys.World.Pids.StartedAt(pid);
    public static bool ProcessIsClaude(long pid) => Sys.World.Pids.IsClaude(pid);

    /// <summary>`Wed Sep  2 20:35:59 2026` (UTC) to epoch seconds.</summary>
    public static double? ParseLstart(string text)
    {
        var m = Regex.Match(text.Trim(), @"^[A-Za-z]{3}\s+([A-Za-z]{3})\s+([0-9]{1,2})\s+([0-9]{2}):([0-9]{2}):([0-9]{2})\s+([0-9]{4})$");
        if (!m.Success) return null;
        var month = Array.IndexOf(Months, m.Groups[1].Value) + 1;
        if (month == 0) return null;
        int G(int i) => int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture);
        // calendar.timegm takes out-of-range days and times and carries them over.
        try
        {
            var day = new DateTime(G(6), month, 1, 0, 0, 0, DateTimeKind.Utc)
                .AddDays(G(2) - 1).AddHours(G(3)).AddMinutes(G(4)).AddSeconds(G(5));
            return (day - DateTime.UnixEpoch).TotalSeconds;
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>Does pid still belong to the claude that stamped the record with procStart?</summary>
    public static bool PidMatchesRecord(long pid, JsonNode? procStart)
    {
        var stamp = procStart is null ? "" : (procStart.Str() ?? PyJson.Dumps(procStart)).Trim();
        if (stamp.Length == 0) return true;
        if (PyCompat.IsDigit(stamp))
        {
            if (!Sys.IsWindows) return true;
            var created = ProcessCreated(pid);
            return created is null || (System.Numerics.BigInteger.TryParse(stamp, out var s)
                && System.Numerics.BigInteger.Abs(created.Value - s) <= KeySlackS * TicksPerS);
        }
        var recorded = ParseLstart(stamp);
        var actual = ProcessStartedAt(pid);
        if (recorded is null || actual is null) return true;
        if (actual - recorded <= PidReuseSlackS) return true;
        return ProcessIsClaude(pid); // started much later: a recycled pid unless it is claude anyway
    }

    public static double? StartedEpoch(long pid)
    {
        if (Sys.IsWindows) return ProcessCreated(pid) is { } created ? (created - FiletimeEpochOffset) / (double)TicksPerS : null;
        return ProcessStartedAt(pid);
    }

    private static readonly Regex RecordName = new(@"^([0-9]+)\.json$");
    private static readonly Regex KeyName = new(@"^([0-9]+)\.[^.]+\.key$");

    private static (ClaudeSession Session, JsonNode? ProcStart) ParseRecord(string path)
    {
        if (PyJson.Parse(FsUtil.ReadText(path)) is not JsonObject data) throw new ValueError("record is not an object");
        if (data.Get("pid").Int() is not { } pid || pid <= 0 || pid > MaxPid) throw new ValueError("bad pid");
        if (data.Get("startedAt").Num() is not { } started || !double.IsFinite(started)) throw new ValueError("bad startedAt");
        string Text(string key, string? fallback) =>
            (data.TryGetPropertyValue(key, out var v) ? v.Str() : fallback) ?? throw new ValueError("bad field type");
        var status = data.Get("status");
        if (status is not null && status.Str() is null) throw new ValueError("bad status");
        var session = new ClaudeSession(pid, Text("sessionId", null), Text("cwd", null), (long)started,
            Text("kind", "interactive"), Text("entrypoint", "cli"), status.Str());
        return (session, data.Get("procStart"));
    }

    private static bool KeyedSessionLive(long pid, string keyPath)
    {
        if (!IsPidAlive(pid)) return false;
        double written;
        try
        {
            if (!File.Exists(keyPath)) return true;
            written = (File.GetLastWriteTimeUtc(keyPath) - DateTime.UnixEpoch).TotalSeconds;
        }
        catch (Exception e) when (Errors.IsOs(e)) { return true; }
        var started = StartedEpoch(pid);
        return started is null || started <= written + KeySlackS;
    }

    private static string[] Names(string directory) =>
        [.. Directory.EnumerateFileSystemEntries(directory).Select(p => Path.GetFileName(p)!).Order(CodePointOrder.Instance)];

    /// <summary>
    /// Live sessions plus the number of records that could not be read. Callers guarding a destructive step
    /// must treat a non-zero count as "a session might be live". IOException when the folder is unreadable.
    /// </summary>
    public static (List<ClaudeSession> Sessions, int Unreadable) ScanSessions(string? claudeDir = null)
    {
        var directory = Paths.Join(claudeDir ?? Paths.GetClaudeConfigHome(), "sessions");
        Sys.CheckPath(directory);
        var sessions = new List<ClaudeSession>();
        if (File.Exists(directory)) throw new IOException($"Not a directory: '{directory}'");
        if (!Directory.Exists(directory)) return (sessions, 0);
        var names = Names(directory);
        var records = new HashSet<long>();
        foreach (var n in names)
            if (RecordName.Match(n) is { Success: true } m && long.TryParse(m.Groups[1].Value, out var id)) records.Add(id);
        var unreadable = 0;
        var keyed = new List<(long Pid, string Path)>();
        var seen = new HashSet<long>();
        foreach (var name in names)
        {
            if (RecordName.IsMatch(name))
            {
                (ClaudeSession Session, JsonNode? ProcStart) record;
                try { record = ParseRecord(Paths.Join(directory, name)); }
                catch (Exception e) when (!Errors.IsFlow(e)) // any failure to read or parse counts
                {
                    unreadable++;
                    continue;
                }
                if (IsPidAlive(record.Session.Pid) && PidMatchesRecord(record.Session.Pid, record.ProcStart))
                    sessions.Add(record.Session);
            }
            else if (KeyName.Match(name) is { Success: true } k && long.TryParse(k.Groups[1].Value, out var pid)
                     && !records.Contains(pid) && seen.Add(pid))
                keyed.Add((pid, Paths.Join(directory, name)));
        }
        foreach (var (pid, keyPath) in keyed)
            if (pid is > 0 and <= MaxPid && KeyedSessionLive(pid, keyPath))
                sessions.Add(new ClaudeSession(pid, "", "", 0, "interactive", "cli"));
        return (sessions, unreadable);
    }

    /// <summary>Scan-only view. Never use it to guard a destructive step: it hides unreadable records.</summary>
    public static List<ClaudeSession> ListSessions(string? claudeDir = null) => ScanSessions(claudeDir).Sessions;

    public static List<IdeInstance> ListIdeInstances(string? claudeDir = null)
    {
        var directory = Paths.Join(claudeDir ?? Paths.GetClaudeConfigHome(), "ide");
        Sys.CheckPath(directory);
        var found = new List<IdeInstance>();
        string[] names;
        try { names = Names(directory); }
        catch (Exception e) when (Errors.IsOs(e)) { return found; }
        foreach (var name in names)
        {
            var dot = name.LastIndexOf('.');
            if (dot < 0 || name[(dot + 1)..] != "lock" || !PyCompat.IsDigit(name[..dot])) continue;
            try
            {
                var data = PyJson.Parse(FsUtil.ReadText(Paths.Join(directory, name)));
                if (data.Get("pid").Int() is not { } pid || !IsPidAlive(pid)) continue;
                var folders = data.Get("workspaceFolders") as JsonArray;
                var ide = data.Get("ideName");
                found.Add(new IdeInstance(long.Parse(name[..dot], CultureInfo.InvariantCulture), pid,
                    ide.Truthy() ? ide.Str() ?? PyCompat.Repr(ide) : "Unknown IDE",
                    [.. (folders ?? []).Select(f => f.Str() ?? PyCompat.Repr(f))]));
            }
            catch (Exception e) when (!Errors.IsFlow(e)) { }
        }
        return found;
    }

    public static (List<ClaudeSession> Sessions, List<IdeInstance> Ides) GetRunningInstances(string? claudeDir = null) =>
        (ListSessions(claudeDir), ListIdeInstances(claudeDir));
}
