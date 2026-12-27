// oauth.py: the Anthropic OAuth, profile and usage endpoints. Never called while holding a credential or
// config lock, and no token is ever logged (logging uses the account number).
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed record RefreshOutcome(string? Credentials, string? Error, JsonObject? TokenAccount = null,
    string? ConsumedFp = null, bool Stashed = false);

internal sealed record UsageOutcome(JsonObject? Usage, string? Error = null, double? RetryAfterS = null, string? StruckFp = null);

internal static class Oauth
{
    public const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    public const string TokenUrl = "https://platform.claude.com/v1/oauth/token";
    public const string ProfileUrl = "https://api.anthropic.com/api/oauth/profile";
    public const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";
    public const string Beta = "oauth-2025-04-20";
    public const string UserAgent = "claude-swap/1.0";
    public const long ExpiryBufferMs = 5 * 60 * 1000;
    public static readonly string[] DeterministicRefreshErrors = ["store-unmirrored", "invalid_client", "consume-busy", "stash-unreadable"];
    public static readonly string[] PermanentRefreshErrors = ["invalid_grant", "no_refresh_token"];

    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    // ---- credential helpers -----------------------------------------------------------------

    public static JsonObject? ExtractOauthData(string? text) =>
        PyJson.TryParse(text ?? "", out var data) ? data.Get("claudeAiOauth") as JsonObject : null;

    public static string? ExtractAccessToken(string? text) =>
        ExtractOauthData(text).Get("accessToken").Str() is { Length: > 0 } token ? token : null;

