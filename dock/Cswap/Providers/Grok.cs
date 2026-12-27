// providers/grok.py: `cswap grok <cmd> --json` (xAI Grok Build CLI).
//
// Store (<backup root>/providers/grok/):
//   accounts.json        roster, no secrets: number, email, userId, scope, alias
//   creds/<n>.enc        {"scope", "record"} (one auth.json entry), sealed
//   cache.json           last usage reading per identity (no secrets)
//   homes/<n>/           transient GROK_HOME for `run` (plaintext deleted on exit)
//
// $GROK_HOME/auth.json (or $GROK_AUTH_PATH) maps a scope key to one plaintext login record. `switch` swaps that
// scope's record while holding grok's own auth.json.lock. Tokens are never refreshed here (grok refresh tokens
// rotate and are single-use).
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class GrokError(string message) : Exception(message);

internal static class Grok
{
    public const string Issuer = "https://auth.x.ai";
    public const string DefaultScope = Issuer + "::b1a00492-073a-47ea-816f-4c329264a828";
    public const string LegacyScope = "https://accounts.x.ai/sign-in";
    public const string BillingUrl = "https://cli-chat-proxy.grok.com/v1/billing?format=credits";
    public const string ClientVersion = "1.0.45";
    public const double FetchTtlS = 180;
    public const double ForcedMinS = 60;
    public const double TokenTtlS = 30 * 86400; // grok's TOKEN_TTL when expires_at is absent
    public const double LockWaitS = 5.0;
    public const double RenewEveryS = 1800;
    public const string RestartNote =
        "running grok sessions keep their account until restarted (they may later write their own refreshed login back); " +
        "new grok sessions use the new account";

    public static ProviderModule Module => new("grok", StoreDir, CmdList, CmdSwitch, Main);

    public static string StoreDir() => Paths.Join(Paths.GetBackupRoot(), "providers", "grok");

    /// <summary>$GROK_HOME, else ~/.grok.</summary>
    public static string GrokHome() =>
        Sys.Env("GROK_HOME") is { Length: > 0 } env ? Paths.Normalize(env) : Paths.Join(Sys.Home, ".grok");

    internal static string AuthPath() =>
        Sys.Env("GROK_AUTH_PATH") is { Length: > 0 } env ? Paths.Normalize(env) : Paths.Join(GrokHome(), "auth.json");

    // ---- files -------------------------------------------------------------------------------

    /// <summary>Grok's advisory auth.json.lock, held so a swap never races a refresh.</summary>
    private static FileLock AuthLock(string path)
    {
        var full = Paths.FromCwd(path);
        var held = new FileLock(Paths.Join(Paths.Parent(full), Paths.Name(full) + ".lock"), LockWaitS);
        return held.Acquire() ? held : throw new GrokError("grok is updating its login (auth.json.lock held); retry");
    }

    internal static List<JsonObject> Roster() => ProviderFiles.Roster(StoreDir());
    internal static void SaveRoster(IEnumerable<JsonObject> accounts) => ProviderFiles.SaveRoster(StoreDir(), accounts);
    internal static string CredPath(long n) => Paths.Join(StoreDir(), "creds", $"{n}.enc");

    internal static void Seal(long n, string scope, JsonObject record) =>
        ProviderCredentials.Write(CredPath(n),
            PyJson.Dumps(new JsonObject { ["scope"] = scope, ["record"] = record.Clone() }), ProviderFiles.AtomicWrite);

    internal static (string Scope, JsonObject Record) Unseal(long n)
    {
        string text;
        try { text = ProviderCredentials.Read(CredPath(n), ProviderFiles.AtomicWrite); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new GrokError($"account {n} has no stored credentials");
        }
        var data = PyJson.Parse(text);
        var scope = ProviderFiles.Need(data, "scope");
        var record = ProviderFiles.Need(data, "record");
        return (ProviderFiles.PyStr(scope), record as JsonObject ?? throw new InvalidOperationException("record is not an object"));
    }

    // ---- auth parsing ------------------------------------------------------------------------

    /// <summary>
    /// (scope, record) of the usable login in an auth.json store: the default xAI OAuth scope, then any other
    /// OAuth scope, then an API-key login. Legacy accounts.x.ai records are ignored (grok does too).
    /// </summary>
    internal static (string Scope, JsonObject Record) PickLogin(JsonNode? store)
    {
        if (store is not JsonObject o) throw new GrokError("grok auth.json is not a JSON object");
        var candidates = o
            .Where(p => p.Key != LegacyScope && p.Value is JsonObject r && r.Get("key").Truthy() && r.Get("user_id").Truthy())
            .OrderBy(p => p.Key != DefaultScope).ThenBy(p => p.Value.Get("auth_mode").Str() == "api_key")
            .ToList();
        if (candidates.Count == 0) throw new GrokError("no grok login found (run `grok login`)");
        return (candidates[0].Key, (JsonObject)candidates[0].Value!);
    }

