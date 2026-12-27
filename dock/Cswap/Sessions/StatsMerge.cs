// stats_merge.py: `cswap stats-sync`: count every account profile's Claude Code usage in the default
// login's /stats. /stats reads ~/.claude/stats-cache.json (finished UTC days, frozen once computed) plus a
// live scan of today's transcripts in ~/.claude/projects; accounts that run through `cswap run` write theirs
// to <store>/sessions/<n>-<email>/projects, so the default /stats never sees them. This replays Claude
// Code's own aggregation (cache format 5) over those transcripts and adds the result to the default cache,
// one finished day at a time. Transcripts, logins and running sessions are never touched.
//
// The ledger <store>/stats-merge.json keeps every day added and the cache entries it produced. A day whose
// entries no longer match is added again; a matching one never is. It is written before the cache, so a
// crash between the two only repeats work.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap;

internal static class StatsMerge
{
    public const int Format = 5;
    public const string Ledger = "stats-merge.json";
    public const string Before = "stats-cache.pre-merge.json"; // the default cache as it was before the first merge
    private const long DayMs = 86_400_000;
    private const string Synthetic = "<synthetic>";

    private static readonly string[] Types = ["user", "assistant", "attachment", "system"];
    // Claude skips a model named like an Object.prototype member.
    private static readonly HashSet<string> Proto =
    [
        "constructor", "hasOwnProperty", "isPrototypeOf", "propertyIsEnumerable", "toLocaleString", "toString", "valueOf",
        "__proto__", "__defineGetter__", "__defineSetter__", "__lookupGetter__", "__lookupSetter__",
    ];
    private static readonly string[] UsageKeys = ["input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens"];
    private static readonly string[] ModelKeys = ["inputTokens", "outputTokens", "cacheReadInputTokens", "cacheCreationInputTokens"];

    internal sealed class LedgerError(string message) : Exception(message);

    /// <summary>What a test changes and watches (module globals of the Python code).</summary>
    internal sealed class Tuning
    {
        public long Tail = 100 * 1024 * 1024; // Claude reads a bigger transcript from its last 100 MiB only
        public Action<string>? OnRead;
        public Action? BeforeCacheWrite;
    }

    private static Tuning Current => Sys.World.Local<Tuning>();

    // ---- numbers, as Python adds them: whole stays whole, anything else is a float ----------------

    private static JsonNode Zero() => JsonValue.Create(0L);

    /// <summary>A finite number (never a bool), else 0.</summary>
    private static JsonNode Number(JsonNode? value)
    {
        if (value.Int() is { } whole) return JsonValue.Create(whole);
        return value.Num() is { } n && double.IsFinite(n) ? value!.DeepClone() : Zero();
    }

    private static double Value(JsonNode? value) => value.Num() is { } n && double.IsFinite(n) ? n : 0;

    private static JsonNode Plus(JsonNode? a, JsonNode? b)
    {
        var (x, y) = (Number(a), Number(b));
        if (x.Int() is { } i && y.Int() is { } j) return JsonValue.Create(i + j);
        return JsonValue.Create(Value(x) + Value(y));
    }

    private static JsonNode Total(IEnumerable<JsonNode?> values) => values.Aggregate(Zero(), Plus);