    private static string Sha(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>Credential generation: refresh-token hash, else a hash of the whole text.</summary>
    public static string? CredentialFingerprint(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (ExtractOauthData(text).Get("refreshToken").Str() is { Length: > 0 } refresh) return "sha256:" + Sha(refresh);
        return "sha256-full:" + Sha(text);
    }

    public static string? AccessTokenFingerprint(string? text) =>
        ExtractAccessToken(text) is { } token ? "sha256-at:" + Sha(token) : null;

    public static string? LoginExpiresAtIso(string? text)
    {
        if (ExtractOauthData(text).Get("refreshTokenExpiresAt").Num() is not { } ms || ms <= 0) return null;
        return IsoSeconds(ms / 1000);
    }

    /// <summary>strftime("%Y-%m-%dT%H:%M:%SZ") of an epoch; null where datetime cannot hold it.</summary>
    private static string? IsoSeconds(double seconds)
    {
        if (!double.IsFinite(seconds) || Math.Abs(seconds) > 3e11) return null;
        try { return PyCompat.UtcFromUnix(seconds).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public static long NowMs() => (long)(Sys.Time() * 1000);

    public static bool IsOauthTokenExpired(JsonNode? expiresAtMs) =>
        expiresAtMs.Num() is { } at && NowMs() >= at - ExpiryBufferMs;

    public static string? BuildTokenStatus(string? text)
    {
        if (ExtractOauthData(text) is not { } oauth) return null;
        var refresh = oauth.Get("refreshToken").Truthy() ? "yes" : "no";
        var expires = oauth.Get("expiresAt");
        if (expires.Num() is not { } at) return $"oauth: unknown expiry, refresh token {refresh}";
        var reset = IsoSeconds(at / 1000) is { } iso ? FormatReset(iso) : null;
        var state = IsOauthTokenExpired(expires) ? "expired" : "fresh";
        var when = reset is { } r ? $"expires {r.Clock} in {r.Countdown}" : "expires unknown";
        return $"oauth: {state}, refresh token {refresh}, {when}";
    }

    // ---- HTTP -------------------------------------------------------------------------------

    /// <summary>urllib's HTTPError: any status outside 2xx.</summary>
    private sealed class HttpStatusError(HttpReply reply) : IOException($"HTTP Error {reply.Status}")
    {
        public HttpReply Reply { get; } = reply;
    }

    private static JsonNode? JsonRequest(string url, (string Name, string Value)[] headers, JsonNode? body, double timeout)
    {
        var call = new HttpCall(url) { TimeoutS = timeout, Method = body is null ? "GET" : "POST" };
        call.Headers["User-Agent"] = UserAgent;
        // urllib closes after every request. It also means a token request never travels on an old
        // connection, which .NET would send a second time if the server dropped it unanswered.
        call.Headers["Connection"] = "close";
        foreach (var (name, value) in headers) call.Headers[name] = value;
        if (body is not null) call.Body = Encoding.UTF8.GetBytes(PyJson.Dumps(body));
        else if (call.Headers.ContainsKey("Content-Type")) call.Body = []; // the only way to send that header on a GET
        var reply = Http.Send(call);
        if (reply.Status is < 200 or >= 300) throw new HttpStatusError(reply);
        return PyJson.Parse(Decode(reply.Body));
    }

    private static string Decode(byte[] body)
    {
        try { return Strict.GetString(body); }
        catch (DecoderFallbackException) { throw new DecodeError("'utf-8' codec can't decode the response"); }
    }

    private static string? CleanStr(JsonNode? value) => value.Str();

    /// <summary>{"uuid", "email", "organizationUuid"} from a response's account/organization blocks, or null.</summary>
    private static JsonObject? IdentityOf(JsonNode? account, JsonNode? org, string emailKey)
    {
        if (account is not JsonObject a || a.Get("uuid").Str() is not { } uuid || uuid.Trim().Length == 0) return null;
        return new JsonObject
        {
            ["uuid"] = uuid.Trim(),
            ["email"] = CleanStr(a.Get(emailKey)),
            ["organizationUuid"] = CleanStr(org.Get("uuid")),
        };
    }

    // ---- refresh ----------------------------------------------------------------------------

    /// <summary>Rotate the access token with the refresh token. One request, never repeated.</summary>
    public static RefreshOutcome TryRefreshOauthCredentials(string credentials, double timeoutS = 10.0)
    {
        if (!PyJson.TryParse(credentials, out var node) || node is not JsonObject data)
            return new RefreshOutcome(null, "transient"); // a torn read is not a verdict
        var oauth = data.Get("claudeAiOauth") as JsonObject;
        if (oauth.Get("refreshToken").Str() is not { Length: > 0 } refresh) return new RefreshOutcome(null, "no_refresh_token");
        var body = new JsonObject { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = ClientId };
        JsonNode? reply;
        try { reply = JsonRequest(TokenUrl, [("Content-Type", "application/json")], body, timeoutS); }
        catch (HttpStatusError e) { return new RefreshOutcome(null, RefusalKind(e.Reply)); }
        catch (Exception e) when (!Errors.IsFlow(e)) // network, timeout, bad body: all transient
        {
            Log.Debug($"token refresh failed: {Errors.PyName(e)}");
            return new RefreshOutcome(null, "transient");
        }
        if (reply.Get("access_token").Str() is not { Length: > 0 } token || reply.Get("expires_in").Num() is not { } ttl
            || !double.IsFinite(ttl))
            return new RefreshOutcome(null, "transient");
        oauth!["accessToken"] = token;
        oauth["expiresAt"] = NowMs() + (long)(ttl * 1000);
        if (reply.Get("refresh_token").Str() is { Length: > 0 } rotated) oauth["refreshToken"] = rotated;
        if (reply.Get("scope").Str() is { } scope)
            oauth["scopes"] = PyJson.Strings(scope.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var identity = IdentityOf(reply.Get("account"), reply.Get("organization"), "email_address");
        return new RefreshOutcome(PyJson.Dumps(data, compact: true), null, identity);
    }

    /// <summary>Only the top-level `error` member of a 400/401/403 JSON body gives a verdict.</summary>
    private static string RefusalKind(HttpReply reply)
    {
        if (reply.Status is 400 or 401 or 403)
        {
            try
            {
                var error = PyJson.Parse(Decode(reply.Body)).Get("error").Str();
                if (error is "invalid_grant" or "invalid_client") return error;
            }
            catch (ValueError) { }
        }
        return "transient";
    }

    public static string? RefreshOauthCredentials(string credentials) => TryRefreshOauthCredentials(credentials).Credentials;

    // ---- profile ----------------------------------------------------------------------------

    /// <summary>Identity behind an access token, or null on any failure (advisory: callers fail open).</summary>
    public static JsonObject? FetchOauthProfile(string accessToken)
    {
        try
        {
            var reply = JsonRequest(ProfileUrl,
                [("Authorization", $"Bearer {accessToken}"), ("Content-Type", "application/json")], null, 5.0);
            if (reply is not JsonObject data)
            {
                Log.Debug("OAuth profile lookup failed: AttributeError");
                return null;
            }
            return IdentityOf(data.Get("account"), data.Get("organization"), "email");
        }
        catch (HttpStatusError e)
        {
            if (e.Reply.Status == 401) Log.Warning("OAuth profile lookup was refused (401); proceeding without identity");
            else Log.Debug($"OAuth profile lookup failed: http-{e.Reply.Status}");
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { Log.Debug($"OAuth profile lookup failed: {Errors.PyName(e)}"); }
        return null;
    }

    // ---- reset strings ----------------------------------------------------------------------

    /// <summary>fromisoformat with Z; a naive time is UTC here.</summary>
    private static double? ParseIso(JsonNode? value)
    {
        if (value.Str() is not { } text || PyCompat.FromIsoFormat(text.Replace("Z", "+00:00")) is not { } parsed) return null;
        return (parsed.Offset is null ? parsed with { Offset = TimeSpan.Zero } : parsed).Timestamp;
    }

    /// <summary>(countdown, clock) for an ISO reset time: "2d 3h" / "3h 5m" / "5m", and local "HH:MM" or "Mon D HH:MM".</summary>
    public static (string Countdown, string Clock)? FormatReset(JsonNode? resetsAt, double? now = null)
    {
        if (ParseIso(resetsAt) is not { } when) return null;
        var at = now ?? Sys.Time();
        var minutes = Math.Max(0L, (long)(when - at)) / 60;
        long days = minutes / 1440, hours = minutes / 60 % 24, mins = minutes % 60;
        var countdown = days != 0 ? $"{days}d {hours}h" : hours != 0 ? $"{hours}h {mins}m" : $"{mins}m";
        DateTime local, localNow;
        try
        {
            local = PyCompat.LocalFromUnix(when);
            localNow = PyCompat.LocalFromUnix(at);
        }
        catch (ArgumentOutOfRangeException) { return null; }
        var time = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return (countdown, local.Date == localNow.Date ? time : $"{Months[local.Month - 1]} {local.Day} {time}");
    }

    public static string? ResetClockString(JsonNode? resetsAt, double? now = null) => FormatReset(resetsAt, now)?.Clock;

    /// <summary>(countdown, clock) recomputed from resets_at now; the stored strings when it is absent or unparseable.</summary>
    public static (string? Countdown, string? Clock) FreshResetStrings(JsonObject window) =>
        FormatReset(window.Get("resets_at")) is { } fresh
            ? (fresh.Countdown, fresh.Clock) : (window.Get("countdown").Str(), window.Get("clock").Str());

    // ---- usage ------------------------------------------------------------------------------

    /// <summary>A reply whose shape makes Python raise TypeError (reported as that error kind).</summary>
    private sealed class ShapeError() : ValueError("unexpected usage reply");

    private static JsonObject? Window(JsonNode? raw, (string Key, JsonNode? Value)[]? extra = null)
    {
        if (raw is not JsonObject w || w.Get("utilization").Num() is null) return null;
        var result = new JsonObject { ["pct"] = w.Get("utilization")!.DeepClone() };
        foreach (var (key, value) in extra ?? []) result[key] = value;
        var resets = w.Get("resets_at");
        if (resets.Str() is { } text && FormatReset(resets) is { } formatted)
        {
            result["resets_at"] = text;
            result["countdown"] = formatted.Countdown;
            result["clock"] = formatted.Clock;
        }
        return result;
    }

    /// <summary>Usage endpoint JSON to {five_hour, seven_day, spend, scoped} (only the parts present), or null.</summary>
    public static JsonObject? BuildUsageResult(JsonNode? data)
    {
        if (data is not JsonObject root) return null;
        var result = new JsonObject();
        foreach (var key in new[] { "five_hour", "seven_day" })
            if (Window(root.Get(key)) is { } window) result[key] = window;
        if (root.Get("extra_usage") is JsonObject extra && extra.Get("is_enabled").Truthy())
        {
            var used = extra.Get("used_credits");
            var limit = extra.Get("monthly_limit");
            double? Amount(JsonNode? n) => n.Bool() is { } b ? (b ? 1 : 0) : n.Num();
            if (used is not null && limit is not null && extra.Get("utilization") is not null
                && Amount(used) is { } u && Amount(limit) is { } l)
            {
                var currency = extra.Get("currency");
                if (Window(extra, [("used", u / 100), ("limit", l / 100),
                        ("currency", currency.Truthy() ? currency!.DeepClone() : "USD")]) is { } spend)
                    result["spend"] = spend;
            }
        }
        var limits = root.Get("limits");
        if (limits.Truthy() && limits is not JsonArray && limits is not JsonObject && limits.Str() is null) throw new ShapeError();
        var scoped = new JsonArray();
        foreach (var item in limits as JsonArray ?? [])
        {
            if (item.Get("scope").Get("model").Get("display_name").Str() is not { } name) continue;
            if (item.Get("percent").Num() is null) continue;
            var raw = new JsonObject
            {
                ["utilization"] = item.Get("percent")!.DeepClone(), ["resets_at"] = item.Get("resets_at")?.DeepClone(),
            };
            scoped.Add((JsonNode?)Window(raw, [("name", name)]));
        }
        if (scoped.Count > 0) result["scoped"] = scoped;
        return result.Count > 0 ? result : null;
    }

    public static List<(string Label, double Pct, string? ResetsAt)> RelevantWindows(JsonObject usage, IReadOnlyList<string>? models = null)
    {
        var found = new List<(string, double, string?)>();
        foreach (var (label, key) in new[] { ("5h", "five_hour"), ("7d", "seven_day") })
            if (usage.Get(key) is JsonObject window && window.Get("pct").Num() is { } pct)
                found.Add((label, pct, window.Get("resets_at").Str()));
        var wanted = (models ?? []).Select(PyCompat.CaseFold).ToHashSet();
        foreach (var item in usage.Get("scoped") as JsonArray ?? [])
            if (item.Get("pct").Num() is { } pct && item.Get("name").Str() is { } name
                && (wanted.Contains("all") || wanted.Contains(PyCompat.CaseFold(name))))
                found.Add((name, pct, item.Get("resets_at").Str()));
        return found;
    }

    public static double? AccountHeadroom(JsonObject usage, IReadOnlyList<string>? models = null)
    {
        var windows = RelevantWindows(usage, models);
        return windows.Count > 0 ? 100 - windows.Max(w => w.Pct) : null;
    }

    private static JsonNode? RequestUsageNode(string accessToken) => JsonRequest(UsageUrl,
        [("Authorization", $"Bearer {accessToken}"), ("anthropic-beta", Beta)], null, 5.0);

    /// <summary>Raw usage JSON; throws on any failure.</summary>
    public static JsonObject RequestUsageData(string accessToken) => RequestUsageNode(accessToken) as JsonObject ?? new JsonObject();

    private static JsonObject? ReadUsage(string accessToken) => BuildUsageResult(RequestUsageNode(accessToken));

    private static string ClassifyUsageError(Exception e) => e switch
    {
        HttpStatusError status => $"http-{status.Reply.Status}",
        HttpFailure failure => failure.IsTimeout ? "timeout" : "network",
        ShapeError => "TypeError",
        ValueError => "bad-response",
        _ => Errors.PyName(e),
    };

    private static double? RetryAfter(Exception e)
    {
        if (e is not HttpStatusError status || status.Reply.Header("Retry-After") is not { } text
            || !PyCompat.TryFloat(text, out var seconds)) return null;
        return seconds > 0 ? seconds : 0.0;
    }

    /// <summary>The usage outcome a failed refresh ends in, or null when it was only transient.</summary>
    private static UsageOutcome? RefreshStop(RefreshOutcome outcome, string credentials)
    {
        if (outcome.Error is not { } error) return null;
        if (PermanentRefreshErrors.Contains(error))
            return new UsageOutcome(null, error, StruckFp: string.IsNullOrEmpty(outcome.ConsumedFp)
                ? CredentialFingerprint(credentials) : outcome.ConsumedFp);
        return DeterministicRefreshErrors.Contains(error) ? new UsageOutcome(null, error) : null;
    }

    /// <summary>Usage for one account. Only inactive accounts are refreshed (claude owns the active credential).</summary>
    public static UsageOutcome TryFetchUsageForAccount(string num, string email, string credentials, bool isActive,
        Action<string, string, string>? persistCredentials = null, Func<string, string, string, RefreshOutcome>? refreshVia = null)
    {
        var oauth = ExtractOauthData(credentials) ?? new JsonObject();
        var node = oauth.Get("accessToken");
        if (!node.Truthy()) return new UsageOutcome(null, "no-access-token");
        var token = node.Str() ?? PyCompat.Repr(node);
        var refreshable = !isActive && oauth.Get("refreshToken").Truthy();

        (string? Token, UsageOutcome? Stop) Refresh()
        {
            RefreshOutcome outcome;
            if (refreshVia is not null) outcome = refreshVia(num, email, credentials);
            else
            {
                outcome = TryRefreshOauthCredentials(credentials);
                if (!string.IsNullOrEmpty(outcome.Credentials) && persistCredentials is not null)
                {
                    try { persistCredentials(num, email, outcome.Credentials); }
                    catch (Exception e) when (!Errors.IsFlow(e))
                    {
                        Log.Warning($"could not store the refreshed token for Account-{num}: {Errors.PyName(e)}");
                        Sys.PrintErr($"Warning: could not store the refreshed token for Account-{num}; if the next refresh " +
                                     "fails, re-add the account.");
                    }
                }
            }
            var fresh = string.IsNullOrEmpty(outcome.Credentials) ? null : ExtractAccessToken(outcome.Credentials);
            return fresh is not null ? (fresh, null) : (null, RefreshStop(outcome, credentials));
        }

        if (refreshable && IsOauthTokenExpired(oauth.Get("expiresAt")))
        {
            var (fresh, stop) = Refresh();
            if (stop is not null) return stop;
            token = fresh ?? token; // transient: try the token we have
        }
        try { return new UsageOutcome(ReadUsage(token)); }
        catch (Exception e) when (!Errors.IsFlow(e))
        {
            var error = ClassifyUsageError(e);
            var retry = RetryAfter(e);
            if (error == "http-429")
                Log.Warning($"usage endpoint budget reached for Account-{num}; backing off" +
                            (retry is { } r ? $" (retry-after {PyCompat.G(r)}s)" : ""));
            if (!(error == "http-401" && refreshable)) return new UsageOutcome(null, error, retry);
        }
        var (renewed, halt) = Refresh(); // 401 on an inactive account: one refresh, one retry
        if (halt is not null) return halt;
        if (renewed is null) return new UsageOutcome(null, "refresh-failed");
        try { return new UsageOutcome(ReadUsage(renewed)); }
        catch (Exception e) when (!Errors.IsFlow(e)) { return new UsageOutcome(null, ClassifyUsageError(e), RetryAfter(e)); }
    }

    public static JsonObject? FetchUsage(string accessToken)
    {
        try { return ReadUsage(accessToken); }
        catch (Exception e) when (!Errors.IsFlow(e))
        {
            Log.Debug($"usage fetch failed: {ClassifyUsageError(e)}");
            return null;
        }
    }

    public static JsonObject? FetchUsageForAccount(string num, string email, string credentials, bool isActive,
        Action<string, string, string>? persistCredentials = null, Func<string, string, string, RefreshOutcome>? refreshVia = null) =>
        TryFetchUsageForAccount(num, email, credentials, isActive, persistCredentials, refreshVia).Usage;
}
