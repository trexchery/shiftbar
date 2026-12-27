// providers/codex.py: `cswap codex <cmd> --json`.
//
// Store (<backup root>/providers/codex/):
//   accounts.json        roster, no secrets: number, email, accountId, alias
//   creds/<n>.enc        the account's auth.json, sealed
//   cache.json           last usage reading per identity (no secrets)
//   homes/<n>/           transient CODEX_HOME for `run` (plaintext deleted on exit)
//
// Codex caches auth in memory, so `switch` rewrites $CODEX_HOME/auth.json: running sessions keep their account
// until restarted, unless live swap is on (`seamless on`). Tokens are never refreshed here (Codex refresh
// tokens are single-use).
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class CodexError(string message) : Exception(message);

internal static partial class Codex
{
    public const string UsageUrl = "https://chatgpt.com/backend-api/wham/usage";
    public const double FetchTtlS = 180;
    public const double ForcedMinS = 60;
    public const int FiveHourS = 18000;
    public const int WeekS = 604800;
    public const string RestartNote =
        "running codex sessions (and the app-server daemon) keep their account until restarted; new codex sessions use the new account";

    public static ProviderModule Module => new("codex", StoreDir, CmdList, CmdSwitch, Main);

    public static string StoreDir() => Paths.Join(Paths.GetBackupRoot(), "providers", "codex");

    /// <summary>$CODEX_HOME, else ~/.codex.</summary>
    public static string CodexHome() =>
        Sys.Env("CODEX_HOME") is { Length: > 0 } env ? Paths.Normalize(env) : Paths.Join(Sys.Home, ".codex");

    // ---- files -------------------------------------------------------------------------------

    internal static List<JsonObject> Roster() => ProviderFiles.Roster(StoreDir());
    internal static void SaveRoster(IEnumerable<JsonObject> accounts) => ProviderFiles.SaveRoster(StoreDir(), accounts);
    internal static string CredPath(long n) => Paths.Join(StoreDir(), "creds", $"{n}.enc");

    internal static void SealAuth(long n, JsonNode auth) =>
        ProviderCredentials.Write(CredPath(n), PyJson.Dumps(auth), ProviderFiles.AtomicWrite);

    internal static JsonNode? UnsealAuth(long n)
    {
        string text;
        try { text = ProviderCredentials.Read(CredPath(n), ProviderFiles.AtomicWrite); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new CodexError($"account {n} has no stored credentials");
        }
        return PyJson.Parse(text);
    }

    // ---- auth parsing ------------------------------------------------------------------------