    private static JsonObject? LiveStore()
    {
        try { return PyJson.Parse(ProviderFiles.ReadText(AuthPath())) as JsonObject; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonError) { return null; }
    }

    private static (string Scope, JsonObject Record)? LiveLogin()
    {
        var store = LiveStore();
        try { return store is null ? null : PickLogin(store); }
        catch (GrokError) { return null; }
    }

    private static string UserKey(JsonObject record) => ProviderFiles.PyStr(ProviderFiles.Need(record, "user_id"));
    private static string AccountKey(JsonObject account) => ProviderFiles.PyStr(ProviderFiles.Need(account, "userId"));

    private static JsonObject Find(long n) =>
        Roster().FirstOrDefault(a => ProviderFiles.IsNumber(a, n)) ?? throw new GrokError($"no grok account {n}");

    // ---- usage -------------------------------------------------------------------------------

    private static IsoDateTime? ParseTime(JsonNode? value) =>
        PyCompat.FromIsoFormat(ProviderFiles.PyStr(value).Replace("Z", "+00:00"));

    private static bool Expired(JsonObject record, double now)
    {
        if (ParseTime(record.Get("expires_at")) is { } exp) return exp.Timestamp <= now;
        return ParseTime(record.Get("create_time")) is { } created && created.Timestamp + TokenTtlS <= now; // else unknown
    }

    /// <summary>
    /// billing?format=credits payload to the internal usage dict. proto3 JSON omits zero values, so a missing
    /// creditUsagePercent is 0. A weekly period maps to seven_day; anything else to a named scoped window.
    /// </summary>
    internal static JsonObject ParseUsage(JsonNode? payload)
    {
        if (payload.Get("config") is not JsonObject cfg) return new JsonObject();
        var pct = cfg.Has("creditUsagePercent") ? ProviderFiles.Number(cfg.Get("creditUsagePercent")) : 0;
        if (pct is null) return new JsonObject();
        var period = cfg.Get("currentPeriod") as JsonObject ?? new JsonObject();
        var type = period.Has("type") ? ProviderFiles.PyStr(period.Get("type")) : "";
        var entry = new JsonObject { ["pct"] = pct.Value };
        var end = period.Get("end").Truthy() ? period.Get("end") : cfg.Get("billingPeriodEnd");
        if (end.Truthy() && ParseTime(end) is not null) entry["resets_at"] = end.Clone();
        if (type.Contains("WEEKLY")) return new JsonObject { ["seven_day"] = entry };
        var named = new JsonObject { ["name"] = "Monthly limit" };
        foreach (var (k, v) in entry) named[k] = v.Clone();
        return new JsonObject { ["scoped"] = new JsonArray((JsonNode)named) };
    }

    /// <summary>(status, usage, error) for one login; never refreshes. pace runs right before the request.</summary>
    private static (string Status, JsonObject? Usage, string? Error) Fetch(string scope, JsonObject record, double now, Action pace)
    {
        var mode = record.Get("auth_mode").Str();
        var firstParty = mode is "oidc" or "external" or "grok" or "web_login"
                         && ((record.Has("oidc_issuer") ? record.Get("oidc_issuer").Str() : Issuer) == Issuer
                             || scope.StartsWith(Issuer, StringComparison.Ordinal));
        if (!firstParty) return ("api_key", null, null);
        if (Expired(record, now)) return ("token_expired", null, null);
        var headers = new[]
        {
            ("Authorization", $"Bearer {ProviderFiles.PyStr(ProviderFiles.Need(record, "key"))}"),
            ("X-XAI-Token-Auth", "xai-grok-cli"),
            ("x-userid", record.Has("user_id") ? ProviderFiles.PyStr(record.Get("user_id")) : ""),
            ("x-grok-client-version", ClientVersion),
            ("x-grok-client-mode", "headless"),
            ("Accept", "application/json"),
        };
        pace();
        int code;
        JsonNode? body;
        try { (code, body) = ProviderFiles.HttpGet(BillingUrl, headers); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError)
        {
            return ("unavailable", null, e is HttpFailure { IsTimeout: true } ? "timeout" : "network");
        }
        if (code is 401 or 403) return ("token_expired", null, null);
        if (code != 200 || body is not JsonObject) return ("unavailable", null, $"http-{code}");
        var usage = ParseUsage(body);
        return usage.Count > 0 ? ("ok", usage, null) : ("unavailable", null, "no-windows");
    }

