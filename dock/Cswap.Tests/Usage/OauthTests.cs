// tests/test_session_oauth.py: credential helpers, refresh classification, usage parsing and fetching.
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class OauthTests
{
    private static string Creds(string tag, JsonNode? mcp = null)
    {
        var data = (JsonObject)PyJson.Parse(Made.Creds(tag))!;
        if (mcp is not null) data["mcpOAuth"] = mcp;
        return PyJson.Dumps(data);
    }

    private static string Expired(string tag = "1") => Made.Creds(tag, expiresAt: 1000);

    /// <summary>Answers in order, one per request.</summary>
    private static Queue<FakeReply> Script(TestHome home, string url, params FakeReply[] replies)
    {
        var queue = new Queue<FakeReply>(replies);
        home.Server.On(url, _ => queue.Dequeue());
        return queue;
    }

    private static FakeReply Json(string json, int status = 200) => FakeReply.Text(json, status);

    [Fact]
    public void FingerprintSurvivesAccessRotationAndNeverCollides()
    {
        var a = Made.Creds("x");
        var rotated = (JsonObject)PyJson.Parse(a)!;
        rotated["claudeAiOauth"]!["accessToken"] = "other";
        Assert.Equal(Oauth.CredentialFingerprint(a), Oauth.CredentialFingerprint(PyJson.Dumps(rotated)));
        Assert.StartsWith("sha256:", Oauth.CredentialFingerprint(a));
        Assert.StartsWith("sha256-full:", Oauth.CredentialFingerprint("sk-ant-api03-key"));
        Assert.Null(Oauth.CredentialFingerprint(""));
        Assert.NotEqual(Oauth.AccessTokenFingerprint(a), Oauth.AccessTokenFingerprint(PyJson.Dumps(rotated)));
        // hashlib.sha256(b"rt-x").hexdigest()
        Assert.Equal("sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("rt-x"u8)).ToLowerInvariant(),
            Oauth.CredentialFingerprint(a));
    }

    [Fact]
    public void LoginExpiryIsIsoOrUnknown()
    {
        Assert.Equal("2030-01-01T00:00:00Z",
            Oauth.LoginExpiresAtIso("{\"claudeAiOauth\": {\"refreshTokenExpiresAt\": 1893456000000}}"));
        foreach (var bad in new[] { "0", "-5", "true", "\"soon\"", "null", "1e30", "NaN", "Infinity" })
            Assert.Null(Oauth.LoginExpiresAtIso("{\"claudeAiOauth\": {\"refreshTokenExpiresAt\": " + bad + "}}"));
    }

    [Fact]
    public void RefreshSendsTheExactBodyAndKeepsSiblings()
    {
        using var home = new TestHome();
        home.Server.On(Oauth.TokenUrl, PyJson.Parse("""
            {"access_token": "new-at", "expires_in": 3600, "refresh_token": "new-rt", "scope": "a b",
             "account": {"uuid": " u1 ", "email_address": "a@example.com"}, "organization": {"uuid": "o1"}}
            """)!);
        var outcome = Oauth.TryRefreshOauthCredentials(Creds("1", PyJson.Parse("{\"srv\": {\"token\": \"keep\"}}")), 3);
        var request = Assert.Single(home.Server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(Oauth.TokenUrl, request.Url);
        Assert.Equal("{\"grant_type\": \"refresh_token\", \"refresh_token\": \"rt-1\", \"client_id\": \"" + Oauth.ClientId + "\"}",
            request.Text);
        Assert.Equal("application/json", request.Header("Content-Type"));
        Assert.Equal(Oauth.UserAgent, request.Header("User-Agent"));
        var data = PyJson.ParseObject(outcome.Credentials)!;
        Assert.Equal("new-at", data["claudeAiOauth"]!["accessToken"].Str());
        Assert.Equal("new-rt", data["claudeAiOauth"]!["refreshToken"].Str());
        Assert.Equal("[\"a\",\"b\"]", PyJson.Dumps(data["claudeAiOauth"]!["scopes"], compact: true));
        Assert.Equal("{\"srv\":{\"token\":\"keep\"}}", PyJson.Dumps(data["mcpOAuth"], compact: true));
        Assert.Equal(Oauth.NowMs() + 3_600_000, data["claudeAiOauth"]!["expiresAt"].Int());
        Assert.Null(outcome.Error);
        Assert.Equal("{\"uuid\":\"u1\",\"email\":\"a@example.com\",\"organizationUuid\":\"o1\"}",
            PyJson.Dumps(outcome.TokenAccount, compact: true));
    }

    [Theory]
    [InlineData(400, "{\"error\": \"invalid_grant\"}", "invalid_grant")]
    [InlineData(401, "{\"error\": \"invalid_grant\"}", "invalid_grant")]
    [InlineData(403, "{\"error\": \"invalid_client\"}", "invalid_client")]
    [InlineData(400, "{\"error\": {\"type\": \"bad\"}}", "transient")]
    [InlineData(500, "{\"error\": \"invalid_grant\"}", "transient")]
    [InlineData(400, "{\"detail\": \"invalid_grant\", \"error_description\": \"invalid_grant\"}", "transient")]
    [InlineData(400, "<html>invalid_grant</html>", "transient")]
    [InlineData(400, "[\"invalid_grant\"]", "transient")]
    [InlineData(200, "not json", "transient")]
    [InlineData(200, "[1]", "transient")]
    [InlineData(200, "{\"access_token\": \"\", \"expires_in\": 1}", "transient")]
    [InlineData(200, "{\"access_token\": \"a\", \"expires_in\": true}", "transient")]
    [InlineData(200, "{\"access_token\": \"a\"}", "transient")]
    public void RefreshFailureClassification(int status, string body, string kind)
    {
        using var home = new TestHome();
        home.Server.On(Oauth.TokenUrl, _ => Json(body, status));
        var outcome = Oauth.TryRefreshOauthCredentials(Creds("1"));
        Assert.Null(outcome.Credentials);
        Assert.Equal(kind, outcome.Error);
        Assert.Single(home.Server.Requests);
    }

    [Fact]
    public void RefreshWithoutNetworkOrInTimeIsTransient()
    {
        using var home = new TestHome();
        home.Http.Offline = true;
        Assert.Equal("transient", Oauth.TryRefreshOauthCredentials(Creds("1")).Error);
        home.Http.Offline = false;
        home.Server.On(Oauth.TokenUrl, _ => throw new OperationCanceledException());
        Assert.Equal("transient", Oauth.TryRefreshOauthCredentials(Creds("1")).Error);
    }

    [Fact]
    public void RefreshNeedsAWholeCredentialAndARefreshToken()
    {
        using var home = new TestHome();
        Assert.Equal("transient", Oauth.TryRefreshOauthCredentials("{\"claudeAiOau").Error);
        Assert.Equal("transient", Oauth.TryRefreshOauthCredentials("[1]").Error);
        Assert.Equal("no_refresh_token", Oauth.TryRefreshOauthCredentials("{\"claudeAiOauth\": {\"accessToken\": \"a\"}}").Error);
        Assert.Equal("no_refresh_token", Oauth.TryRefreshOauthCredentials("{\"other\": 1}").Error);
        Assert.Empty(home.Server.Requests);
    }

    [Fact]
    public void ProfileLookupNormalizesAndFailsOpen()
    {
        using var home = new TestHome();
        home.Server.On(Oauth.ProfileUrl,
            PyJson.Parse("{\"account\": {\"uuid\": \" u \", \"email\": \"a@example.com\"}, \"organization\": {\"uuid\": 5}}")!);
        Assert.Equal("{\"uuid\":\"u\",\"email\":\"a@example.com\",\"organizationUuid\":null}",
            PyJson.Dumps(Oauth.FetchOauthProfile("tok"), compact: true));
        var request = home.Server.Requests[0];
        Assert.Equal("GET", request.Method);
        Assert.Equal("Bearer tok", request.Header("Authorization"));
        Assert.Equal("application/json", request.Header("Content-Type"));
        foreach (var bad in new[] { "{}", "{\"account\": \"x\"}", "{\"account\": {\"uuid\": \"\"}}", "{\"account\": {\"uuid\": 3}}", "[1]" })
        {
            home.Server.On(Oauth.ProfileUrl, _ => Json(bad));
            Assert.Null(Oauth.FetchOauthProfile("tok"));
        }
        home.Server.On(Oauth.ProfileUrl, _ => Json("{}", 401));
        home.ClearOutput();
        Assert.Null(Oauth.FetchOauthProfile("tok"));
        // without a log file yet, a warning goes to stderr, as Python's last-resort handler does
        Assert.Contains("401", home.Stderr);
    }

    [Fact]
    public void UsageResultShapes()
    {
        using var home = new TestHome();
        var result = Oauth.BuildUsageResult(PyJson.Parse("""
            {"five_hour": {"utilization": 12.5, "resets_at": "2999-01-01T00:00:00Z"},
             "seven_day": {"utilization": 3, "resets_at": null},
             "extra_usage": {"is_enabled": true, "used_credits": 250, "monthly_limit": 1000, "utilization": 25.0},
             "limits": [{"scope": {"model": {"display_name": "Opus"}}, "percent": 40, "resets_at": null},
                        {"scope": {}, "percent": 5}, {"scope": {"model": {"display_name": "X"}}, "percent": "n"}]}
            """))!;
        Assert.Equal(12.5, result["five_hour"]!["pct"].Num());
        Assert.Equal(["pct", "resets_at", "countdown", "clock"], result["five_hour"]!.AsObject().Select(p => p.Key));
        Assert.Equal("{\"pct\":3}", PyJson.Dumps(result["seven_day"], compact: true));
        Assert.Equal("{\"pct\":25.0,\"used\":2.5,\"limit\":10.0,\"currency\":\"USD\"}", PyJson.Dumps(result["spend"], compact: true));
        Assert.Equal("[{\"pct\":40,\"name\":\"Opus\"}]", PyJson.Dumps(result["scoped"], compact: true));
        Assert.Null(Oauth.BuildUsageResult(PyJson.Parse("{}")));
        Assert.Null(Oauth.BuildUsageResult(PyJson.Parse("[1]")));
        foreach (var extra in new[]
                 {
                     "{\"is_enabled\": true, \"used_credits\": 5, \"monthly_limit\": null, \"utilization\": null}",
                     "{\"is_enabled\": false}", "{\"is_enabled\": true}",
                 })
            Assert.False(Oauth.BuildUsageResult(PyJson.Parse("{\"five_hour\": {\"utilization\": 1}, \"extra_usage\": " + extra + "}"))!
                .ContainsKey("spend"));
    }

    [Fact]
    public void WindowsAndHeadroom()
    {
        var usage = PyJson.ParseObject(
            "{\"five_hour\": {\"pct\": 40}, \"seven_day\": {\"pct\": 70}, \"scoped\": [{\"name\": \"Opus\", \"pct\": 95}]}")!;
        Assert.Equal(["5h", "7d"], Oauth.RelevantWindows(usage).Select(w => w.Label));
        Assert.Equal(30, Oauth.AccountHeadroom(usage));
        Assert.Equal(5, Oauth.AccountHeadroom(usage, ["opus"]));
        Assert.Equal(5, Oauth.AccountHeadroom(usage, ["all"]));
        Assert.Null(Oauth.AccountHeadroom(new JsonObject()));
    }

    [Fact]
    public void ResetFormattingIsFlooredAndNeverNegative()
    {
        using var home = new TestHome();
        var now = PyCompat.FromIsoFormat("2026-01-01T12:00:00Z")!.Value.Timestamp;
        Assert.Equal("2d 3h", Oauth.FormatReset("2026-01-03T15:30:00Z", now)!.Value.Countdown);
        Assert.Equal("3h 30m", Oauth.FormatReset("2026-01-01T15:30:59Z", now)!.Value.Countdown);
        Assert.Equal("9m", Oauth.FormatReset("2026-01-01T12:09:59Z", now)!.Value.Countdown);
        Assert.Equal("0m", Oauth.FormatReset("2025-01-01T00:00:00Z", now)!.Value.Countdown);
        Assert.Equal("9m", Oauth.FormatReset("2026-01-01T12:09:59", now)!.Value.Countdown); // naive is UTC here
        Assert.Null(Oauth.FormatReset("garbage", now));
        Assert.Null(Oauth.FormatReset(5, now));
        Assert.Equal(("1h 0m", "10:00"), Oauth.FreshResetStrings(
            PyJson.ParseObject("{\"resets_at\": \"nope\", \"countdown\": \"1h 0m\", \"clock\": \"10:00\"}")!));
    }

    [Fact]
    public void UsageErrorClassificationAndRetryAfter()
    {
        using var home = new TestHome();
        UsageOutcome Ask() => Oauth.TryFetchUsageForAccount("1", "a@example.com", Creds("1"), true);
        home.Server.On(Oauth.UsageUrl, _ => Json("{}", 429) with { Headers = new() { ["Retry-After"] = "30" } });
        Assert.Equal(("http-429", 30.0), (Ask().Error!, Ask().RetryAfterS!.Value));
        home.Server.On(Oauth.UsageUrl, _ => Json("{}", 429) with { Headers = new() { ["Retry-After"] = "-5" } });
        Assert.Equal(0.0, Ask().RetryAfterS);
        home.Server.On(Oauth.UsageUrl, _ => Json("{}", 429) with { Headers = new() { ["Retry-After"] = "Wed, 21 Oct 2026 07:28:00 GMT" } });
        Assert.Null(Ask().RetryAfterS);
        home.Server.On(Oauth.UsageUrl, _ => Json("not json"));
        Assert.Equal("bad-response", Ask().Error);
        home.Server.On(Oauth.UsageUrl, _ => Json("{\"limits\": 5}"));
        Assert.Equal("TypeError", Ask().Error);
        home.Server.On(Oauth.UsageUrl, _ => throw new OperationCanceledException());
        Assert.Equal("timeout", Ask().Error);
        home.Http.Offline = true;
        Assert.Equal("network", Ask().Error);
    }

    [Fact]
    public void InactiveExpiredTokenIsRefreshedAndPersistedOnce()
    {
        using var home = new TestHome();
        home.Server.On(Oauth.TokenUrl, PyJson.Parse("{\"access_token\": \"at-2\", \"expires_in\": 3600, \"refresh_token\": \"rt-2\"}")!);
        home.Server.On(Oauth.UsageUrl, PyJson.Parse("{\"five_hour\": {\"utilization\": 9}}")!);
        var persisted = new List<(string, string, string)>();
        var outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Expired(), false,
            persistCredentials: (n, e, c) => persisted.Add((n, e, c)));
        var (num, email, text) = Assert.Single(persisted);
        Assert.Equal(("1", "a@example.com"), (num, email));
        Assert.Contains("rt-2", text);
        Assert.Equal(9, outcome.Usage!["five_hour"]!["pct"].Num());
        Assert.Null(outcome.Error);
        Assert.Equal("Bearer at-2", home.Server.Requests[^1].Header("Authorization"));
        Assert.Equal(1, home.Server.Requests.Count(r => r.Url == Oauth.TokenUrl));
    }

    [Fact]
    public void ActiveAccountIsNeverRefreshed()
    {
        using var home = new TestHome();
        home.Server.On(Oauth.UsageUrl, _ => Json("{}", 401));
        var outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Expired(), true);
        Assert.Null(outcome.Usage);
        Assert.Equal("http-401", outcome.Error);
        Assert.Single(home.Server.Requests);
    }

    [Fact]
    public void PermanentRefreshFailureSkipsTheUsageCallAndCarriesTheStrike()
    {
        using var home = new TestHome();
        var outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Expired(), false,
            refreshVia: (_, _, _) => new RefreshOutcome(null, "invalid_grant", ConsumedFp: "sha256:posted"));
        Assert.Equal(("invalid_grant", "sha256:posted"), (outcome.Error!, outcome.StruckFp!));
        outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Expired(), false,
            refreshVia: (_, _, _) => new RefreshOutcome(null, "no_refresh_token"));
        Assert.Equal(Oauth.CredentialFingerprint(Expired()), outcome.StruckFp);
        Assert.Empty(home.Server.Requests);
    }

    [Theory]
    [InlineData("store-unmirrored")]
    [InlineData("invalid_client")]
    [InlineData("consume-busy")]
    [InlineData("stash-unreadable")]
    public void DeterministicRefusalsKeepTheirIdentityWithoutAStrike(string kind)
    {
        using var home = new TestHome();
        var outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Expired(), false,
            refreshVia: (_, _, _) => new RefreshOutcome(null, kind));
        Assert.Equal(kind, outcome.Error);
        Assert.Null(outcome.StruckFp);
        Assert.Empty(home.Server.Requests);
    }

    [Fact]
    public void A401OnAnInactiveAccountRefreshesAndRetriesOnce()
    {
        using var home = new TestHome();
        Script(home, Oauth.UsageUrl, Json("{}", 401), Json("{\"seven_day\": {\"utilization\": 5}}"));
        var outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Creds("1"), false,
            refreshVia: (_, _, _) => new RefreshOutcome(Creds("2"), null));
        Assert.Equal(5, outcome.Usage!["seven_day"]!["pct"].Num());
        Assert.Equal(2, home.Server.Requests.Count);
        Assert.Equal("Bearer at-2", home.Server.Requests[1].Header("Authorization"));
        Script(home, Oauth.UsageUrl, Json("{}", 401));
        outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Creds("1"), false,
            refreshVia: (_, _, _) => new RefreshOutcome(null, "transient"));
        Assert.Equal("refresh-failed", outcome.Error);
    }

    [Fact]
    public void PersistFailureWarnsOnStderrOnly()
    {
        using var home = new TestHome();
        home.Server.On(Oauth.TokenUrl, PyJson.Parse("{\"access_token\": \"at-2\", \"expires_in\": 3600}")!);
        home.Server.On(Oauth.UsageUrl, PyJson.Parse("{\"five_hour\": {\"utilization\": 1}}")!);
        var outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Expired(), false,
            persistCredentials: (_, _, _) => throw new IOException("disk"));
        Assert.NotNull(outcome.Usage);
        Assert.Equal("", home.Stdout);
        Assert.Contains("re-add", home.Stderr);
    }

    [Fact]
    public void MissingAccessTokenAndRetryAfterOn429()
    {
        using var home = new TestHome();
        Assert.Equal("no-access-token", Oauth.TryFetchUsageForAccount("1", "a@example.com", "{\"claudeAiOauth\": {}}", true).Error);
        home.Server.On(Oauth.UsageUrl, _ => Json("{}", 429) with { Headers = new() { ["Retry-After"] = "12" } });
        var outcome = Oauth.TryFetchUsageForAccount("1", "a@example.com", Creds("1"), true);
        Assert.Equal(("http-429", 12.0), (outcome.Error!, outcome.RetryAfterS!.Value));
    }

    [Fact]
    public void TokenStatusLines()
    {
        using var home = new TestHome();
        Assert.Null(Oauth.BuildTokenStatus("sk-ant-api03-x"));
        Assert.Equal("oauth: unknown expiry, refresh token no", Oauth.BuildTokenStatus("{\"claudeAiOauth\": {}}"));
        var status = Oauth.BuildTokenStatus(Made.Creds("1", expiresAt: 1000))!;
        Assert.Matches("^oauth: expired, refresh token yes, expires (Dec 31|Jan 1) ", status); // local time
        Assert.EndsWith(" in 0m", status);
        Assert.StartsWith("oauth: fresh, refresh token yes, expires ", Oauth.BuildTokenStatus(Made.Creds("1")));
    }

    // ---- a refresh token is sent once ---------------------------------------------------------

    /// <summary>The engine's own HTTP handler, turned towards a local server.</summary>
    private sealed class Local(int port) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri($"http://127.0.0.1:{port}{request.RequestUri!.AbsolutePath}");
            return base.Send(request, cancellationToken);
        }
    }

    [Fact]
    public async Task ADroppedAnswerDoesNotSendTheRefreshTokenAgain()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = 0;
        // Answers the first request and keeps the connection; then reads and hangs up without answering.
        var server = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var buffer = new byte[65536];
                while (true)
                {
                    var text = new StringBuilder();
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0)
                    {
                        text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        if (text.ToString().Contains("\"client_id\"")) break;
                    }
                    if (read == 0) break;
                    if (Interlocked.Increment(ref received) != 1) break;
                    var body = "{\"access_token\": \"at-2\", \"expires_in\": 3600}";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
                }
            }
        });
        try
        {
            using var home = new TestHome();
            home.World.Http = new Local(((IPEndPoint)listener.LocalEndpoint).Port);
            Assert.Null(Oauth.TryRefreshOauthCredentials(Creds("1")).Error);
            Assert.Equal("transient", Oauth.TryRefreshOauthCredentials(Creds("1")).Error);
            await Task.Delay(200);
            Assert.Equal(2, received);
        }
        finally { listener.Stop(); }
    }
}
