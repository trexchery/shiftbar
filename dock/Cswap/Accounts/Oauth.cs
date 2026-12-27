// oauth.py: the Anthropic OAuth, profile and usage endpoints.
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

    public static JsonObject? ExtractOauthData(string? text) => throw new NotImplementedException();
    public static string? ExtractAccessToken(string? text) => throw new NotImplementedException();
    /// <summary>Credential generation: refresh-token hash, else a hash of the whole text.</summary>
    public static string? CredentialFingerprint(string? text) => throw new NotImplementedException();
    public static string? AccessTokenFingerprint(string? text) => throw new NotImplementedException();
    public static string? LoginExpiresAtIso(string? text) => throw new NotImplementedException();
    public static long NowMs() => (long)(Sys.Time() * 1000);
    public static bool IsOauthTokenExpired(JsonNode? expiresAtMs) => throw new NotImplementedException();
    public static string? BuildTokenStatus(string? text) => throw new NotImplementedException();
    public static RefreshOutcome TryRefreshOauthCredentials(string credentials, double timeoutS = 10.0) => throw new NotImplementedException();
    public static string? RefreshOauthCredentials(string credentials) => throw new NotImplementedException();
    /// <summary>Identity behind an access token, or null on any failure (advisory: callers fail open).</summary>
    public static JsonObject? FetchOauthProfile(string accessToken) => throw new NotImplementedException();
    /// <summary>(countdown, clock) for an ISO reset time.</summary>
    public static (string Countdown, string Clock)? FormatReset(JsonNode? resetsAt, double? now = null) => throw new NotImplementedException();
    public static string? ResetClockString(JsonNode? resetsAt, double? now = null) => throw new NotImplementedException();
    public static (string? Countdown, string? Clock) FreshResetStrings(JsonObject window) => throw new NotImplementedException();
    /// <summary>Usage endpoint JSON to {five_hour, seven_day, spend, scoped} (only the parts present), or null.</summary>
    public static JsonObject? BuildUsageResult(JsonNode? data) => throw new NotImplementedException();
    public static List<(string Label, double Pct, string? ResetsAt)> RelevantWindows(JsonObject usage, IReadOnlyList<string>? models = null) =>
        throw new NotImplementedException();
    public static double? AccountHeadroom(JsonObject usage, IReadOnlyList<string>? models = null) => throw new NotImplementedException();
    /// <summary>Raw usage JSON; throws on any failure.</summary>
    public static JsonObject RequestUsageData(string accessToken) => throw new NotImplementedException();
    /// <summary>Usage for one account. Only inactive accounts are refreshed (claude owns the active credential).</summary>
    public static UsageOutcome TryFetchUsageForAccount(string num, string email, string credentials, bool isActive,
        Action<string, string, string>? persistCredentials = null, Func<string, string, string, RefreshOutcome>? refreshVia = null) =>
        throw new NotImplementedException();
    public static JsonObject? FetchUsage(string accessToken) => throw new NotImplementedException();
}