    private static JsonObject Row(JsonObject acc, bool active, (string Scope, JsonObject Record)? login, bool refresh,
        JsonObject cache, double now, Action pace)
    {
        var key = AccountKey(acc);
        var entry = cache.Get(key) as JsonObject ?? new JsonObject();
        var due = now - (ProviderFiles.Number(entry.Get("attemptAt")) ?? 0) >= (refresh ? ForcedMinS : FetchTtlS);
        if (login is { } l && due)
        {
            var (fetchedStatus, fetchedUsage, err) = Fetch(l.Scope, l.Record, now, pace);
            entry = entry.Clone()!;
            entry["attemptAt"] = now;
            entry["status"] = fetchedStatus;
            entry["error"] = err;
            if (fetchedUsage is not null)
            {
                entry["usage"] = fetchedUsage;
                entry["fetchedAt"] = now;
            }
            cache[key] = entry;
        }
        var row = new JsonObject
        {
            ["number"] = ProviderFiles.Need(acc, "number").Clone(), ["email"] = ProviderFiles.Need(acc, "email").Clone(), ["active"] = active,
        };
        if (acc.Get("alias").Truthy()) row["alias"] = acc.Get("alias").Clone();
        var status = login is not null ? entry.Get("status") : JsonValue.Create("no_credentials");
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
        if (status.Str() == "token_expired") row["usageNote"] = "login expired; Shiftbar asks grok to renew it, else sign in again";
        else if (!usage.Truthy()) row["usageNote"] = "usage not available";
        return row;
    }

    // ---- commands ----------------------------------------------------------------------------

    /// <summary>
    /// Delete the plaintext auth.json left in homes/&lt;n&gt; by a `run` that died (console closed), after
    /// sealing back a same-user refreshed login.
    /// </summary>
    private static void SweepHomes()
    {
        var homes = ProviderFiles.Entries(Paths.Join(StoreDir(), "homes")).Where(h => Paths.Exists(Paths.Join(h, "auth.json"))).ToList();
        if (homes.Count == 0) return;
        using var held = ProviderFiles.TryChanging(StoreDir());
        if (held is null) return; // the next one does it
        foreach (var home in homes)
            if (!ProviderFiles.PidFileAlive(Paths.Join(home, ".pid")) && Saved(home)) ProviderFiles.Unlink(Paths.Join(home, "auth.json"));
    }

    /// <summary>
    /// The login in homes/&lt;n&gt; goes back into the store when it is this account's and changed. True: nothing is
    /// lost by deleting the file. False: it holds the only copy of a renewed login (locked Keychain, full disk).
    /// </summary>
    private static bool Saved(string home, string? original = null)
    {
        (string Scope, JsonObject Record) login;
        long number;
        try
        {
            var text = ProviderFiles.ReadText(Paths.Join(home, "auth.json"));
            if (text == original || !PyCompat.TryInt(Paths.Name(home), out var n)) return true;
            login = PickLogin(PyJson.Parse(text));
            List<JsonObject> roster;
            try { roster = Roster(); }
            catch (ValueError) { return false; } // whose it is cannot be told now
            if (roster.FirstOrDefault(a => ProviderFiles.IsNumber(a, n)) is not { } acc || UserKey(login.Record) != AccountKey(acc)) return true;
            number = (long)ProviderFiles.Number(acc["number"])!.Value;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception e) when (Errors.IsOs(e)) { return false; }
        catch (Exception e) when (e is GrokError or ValueError or KeyError) { return true; } // no login
        try { Seal(number, login.Scope, login.Record); }
        catch (Exception e) when (e is ValueError || Errors.IsOs(e)) { return false; }
        return true;
    }

    private static Dictionary<string, string> CleanEnv()
    {
        var env = new Dictionary<string, string>(Sys.World.Env, Sys.World.Env.Comparer);
        env.Remove("GROK_AUTH");
        env.Remove("GROK_AUTH_PATH");
        return env;
    }

    /// <summary>
    /// The live login's token expired while no grok ran (grok renews it only when it starts): grok is started
    /// once, as `grok models` (its full sign-in start-up, no model call), so grok itself renews its own
    /// single-use refresh token. At most once per RenewEveryS; whether it ran.
    /// </summary>
    private static bool RenewLive(JsonObject cache, double now)
    {
        if (now - (ProviderFiles.Number(cache.Get("_renewAt")) ?? 0) < RenewEveryS) return false;
        if (Sys.World.Processes.Which("grok") is not { } exe) return false;
        cache["_renewAt"] = now;
        try
        {
            Sys.World.Processes.Run(new ProcessSpec(exe, "models")
            {
                Env = CleanEnv(), Input = "", TimeoutS = 45, Cwd = Sys.Home, NoWindow = true,
            });
        }
        catch (Exception e) when (e is ProcessTimeout || Errors.IsOs(e)) { return false; }
        return true;
    }

