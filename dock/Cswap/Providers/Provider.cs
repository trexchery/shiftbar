// What providers/_auto.py needs of a provider module (the Python code passes the module itself), and the file,
// HTTP and value helpers the provider modules each define for themselves in Python.
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap;

/// <param name="Name">"codex", "grok" or "antigravity" (the Python module name).</param>
internal sealed record ProviderModule(string Name, Func<string> StoreDir, Func<bool, JsonObject> CmdList,
    Func<long, JsonObject> CmdSwitch, Func<IReadOnlyList<string>, int> Main);

/// <summary>Python's KeyError: its text is the repr of the missing key (a field name, never a value).</summary>
internal sealed class KeyError(string key) : Exception(PyCompat.Repr(key));

internal static class ProviderFiles
{
    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly UTF8Encoding Replacing = new(false, false);

    /// <summary>
    /// type(e).__name__. A sealed file that is not base64 raises binascii.Error in Python (class name "Error"),
    /// which Dpapi reports as a plain ValueError with the same text.
    /// </summary>
    public static string PyName(Exception e) =>
        e.GetType() == typeof(ValueError) && e.Message is "Only base64 data is allowed" or "Incorrect padding" ? "Error" : Errors.PyName(e);

    /// <summary>The CLI's answer to a command that failed.</summary>
    public static string Failure(Exception e) => PyJson.Dumps(JsonOutput.ErrorEnvelope(PyName(e), e.Message));

    /// <summary>str(value).</summary>
    public static string PyStr(JsonNode? node) => node.Str() ?? PyCompat.Repr(node);

    /// <summary>isinstance(value, (int, float)), which also takes a bool.</summary>
    public static double? Number(JsonNode? node) => node.Bool() is { } b ? (b ? 1 : 0) : node.Num();

    /// <summary>record["key"].</summary>
    public static JsonNode? Need(JsonNode? record, string key) =>
        record is JsonObject o && o.TryGetPropertyValue(key, out var value) ? value : throw new KeyError(key);

    // ---- files ------------------------------------------------------------------------------

    /// <summary>What Python's text mode writes: \n as the system's line end.</summary>
    public static byte[] TextBytes(string text)
    {
        try { return Strict.GetBytes(Sys.IsWindows ? text.Replace("\n", "\r\n") : text); }
        catch (EncoderFallbackException) { throw new ValueError("'utf-8' codec can't encode: surrogates not allowed"); }
    }

    /// <summary>A provider's _atomic_write: a temporary file beside the target, then a rename over it.</summary>
    public static void AtomicWrite(string path, string text)
    {
        var target = Paths.FromCwd(path);
        var parent = Paths.Parent(target);
        FsUtil.MakeDirs(parent);
        var temp = FsUtil.MakeTemp(parent, $".{Paths.Name(target)}.", ".tmp");
        try
        {
            FsUtil.WriteDurably(temp, TextBytes(text));
            FsUtil.ReplaceWithRetry(temp, target);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            throw;
        }
    }

    public static string ReadText(string path) => FsUtil.ReadTextWithRetry(Paths.FromCwd(path));

    public static bool IsFile(string path) => File.Exists(Paths.FromCwd(path));
    public static bool IsDirectory(string path) => Directory.Exists(Paths.FromCwd(path));

    public static void Unlink(string path) => FsUtil.Unlink(Paths.FromCwd(path));

