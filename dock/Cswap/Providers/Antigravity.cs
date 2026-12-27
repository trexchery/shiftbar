// providers/antigravity.py: `cswap agy <cmd> --json` (Antigravity CLI).
//
// Store (<backup root>/providers/agy/):
//   accounts.json        roster, no secrets: number, email, authMethod, alias
//   creds/<n>.enc        {"blob": <agy stored token>}, sealed like grok's
//   creds/live-backup.enc  the live login as it was before the last `switch`
//   layout.json          where agy's file token storage keeps its token, learned by `enroll`
//   cache.json           last usage reading per identity (no secrets)
//   homes/<n>/           transient profile for `run` (plaintext deleted on exit)
//
// agy keeps one login: on Windows the generic credential gemini:antigravity in Credential Manager (on macOS the
// Keychain item service gemini, account antigravity, go-keyring layout). agy 1.6.4 added a second entry,
// antigravity-unified, and reads only that one while ~/.gemini/antigravity-unified-session exists. Usage comes
// from agy itself (`agy usage --json`), for the other accounts with the login in a profile of its own.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

internal sealed class AgyError(string message) : Exception(message);

internal static class Antigravity
{
    public const string KeyringService = "gemini";
    public const string KeyringUser = "antigravity";
    public const string UnifiedUser = "antigravity-unified";
    public const string UnifiedMark = ".gemini/antigravity-unified-session"; // under the user profile
    public const string GoKeyringB64 = "go-keyring-base64:";
    public const string GoKeyringHex = "go-keyring-encoded:";
    public const string UserinfoUrl = "https://openidconnect.googleapis.com/v1/userinfo";
    public const double FetchTtlS = 180;
    public const double IdleTtlS = 900; // an account not in use changes only when a window resets
    public const double AskTimeoutS = 45;
    public const double ForcedMinS = 60;
    public const double ExpirySkewS = 30;
    public const string ForceFileEnv = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE";
    // Where agy's file storage keeps a consumer login. The name moved between releases and agy updates itself,
    // so `run` writes both, plus whatever `enroll` learned.
    public static readonly string[] TokenFiles =
    [
        ".gemini/antigravity-cli/antigravity-oauth-token",
        ".gemini/antigravity-cli/antigravity-oauth-token-unified",
    ];
    private static readonly HashSet<string> ScanSkipDirs = new(StringComparer.Ordinal)
    {
        "conversations", "brain", "builtin", "plugins", "log", "cache", "sandbox", "node_modules", "crashes",
        "persistent_terminals", "annotations", "implicit",
    };
    public const int ScanMaxBytes = 64 * 1024;
    public const string RestartNote =
        "running agy sessions keep their account until restarted (they write their own login back when they refresh it, " +
        "which can undo the switch); new agy sessions use the new account";
    private const int CredMaxBlob = 5 * 512; // CRED_MAX_CREDENTIAL_BLOB_SIZE

    public static ProviderModule Module => new("antigravity", StoreDir, CmdList, CmdSwitch, Main);

    public static string StoreDir() => Paths.Join(Paths.GetBackupRoot(), "providers", "agy");

    public static string AgyLogDir(string? home = null) => Paths.Join(home ?? Sys.Home, ".gemini", "antigravity-cli", "log");

    /// <summary>Environment that keeps an agy process's login inside <paramref name="home"/>.</summary>
    public static Dictionary<string, string> LoginEnv(string home)
    {
        home = Paths.Normalize(home);
        return new Dictionary<string, string>
        {
            ["USERPROFILE"] = home,
            ["HOME"] = home,
            ["APPDATA"] = Paths.Join(home, "AppData", "Roaming"),
            ["LOCALAPPDATA"] = Paths.Join(home, "AppData", "Local"),
            [ForceFileEnv] = "1",
        };
    }

    // ---- files -------------------------------------------------------------------------------

    internal static List<JsonObject> Roster() => ProviderFiles.Roster(StoreDir());
    internal static void SaveRoster(IEnumerable<JsonObject> accounts) => ProviderFiles.SaveRoster(StoreDir(), accounts);
    internal static string CredPath(string n) => Paths.Join(StoreDir(), "creds", $"{n}.enc");
    internal static string CredPath(long n) => CredPath(n.ToString(CultureInfo.InvariantCulture));

    internal static void Seal(string n, JsonNode blob) =>
        ProviderCredentials.Write(CredPath(n), PyJson.Dumps(new JsonObject { ["blob"] = blob.DeepClone() }), ProviderFiles.AtomicWrite);

    internal static void Seal(long n, JsonNode blob) => Seal(n.ToString(CultureInfo.InvariantCulture), blob);

    internal static JsonObject Unseal(long n)
    {
        string text;
        try { text = ProviderCredentials.Read(CredPath(n), ProviderFiles.AtomicWrite); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new AgyError($"account {n} has no stored credentials");
        }
        return ProviderFiles.Need(PyJson.Parse(text), "blob") as JsonObject ?? throw new InvalidOperationException("blob is not an object");
    }