    /// <summary>JavaScript truthiness of a JSON value.</summary>
    private static bool Truthy(JsonNode? v) => v switch
    {
        null => false,
        JsonObject or JsonArray => true,
        _ when v.Bool() is { } b => b,
        _ when v.Str() is { } s => s.Length > 0,
        _ => v.Num() != 0,
    };

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);
    private static int Order(string a, string b) => string.CompareOrdinal(a, b);

    // ---- Claude's reading of a transcript -----------------------------------------------------

    /// <summary>Epoch milliseconds of a timestamp as `new Date(ts)` reads it; null when invalid.</summary>
    private static long? Millis(JsonNode? ts)
    {
        if (ts.Str() is { } text)
        {
            if (PyCompat.FromIsoFormat(text) is not { } parsed) return null;
            if (parsed.Offset is { } offset)
            {
                var ticks = parsed.Local.Ticks - offset.Ticks - DateTime.UnixEpoch.Ticks;
                return Floor(ticks, TimeSpan.TicksPerMillisecond);
            }
            // JavaScript reads a date-time without an offset as local time
            return Floor((long)Math.Round(PyCompat.LocalToUnix(parsed.Local) * 1e6), 1000);
        }
        return ts.Num() is { } n && double.IsFinite(n) && Math.Abs(n) < 9e18 ? (long)n : null;
    }

    private static long Floor(long value, long by) => value / by - (value % by < 0 ? 1 : 0);

    private static string Date(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The UTC date of ms.</summary>
    private static string Day(long ms) => Date(DateTime.UnixEpoch.AddDays(Floor(ms, DayMs)));

    /// <summary>Local hour of ms (getHours()), as hourCounts keys it.</summary>
    private static string Hour(long ms)
    {
        if (ms < 0 && Sys.IsWindows) return "0";
        try { return PyCompat.LocalFromUnix(ms / 1000.0).Hour.ToString(CultureInfo.InvariantCulture); }
        catch (ArgumentException) { return "0"; }
    }

    private static string? Next(string? day) => day is null ? null
        : Date(DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(1));

    /// <summary>Claude's last cacheable day: one day back on the local calendar, as a UTC date.</summary>
    public static string Yesterday(double? now = null)
    {
        if (now is { } aware) return Date(PyCompat.UtcFromUnix(aware - 86400));
        return Date(PyCompat.UtcFromUnix(PyCompat.LocalToUnix(PyCompat.LocalFromUnix(Sys.Time()).AddDays(-1))));
    }

    /// <summary>st_mtime; null when the file cannot be asked.</summary>
    private static DateTime? Mtime(string path)
    {
        Sys.CheckPath(path);
        try { return File.Exists(path) || Directory.Exists(path) ? File.GetLastWriteTimeUtc(path) : null; }
        catch (Exception e) when (Errors.IsOs(e)) { return null; }
    }

    /// <summary>The transcript's entries /stats looks at; null if unreadable.</summary>
    private static List<JsonObject>? Read(string path)
    {
        Current.OnRead?.Invoke(path);
        byte[] data;
        try
        {
            Sys.CheckPath(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var size = file.Length;
            var tail = Current.Tail;
            if (size > tail)
            {
                file.Seek(size - tail, SeekOrigin.Begin);
                data = new byte[tail];
                var got = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                if (got < data.Length) data = data[..got];
                var cut = Array.IndexOf(data, (byte)'\n');
                if (cut != -1 && cut < data.Length - 1) data = data[(cut + 1)..];
            }
            else
            {
                using var all = new MemoryStream();
                file.CopyTo(all);
                data = all.ToArray();
            }
        }
        catch (Exception e) when (Errors.IsOs(e))
        {
            Sys.PrintErr($"stats-sync: cannot read {path}: {e.Message}");
            return null;
        }
        var start = data.Length >= 3 && data[0] == 0xef && data[1] == 0xbb && data[2] == 0xbf ? 3 : 0;
        var result = new List<JsonObject>();
        foreach (var raw in Encoding.UTF8.GetString(data, start, data.Length - start).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || !PyJson.TryParse(line, out var node) || node is not JsonObject entry) continue;
            // JSON.parse has no NaN/Infinity
            if ((line.Contains("NaN") || line.Contains("Infinity")) && NotFinite(entry)) continue;
            if (entry.Get("type").Str() is { } type && Types.Contains(type)) result.Add(entry);
        }
        return result;
    }

    private static bool NotFinite(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(p => NotFinite(p.Value)),
        JsonArray a => a.Any(NotFinite),
        _ => node.Num() is { } n && !double.IsFinite(n),
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint SizeHigh, SizeLow, Reparse, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string name, IntPtr data);
    [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr handle);

    /// <summary>A symbolic link (a Windows junction is not one to Python).</summary>
    private static bool IsSymlink(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) return false;
        if (!OperatingSystem.IsWindows()) return true;
        var buffer = Marshal.AllocHGlobal(1024);
        try
        {
            var handle = FindFirstFileW(entry.FullName, buffer);
            if (handle == new IntPtr(-1)) return true;
            FindClose(handle);
            const int reparseTagAt = 36; // WIN32_FIND_DATAW.dwReserved0
            return unchecked((uint)Marshal.ReadInt32(buffer, reparseTagAt)) == 0xA000000C;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static List<FileSystemInfo> Entries(string directory)
    {
        Sys.CheckPath(directory);
        try { return [.. new DirectoryInfo(directory).EnumerateFileSystemInfos()]; }
        catch (Exception e) when (Errors.IsOs(e)) { return []; }
    }

    private static bool RealDirectory(FileSystemInfo e) => e is DirectoryInfo && !IsSymlink(e);
    private static bool Transcript(FileSystemInfo e) =>
        e is FileInfo && !IsSymlink(e) && e.Name.EndsWith(".jsonl", StringComparison.Ordinal);

    /// <summary>
    /// (path, key) for every transcript /stats reads, in the order Claude lists them. The key names a
    /// transcript the same way in every profile, so a copy carried to another profile shares it.
    /// </summary>
    public static List<(string Path, string Key)> Transcripts(string projects)
    {
        var result = new List<(string, string)>();
        foreach (var project in Entries(projects))
        {
            if (!RealDirectory(project)) continue;
            var children = Entries(Paths.Join(projects, project.Name));
            var folder = Paths.Join(projects, project.Name);
            result.AddRange(children.Where(Transcript).Select(c => (Paths.Join(folder, c.Name), c.Name)));
            foreach (var child in children.Where(RealDirectory))
            {
                var agents = Paths.Join(folder, child.Name, "subagents");
                result.AddRange(Entries(agents).Where(a => Transcript(a) && a.Name.StartsWith("agent-", StringComparison.Ordinal))
                    .Select(a => (Paths.Join(agents, a.Name), $"{child.Name}/subagents/{a.Name}")));
            }
        }
        return result;
    }

    /// <summary>One day's contribution: activity, tokens, and its share of the cache's running totals.</summary>
    private static JsonObject Blank() => new()
    {
        ["active"] = false, ["messages"] = 0L, ["sessions"] = 0L, ["tools"] = 0L, ["tokens"] = new JsonObject(),
        ["usage"] = new JsonObject(), ["hours"] = new JsonObject(), ["longest"] = null, ["first"] = null,
    };

    private static JsonObject Part(JsonObject day, string key)
    {
        if (day.Get(key) is JsonObject existing) return existing;
        var made = new JsonObject();
        day[key] = made;
        return made;
    }

    /// <summary>Claude's per-day sums over one profile, start..end (UTC, inclusive, null open).</summary>
    internal sealed class Scan(string? start, string? end)
    {
        public OrderedDays Days { get; } = new();

        /// <summary>Claude's pre-filter: a file last written before the window holds nothing in it.</summary>
        public bool Wants(string path) =>
            start is null || Mtime(path) is not { } written || Order(Date(written), start) >= 0;

        /// <param name="dup">(uuid, day): the entry is counted elsewhere already.</param>
        /// <param name="session">(day): whether this copy counts the session itself.</param>
        public void Add(string path, Func<string?, string, bool>? dup = null, Func<string, bool>? session = null)
        {
            if (!Wants(path)) return;
            var entries = Read(path);
            if (entries is null || entries.Count == 0) return;
            var sep = System.IO.Path.DirectorySeparatorChar;
            var sub = path.Contains($"{sep}subagents{sep}", StringComparison.Ordinal);
            var kept = sub ? entries : [.. entries.Where(e => !Truthy(e.Get("isSidechain")))];
            if (kept.Count == 0) return;
            if (Millis(kept[0].Get("timestamp")) is not { } t0 || Millis(kept[^1].Get("timestamp")) is not { } t1) return;
            var d0 = Day(t0);
            if (end is not null && Order(end, d0) < 0) return;
            if (!sub && !(start is not null && Order(d0, start) < 0) && (session is null || session(d0)))
            {
                var x = Days.Get(d0);
                x["active"] = true;
                x["sessions"] = Plus(x.Get("sessions"), 1L);
                var hours = Part(x, "hours");
                var h = Hour(t0);
                hours[h] = Plus(hours.Get(h), 1L);
                var ts = kept[0].Get("timestamp");
                var name = System.IO.Path.GetFileName(path);
                var duration = t1 - t0;
                if (x.Get("longest") is not JsonObject longest || duration > Value(longest.Get("duration")))
                    x["longest"] = new JsonObject
                    {
                        ["sessionId"] = name[..Math.Max(0, name.Length - ".jsonl".Length)], ["duration"] = duration,
                        ["messageCount"] = kept.Count, ["timestamp"] = ts?.DeepClone(),
                    };
                if (ts.Str() is { } text && (x.Get("first").Str() is not { } first || Order(text, first) < 0)) x["first"] = text;
            }
            foreach (var e in kept)
            {
                if (Millis(e.Get("timestamp")) is not { } t) continue;
                var d = Day(t);
                if ((start is not null && Order(d, start) < 0) || (end is not null && Order(d, end) > 0)) continue;
                if (dup is not null && dup(e.Get("uuid").Str(), d)) continue;
                var x = Days.Find(d);
                if (!sub)
                {
                    x = Days.Get(d);
                    x["active"] = true;
                    x["messages"] = Plus(x.Get("messages"), 1L);
                }
                if (e.Get("type").Str() != "assistant" || e.Get("message") is not JsonObject message) continue;
                if (message.Get("content") is JsonArray content && x is not null && x.Get("active").Truthy())
                    x["tools"] = Plus(x.Get("tools"), (long)content.Count(b => b.Get("type").Str() == "tool_use"));
                var usage = message.Get("usage");
                if (!Truthy(usage)) continue;
                string? model = "unknown";
                if (Truthy(message.Get("model"))) model = message.Get("model").Str();
                if (model is null || model == Synthetic || Proto.Contains(model)) continue;
                var numbers = UsageKeys.Select(k => Number(usage.Get(k))).ToList();
                x = Days.Get(d);
                var models = Part(x, "usage");
                var before = models.Get(model) as JsonArray;
                models[model] = PyJson.Arr(numbers.Select((n, i) => (JsonNode?)Plus(before?[i], n)));
                var total = Total(numbers);
                if (Value(total) > 0)
                {
                    var tokens = Part(x, "tokens");
                    tokens[model] = Plus(tokens.Get(model), total);
                }
            }
        }
    }

    /// <summary>A dict of days that keeps the order they were first seen in.</summary>
    internal sealed class OrderedDays : IEnumerable<(string Day, JsonObject Sums)>
    {
        private readonly Dictionary<string, JsonObject> _map = new(StringComparer.Ordinal);
        private readonly List<string> _order = [];

        public int Count => _order.Count;
        public JsonObject? Find(string day) => _map.GetValueOrDefault(day);

        public JsonObject Get(string day)
        {
            if (_map.TryGetValue(day, out var x)) return x;
            Set(day, x = Blank());
            return x;
        }

        public void Set(string day, JsonObject sums)
        {
            if (!_map.ContainsKey(day)) _order.Add(day);
            _map[day] = sums;
        }

        public IEnumerator<(string Day, JsonObject Sums)> GetEnumerator() => _order.Select(d => (d, _map[d])).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void Sum(OrderedDays into, OrderedDays days)
    {
        foreach (var (d, x) in days)
        {
            var y = into.Get(d);
            y["active"] = y.Get("active").Truthy() || x.Get("active").Truthy();
            foreach (var key in new[] { "messages", "sessions", "tools" }) y[key] = Plus(y.Get(key), x.Get(key));
            var tokens = Part(y, "tokens");
            foreach (var (m, n) in Part(x, "tokens")) tokens[m] = Plus(tokens.Get(m), n);
            var usage = Part(y, "usage");
            foreach (var (m, u) in Part(x, "usage"))
            {
                var before = usage.Get(m) as JsonArray;
                usage[m] = PyJson.Arr((u as JsonArray ?? []).Select((n, i) => (JsonNode?)Plus(before?[i], n)));
            }
            var hours = Part(y, "hours");
            foreach (var (h, n) in Part(x, "hours")) hours[h] = Plus(hours.Get(h), n);
            if (x.Get("longest") is JsonObject longest
                && (y.Get("longest") is not JsonObject best || Value(longest.Get("duration")) > Value(best.Get("duration"))))
                y["longest"] = longest.DeepClone();
            if (x.Get("first").Str() is { Length: > 0 } first
                && (y.Get("first").Str() is not { Length: > 0 } old || Order(first, old) < 0))
                y["first"] = first;
        }
    }

    private static bool Counts(JsonObject x) =>
        x.Get("messages").Truthy() || x.Get("sessions").Truthy() || x.Get("tools").Truthy() || x.Get("tokens").Truthy();

    // ---- the stats cache ------------------------------------------------------------------------

    private static JsonObject Empty() => new()
    {
        ["version"] = Format, ["lastComputedDate"] = null, ["dailyActivity"] = new JsonArray(),
        ["dailyModelTokens"] = new JsonArray(), ["dailyModelTokensVersion"] = Format, ["modelUsage"] = new JsonObject(),
        ["totalSessions"] = 0, ["totalMessages"] = 0, ["longestSession"] = null, ["firstSessionDate"] = null,
        ["hourCounts"] = new JsonObject(),
    };

    private static bool IsDay(JsonNode? v) => v.Str() is { Length: 10 } s
        && DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static bool Valid(JsonNode? node)
    {
        if (node is not JsonObject c || c.Get("version").Num() != Format || c.Get("dailyModelTokensVersion").Num() != Format
            || c.Get("dailyActivity") is not JsonArray activity || c.Get("dailyModelTokens") is not JsonArray tokens)
            return false;
        if (!activity.All(e => e is JsonObject && IsDay(e.Get("date")))) return false;
        if (!tokens.All(e => e is JsonObject && IsDay(e.Get("date")) && e.Get("tokensByModel") is JsonObject)) return false;
        foreach (var key in new[] { "modelUsage", "hourCounts" })
            if (c.Has(key) && c.Get(key) is not JsonObject) return false;
        return c.Get("totalSessions").Num() is not null && c.Get("totalMessages").Num() is not null
            && (c.Get("lastComputedDate") is null || IsDay(c.Get("lastComputedDate")));
    }

    /// <summary>lastComputedDate, or as Claude fills in a missing one: the newest cached day.</summary>
    private static string? Watermark(JsonObject c)
    {
        if (c.Get("lastComputedDate").Str() is { Length: > 0 } computed) return computed;
        var days = ((JsonArray)c["dailyActivity"]!).Concat((JsonArray)c["dailyModelTokens"]!).Select(e => e.Get("date").Str()!);
        return days.Order(StringComparer.Ordinal).LastOrDefault();
    }

    /// <summary>(raw, cache, problem); a missing cache reads as Claude's empty one.</summary>
    private static (byte[]? Raw, JsonObject? Cache, string? Problem) LoadCache(string path)
    {
        byte[] raw;
        try { raw = FsUtil.ReadBytes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, Empty(), null); }
        catch (Exception e) when (Errors.IsOs(e)) { return (null, null, $"cannot read {path}: {e.Message}"); }
        JsonNode? cache;
        try { cache = ParseBytes(raw); }
        catch (ValueError) { return (raw, null, $"{path} is not valid JSON (Claude rebuilds it on the next /stats)"); }
        return Valid(cache)
            ? (raw, (JsonObject)cache!, null)
            : (raw, null, $"{path} is format {PyCompat.Repr(cache.Get("version"))}, not {Format}: left alone");
    }

    private static JsonNode? ParseBytes(byte[] raw)
    {
        var start = raw.Length >= 3 && raw[0] == 0xef && raw[1] == 0xbb && raw[2] == 0xbf ? 3 : 0;
        string text;
        try { text = new UTF8Encoding(false, true).GetString(raw, start, raw.Length - start); }
        catch (DecoderFallbackException) { throw new DecodeError("'utf-8' codec can't decode the file"); }
        return PyJson.Parse(text);
    }

    private static Dictionary<string, JsonObject> Activity(JsonObject cache)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var e in ((JsonArray)cache["dailyActivity"]!).OfType<JsonObject>()) result[e.Get("date").Str()!] = e;
        return result;
    }

    private static Dictionary<string, JsonObject> Tokens(JsonObject cache)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var e in ((JsonArray)cache["dailyModelTokens"]!).OfType<JsonObject>())
            result[e.Get("date").Str()!] = (JsonObject)e["tokensByModel"]!;
        return result;
    }

    /// <summary>Add per-day contributions to the cache the way Claude's own merge adds a new run.</summary>
    private static void Apply(JsonObject cache, IEnumerable<(string Day, JsonObject Sums)> days)
    {
        var activity = Activity(cache);
        var tokens = Tokens(cache);
        var usage = Part(cache, "modelUsage");
        var hours = Part(cache, "hourCounts");
        foreach (var (d, x) in days)
        {
            if (x.Get("active").Truthy())
            {
                if (!activity.TryGetValue(d, out var a))
                    activity[d] = a = new JsonObject
                    {
                        ["date"] = d, ["messageCount"] = 0, ["sessionCount"] = 0, ["toolCallCount"] = 0,
                    };
                foreach (var (key, from) in new[] { ("messageCount", "messages"), ("sessionCount", "sessions"), ("toolCallCount", "tools") })
                    a[key] = Plus(a.Get(key), x.Get(from));
            }
            if (x.Get("tokens") is JsonObject { Count: > 0 } added)
            {
                if (!tokens.TryGetValue(d, out var t)) tokens[d] = t = new JsonObject();
                foreach (var (m, n) in added) t[m] = Plus(t.Get(m), n);
            }
            foreach (var (m, u) in x.Get("usage") as JsonObject ?? [])
            {
                if (usage.Get(m) is not JsonObject mu)
                    usage[m] = mu = new JsonObject
                    {
                        ["inputTokens"] = 0, ["outputTokens"] = 0, ["cacheReadInputTokens"] = 0, ["cacheCreationInputTokens"] = 0,
                        ["webSearchRequests"] = 0, ["costUSD"] = 0, ["contextWindow"] = 0, ["maxOutputTokens"] = 0,
                    };
                for (var i = 0; i < ModelKeys.Length; i++)
                    mu[ModelKeys[i]] = Plus(mu.Get(ModelKeys[i]), (u as JsonArray)?[i]);
            }
            foreach (var (h, n) in x.Get("hours") as JsonObject ?? []) hours[h] = Plus(hours.Get(h), n);
            cache["totalSessions"] = Plus(cache.Get("totalSessions"), x.Get("sessions"));
            cache["totalMessages"] = Plus(cache.Get("totalMessages"), x.Get("messages"));
            var best = cache.Get("longestSession") as JsonObject;
            if (x.Get("longest") is JsonObject longest
                && !(best is not null && Value(best.Get("duration")) >= Value(longest.Get("duration"))))
                cache["longestSession"] = longest.DeepClone();
            var first = cache.Get("firstSessionDate").Str();
            if (x.Get("first").Str() is { Length: > 0 } seen && !(first is not null && Order(first, seen) <= 0))
                cache["firstSessionDate"] = seen;
        }
        ((JsonArray)cache["dailyActivity"]!).Clear();
        cache["dailyActivity"] = PyJson.Arr(activity.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value));
        var rows = new JsonArray();
        foreach (var (d, t) in tokens.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            (t.Parent as JsonObject)?.Remove("tokensByModel");
            rows.Add((JsonNode)new JsonObject { ["date"] = d, ["tokensByModel"] = t });
        }
        cache["dailyModelTokens"] = rows;
    }

    /// <summary>The cache's own entries for a day, [dailyActivity entry, tokensByModel] (null when absent).</summary>
    private static Func<string, JsonArray> EntriesOf(JsonObject cache)
    {
        var activity = Activity(cache);
        var tokens = Tokens(cache);
        return d => new JsonArray((JsonNode?)activity.GetValueOrDefault(d)?.DeepClone(), tokens.GetValueOrDefault(d)?.DeepClone());
    }

    /// <summary>As Claude writes it: a 0600 temporary file renamed over the cache.</summary>
    private static void WriteCache(string path, JsonObject cache)
    {
        Current.BeforeCacheWrite?.Invoke();
        var parent = Paths.Parent(path);
        FsUtil.MakeDirs(parent);
        var temp = FsUtil.MakeTemp(parent, ".stats-cache-", ".tmp");
        try
        {
            var text = PyJson.Dumps(cache, indent: 2, ensureAscii: false);
            if (OperatingSystem.IsWindows()) text = text.Replace("\n", "\r\n"); // Python's text mode
            File.WriteAllBytes(temp, Encoding.UTF8.GetBytes(text));
            FsUtil.ReplaceWithRetry(temp, path);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            throw;
        }
    }

    // ---- the profiles ---------------------------------------------------------------------------

    private static string Resolved(string path) => Paths.NormCase(Paths.RealPath(path));

    /// <summary>Every `cswap run` profile once, without one whose projects folder is the default's (a link).</summary>
    private static List<string> Profiles(string home, string store)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { Resolved(Paths.Join(home, "projects")) };
        var sessions = Paths.Join(store, "sessions");
        return [.. Entries(sessions).Select(e => Paths.Join(sessions, e.Name))
            .OrderBy(Paths.NormCase, StringComparer.Ordinal)
            .Where(p => Directory.Exists(p) && seen.Add(Resolved(Paths.Join(p, "projects"))))];
    }

    /// <summary>
    /// Days only the profile's own stats cache still has (its transcripts were cleaned up), and the first
    /// day its transcripts supply instead.
    /// </summary>
    private static (OrderedDays Days, string? First) OwnCache(string profile, List<(string Path, string Key)> files, string? start)
    {
        var days = new OrderedDays();
        var cache = LoadCache(Paths.Join(profile, "stats-cache.json")).Cache;
        if (cache is null || Watermark(cache) is not { Length: > 0 } c) return (days, start);
        var oldest = files.Select(f => Mtime(f.Path)).Where(t => t is not null).Select(t => Date(t!.Value)).ToList();
        // Every transcript touched since the oldest one left survived each cleanup, so the files are
        // complete from that day on; the cache holds what came before, up to its watermark.
        var next = Next(c)!;
        var first = oldest.Count > 0 ? oldest.Min(StringComparer.Ordinal)! : next;
        if (Order(next, first) < 0) first = next;
        var activity = Activity(cache);
        var tokens = Tokens(cache);
        var used = activity.Keys.Union(tokens.Keys)
            .Where(d => (start is null || Order(d, start) >= 0) && Order(d, first) < 0).Order(StringComparer.Ordinal).ToList();
        var later = start is null || Order(first, start) > 0 ? first : start;
        if (used.Count == 0) return (days, later);
        foreach (var d in used)
        {
            var x = days.Get(d);
            if (activity.GetValueOrDefault(d) is { } a)
            {
                x["active"] = true;
                x["messages"] = Number(a.Get("messageCount"));
                x["sessions"] = Number(a.Get("sessionCount"));
                x["tools"] = Number(a.Get("toolCallCount"));
            }
            var mine = new JsonObject();
            foreach (var (m, n) in tokens.GetValueOrDefault(d) ?? [])
                if (Value(n) != 0) mine[m] = Number(n);
            x["tokens"] = mine;
        }
        // The cache keeps modelUsage and hourCounts as totals only, so the used days get them pro rata
        // (tokens per model, sessions); exact when every cached day is used.
        var anchor = days.Find(used[^1])!;
        var all = new Dictionary<string, double>(StringComparer.Ordinal);
        var taken = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (d, t) in tokens)
            foreach (var (m, n) in t)
            {
                all[m] = all.GetValueOrDefault(m) + Value(n);
                if (days.Find(d) is not null) taken[m] = taken.GetValueOrDefault(m) + Value(n);
            }
        static JsonNode Rounded(double n) => JsonValue.Create((long)PyCompat.Round(n));
        foreach (var (m, mu) in cache.Get("modelUsage") as JsonObject ?? [])
        {
            if (mu is not JsonObject || all.GetValueOrDefault(m) == 0) continue;
            var share = taken.GetValueOrDefault(m) / all[m];
            if (share != 0) Part(anchor, "usage")[m] = PyJson.Arr(ModelKeys.Select(k => (JsonNode?)Rounded(Value(mu.Get(k)) * share)));
        }
        var sessions = used.Sum(d => Value(days.Find(d)!.Get("sessions")));
        var total = Value(cache.Get("totalSessions"));
        var part = total != 0 ? sessions / total : 0;
        var hours = new JsonObject();
        foreach (var (h, v) in cache.Get("hourCounts") as JsonObject ?? [])
            if ((long)PyCompat.Round(Value(v) * part) is var n && n != 0) hours[h] = n;
        anchor["hours"] = hours;
        if (cache.Get("longestSession") is JsonObject longest && Millis(longest.Get("timestamp")) is { } t0
            && Order(Day(t0), first) < 0)
            anchor["longest"] = longest.DeepClone();
        if (cache.Get("firstSessionDate") is { } since && since.Str() is { } text && Millis(since) is { } t1
            && Order(Day(t1), first) < 0)
            anchor["first"] = text;
        return (days, later);
    }

    private static long Size(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception e) when (Errors.IsOs(e)) { return 0; }
    }

    /// <summary>st_birthtime; null where the file system keeps none.</summary>
    private static double? Born(string path)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) || !File.Exists(path)) return null;
        try { return (File.GetCreationTimeUtc(path) - DateTime.UnixEpoch).TotalSeconds; }
        catch (Exception e) when (Errors.IsOs(e)) { return null; }
    }

    /// <summary>
    /// What the profiles add for start..end, each copied transcript counted once; and how many profiles
    /// were read. A copy shared with the default profile was (or is now being) counted there: its entries
    /// are left out, unless the copy landed after Claude cached that day. Copies shared between profiles
    /// count once, from the fullest copy.
    /// </summary>
    private static (List<(string Day, JsonObject Sums)> Days, int Read) SideDays(string home, string store, string? start,
        string end, string? watermark, double? cacheMtime)
    {
        var main = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (p, k) in Transcripts(Paths.Join(home, "projects"))) main.TryAdd(k, p);
        var plans = Profiles(home, store).Select(p => (Profile: p, Files: Transcripts(Paths.Join(p, "projects")))).ToList();
        var copies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (_, files) in plans)
            foreach (var (p, k) in files)
            {
                if (!copies.TryGetValue(k, out var list)) copies[k] = list = [];
                list.Add(p);
            }
        var seen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var window = new Scan(start, end);

        HashSet<string> Uuids(string p)
        {
            // A copy last written before the window shares no entry with it (a copy keeps its mtime).
            if (seen.TryGetValue(p, out var known)) return known;
            var found = new HashSet<string>(StringComparer.Ordinal);
            if (window.Wants(p))
                foreach (var e in StatsMerge.Read(p) ?? [])
                    if (e.Get("uuid").Str() is { } uuid) found.Add(uuid);
            return seen[p] = found;
        }

        Func<string, bool> CountedInMain(string p)
        {
            var late = Born(p) is { } born && cacheMtime is { } cached && born > cached;
            return d => !late || watermark is null || Order(d, watermark) > 0;
        }

        (Func<string?, string, bool>, Func<string, bool>) Rules(string p, string k)
        {
            var ps = copies[k].OrderByDescending(Size).ToList(); // the fullest copy is the session's own record
            var rank = ps.IndexOf(p);
            var mp = main.GetValueOrDefault(k);
            var theirs = mp is not null ? Uuids(mp) : [];
            var inMain = mp is not null ? CountedInMain(mp) : _ => false;
            var earlier = new HashSet<string>(StringComparer.Ordinal);
            foreach (var q in ps.Take(rank)) earlier.UnionWith(Uuids(q));
            return ((u, d) => u is not null && (earlier.Contains(u) || (theirs.Contains(u) && inMain(d))),
                d => rank == 0 && !(mp is not null && inMain(d)));
        }

        var result = new OrderedDays();
        foreach (var (profile, files) in plans)
        {
            var (days, first) = OwnCache(profile, files, start);
            Sum(result, days);
            var scan = new Scan(first, end);
            foreach (var (p, k) in files)
            {
                if (!scan.Wants(p)) continue;
                if (copies[k].Count > 1 || main.ContainsKey(k))
                {
                    var (dup, session) = Rules(p, k);
                    scan.Add(p, dup, session);
                }
                else scan.Add(p);
            }
            Sum(result, scan.Days);
        }
        return (result.Where(p => Counts(p.Sums) && Order(p.Day, end) <= 0).ToList(), plans.Count);
    }

    /// <summary>The default profile's days, as Claude's next /stats would cache them.</summary>
    private static OrderedDays OwnDays(string home, string? start, string end)
    {
        var scan = new Scan(start, end);
        foreach (var (p, _) in Transcripts(Paths.Join(home, "projects"))) scan.Add(p);
        return scan.Days;
    }

    // ---- the ledger and the sync ----------------------------------------------------------------

    private static JsonObject LoadLedger(string path)
    {
        JsonNode? data;
        try { data = PyJson.Parse(FsUtil.ReadText(path)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new JsonObject { ["version"] = 1, ["mergedThrough"] = null, ["days"] = new JsonObject() };
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError)
        {
            throw new LedgerError($"{path} is unreadable ({e.Message}); merging without it would count every day twice");
        }
        if (data is JsonObject ledger && ledger.Get("days") is JsonObject days
            && days.All(p => IsDay(p.Key) && p.Value is JsonObject r && r.Get("add") is JsonObject add
                             && Blank().All(b => add.ContainsKey(b.Key)))
            && (ledger.Get("mergedThrough") is null || IsDay(ledger.Get("mergedThrough"))))
            return ledger;
        throw new LedgerError($"{path} is not a stats ledger; merging without it would count every day twice");
    }

    /// <summary>One pass: add every finished day the profiles have that the default cache lacks.</summary>
    public static JsonObject Sync(bool dryRun = false, double? now = null)
    {
        var (home, store) = (Paths.GetDefaultClaudeConfigHome(), Paths.GetBackupRoot());
        if (!Directory.Exists(Paths.Join(store, "sessions"))) return new JsonObject { ["status"] = "current", ["profiles"] = 0 };
        using var held = new FileLock(Paths.Join(store, ".stats-sync.lock"), timeout: 0);
        if (!held.Acquire()) return new JsonObject { ["status"] = "busy" };
        return SyncLocked(home, store, dryRun, now);
    }

    private static byte[]? Bytes(string path)
    {
        try { return FsUtil.ReadBytes(path); }
        catch (Exception e) when (Errors.IsOs(e)) { return null; }
    }

    private static JsonObject SyncLocked(string home, string store, bool dryRun, double? now)
    {
        var (cachePath, ledgerPath) = (Paths.Join(home, "stats-cache.json"), Paths.Join(store, Ledger));
        var (raw, cache, problem) = LoadCache(cachePath);
        if (cache is null) return new JsonObject { ["status"] = "skipped", ["reason"] = problem };
        var cacheMtime = Mtime(cachePath) is { } written ? (double?)(written - DateTime.UnixEpoch).TotalSeconds : null;
        var ledger = LoadLedger(ledgerPath);
        var (end, c, m) = (Yesterday(now), Watermark(cache), ledger.Get("mergedThrough").Str());
        var top = c is not null && Order(c, end) > 0 ? c : end;

        var entries = EntriesOf(cache);
        var days = (JsonObject)ledger["days"]!;
        var add = new OrderedDays();
        var lost = 0;
        foreach (var (d, value) in days)
        {
            var record = (JsonObject)value!;
            if (Order(d, top) > 0 || (c is not null && Order(d, c) <= 0 && PyJson.Same(entries(d), record.Get("post")))) continue;
            add.Set(d, (JsonObject)record["add"]!.DeepClone());
            lost++;
        }
        var (fresh, read) = m is not null && Order(m, end) >= 0
            ? (new List<(string Day, JsonObject Sums)>(), 0) : SideDays(home, store, Next(m), end, c, cacheMtime);
        foreach (var (d, x) in fresh) add.Set(d, x);
        var mergedThrough = m is not null && Order(m, end) > 0 ? m : end;
        var summary = new JsonObject { ["status"] = "current", ["watermark"] = c, ["mergedThrough"] = mergedThrough, ["profiles"] = read };
        JsonObject? merged = null;
        if (add.Count > 0)
        {
            var own = new OrderedDays();
            if (c is null || add.Any(p => Order(p.Day, c) > 0))
            {
                own = OwnDays(home, Next(c), end); // the default's own days up to `end`, as Claude would add them
                summary["watermark"] = top;
            }
            merged = raw is { Length: > 0 } ? (JsonObject)ParseBytes(raw)! : Empty();
            Apply(merged, own);
            Apply(merged, add);
            merged["lastComputedDate"] = summary.Get("watermark")?.DeepClone();
            summary["status"] = "merged";
            summary["days"] = fresh.Count;
            summary["reapplied"] = lost;
            summary["sessions"] = Total(add.Select(p => p.Sums.Get("sessions")));
            summary["messages"] = Total(add.Select(p => p.Sums.Get("messages")));
            summary["tokens"] = Total(add.SelectMany(p => (p.Sums.Get("tokens") as JsonObject ?? []).Select(t => t.Value)));
            var after = EntriesOf(merged);
            foreach (var (d, x) in add) days[d] = new JsonObject { ["add"] = x.DeepClone(), ["post"] = after(d) };
        }
        if (dryRun)
        {
            summary["dryRun"] = true;
            return summary;
        }
        if (Same(summary.Get("mergedThrough").Str(), m) && add.Count == 0) return summary;
        if (add.Count > 0 && !SameBytes(Bytes(cachePath), raw))
        {
            summary["status"] = "retry";
            summary["reason"] = "the stats cache changed while reading; next pass";
            return summary;
        }
        var kept = Paths.Join(store, Before);
        if (add.Count > 0 && raw is not null && !Paths.Exists(kept))
        {
            Sys.CheckPath(kept);
            File.WriteAllBytes(kept, FsUtil.ReadBytes(cachePath));
        }
        ledger["mergedThrough"] = summary.Get("mergedThrough")?.DeepClone();
        Settings.AtomicWriteJson(ledgerPath, ledger); // first: a crash before the cache write only repeats the work
        if (merged is not null) WriteCache(cachePath, merged);
        return summary;
    }

    private static bool SameBytes(byte[]? a, byte[]? b) => a is null || b is null ? a is null && b is null : a.AsSpan().SequenceEqual(b);

    private static string Grouped(JsonNode? number)
    {
        if (number.Int() is { } whole) return whole.ToString("#,0", CultureInfo.InvariantCulture);
        var text = PyCompat.Repr(Value(number));
        var dot = text.IndexOf('.');
        return dot > 0 && !text.Contains('e')
            ? long.Parse(text[..dot], CultureInfo.InvariantCulture).ToString("#,0", CultureInfo.InvariantCulture) + text[dot..] : text;
    }

    public static int Main(IReadOnlyList<string> argv)
    {
        var parser = new ArgParser("cswap stats-sync", description:
            "Count every account profile's Claude Code usage in the default login's /stats " +
            "(All time): finished days are added to ~/.claude/stats-cache.json, each once.");
        parser.AddFlag("--dry-run", "show what would be added, write nothing");
        parser.AddFlag("--json", "print the result as JSON");
        var args = parser.Parse(argv);
        JsonObject result;
        try { result = Sync(dryRun: args.Bool("dry_run")); }
        catch (Exception e) when (e is LedgerError || Errors.IsOs(e))
        {
            result = new JsonObject { ["status"] = "error", ["reason"] = e.Message };
        }
        var status = result.Get("status").Str();
        string Show(string key) => result.Get(key) is { } v ? v.Str() ?? PyJson.Dumps(v) : "None";
        if (args.Bool("json")) Sys.Print(PyJson.Dumps(result));
        else if (status == "merged")
            Sys.Print($"Added {Show("days")} day(s) from {Show("profiles")} profile(s)"
                      + (result.Get("reapplied").Truthy() ? $", re-added {Show("reapplied")}" : "")
                      + $": {Show("sessions")} sessions, {Show("messages")} messages, {Grouped(result.Get("tokens"))} tokens"
                      + $"; /stats now runs through {Show("watermark")}." + (args.Bool("dry_run") ? " (dry run)" : ""));
        else if (status == "current") Sys.Print($"Nothing new: profiles merged through {Show("mergedThrough")}.");
        else Sys.PrintErr($"{status}: {result.Get("reason").Str() ?? "another stats-sync is running"}");
        return status == "error" ? 1 : 0;
    }
}