    public static JsonObject CmdList(bool refresh)
    {
        SweepHomes();
        var live = LiveLogin();
        var cachePath = Paths.Join(StoreDir(), "cache.json");
        var cache = ProviderFiles.ReadCache(cachePath);
        var now = Sys.Time();
        if (live is { } expired && Expired(expired.Record, now) && RenewLive(cache, now))
        {
            live = LiveLogin();
            foreach (var (_, value) in cache.ToList()) // read again now, not at the next poll
                if (value is JsonObject entry && entry.Get("status").Str() == "token_expired") entry["attemptAt"] = 0;
        }
        var liveKey = live is { } present ? UserKey(present.Record) : null;
        var pace = PollPolicy.Pacer();
        var rows = new JsonArray();
        JsonNode? activeNumber = null;
        foreach (var acc in Roster())
        {
            var active = AccountKey(acc) == liveKey;
            (string, JsonObject)? login;
            if (active)
            {
                activeNumber = ProviderFiles.Need(acc, "number").Clone();
                login = live; // the live token is the freshest; read-only use
            }
            else
            {
                try { login = Unseal((long)ProviderFiles.Number(ProviderFiles.Need(acc, "number"))!.Value); }
                catch (Exception e) when (e is GrokError or ValueError or KeyError || Errors.IsOs(e)) { login = null; }
            }
            rows.Add((JsonNode)Row(acc, active, login, refresh, cache, now, pace));
        }
        ProviderFiles.AtomicWrite(cachePath, PyJson.Dumps(cache));
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["activeAccountNumber"] = activeNumber, ["accounts"] = rows };
    }

    /// <summary>Add or overwrite (same user_id) an account; returns what was added.</summary>
    internal static JsonObject Import(string scope, JsonObject record)
    {
        var email = record.Get("email").Truthy() ? record.Get("email") : null;
        using var held = ProviderFiles.Changing(StoreDir());
        var accounts = Roster();
        var user = UserKey(record);
        var acc = accounts.FirstOrDefault(a => AccountKey(a) == user);
        var created = acc is null;
        if (acc is null)
        {
            acc = new JsonObject { ["number"] = ProviderFiles.NextNumber(accounts) };
            accounts.Add(acc);
        }
        acc["email"] = email?.Clone() ?? (acc.Get("email").Truthy() ? acc.Get("email").Clone() : JsonValue.Create(user));
        acc["userId"] = user;
        acc["scope"] = scope;
        Seal((long)ProviderFiles.Number(acc["number"])!.Value, scope, record);
        SaveRoster(accounts);
        return new JsonObject { ["number"] = acc["number"].Clone(), ["email"] = acc["email"].Clone(), ["created"] = created };
    }

    private static JsonObject Added((string Scope, JsonObject Record) login) =>
        new() { ["schemaVersion"] = JsonOutput.SchemaVersion, ["added"] = Import(login.Scope, login.Record) };

    public static JsonObject CmdAddCurrent()
    {
        var live = LiveLogin() ?? throw new GrokError($"no grok login in {AuthPath()} (run `grok login`)");
        return Added(live);
    }

    public static JsonObject CmdEnroll(string configDir)
    {
        var path = Paths.Join(Paths.ExpandUser(Paths.Normalize(configDir)), "auth.json");
        if (!ProviderFiles.IsFile(path)) throw new GrokError($"no login found in {configDir} (did `grok login` finish?)");
        return Added(PickLogin(PyJson.Parse(ProviderFiles.ReadText(path))));
    }

    private static JsonObject Ref(long n, JsonObject account) => new() { ["number"] = n, ["email"] = ProviderFiles.Need(account, "email").Clone() };

    public static JsonObject CmdSwitch(long n)
    {
        var target = Find(n);
        var to = Ref(n, target);
        using var held = ProviderFiles.Changing(StoreDir());
        SweepHomes();
        var (scope, record) = Unseal(n);
        var path = AuthPath();
        JsonObject? from = null;
        using (AuthLock(path))
        {
            var store = LiveStore() ?? new JsonObject();
            (string Scope, JsonObject Record)? live = null;
            try { live = PickLogin(store); }
            catch (GrokError) { }
            if (live is { } l && UserKey(l.Record) == AccountKey(target))
                return new JsonObject
                {
                    ["schemaVersion"] = JsonOutput.SchemaVersion, ["switched"] = false, ["from"] = null, ["to"] = to, ["reason"] = "already active",
                };
            // Two processes sharing one single-use refresh token revoke each other.
            if (ProviderFiles.PidFileAlive(Paths.Join(HomeOf(n), ".pid")))
                throw new GrokError($"account {n} is open in a window of its own; close that window first");
            if (live is { } outgoing)
            {
                // Keep the live login's (possibly refreshed) tokens, enrolling it if new.
                var kept = Import(outgoing.Scope, outgoing.Record);
                from = new JsonObject { ["number"] = kept["number"].Clone(), ["email"] = kept["email"].Clone() };
                store.Remove(outgoing.Scope);
            }
            store[scope] = record.Clone();
            ProviderFiles.AtomicWrite(path, PyJson.Dumps(store, indent: 2));
        }
        var result = new JsonObject
        {
            ["schemaVersion"] = JsonOutput.SchemaVersion, ["switched"] = true, ["from"] = from, ["to"] = to, ["reason"] = null,
            ["note"] = RestartNote,
        };
        if (Sys.Env("GROK_AUTH") is { Length: > 0 }) result["warning"] = "GROK_AUTH is set; grok processes using it ignore auth.json";
        return result;
    }

    public static JsonObject CmdRemove(long n)
    {
        var acc = Find(n);
        using var held = ProviderFiles.Changing(StoreDir());
        if (Sys.IsMac) ProviderCredentials.Delete(CredPath(n));
        SaveRoster(Roster().Where(a => !ProviderFiles.IsNumber(a, n)));
        if (!Sys.IsMac) ProviderFiles.Unlink(CredPath(n));
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["removed"] = Ref(n, acc) };
    }

    private static string HomeOf(long n) => Paths.Join(StoreDir(), "homes", n.ToString(CultureInfo.InvariantCulture));

    public static JsonObject CmdRun(long n)
    {
        var acc = Find(n);
        // Two processes sharing one single-use refresh token revoke each other.
        if (LiveLogin() is { } live && UserKey(live.Record) == AccountKey(acc))
            throw new GrokError($"account {n} is the live login; run plain `grok` instead");
        var exe = Sys.World.Processes.Which("grok") ?? throw new GrokError("grok CLI not found on PATH");
        var home = HomeOf(n);
        var (path, pid) = (Paths.Join(home, "auth.json"), Paths.Join(home, ".pid"));
        string original;
        using (ProviderFiles.Changing(StoreDir()))
        {
            if (ProviderFiles.PidFileAlive(pid)) throw new GrokError($"account {n} is already open in another window");
            if (Paths.Exists(path) && !Saved(home)) throw new GrokError(ProviderFiles.NotSaved(n));
            var (scope, record) = Unseal(n);
            original = PyJson.Dumps(new JsonObject { [scope] = record.Clone() }, indent: 2);
            ProviderFiles.AtomicWrite(pid, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            ProviderFiles.AtomicWrite(path, original);
        }
        var env = CleanEnv();
        env["GROK_HOME"] = home;
        int code;
        try { code = Sys.World.Processes.Run(new ProcessSpec(exe) { Env = env, CaptureOutput = false }).ExitCode; }
        finally
        {
            using var shield = Sys.Shield();
            using var held = ProviderFiles.TryChanging(StoreDir());
            if (Saved(home, original)) ProviderFiles.Unlink(path);
            else Sys.PrintErr(ProviderFiles.NotSaved(n));
            ProviderFiles.Unlink(pid);
        }
        Sys.CheckInterrupt();
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["ran"] = Ref(n, acc), ["exitCode"] = code };
    }

    public static int Main(IReadOnlyList<string> argv)
    {
        var parser = new ArgParser("cswap grok");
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
        foreach (var name in new[] { "switch", "remove", "run" }) Verb(name).AddPositional("n", type: ArgType.Int);
        Args args;
        try { args = parser.Parse(argv); }
        catch (SystemExit)
        {
            Sys.Print(PyJson.Dumps(JsonOutput.ErrorEnvelope("GrokError", "invalid arguments")));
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
                "switch" => CmdSwitch(args.Int("n")!.Value),
                "remove" => CmdRemove(args.Int("n")!.Value),
                _ => CmdRun(args.Int("n")!.Value),
            };
        }
        catch (Exception e) when (e is GrokError or ValueError or KeyError or LockError || Errors.IsOs(e))
        {
            // KeyError text is a field name, never a value.
            Sys.Print(ProviderFiles.Failure(e));
            return 1;
        }
        Sys.Print(PyJson.Dumps(result));
        return 0;
    }
}