    /// <summary>Unverified JWT payload (identity only; never trusted for auth).</summary>
    private static JsonObject JwtClaims(JsonNode? token)
    {
        try
        {
            var part = token.Str()!.Split('.')[1];
            return PyJson.Parse(ProviderFiles.Utf8(ProviderFiles.LenientBase64(part))) as JsonObject ?? new JsonObject();
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { return new JsonObject(); }
    }

    internal sealed record Identity(string Email, JsonNode? AccountId, JsonNode? Plan);

    /// <summary>(email, accountId, plan) from a ChatGPT-login auth.json.</summary>
    internal static Identity IdentityOf(JsonNode? auth)
    {
        var tokens = auth.Get("tokens") as JsonObject;
        if (tokens is null || !tokens.Get("access_token").Truthy())
            throw new CodexError("no ChatGPT login found (API-key logins have no quota and are not supported)");
        var claims = JwtClaims(tokens.Get("id_token"));
        var oa = claims.Get("https://api.openai.com/auth") as JsonObject;
        if (claims.Get("email").Str() is not { Length: > 0 } email) throw new CodexError("codex login carries no email");
        var account = tokens.Get("account_id").Truthy() ? tokens.Get("account_id")
            : oa.Get("chatgpt_account_id").Truthy() ? oa.Get("chatgpt_account_id") : JsonValue.Create("");
        return new Identity(email, account.Clone(), oa.Get("chatgpt_plan_type").Clone());
    }

    private static string Key(Identity ident) => $"{ident.Email.ToLowerInvariant()}|{ProviderFiles.PyStr(ident.AccountId)}";

    private static string Key(JsonObject account) =>
        $"{(ProviderFiles.Need(account, "email").Str() ?? throw new InvalidOperationException("email is not text")).ToLowerInvariant()}|" +
        ProviderFiles.PyStr(ProviderFiles.Need(account, "accountId"));

    /// <summary>LiveAuth, but a file that does not read is given a second: Codex may be writing it.</summary>
    private static JsonNode? SettledLiveAuth()
    {
        for (var i = 0; ; i++)
        {
            if (LiveAuth() is { } auth) return auth;
            if (i == 10 || !Paths.Exists(Paths.Join(CodexHome(), "auth.json"))) return null;
            Sys.Sleep(0.1);
        }
    }

    /// <summary>The live auth.json; null when there is none or it is not JSON.</summary>
    private static JsonNode? LiveAuth()
    {
        try { return PyJson.Parse(ProviderFiles.ReadText(Paths.Join(CodexHome(), "auth.json"))); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonError) { return null; }
    }

    private static string? LiveKey() => KeyOf(LiveAuth());

    private static string? KeyOf(JsonNode? auth)
    {
        try { return auth.Truthy() ? Key(IdentityOf(auth)) : null; }
        catch (CodexError) { return null; }
    }

    private static JsonObject Find(long n) =>
        Roster().FirstOrDefault(a => ProviderFiles.IsNumber(a, n)) ?? throw new CodexError($"no codex account {n}");

    // ---- usage -------------------------------------------------------------------------------

    private static string? Iso(JsonNode? ts) => ProviderFiles.Number(ts) is { } n ? Iso(n) : null;

    private static string Iso(double ts) =>
        PyCompat.UtcFromUnix(ts).ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "+00:00";

    /// <summary>
    /// wham/usage payload to the internal usage dict (five_hour / seven_day). Windows are picked by
    /// limit_window_seconds; the order (primary = 5 h, secondary = weekly) is the fallback.
    /// </summary>
    internal static JsonObject ParseUsage(JsonNode? payload)
    {
        var rl = payload.Get("rate_limit") as JsonObject ?? new JsonObject();
        var result = new JsonObject();
        foreach (var (slot, fallback) in new[] { ("primary_window", "five_hour"), ("secondary_window", "seven_day") })
        {
            if (rl.Get(slot) is not JsonObject w || ProviderFiles.Number(w.Get("used_percent")) is not { } used) continue;
            var length = ProviderFiles.Number(w.Get("limit_window_seconds"));
            var name = length == FiveHourS ? "five_hour" : length == WeekS ? "seven_day" : fallback;
            var entry = new JsonObject { ["pct"] = used };
            var reset = Iso(w.Get("reset_at"));
            if (reset is null && ProviderFiles.Number(w.Get("reset_after_seconds")) is { } after) reset = Iso(Sys.Time() + after);
            if (reset is not null) entry["resets_at"] = reset;
            result[name] = entry;
        }
        // The account itself can be refused while both windows read under 100 (a team workspace whose owner's
        // credits ran out): the payload says so, and the meters alone would call the account usable.
        if ((rl.Get("allowed").Bool() == false || rl.Get("limit_reached").Bool() == true)
            && !result.Any(p => p.Value.Get("pct").Num() >= 100))
        {
            var type = payload.Get("rate_limit_reached_type").Get("type");
            var kind = type.Truthy() ? ProviderFiles.PyStr(type) : "";
            var blocked = new JsonObject { ["name"] = kind.Contains("credits") ? "Workspace credits" : "Limit reached", ["pct"] = 100.0 };
            var reset = Iso(payload.Get("rate_limit_upsell").Get("reset_at")) ?? result.Get("five_hour").Get("resets_at").Str();
            if (!string.IsNullOrEmpty(reset)) blocked["resets_at"] = reset;
            result["scoped"] = new JsonArray((JsonNode)blocked);
        }
        return result;
    }

    /// <summary>(status, usage, error) for one auth; never throws for the network. pace runs right before the request.</summary>
    private static (string Status, JsonObject? Usage, string? Error) Fetch(JsonNode? auth, Action pace)
    {
        var tokens = ProviderFiles.Need(auth, "tokens");
        var headers = new[]
        {
            ("Authorization", $"Bearer {ProviderFiles.PyStr(ProviderFiles.Need(tokens, "access_token"))}"),
            ("ChatGPT-Account-Id", tokens.Get("account_id").Truthy() ? ProviderFiles.PyStr(tokens.Get("account_id")) : ""),
            ("User-Agent", "codex-cli"),
            ("Accept", "application/json"),
        };
        pace();
        int code;
        JsonNode? body;
        try { (code, body) = ProviderFiles.HttpGet(UsageUrl, headers); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError)
        {
            return ("unavailable", null, e is HttpFailure { IsTimeout: true } ? "timeout" : "network");
        }
        if (code == 401) return ("token_expired", null, null);
        if (code != 200 || body is not JsonObject) return ("unavailable", null, $"http-{code}");
        var usage = ParseUsage(body);
        return usage.Count > 0 ? ("ok", usage, null) : ("unavailable", null, "no-windows");
    }

    private static JsonObject Row(JsonObject acc, bool active, JsonNode? auth, bool refresh, JsonObject cache, double now, Action pace)
    {
        var key = Key(acc);
        var entry = cache.Get(key) as JsonObject ?? new JsonObject();
        var lastAttempt = ProviderFiles.Number(entry.Get("attemptAt")) ?? 0;
        if (auth is not null && now - lastAttempt >= (refresh ? ForcedMinS : FetchTtlS))
        {
            var (fetched_status, fetched_usage, err) = Fetch(auth, pace);
            entry = entry.Clone()!;
            entry["attemptAt"] = now;
            entry["status"] = fetched_status;
            entry["error"] = err;
            if (fetched_usage is not null)
            {
                entry["usage"] = fetched_usage;
                entry["fetchedAt"] = now;
            }
            cache[key] = entry;
        }
        var row = new JsonObject
        {
            ["number"] = ProviderFiles.Need(acc, "number").Clone(), ["email"] = ProviderFiles.Need(acc, "email").Clone(), ["active"] = active,
        };
        if (acc.Get("alias").Truthy()) row["alias"] = acc.Get("alias").Clone();
        if (acc.Get("plan").Truthy()) row["plan"] = acc.Get("plan").Clone();
        var status = auth is not null ? entry.Get("status") : JsonValue.Create("no_credentials");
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
        if (status.Str() == "token_expired") row["usageNote"] = "login expired; codex renews it after a switch, else re-enroll";
        else if (!usage.Truthy()) row["usageNote"] = "usage not available";
        return row;
    }

    // ---- commands ----------------------------------------------------------------------------

    /// <summary>
    /// Delete the plaintext auth.json left in homes/&lt;n&gt; by a `run` that died (console closed), after
    /// sealing back a same-identity refreshed login.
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
    /// Whether a login found in an account's own home is that account's. One without an ID token names no e-mail address;
    /// the account's number then tells, and with neither it is what Codex made of the login put there.
    /// </summary>
    private static bool Belongs(JsonNode auth, JsonObject account)
    {
        var tokens = auth.Get("tokens") as JsonObject;
        if (tokens is null || !tokens.Get("access_token").Truthy()) return false;
        if (JwtClaims(tokens.Get("id_token")).Get("email").Str() is { Length: > 0 }) return Key(IdentityOf(auth)) == Key(account);
        return !tokens.Get("account_id").Truthy() || ProviderFiles.PyStr(tokens.Get("account_id")) == ProviderFiles.PyStr(ProviderFiles.Need(account, "accountId"));
    }

    /// <summary>
    /// The login in homes/&lt;n&gt; goes back into the store when it is this account's and changed. True: nothing is
    /// lost by deleting the file. False: it holds the only copy of a renewed login (locked Keychain, full disk).
    /// </summary>
    private static bool Saved(string home, string? original = null)
    {
        JsonNode auth;
        long number;
        try
        {
            var text = ProviderFiles.ReadText(Paths.Join(home, "auth.json"));
            if (text == original || !PyCompat.TryInt(Paths.Name(home), out var n)) return true;
            auth = PyJson.Parse(text)!;
            List<JsonObject> roster;
            try { roster = Roster(); }
            catch (ValueError) { return false; } // whose it is cannot be told now
            if (roster.FirstOrDefault(a => ProviderFiles.IsNumber(a, n)) is not { } acc || !Belongs(auth, acc)) return true;
            number = (long)ProviderFiles.Number(acc["number"])!.Value;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception e) when (Errors.IsOs(e)) { return false; }
        catch (Exception e) when (e is CodexError or ValueError or KeyError or InvalidOperationException) { return true; } // no login
        try { SealAuth(number, auth); }
        catch (Exception e) when (e is ValueError || Errors.IsOs(e)) { return false; }
        return true;
    }

    public static JsonObject CmdList(bool refresh)
    {
        SweepHomes();
        KeepLiveSwap();
        var live = LiveAuth();
        var liveKey = KeyOf(live);
        var cachePath = Paths.Join(StoreDir(), "cache.json");
        var cache = ProviderFiles.ReadCache(cachePath);
        var now = Sys.Time();
        var pace = PollPolicy.Pacer();
        var rows = new JsonArray();
        JsonNode? activeNumber = null;
        foreach (var acc in Roster())
        {
            var active = Key(acc) == liveKey;
            JsonNode? auth;
            if (active)
            {
                activeNumber = ProviderFiles.Need(acc, "number").Clone();
                auth = live; // live tokens are the freshest; read-only use
            }
            else
            {
                try { auth = UnsealAuth((long)ProviderFiles.Number(ProviderFiles.Need(acc, "number"))!.Value); }
                catch (Exception e) when (e is CodexError or ValueError || Errors.IsOs(e)) { auth = null; }
            }
            rows.Add((JsonNode)Row(acc, active, auth, refresh, cache, now, pace));
        }
        ProviderFiles.AtomicWrite(cachePath, PyJson.Dumps(cache));
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["activeAccountNumber"] = activeNumber, ["accounts"] = rows };
    }