    internal static JsonObject? Layout()
    {
        if (ProviderFiles.ReadJson(Paths.Join(StoreDir(), "layout.json"), () => null) is not JsonObject data
            || data.Get("relpath").Str() is not { } relpath) return null;
        var rel = Paths.Normalize(relpath);
        var absolute = OperatingSystem.IsWindows()
            ? rel.StartsWith(@"\\", StringComparison.Ordinal) || (rel.Length > 2 && rel[1] == ':' && rel[2] == '\\')
            : rel.StartsWith('/');
        return absolute || rel.Split(Path.DirectorySeparatorChar).Contains("..") ? null : data;
    }

    /// <summary>(path, shape) of every file an agy release may read its login from.</summary>
    private static List<(string Path, string Shape)> TokenFilesOf(string home, JsonObject? layout)
    {
        var files = TokenFiles.Select(rel => (Path: Paths.Join(home, rel), Shape: "stored")).ToList();
        if (layout is not null)
        {
            var path = Paths.Join(home, ProviderFiles.PyStr(ProviderFiles.Need(layout, "relpath")));
            var shape = layout.Has("shape") ? ProviderFiles.PyStr(layout.Get("shape")) : "stored";
            var at = files.FindIndex(f => ProviderFiles.PathComparer.Equals(f.Path, path));
            if (at < 0) files.Add((path, shape));
            else files[at] = (files[at].Path, shape);
        }
        return files;
    }

    private static List<string> NewestFirst(IEnumerable<string> paths) =>
        [.. paths.Where(p => Paths.Exists(Paths.FromCwd(p))).OrderByDescending(p => ProviderFiles.MtimeTicks(p) ?? 0)];

    // ---- live credential (Credential Manager / Keychain) -------------------------------------

    private static string? WinCredRead(string user)
    {
        byte[]? raw;
        try { raw = Sys.World.WinCredentials.Read($"{KeyringService}:{user}"); }
        catch (WinCredentialError e) { throw new AgyError($"Credential Manager read failed (error {e.Error})"); }
        if (raw is null) return null;
        try { return new UTF8Encoding(false, true).GetString(raw); }
        catch (DecoderFallbackException) { throw new AgyError("agy credential is not UTF-8 text"); }
    }

