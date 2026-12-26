using System.Diagnostics;
using System.Text.Json;

namespace Shiftbar.Runs;

/// A run some other program reports: a queue that knows which machine a check went to, how many workers it got and how long
/// it should take. `Pid`: a process of it on this computer, by which it is matched to the command an agent started.
public sealed record FedRun(string Id, string Machine, string? Label, string? Phase, bool Waiting, DateTime StartedUtc, double? Estimate, int Workers,
    string? Cli, string? Session, string? Window, string? Folder, string? Command, int Pid);

/// The last run that ended. `Window`: the name of the window it was in.
public sealed record Finished(string Text, bool Ok, DateTime AtUtc, string? Window = null, string? Cli = null)
{
    /// Whether it ended well is known (macOS does not say).
    public bool Sure { get; init; } = true;
}

/// One report: the machines it speaks for, the runs on them, and the last one that ended.
public sealed record Feed(IReadOnlyList<Machine> Machines, IReadOnlyList<FedRun> Runs, Finished? Last)
{
    /// The report as JSON (docs/runs.md has the fields). Unknown fields are ignored, missing ones are unknown values; null
    /// for text that is no report.
    public static Feed? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            var machines = Items(r, "machines").Select(m => new Machine(S(m, "id") ?? "", S(m, "name") ?? S(m, "id") ?? "", B(m, "up") ?? true, N(m, "cpu"),
                N(m, "ramUsed") ?? 0, N(m, "ramTotal") ?? 0, N(m, "diskFree") ?? 0, N(m, "diskTotal") ?? 0, S(m, "note")) { Cores = (int)(N(m, "cores") ?? 0) }).Where(m => m.Id.Length > 0).ToList();
            var runs = Items(r, "runs").Select(ParseRun).OfType<FedRun>().ToList();
            var last = r.TryGetProperty("last", out var l) && l.ValueKind == JsonValueKind.Object && S(l, "text") is { } text
                ? new Finished(Labels.Tidy(text), B(l, "ok") ?? true, Time(l, "at")) : null;
            return new(machines, runs, last);
        }
        catch (JsonException) { return null; }
    }

    static FedRun? ParseRun(JsonElement e) => S(e, "id") is not { } id ? null
        : new(id, B(e, "unplaced") == true && B(e, "waiting") == true ? Run.Unplaced : S(e, "machine") ?? LocalMachine.Id, S(e, "label") is { } l ? Labels.Tidy(l) : null, S(e, "phase"), B(e, "waiting") ?? false, Time(e, "start"),
            N(e, "estimate") is > 0 and var est ? est : null, (int)(N(e, "workers") ?? 0), S(e, "cli"), S(e, "session"), S(e, "window"), S(e, "folder"), S(e, "command"), (int)(N(e, "pid") ?? 0));

    static IEnumerable<JsonElement> Items(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object) : [];
    static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
    static double? N(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    static bool? B(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;
    static DateTime Time(JsonElement e, string name) => N(e, name) is { } s and > 0 and < 1e11 ? DateTime.UnixEpoch.AddSeconds(s) : DateTime.UtcNow;
}

/// Keeps a feed command running and holds its latest report: one JSON report per line on its output. It is started again a
/// little later each time it ends, and a report older than 30 seconds is dropped rather than shown as now.
public sealed class FeedCommand(string file, IReadOnlyList<string> args, Action<string> log) : IDisposable
{
    readonly object _gate = new();
    Feed? _latest;
    DateTime _at;
    Process? _process;
    volatile bool _stop;
    Thread? _thread;

    public Feed? Latest { get { lock (_gate) return DateTime.UtcNow - _at < TimeSpan.FromSeconds(30) ? _latest : null; } }

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "runs feed" };
        _thread.Start();
    }

    void Loop()
    {
        for (var wait = 2; !_stop; wait = Math.Min(60, wait * 2))
        {
            try
            {
                var si = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
                foreach (var a in args) si.ArgumentList.Add(a);
                using var p = Process.Start(si)!;
                lock (_gate) _process = p;
                p.ErrorDataReceived += (_, _) => { }; // drained, so a chatty command never blocks
                p.BeginErrorReadLine();
                while (!_stop && p.StandardOutput.ReadLine() is { } line)
                {
                    if (Feed.Parse(line) is not { } f) continue;
                    lock (_gate) (_latest, _at) = (f, DateTime.UtcNow);
                    wait = 2;
                }
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException) { if (wait == 2) log("runs feed: " + e.Message); }
            finally { lock (_gate) _process = null; }
            for (var i = 0; i < wait * 5 && !_stop; i++) Thread.Sleep(200);
        }
    }

    public void Dispose()
    {
        _stop = true;
        lock (_gate) try { _process?.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