    /// <summary>Add or overwrite (same identity) an account; returns what was added.</summary>
    internal static JsonObject Import(JsonNode? auth)
    {
        var ident = IdentityOf(auth);
        using var held = ProviderFiles.Changing(StoreDir());
        var accounts = Roster();
        var acc = accounts.FirstOrDefault(a => Key(a) == Key(ident));
        var created = acc is null;
        if (acc is null)
        {
            acc = new JsonObject { ["number"] = ProviderFiles.NextNumber(accounts) };
            accounts.Add(acc);
        }
        acc["email"] = ident.Email;
        acc["accountId"] = ident.AccountId.Clone();
        acc["plan"] = ident.Plan.Clone();
        SealAuth((long)ProviderFiles.Number(acc["number"])!.Value, auth!);
        SaveRoster(accounts);
        return new JsonObject { ["number"] = acc["number"].Clone(), ["email"] = ident.Email, ["created"] = created };
    }

    private static JsonObject Added(JsonNode? auth) => new() { ["schemaVersion"] = JsonOutput.SchemaVersion, ["added"] = Import(auth) };

    public static JsonObject CmdAddCurrent()
    {
        var auth = LiveAuth();
        if (auth is null) throw new CodexError($"no codex login in {CodexHome()} (run `codex login`)");
        return Added(auth);
    }