    private static void WinCredWrite(string user, string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > CredMaxBlob) throw new AgyError("agy credential exceeds the Credential Manager size limit");
        try { Sys.World.WinCredentials.Write($"{KeyringService}:{user}", user, data); }
        catch (WinCredentialError e) { throw new AgyError($"Credential Manager write failed (error {e.Error})"); }
    }

    internal static string KeychainDecode(string value)
    {
        value = value.Trim();
        if (value.StartsWith(GoKeyringB64, StringComparison.Ordinal))
            return ProviderFiles.Utf8(ProviderFiles.LenientBase64(value[GoKeyringB64.Length..]));
        if (value.StartsWith(GoKeyringHex, StringComparison.Ordinal))
        {
            var hex = new string([.. value[GoKeyringHex.Length..].Where(c => !char.IsWhiteSpace(c))]);
            try { return ProviderFiles.Utf8(Convert.FromHexString(hex)); }
            catch (FormatException) { throw new ValueError("non-hexadecimal number found in fromhex() arg"); }
        }
        return value;
    }

    private static string? KeyringRead(string user)
    {
        if (Sys.IsWindows) return WinCredRead(user);
        if (Sys.IsMac)
        {
            string? value;
            try { value = MacKeychain.GetPassword(KeyringService, user); }
            catch (Exception e) when (MacKeychain.IsKeychainError(e)) { throw new AgyError("Keychain is unavailable; unlock it and retry"); }
            return value is null ? null : KeychainDecode(value);
        }
        throw new AgyError("agy accounts are supported on Windows and macOS only");
    }

    private static void KeyringWrite(string user, string text)
    {
        if (Sys.IsWindows)
        {
            WinCredWrite(user, text);
            if (WinCredRead(user) != text) throw new AgyError("Credential Manager write verification failed");
            return;
        }
        if (Sys.IsMac)
        {
            var encoded = GoKeyringB64 + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
            try { MacKeychain.SetPassword(KeyringService, user, encoded); }
            catch (Exception e) when (MacKeychain.IsKeychainError(e)) { throw new AgyError("Keychain write failed; unlock it and retry"); }
            return;
        }
        throw new AgyError("agy accounts are supported on Windows and macOS only");
    }

    private static string UnifiedMarkPath() => Paths.Join(Sys.Home, UnifiedMark);

    /// <summary>The login text agy signs in with, or null when signed out.</summary>
    internal static string? ReadLiveBlob() => KeyringRead(Paths.Exists(UnifiedMarkPath()) ? UnifiedUser : KeyringUser);

    /// <summary>Make the text the login agy signs in with next. The mark moves last: until then agy keeps the login it had.</summary>
    internal static void WriteLiveBlob(string text)
    {
        var mark = UnifiedMarkPath();
        if ((ParseBlob(text)?.Get("unified")).Truthy())
        {
            KeyringWrite(UnifiedUser, text);
            FsUtil.MakeDirs(Paths.Parent(mark));
            if (File.Exists(mark)) File.SetLastWriteTimeUtc(mark, DateTime.UtcNow);
            else if (!Directory.Exists(mark)) File.Create(mark).Dispose();
        }
        else
        {
            KeyringWrite(KeyringUser, text);
            FsUtil.Unlink(mark);
        }
    }

    // ---- auth parsing ------------------------------------------------------------------------

    /// <summary>A StoredToken object from agy's stored JSON, or a bare oauth2 token.</summary>
    internal static JsonObject? AsBlob(JsonNode? obj)
    {
        if (obj is not JsonObject o) return null;
        if (o.Get("token") is JsonObject token && (token.Get("access_token").Truthy() || token.Get("refresh_token").Truthy())) return o;
        if (o.Get("refresh_token").Truthy() && o.Get("access_token").Truthy()) return new JsonObject { ["token"] = o.DeepClone() };
        return null;
    }

    internal static JsonObject? ParseBlob(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try { return AsBlob(PyJson.Parse(text)); }
        catch (JsonError) { return null; }
    }

    private static IsoDateTime? ParseTime(JsonNode? value)
    {
        if (value.Str() is not { Length: > 0 } s) return null;
        // Go writes up to 9 fractional digits; datetime takes at most 6.
        var text = Regex.Replace(s.Replace("Z", "+00:00"), @"(\.[0-9]{6})[0-9]+", "$1");
        return PyCompat.FromIsoFormat(text) is { Offset: not null } time ? time : null;
    }

    internal static bool Expired(JsonObject blob, double now) =>
        ParseTime(blob.Get("token").Get("expiry")) is { } exp && exp.Timestamp <= now + ExpirySkewS;

    /// <summary>Last "OAuth: authenticated successfully as &lt;email&gt;" in agy's newest logs.</summary>
    private static string? EmailFromLogs(string logDir)
    {
        var logs = ProviderFiles.Entries(logDir)
            .Where(p => Glob(Paths.Name(p), "cli-", ".log"))
            .OrderByDescending(p => ProviderFiles.MtimeTicks(p) ?? 0).Take(3);
        foreach (var path in logs)
        {
            string text;
            try { text = ProviderFiles.ReadText(path); }
            catch (Exception e) when (e is ValueError || Errors.IsOs(e)) { continue; }
            var found = Regex.Matches(text, @"authenticated successfully as (\S+@\S+)");
            if (found.Count > 0) return found[^1].Groups[1].Value;
        }
        return null;
    }

    private static bool Glob(string name, string prefix, string suffix)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return name.Length >= prefix.Length + suffix.Length && name.StartsWith(prefix, comparison) && name.EndsWith(suffix, comparison);
    }

    /// <summary>The Google account email of a login: stored claim, else userinfo, else logs.</summary>
    internal static string EmailOf(JsonObject blob, string? logDir = null, double? now = null)
    {
        if (blob.Get("id_token_email").Str() is { } claim && claim.Contains('@')) return claim;
        var access = blob.Get("token").Get("access_token");
        if (access.Truthy() && !Expired(blob, now ?? Sys.Time()))
        {
            try
            {
                var (code, body) = ProviderFiles.HttpGet(UserinfoUrl,
                    ("Authorization", $"Bearer {ProviderFiles.PyStr(access)}"), ("Accept", "application/json"));
                if (code == 200 && body.Get("email").Str() is { } found) return found;
            }
            catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { }
        }
        if (logDir is not null && EmailFromLogs(logDir) is { Length: > 0 } email) return email;
        throw new AgyError("could not tell which Google account this agy login belongs to");
    }

    private static string Key(string email) => email.Trim().ToLowerInvariant();

    private static string AccountEmail(JsonObject account) =>
        ProviderFiles.Need(account, "email").Str() ?? throw new InvalidOperationException("email is not text");

    private static JsonObject? Live() => ParseBlob(ReadLiveBlob());

    private static JsonObject Find(long n) =>
        Roster().FirstOrDefault(a => ProviderFiles.IsNumber(a, n)) ?? throw new AgyError($"no agy account {n}");

    private static long Number(JsonObject account) => (long)ProviderFiles.Number(ProviderFiles.Need(account, "number"))!.Value;

    private static string? LiveKey(JsonObject? live)
    {
        if (live is null) return null;
        if (live.Get("id_token_email").Str() is { Length: > 0 } email) return Key(email);
        // No stored claim: match by token instead of a network/log lookup.
        foreach (var acc in Roster())
        {
            try
            {
                if (PyJson.Same(Unseal(Number(acc)).Get("token").Get("refresh_token"), live.Get("token").Get("refresh_token")))
                    return Key(AccountEmail(acc));
            }
            catch (Exception e) when (e is AgyError or ValueError or KeyError || Errors.IsOs(e)) { }
        }
        return null;
    }

    // ---- usage -------------------------------------------------------------------------------

    /// <summary>
    /// The groups of `agy usage --json` to the internal usage dict. Each model group has its own 5-hour and
    /// weekly window, so every bucket becomes a named scoped window. A bucket without a known fraction is skipped.
    /// </summary>
    internal static JsonObject ParseUsage(JsonNode? groups)
    {
        var scoped = new JsonArray();
        foreach (var item in groups as JsonArray ?? [])
        {
            if (item is not JsonObject group) continue;
            foreach (var entryNode in group.Get("buckets") as JsonArray ?? [])
            {
                if (entryNode is not JsonObject bucket || bucket.Get("disabled").Truthy()) continue;
                var fraction = bucket.Get("remaining_fraction");
                if (fraction.Bool() is not null || fraction.Num() is not { } frac) continue;
                var window = bucket.Has("window") ? ProviderFiles.PyStr(bucket.Get("window")) : "";
                var kind = window.ToLowerInvariant() switch { "5h" => "5-hour", "weekly" => "weekly", _ => null };
                if (kind is null) continue;
                var name = group.Get("name").Truthy() ? ProviderFiles.PyStr(group.Get("name")) : "Antigravity";
                // Python's max(0.0, nan) is 0.0 and min(1.0, 0.0) is 0.0
                var clamped = double.IsNaN(frac) ? 0.0 : Math.Min(1.0, Math.Max(0.0, frac));
                var entry = new JsonObject { ["name"] = $"{name} · {kind}", ["pct"] = PyCompat.Round((1.0 - clamped) * 100, 1) };
                var reset = bucket.Get("reset_time");
                if (ParseTime(reset) is not null) entry["resets_at"] = reset.Clone();
                scoped.Add((JsonNode)entry);
            }
        }
        return scoped.Count > 0 ? new JsonObject { ["scoped"] = scoped } : new JsonObject();
    }

    private static string? AgyExe()
    {
        if (Sys.World.Processes.Which("agy") is { } exe) return exe;
        if (Sys.IsWindows && Sys.Env("LOCALAPPDATA") is { Length: > 0 } local)
        {
            var fallback = Paths.Join(local, "agy", "bin", "agy.exe");
            if (ProviderFiles.IsFile(fallback)) return fallback;
        }
        return null;
    }

    /// <summary>Runs agy unseen; an OSError or ProcessTimeout when that fails.</summary>
    private static ProcessOutcome Agy(string[] args, Dictionary<string, string> env)
    {
        var exe = AgyExe() ?? throw new FileNotFoundException("agy");
        return Sys.World.Processes.Run(new ProcessSpec(exe, args) { Env = env, Input = "", TimeoutS = AskTimeoutS, NoWindow = true });
    }

    private static Dictionary<string, string> Environ() => new(Sys.World.Env, Sys.World.Env.Comparer);

    private static Dictionary<string, string> EnvIn(string home)
    {
        var env = Environ();
        foreach (var (name, value) in LoginEnv(home)) env[name] = value;
        return env;
    }

    /// <summary>Whether the installed agy has the usage command. Asked once per release: an older one would take the word for a prompt.</summary>
    private static bool TellsUsage(JsonObject cache)
    {
        if (AgyExe() is not { } exe) return false;
        var stat = ProviderFiles.Stat(exe) ?? throw new FileNotFoundException(exe);
        var release = string.Create(CultureInfo.InvariantCulture, $"{stat.Size}-{stat.Ticks * 100}");
        var known = cache.Get("agy-release") as JsonObject;
        if (known is null || known.Get("release").Str() != release)
        {
            var help = Agy(["usage", "--help"], Environ());
            known = new JsonObject
            {
                ["release"] = release,
                ["usage"] = Regex.IsMatch(help.Stdout + help.Stderr, @"agy(\.exe)? usage", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            };
            cache["agy-release"] = known;
        }
        return ProviderFiles.Need(known, "usage").Truthy();
    }

    private sealed record Answer(string Status, JsonObject? Usage, string? Error);

    /// <summary>The usage of the login agy finds in env; never throws for agy's failures.</summary>
    private static Answer Ask(Dictionary<string, string> env)
    {
        ProcessOutcome done;
        try { done = Agy(["--no-server", "usage", "--json"], env); }
        catch (ProcessTimeout) { return new("unavailable", null, "timeout"); }
        catch (Exception e) when (Errors.IsOs(e)) { return new("unavailable", null, "agy-not-started"); }
        if (done.ExitCode != 0)
            return (done.Stdout + done.Stderr).ToLowerInvariant().Contains("sign in")
                ? new("token_expired", null, null)
                : new("unavailable", null, $"agy-exit-{done.ExitCode}");
        if (!PyJson.TryParse(done.Stdout, out var doc) || doc.Get("command").Get("data") is not JsonObject data || !data.Has("groups"))
            return new("unavailable", null, "unreadable");
        var usage = ParseUsage(data.Get("groups"));
        return usage.Count > 0 ? new("ok", usage, null) : new("unavailable", null, "no-windows");
    }

    private static bool HomeInUse(string home) => ProviderFiles.PidFileAlive(Paths.Join(home, ".pid"));

    private static string HomeOf(JsonObject acc) =>
        Paths.Join(StoreDir(), "homes", ProviderFiles.PyStr(ProviderFiles.Need(acc, "number")));

    private static Answer Fetch(JsonObject acc, bool active, JsonObject blob)
    {
        if (active) return Ask(Environ());
        var home = HomeOf(acc);
        Answer? answer = null;
        try
        {
            // not ours to use: a `run` of this account, whose agy keeps the login there up to date
            if (!SignedIn(acc, blob, Layout(), env => answer = Ask(env))) return Ask(EnvIn(home));
        }
        catch (LockError) { return new Answer("unavailable", null, "timeout"); }
        return answer!;
    }

    private static string Serialize(JsonObject blob, string shape) =>
        PyJson.Dumps(shape == "oauth2" ? ProviderFiles.Need(blob, "token") : blob, compact: true);

    private static JsonObject Row(JsonObject acc, bool active, JsonObject? blob, JsonObject entry, double now)
    {
        var row = new JsonObject
        {
            ["number"] = ProviderFiles.Need(acc, "number").Clone(), ["email"] = ProviderFiles.Need(acc, "email").Clone(), ["active"] = active,
        };
        if (acc.Get("alias").Truthy()) row["alias"] = acc.Get("alias").Clone();
        var status = blob is not null ? entry.Get("status") : JsonValue.Create("no_credentials");
        var usage = entry.Get("usage");
        var at = ProviderFiles.Number(entry.Get("fetchedAt"));
        double? age = at is { } f && f != 0 ? PyCompat.Round(now - f, 1) : null;
        if (status.Str() == "ok" && usage.Truthy())
        {
            row["usageStatus"] = "ok";
            row["usage"] = JsonOutput.UsageToJson(usage);
            row["usageAgeSeconds"] = age;
            return row;
        }
        row["usageStatus"] = status.Truthy() ? status.Clone() : "unavailable";
        row["usage"] = null;
        if (usage.Truthy()) // stale reading, shown as last-known
        {
            row["lastGoodUsage"] = JsonOutput.UsageToJson(usage);
            row["lastGoodAgeSeconds"] = age;
        }
        if (entry.Get("error").Truthy()) row["usageError"] = entry.Get("error").Clone();
        if (status.Str() == "token_expired") row["usageNote"] = "login expired and could not be renewed; sign in again with agy, then re-add";
        else if (entry.Get("error").Str() == "agy-too-old") row["usageNote"] = "update Antigravity (agy update) to see its usage";
        else if (!usage.Truthy()) row["usageNote"] = "usage not available";
        return row;
    }

    // ---- commands ----------------------------------------------------------------------------

    /// <summary>
    /// Delete plaintext tokens left in homes/&lt;n&gt; by a `run` that died (console closed), after sealing back a
    /// same-account refreshed login.
    /// </summary>
    private static void SweepHomes()
    {
        var layout = Layout();
        List<string> Left(string home) => [.. TokenFilesOf(home, layout).Select(f => f.Path).Where(Paths.Exists)];
        var homes = ProviderFiles.Entries(Paths.Join(StoreDir(), "homes")).Where(h => Left(h).Count > 0).ToList();
        if (homes.Count == 0) return;
        using var held = ProviderFiles.TryChanging(StoreDir());
        if (held is null) return; // the next one does it
        foreach (var home in homes)
            if (!HomeInUse(home) && Saved(home, layout))
                foreach (var path in Left(home)) ProviderFiles.Unlink(path);
    }

    /// <summary>
    /// The newest login agy wrote in homes/&lt;n&gt; goes back into the store when it is this account's. True: nothing is
    /// lost by deleting the files. False: they hold the only copy of a renewed login (locked Keychain, full disk).
    /// </summary>
    private static bool Saved(string home, JsonObject? layout, IReadOnlyDictionary<string, string>? originals = null)
    {
        JsonObject? blob = null;
        long number;
        try
        {
            foreach (var path in NewestFirst(TokenFilesOf(home, layout).Select(f => f.Path)))
            {
                var text = ProviderFiles.ReadText(path);
                if (originals?.GetValueOrDefault(path) == text) continue;
                blob = ParseBlob(text);
                break; // the newest file agy wrote is its login; older ones are stale
            }
            if (blob is null || !PyCompat.TryInt(Paths.Name(home), out var n)) return true;
            var email = Key(EmailOf(blob, AgyLogDir(home)));
            List<JsonObject> roster;
            try { roster = Roster(); }
            catch (ValueError) { return false; } // whose it is cannot be told now
            if (roster.FirstOrDefault(a => ProviderFiles.IsNumber(a, n)) is not { } acc || email != Key(AccountEmail(acc))) return true;
            number = Number(acc);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception e) when (Errors.IsOs(e)) { return false; }
        catch (Exception e) when (e is AgyError or ValueError or KeyError) { return true; } // no login
        try { Seal(number, blob); }
        catch (Exception e) when (e is ValueError || Errors.IsOs(e)) { return false; }
        return true;
    }

    private static bool Due(JsonObject entry, bool active, bool refresh, double now) =>
        now - (ProviderFiles.Number(entry.Get("attemptAt")) ?? 0) >= (refresh ? ForcedMinS : active ? FetchTtlS : IdleTtlS);

    /// <summary>Two at a time: each is an agy of its own for a couple of seconds.</summary>
    private static Answer[] FetchAll(List<(JsonObject Account, bool Active, JsonObject Blob)> ask)
    {
        var answers = new Answer[ask.Count];
        var failures = new System.Runtime.ExceptionServices.ExceptionDispatchInfo?[ask.Count];
        using var slots = new SemaphoreSlim(2);
        var tasks = ask.Select((a, i) =>
        {
            slots.Wait();
            return Task.Factory.StartNew(() =>
            {
                try { answers[i] = Fetch(a.Account, a.Active, a.Blob); }
                catch (Exception e) { failures[i] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
                finally { slots.Release(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }).ToArray();
        Task.WaitAll(tasks);
        foreach (var failure in failures) failure?.Throw();
        return answers;
    }

    public static JsonObject CmdList(bool refresh)
    {
        SweepHomes();
        var live = Live();
        var liveKey = LiveKey(live);
        var cachePath = Paths.Join(StoreDir(), "cache.json");
        var cache = ProviderFiles.ReadCache(cachePath);
        var now = Sys.Time();
        var found = new List<(JsonObject Account, bool Active, JsonObject? Blob)>();
        var ask = new List<(JsonObject Account, bool Active, JsonObject Blob)>();
        JsonNode? activeNumber = null;
        foreach (var acc in Roster())
        {
            var active = Key(AccountEmail(acc)) == liveKey;
            JsonObject? blob;
            if (active)
            {
                activeNumber = ProviderFiles.Need(acc, "number").Clone();
                blob = live;
            }
            else
            {
                try { blob = Unseal(Number(acc)); }
                catch (Exception e) when (e is AgyError or ValueError or KeyError || Errors.IsOs(e)) { blob = null; }
            }
            found.Add((acc, active, blob));
            if (blob is not null && Due(cache.Get(Key(AccountEmail(acc))) as JsonObject ?? new JsonObject(), active, refresh, now))
                ask.Add((acc, active, blob));
        }
        if (ask.Count > 0)
        {
            bool able;
            try { able = TellsUsage(cache); }
            catch (Exception e) when (e is ProcessTimeout || Errors.IsOs(e)) { able = false; }
            var answers = able
                ? FetchAll(ask)
                : [.. ask.Select(_ => new Answer("unavailable", null, AgyExe() is not null ? "agy-too-old" : "agy-not-found"))];
            for (var i = 0; i < ask.Count; i++)
            {
                var key = Key(AccountEmail(ask[i].Account));
                var entry = (cache.Get(key) as JsonObject)?.Clone() ?? new JsonObject();
                entry["attemptAt"] = now;
                entry["status"] = answers[i].Status;
                entry["error"] = answers[i].Error;
                if (answers[i].Usage is { } usage)
                {
                    entry["usage"] = usage.Clone();
                    entry["fetchedAt"] = now;
                }
                cache[key] = entry;
            }
        }
        var rows = new JsonArray();
        foreach (var (acc, active, blob) in found)
            rows.Add((JsonNode)Row(acc, active, blob, cache.Get(Key(AccountEmail(acc))) as JsonObject ?? new JsonObject(), now));
        ProviderFiles.AtomicWrite(cachePath, PyJson.Dumps(cache));
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["activeAccountNumber"] = activeNumber, ["accounts"] = rows };
    }

    /// <summary>Add or overwrite (same email) an account; returns what was added.</summary>
    internal static JsonObject Import(JsonObject blob, string email)
    {
        using var held = ProviderFiles.Changing(StoreDir());
        var accounts = Roster();
        var acc = accounts.FirstOrDefault(a => Key(AccountEmail(a)) == Key(email));
        var created = acc is null;
        if (acc is null)
        {
            acc = new JsonObject { ["number"] = ProviderFiles.NextNumber(accounts) };
            accounts.Add(acc);
        }
        acc["email"] = email;
        if (blob.Get("auth_method").Truthy()) acc["authMethod"] = ProviderFiles.PyStr(blob.Get("auth_method"));
        if (!blob.Get("id_token_email").Truthy())
        {
            blob = blob.Clone()!; // agy reads it too; keeps identity offline
            blob["id_token_email"] = email;
        }
        Seal(Number(acc), blob);
        SaveRoster(accounts);
        return new JsonObject { ["number"] = acc["number"].Clone(), ["email"] = acc["email"].Clone(), ["created"] = created };
    }

    private static JsonObject Envelope(string name, JsonNode value) =>
        new() { ["schemaVersion"] = JsonOutput.SchemaVersion, [name] = value };

    public static JsonObject CmdAddCurrent()
    {
        var live = Live() ?? throw new AgyError("no agy login found (sign in by running `agy`)");
        return Envelope("added", Import(live, EmailOf(live, AgyLogDir())));
    }

    /// <summary>Newest file under root holding an agy token: (path, shape, blob).</summary>
    private static (string Path, string Shape, JsonObject Blob)? ScanForToken(string root)
    {
        (long Time, string Path, string Shape, JsonObject Blob)? best = null;
        void Walk(string folder, int depth)
        {
            var full = Paths.FromCwd(folder);
            Sys.CheckPath(full);
            List<string> files, directories;
            try
            {
                directories = [.. Directory.EnumerateDirectories(full).Select(p => Path.GetFileName(p))];
                files = [.. Directory.EnumerateFiles(full).Select(p => Path.GetFileName(p))];
            }
            catch (Exception e) when (Errors.IsOs(e)) { return; }
            foreach (var name in files)
            {
                var path = Paths.Join(folder, name);
                JsonNode? obj;
                if (ProviderFiles.Stat(path) is not { } stat || stat.Size > ScanMaxBytes || stat.Size < 20) continue;
                try { obj = PyJson.Parse(ProviderFiles.ReadText(path)); }
                catch (Exception e) when (e is ValueError || Errors.IsOs(e)) { continue; }
                if (AsBlob(obj) is not { } blob) continue;
                var shape = ReferenceEquals(blob, obj) ? "stored" : "oauth2";
                if (best is null || stat.Ticks > best.Value.Time) best = (stat.Ticks, path, shape, blob);
            }
            foreach (var name in directories)
            {
                if (ScanSkipDirs.Contains(name) || depth > 40) continue;
                var path = Paths.Join(folder, name);
                if (new DirectoryInfo(Paths.FromCwd(path)).LinkTarget is not null) continue;
                Walk(path, depth + 1);
            }
        }
        Walk(root, 0);
        return best is { } b ? (b.Path, b.Shape, b.Blob) : null;
    }

    public static JsonObject CmdEnroll(string configDir)
    {
        var root = Paths.ExpandUser(Paths.Normalize(configDir));
        var found = ProviderFiles.IsDirectory(root) ? ScanForToken(root) : null;
        if (found is not { } token)
            throw new AgyError($"no agy login found in {configDir} (did the sign-in finish? " +
                               "otherwise sign in with plain `agy` and use add-current)");
        var email = EmailOf(token.Blob, AgyLogDir(root));
        var added = Import(token.Blob, email);
        var relpath = Path.GetRelativePath(Paths.FromCwd(root), Paths.FromCwd(token.Path)).Replace('\\', '/');
        ProviderFiles.AtomicWrite(Paths.Join(StoreDir(), "layout.json"),
            PyJson.Dumps(new JsonObject { ["relpath"] = relpath, ["shape"] = token.Shape }));
        return Envelope("added", added);
    }

    /// <summary>Environment the tray sets on agy before `enroll &lt;dir&gt;`.</summary>
    public static JsonObject CmdLoginEnv(string configDir)
    {
        var env = new JsonObject();
        foreach (var (name, value) in LoginEnv(Paths.ExpandUser(Paths.Normalize(configDir)))) env[name] = value;
        return Envelope("env", env);
    }

    private static JsonObject Ref(long n, JsonObject account) => new() { ["number"] = n, ["email"] = ProviderFiles.Need(account, "email").Clone() };

    public static JsonObject CmdSwitch(long n)
    {
        var target = Find(n);
        var to = Ref(n, target);
        using var held = ProviderFiles.Changing(StoreDir());
        SweepHomes();
        var blob = Unseal(n);
        var liveText = ReadLiveBlob();
        var live = ParseBlob(liveText);
        if (live is not null && LiveKey(live) == Key(AccountEmail(target)))
            return new JsonObject
            {
                ["schemaVersion"] = JsonOutput.SchemaVersion, ["switched"] = false, ["from"] = null, ["to"] = to, ["reason"] = "already active",
            };
        JsonObject? from = null;
        // Keep the live login as it is right now, whatever it is.
        if (!string.IsNullOrEmpty(liveText)) Seal("live-backup", new JsonObject { ["raw"] = liveText });
        if (live is not null)
        {
            // Keep the live login's (possibly refreshed) tokens, enrolling it if new.
            try
            {
                var kept = Import(live, EmailOf(live, AgyLogDir()));
                from = new JsonObject { ["number"] = kept["number"].Clone(), ["email"] = kept["email"].Clone() };
            }
            catch (AgyError) { } // unidentifiable; still kept in live-backup
        }
        WriteLiveBlob(Serialize(blob, "stored"));
        return new JsonObject
        {
            ["schemaVersion"] = JsonOutput.SchemaVersion, ["switched"] = true, ["from"] = from, ["to"] = to, ["reason"] = null,
            ["note"] = RestartNote,
        };
    }

    public static JsonObject CmdRemove(long n)
    {
        var acc = Find(n);
        using var held = ProviderFiles.Changing(StoreDir());
        if (Sys.IsMac) ProviderCredentials.Delete(CredPath(n));
        SaveRoster(Roster().Where(a => !ProviderFiles.IsNumber(a, n)));
        if (!Sys.IsMac) ProviderFiles.Unlink(CredPath(n));
        return Envelope("removed", Ref(n, acc));
    }

    /// <summary>
    /// Hands <paramref name="body"/> the environment in which agy finds this account's login, in a profile of its
    /// own. Afterwards what agy renewed there goes back into the sealed record, and the plaintext is deleted.
    /// False: another program is using that profile, and nothing was done.
    /// </summary>
    private static bool SignedIn(JsonObject acc, JsonObject blob, JsonObject? layout, Action<Dictionary<string, string>> body)
    {
        var home = HomeOf(acc);
        var pid = Paths.Join(home, ".pid");
        var originals = TokenFilesOf(home, layout).ToDictionary(f => f.Path, f => Serialize(blob, f.Shape));
        using (ProviderFiles.Changing(StoreDir()))
        {
            if (HomeInUse(home) || (originals.Keys.Any(Paths.Exists) && !Saved(home, layout))) return false;
            ProviderFiles.AtomicWrite(pid, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }
        try
        {
            foreach (var (path, original) in originals) ProviderFiles.AtomicWrite(path, original);
            body(EnvIn(home));
        }
        finally
        {
            using var shield = Sys.Shield();
            using var held = ProviderFiles.TryChanging(StoreDir());
            if (Saved(home, layout, originals)) foreach (var path in originals.Keys) ProviderFiles.Unlink(path);
            else Sys.PrintErr(ProviderFiles.NotSaved(Number(acc)));
            ProviderFiles.Unlink(pid);
        }
        return true;
    }

    public static JsonObject CmdRun(long n)
    {
        var acc = Find(n);
        if (LiveKey(Live()) == Key(AccountEmail(acc))) throw new AgyError($"account {n} is the live login; run plain `agy` instead");
        var layout = Layout() ?? throw new AgyError("run needs agy's token-file layout, learned by the first `enroll`; use switch instead");
        var exe = AgyExe() ?? throw new AgyError("agy CLI not found on PATH");
        var code = 0;
        // Shiftbar may be reading this account's usage in that profile just now: a matter of seconds.
        for (var i = 0; !SignedIn(acc, Unseal(n), layout, env =>
                 code = Sys.World.Processes.Run(new ProcessSpec(exe) { Env = env, CaptureOutput = false }).ExitCode); i++)
        {
            if (i == 30) throw new AgyError($"account {n} is already open in another window");
            Sys.Sleep(0.5);
        }
        Sys.CheckInterrupt();
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["ran"] = Ref(n, acc), ["exitCode"] = code };
    }

    public static int Main(IReadOnlyList<string> argv)
    {
        var parser = new ArgParser("cswap agy");
        parser.AddFlag("--json");
        var subs = parser.AddSubparsers("cmd", required: true);
        ArgParser Verb(string name)
        {
            var sub = subs.Add(name);
            sub.AddFlag("--json");
            return sub;
        }
        Verb("list").AddFlag("--refresh");
        Verb("add-current");
        Verb("enroll").AddPositional("config_dir");
        Verb("login-env").AddPositional("config_dir");
        foreach (var name in new[] { "switch", "remove", "run" }) Verb(name).AddPositional("n", type: ArgType.Int);
        Args args;
        try { args = parser.Parse(argv); }
        catch (SystemExit)
        {
            Sys.Print(PyJson.Dumps(JsonOutput.ErrorEnvelope("AgyError", "invalid arguments")));
            return 1;
        }
        JsonObject result;
        try
        {
            result = args.Str("cmd") switch
            {
                "list" => CmdList(args.Bool("refresh")),
                "add-current" => CmdAddCurrent(),
                "enroll" => CmdEnroll(args.Str("config_dir")!),
                "login-env" => CmdLoginEnv(args.Str("config_dir")!),
                "switch" => CmdSwitch(args.Int("n")!.Value),
                "remove" => CmdRemove(args.Int("n")!.Value),
                _ => CmdRun(args.Int("n")!.Value),
            };
        }
        catch (Exception e) when (e is AgyError or ValueError or KeyError or LockError || Errors.IsOs(e))
        {
            // KeyError text is a field name, never a value.
            Sys.Print(ProviderFiles.Failure(e));
            return 1;
        }
        Sys.Print(PyJson.Dumps(result));
        return 0;
    }
}