    /// <summary>json.loads of the file; <paramref name="fallback"/> when there is none.</summary>
    public static JsonNode? ReadJson(string path, Func<JsonNode?> fallback)
    {
        string text;
        try { text = ReadText(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return fallback(); }
        return PyJson.Parse(text);
    }

    /// <summary>A cache file, which must hold an object.</summary>
    public static JsonObject ReadCache(string path) =>
        ReadJson(path, () => new JsonObject()) as JsonObject ?? throw new InvalidOperationException("The cache is not a JSON object");

    /// <summary>The "accounts" list of accounts.json, each entry detached from the document.</summary>
    public static List<JsonObject> Roster(string storeDir)
    {
        var data = ReadJson(Paths.Join(storeDir, "accounts.json"), () => new JsonObject { ["accounts"] = new JsonArray() });
        if (Need(data, "accounts") is not JsonArray accounts) throw new InvalidOperationException("accounts.json holds no list");
        return [.. accounts.Select(a => a as JsonObject is { } o ? o.Clone()! : throw new InvalidOperationException("Not an account"))];
    }

    public static void SaveRoster(string storeDir, IEnumerable<JsonObject> accounts) =>
        AtomicWrite(Paths.Join(storeDir, "accounts.json"),
            PyJson.Dumps(new JsonObject { ["accounts"] = PyJson.Arr(accounts.Select(a => (JsonNode?)a.Clone())) }, indent: 2));

    public static long NextNumber(List<JsonObject> accounts) =>
        (long)accounts.Select(a => Number(Need(a, "number")) ?? throw new InvalidOperationException("Not a number")).DefaultIfEmpty(0).Max() + 1;

    public static bool IsNumber(JsonObject account, long n) => Number(Need(account, "number")) == n;

    /// <summary>Path(dir).glob("*"): everything in the folder; nothing when there is none.</summary>
    public static List<string> Entries(string directory)
    {
        var full = Paths.FromCwd(directory);
        Sys.CheckPath(full);
        try { return [.. Directory.EnumerateFileSystemEntries(full).Select(p => Paths.Join(directory, Path.GetFileName(p)))]; }
        catch (Exception e) when (Errors.IsOs(e)) { return []; }
    }

    /// <summary>The order Python sorts paths of one folder in.</summary>
    public static List<string> Sorted(IEnumerable<string> paths) =>
        [.. paths.OrderBy(p => Paths.NormCase(p), StringComparer.Ordinal)];

    /// <summary>Path equality: without case on Windows.</summary>
    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>st_mtime_ns / 100 in .NET ticks (following links), or null when there is nothing at the path.</summary>
    public static long? MtimeTicks(string path) => Stat(path)?.Ticks;

    public static (long Ticks, long Size)? Stat(string path)
    {
        var full = Paths.FromCwd(path);
        Sys.CheckPath(full);
        try
        {
            FileSystemInfo info = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
            if (info.LinkTarget is not null && info.ResolveLinkTarget(true) is { } target) info = target;
            if (!info.Exists) return null;
            return (info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks, info is FileInfo f ? f.Length : 0);
        }
        catch (Exception e) when (Errors.IsOs(e)) { return null; }
    }

    /// <summary>st_mtime in seconds.</summary>
    public static double? Mtime(string path) => MtimeTicks(path) is { } ticks ? ticks / (double)TimeSpan.TicksPerSecond : null;

    /// <summary>
    /// The lines of a text file as Python's open(encoding="utf-8", errors="replace") gives them, without
    /// their ends; OSError when it cannot be opened.
    /// </summary>
    public static IEnumerable<string> Lines(string path)
    {
        var full = Paths.FromCwd(path);
        Sys.CheckPath(full);
        if (Directory.Exists(full)) throw new UnauthorizedAccessException($"Is a directory: '{path}'");
        using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Replacing, detectEncodingFromByteOrderMarks: false);
        while (reader.ReadLine() is { } line) yield return line;
    }

    /// <summary>is_pid_alive(int(file)) for a .pid file; false when it cannot be read.</summary>
    public static bool PidFileAlive(string path)
    {
        try { return PyCompat.TryInt(ReadText(path), out var pid) && ProcessDetection.IsPidAlive(pid); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return false; }
    }

    // ---- one change at a time ----------------------------------------------------------------

    [ThreadStatic] private static string? _changing;

    /// <summary>
    /// Held while a provider's accounts change, so that two programs never give out one number or read a login the
    /// other is just replacing. Within it, a further call of the same thread is free. Throws LockError.
    /// </summary>
    public static IDisposable Changing(string storeDir)
    {
        if (_changing == storeDir) return new Release(null, storeDir);
        var held = new FileLock(Paths.Join(storeDir, ".lock")).Enter();
        var before = _changing;
        _changing = storeDir;
        return new Release(held, before);
    }

    /// <summary>A renewed login stays in its window's folder until it can be stored; `list` tries again each time.</summary>
    public static string NotSaved(long n) =>
        $"the renewed login of account {n} could not be stored yet (is the Keychain locked, or the disk full?); it is kept and tried again";

    /// <summary>The same; null when another program holds it for too long.</summary>
    public static IDisposable? TryChanging(string storeDir)
    {
        try { return Changing(storeDir); }
        catch (LockError) { return null; }
    }

    private sealed class Release(FileLock? held, string? before) : IDisposable
    {
        public void Dispose()
        {
            _changing = before;
            held?.Dispose();
        }
    }

    // ---- encodings ---------------------------------------------------------------------------

    /// <summary>b64decode / urlsafe_b64decode as Python does without validate: stray characters are skipped.</summary>
    public static byte[] LenientBase64(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            var x = c == '-' ? '+' : c == '_' ? '/' : c;
            if (char.IsAsciiLetterOrDigit(x) || x is '+' or '/') sb.Append(x);
        }
        if (sb.Length % 4 == 1) throw new ValueError("Incorrect padding");
        sb.Append('=', (4 - sb.Length % 4) % 4);
        return Convert.FromBase64String(sb.ToString());
    }

    public static string Utf8(byte[] bytes)
    {
        try { return Strict.GetString(bytes); }
        catch (DecoderFallbackException) { throw new DecodeError("'utf-8' codec can't decode the file"); }
    }

    // ---- HTTP --------------------------------------------------------------------------------

    /// <summary>
    /// GET giving (status, JSON); an IOException (HttpFailure) when there is no answer and ValueError for an
    /// answer or a header urllib would refuse. An error status gives no body, as urllib's HTTPError.
    /// </summary>
    public static (int Code, JsonNode? Body) HttpGet(string url, params (string Name, string Value)[] headers)
    {
        var call = new HttpCall(url) { TimeoutS = 15 };
        foreach (var (name, value) in headers)
        {
            if (value.Any(c => c is '\r' or '\n' or > 'ÿ')) throw new ValueError("Invalid header value");
            call.Headers[name] = value;
        }
        var reply = Http.Send(call);
        if (reply.Status >= 300) return (reply.Status, null);
        var bytes = reply.Body.AsSpan();
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[3..];
        return (reply.Status, PyJson.Parse(Utf8(bytes.ToArray())));
    }
}