    public static JsonObject CmdEnroll(string configDir)
    {
        var path = Paths.Join(Paths.ExpandUser(Paths.Normalize(configDir)), "auth.json");
        if (!ProviderFiles.IsFile(path)) throw new CodexError($"no login found in {configDir} (did `codex login` finish?)");
        return Added(PyJson.Parse(ProviderFiles.ReadText(path)));
    }

    private static JsonObject Ref(long n, JsonObject account) => new() { ["number"] = n, ["email"] = ProviderFiles.Need(account, "email").Clone() };

    public static JsonObject CmdSwitch(long n)
    {
        var target = Find(n);
        using var held = ProviderFiles.Changing(StoreDir());
        var live = SettledLiveAuth();
        var liveKey = KeyOf(live);
        if (liveKey == Key(target))
            return new JsonObject
            {
                ["schemaVersion"] = JsonOutput.SchemaVersion, ["switched"] = false, ["from"] = null, ["to"] = Ref(n, target),
                ["reason"] = "already active",
            };
        if (live is not null && liveKey is null)
            throw new CodexError("the current codex login is not a ChatGPT login; it would be lost (log out first)");
        // Two processes sharing one single-use refresh token log each other out.
        if (ProviderFiles.PidFileAlive(Paths.Join(HomeOf(n), ".pid")))
            throw new CodexError($"account {n} is open in a window of its own; close that window first");
        SweepHomes();
        JsonObject? from = null;
        if (liveKey is not null)
        {
            // Keep the live login's (possibly refreshed) tokens, enrolling it if new.
            var kept = Import(live);
            from = new JsonObject { ["number"] = kept["number"].Clone(), ["email"] = kept["email"].Clone() };
        }
        ProviderFiles.AtomicWrite(Paths.Join(CodexHome(), "auth.json"), PyJson.Dumps(UnsealAuth(n), indent: 2));
        return new JsonObject
        {
            ["schemaVersion"] = JsonOutput.SchemaVersion, ["switched"] = true, ["from"] = from, ["to"] = Ref(n, target),
            ["reason"] = null, ["note"] = RestartNote,
        };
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

    /// <summary>
    /// --no-daemon: since 0.17x a plain codex is a client of one shared background server, which keeps the
    /// login it started with and ignores CODEX_HOME; without the flag a run would open that server's account.
    /// </summary>
    internal static List<string> RunCommand(string exe) => [exe, "--no-daemon"];

    /// <summary>The child's environment: the isolated home, and no CODEX_API_KEY (it outranks the login in auth.json).</summary>
    internal static Dictionary<string, string> RunEnv(string home)
    {
        var env = new Dictionary<string, string>(Sys.World.Env, Sys.World.Env.Comparer) { ["CODEX_HOME"] = home };
        env.Remove("CODEX_API_KEY");
        return env;
    }

    private static string HomeOf(long n) =>
        Paths.Join(StoreDir(), "homes", n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static JsonObject CmdRun(long n)
    {
        var acc = Find(n);
        // Two processes sharing one single-use refresh token log each other out.
        if (Key(acc) == LiveKey()) throw new CodexError($"account {n} is the live login; run plain `codex` instead");
        var exe = Sys.World.Processes.Which("codex") ?? throw new CodexError("codex CLI not found on PATH");
        var home = HomeOf(n);
        var (authPath, pid) = (Paths.Join(home, "auth.json"), Paths.Join(home, ".pid"));
        string original;
        using (ProviderFiles.Changing(StoreDir()))
        {
            if (ProviderFiles.PidFileAlive(pid)) throw new CodexError($"account {n} is already open in another window");
            if (Paths.Exists(authPath) && !Saved(home)) throw new CodexError(ProviderFiles.NotSaved(n));
            original = PyJson.Dumps(UnsealAuth(n), indent: 2);
            ProviderFiles.AtomicWrite(pid, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            ProviderFiles.AtomicWrite(authPath, original);
        }
        int code;
        try
        {
            var command = RunCommand(exe);
            code = Sys.World.Processes.Run(new ProcessSpec(command[0], [.. command.Skip(1)]) { Env = RunEnv(home), CaptureOutput = false }).ExitCode;
        }
        finally
        {
            using var shield = Sys.Shield();
            using var held = ProviderFiles.TryChanging(StoreDir());
            if (Saved(home, original)) ProviderFiles.Unlink(authPath);
            else Sys.PrintErr(ProviderFiles.NotSaved(n));
            ProviderFiles.Unlink(pid);
        }
        Sys.CheckInterrupt();
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["ran"] = Ref(n, acc), ["exitCode"] = code };
    }

    // ---- live swap ---------------------------------------------------------------------------
    // Codex keeps its ChatGPT login in memory: a switch reaches new sessions only. Codex can instead get its
    // bearer token from a command (a model provider's auth), which it runs again every refresh_interval_ms.
    // With live swap on, ~/.codex/config.toml names such a provider, whose command is `cswap codex token`.
    // Off takes both marked blocks out again.

    public const string ProviderId = "shiftbar";
    public const string BackendUrl = "https://chatgpt.com/backend-api/codex";
    public const int TokenRefreshMs = 30000;
    private static readonly (string Start, string End) Top = (
        "# >>> shiftbar live swap: Codex asks Shiftbar for the active login (cswap codex seamless off removes this)",
        "# <<< shiftbar live swap");
    private static readonly (string Start, string End) Table = ("# >>> shiftbar live swap provider", "# <<< shiftbar live swap provider");

    /// <summary>`cswap codex token`: prints the active access token and nothing else.</summary>
    public static int CmdToken()
    {
        var token = LiveAuth().Get("tokens").Get("access_token").Str();
        if (string.IsNullOrEmpty(token))
        {
            Sys.PrintErr("shiftbar: no ChatGPT login in auth.json");
            return 1;
        }
        if (ProviderFiles.Number(JwtClaims(JsonValue.Create(token)).Get("exp")) is { } exp && exp <= Sys.Time())
        {
            Sys.PrintErr("shiftbar: the active Codex login has expired; run codex once to renew it");
            return 1;
        }
        Sys.Out.Write(token);
        Sys.Out.Flush();
        return 0;
    }

    /// <summary>How Codex runs `cswap codex token`: this very program.</summary>
    private static (string Exe, string[] Args) TokenCommand()
    {
        var exe = Environment.ProcessPath ?? Sys.World.Argv0;
        var argv0 = Sys.World.Argv0;
        // A framework build started as `dotnet cswap.dll`.
        if (Path.GetFileNameWithoutExtension(exe) == "dotnet" && argv0.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return (exe, [argv0, "codex", "token"]);
        return (exe, ["codex", "token"]);
    }

    /// <summary>str.splitlines(keepends=True).</summary>
    private static IEnumerable<string> SplitLines(string text)
    {
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\n' or '\r' or '\v' or '\f' or '\u001c' or '\u001d' or '\u001e' or '\u0085' or '\u2028' or '\u2029'))
                continue;
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            yield return text[start..(i + 1)];
            start = i + 1;
        }
        if (start < text.Length) yield return text[start..];
    }

    private static string Strip(string text, (string Start, string End) marks)
    {
        var result = new StringBuilder();
        var inside = false;
        foreach (var line in SplitLines(text))
        {
            var s = line.Trim();
            if (s == marks.Start)
            {
                inside = true;
                continue;
            }
            if (inside && s == marks.End)
            {
                inside = false;
                continue;
            }
            if (!inside) result.Append(line);
        }
        return result.ToString();
    }

    /// <summary>A top-level model_provider the user set themselves (before any table), or null.</summary>
    private static string? OwnProvider(string text)
    {
        foreach (var line in SplitLines(text))
        {
            var s = line.Trim();
            if (s.StartsWith('[')) return null;
            if (s.StartsWith("model_provider", StringComparison.Ordinal) && s.Contains('='))
                return s.Split('=', 2)[1].Trim().Trim('"', '\'');
        }
        return null;
    }

    internal static bool SeamlessState(string text) =>
        text.Contains(Top.Start, StringComparison.Ordinal) && text.Contains(Table.Start, StringComparison.Ordinal);

    /// <summary>(new text, why it was refused or null): the config with the two marked blocks put in or taken out.</summary>
    internal static (string Text, string? Refused) SeamlessConfig(string text, bool on, (string Exe, string[] Args)? command = null)
    {
        var rest = Strip(Strip(text, Top), Table);
        if (!on) return (rest, null);
        if (OwnProvider(rest) is { } own) return (text, $"own-provider:{own}");
        var (exe, args) = command ?? TokenCommand();
        var top = string.Join("\n", Top.Start, $"model_provider = \"{ProviderId}\"", Top.End) + "\n";
        var table = string.Join("\n",
            Table.Start,
            $"[model_providers.{ProviderId}]",
            "name = \"ChatGPT (accounts from Shiftbar)\"",
            $"base_url = \"{BackendUrl}\"",
            "wire_api = \"responses\"",
            "requires_openai_auth = false",
            $"[model_providers.{ProviderId}.auth]",
            $"command = {PyJson.Dumps(JsonValue.Create(exe))}",
            $"args = {PyJson.Dumps(PyJson.Strings(args))}",
            "timeout_ms = 15000",
            $"refresh_interval_ms = {TokenRefreshMs}",
            Table.End) + "\n";
        var body = rest.Length == 0 || rest.EndsWith('\n') ? rest : rest + "\n";
        return (top + body + table, null);
    }

    /// <summary>
    /// Live swap set up by an older Shiftbar may name a program this one no longer brings: Codex would find no login.
    /// Only an installed engine puts itself there, never one started from its source.
    /// </summary>
    private static void KeepLiveSwap()
    {
        try
        {
            if (Outdated(ProviderFiles.ReadText(Paths.Join(CodexHome(), "config.toml")), TokenCommand().Exe)) CmdSeamless("on");
        }
        catch (Exception e) when (e is ValueError or CodexError || Errors.IsOs(e)) { }
    }

    internal static bool Outdated(string config, string engine)
    {
        if (!SeamlessState(config)) return false;
        var named = LiveSwapCommand().Match(config[config.IndexOf(Table.Start, StringComparison.Ordinal)..]);
        var program = named.Success && PyJson.TryParse(named.Groups[1].Value, out var value) ? value.Str() : null;
        static bool IsEngine(string? path) => Path.GetFileNameWithoutExtension(path) == "cswap";
        return IsEngine(engine) && !(IsEngine(program) && File.Exists(program));
    }

    [System.Text.RegularExpressions.GeneratedRegex("^command = (\".*\")\\s*$", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex LiveSwapCommand();

    public static JsonObject CmdSeamless(string action)
    {
        var path = Paths.Join(CodexHome(), "config.toml");
        string text;
        try { text = ProviderFiles.ReadText(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { text = ""; }
        if (action == "status") return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["seamless"] = SeamlessState(text) };
        var (changed, reason) = SeamlessConfig(text, action == "on");
        if (reason is not null)
            return new JsonObject
            {
                ["schemaVersion"] = JsonOutput.SchemaVersion, ["seamless"] = SeamlessState(text), ["changed"] = false, ["reason"] = reason,
            };
        if (changed != text)
        {
            var backup = Paths.Join(CodexHome(), "config.toml.shiftbar-backup");
            if (text.Length > 0 && !Paths.Exists(Paths.FromCwd(backup))) ProviderFiles.AtomicWrite(backup, text);
            ProviderFiles.AtomicWrite(path, changed);
        }
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["seamless"] = action == "on", ["changed"] = changed != text };
    }

    public static int Main(IReadOnlyList<string> argv)
    {
        if (argv.Count > 0 && argv[0] == "token") return CmdToken(); // raw output, read by Codex itself
        var parser = new ArgParser("cswap codex");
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
        Verb("seamless").AddPositional("action", choices: ["on", "off", "status"]);
        Args args;
        try { args = parser.Parse(argv); }
        catch (SystemExit)
        {
            Sys.Print(PyJson.Dumps(JsonOutput.ErrorEnvelope("CodexError", "invalid arguments")));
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
                "run" => CmdRun(args.Int("n")!.Value),
                _ => CmdSeamless(args.Str("action")!),
            };
        }
        catch (Exception e) when (e is CodexError or ValueError or LockError || Errors.IsOs(e))
        {
            Sys.Print(ProviderFiles.Failure(e));
            return 1;
        }
        Sys.Print(PyJson.Dumps(result));
        return 0;
    }
}
