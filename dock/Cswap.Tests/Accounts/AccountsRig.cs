// tests/_switcher_rig.py: a real ClaudeAccountSwitcher over a made-up home, with made-up accounts.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

internal sealed class AccountsRig : IDisposable
{
    public const long Far = 4102444800000; // year 2100, in ms

    public TestHome Home { get; }
    public ClaudeAccountSwitcher Sw { get; }
    public string ClaudeJson => Home.In(".claude.json");
    public string LiveFile => Home.In(".claude", ".credentials.json");

    /// <summary>Platform.Other: the file backend everywhere, as the Python rig forces it.</summary>
    public AccountsRig(Platform platform = Platform.Other, bool fixedClock = true)
    {
        Home = new TestHome(platform, fixedClock);
        Sw = new ClaudeAccountSwitcher();
        Sw.SetupDirectories();
        Sw.InitSequenceFile();
    }

    public void Dispose() => Home.Dispose();

    public static string Creds(string tag, long expires = Far, JsonObject? extra = null)
    {
        var data = new JsonObject
        {
            ["claudeAiOauth"] = new JsonObject
            {
                ["accessToken"] = $"at-{tag}", ["refreshToken"] = $"rt-{tag}", ["expiresAt"] = expires,
                ["scopes"] = PyJson.Strings(["user:inference"]),
            },
        };
        foreach (var (key, value) in extra ?? []) data[key] = value?.DeepClone();
        return PyJson.Dumps(data);
    }

    public static string AccountConfig(string email, string org = "", string? uuid = null, JsonObject? extra = null)
    {
        var data = new JsonObject
        {
            ["oauthAccount"] = new JsonObject
            {
                ["emailAddress"] = email, ["accountUuid"] = uuid ?? "uuid-" + email,
                ["organizationUuid"] = org, ["organizationName"] = "",
            },
        };
        foreach (var (key, value) in extra ?? []) data[key] = value?.DeepClone();
        return PyJson.Dumps(data);
    }

    /// <summary>A managed slot: backup credential, config copy and roster record. Returns the credential text.</summary>
    public string Seed(int num, string email, string org = "", string? tag = null, string? uuid = null, JsonObject? record = null)
    {
        var slot = num.ToString();
        var text = Creds(tag ?? slot);
        var data = Sw.GetSequenceData()!;
        var entry = new JsonObject
        {
            ["email"] = email, ["uuid"] = uuid ?? "uuid-" + email, ["organizationUuid"] = org, ["organizationName"] = "",
            ["added"] = "2026-01-01T00:00:00Z",
        };
        foreach (var (key, value) in record ?? []) entry[key] = value?.DeepClone();
        data["accounts"]!.AsObject()[slot] = entry;
        Sw.WriteRoster(data);
        Sw.Store.WriteAccountCredentials(slot, email, text);
        Sw.WriteAccountConfig(slot, email, AccountConfig(email, org, uuid));
        return text;
    }

    public void Three()
    {
        Seed(1, "a@example.com");
        Seed(2, "b@example.com");
        Seed(3, "c@example.com");
    }

    public string MakeLive(string email, string org = "", string? text = null, JsonObject? config = null)
    {
        text ??= Creds("live-" + email);
        Home.Write(LiveFile, text);
        Home.Write(ClaudeJson, AccountConfig(email, org, extra: config));
        return text;
    }

    public void SetActive(int? num)
    {
        var data = Sw.GetSequenceData()!;
        data["activeAccountNumber"] = num;
        Sw.WriteJson(Sw.SequenceFile, data);
    }

    public JsonObject Roster() => PyJson.ParseObject(Home.Read(Sw.SequenceFile))!;
    public JsonObject Accounts() => Roster()["accounts"]!.AsObject();
    public string Keys() => string.Join(",", Accounts().Select(p => p.Key));
    public string? Active() => Roster()["activeAccountNumber"]?.ToJsonString();
    public string LiveText() => Home.Read(LiveFile);
    public JsonObject LiveJson() => PyJson.ParseObject(LiveText())!;
    public string? LiveRefresh() => LiveJson().Get("claudeAiOauth").Get("refreshToken").Str();
    public JsonObject Config() => PyJson.ParseObject(Home.Read(ClaudeJson))!;
    public string? LiveEmail() => Config().Get("oauthAccount").Get("emailAddress").Str();
    public string? LiveEmailOrNull() => File.Exists(ClaudeJson) ? LiveEmail() : null;
    public string Backup(int num, string email) => Sw.Store.ReadAccountCredentials(num.ToString(), email);
    public string ConfigBackup(int num, string email) => Sw.ReadAccountConfig(num.ToString(), email);
    public List<string> StashReasons() =>
        [.. Sw.ListUnclaimedCredentials().Select(p => p.Value.Get("reason").Str() ?? "").Order(StringComparer.Ordinal)];

    /// <summary>A `cswap run` window on the slot, as far as the engine can tell: a marker of a live process.</summary>
    public string SessionWindow(int num, string email, long pid = 4242)
    {
        var profile = Sw.SessionDir(num.ToString(), email);
        Home.Write(Paths.Join(profile, ".cswap-runs", pid.ToString()), "");
        Home.World.Pids = new OnlyPids(pid);
        return profile;
    }

    /// <summary>The profile endpoint's answer to "whose token is this?".</summary>
    public void Oracle(string uuid, string email, string org = "") =>
        Home.Server.On(Oauth.ProfileUrl, new JsonObject
        {
            ["account"] = new JsonObject { ["uuid"] = uuid, ["email"] = email, ["email_address"] = email },
            ["organization"] = new JsonObject { ["uuid"] = org },
        });

    /// <summary>The usage endpoint, by access token: percent of the 5h window (null = the request fails).</summary>
    public void Usage(params (string Tag, double? Pct)[] rows) =>
        Home.Server.On(Oauth.UsageUrl, request =>
        {
            foreach (var (tag, pct) in rows)
                if (request.Header("Authorization") == $"Bearer at-{tag}")
                    return pct is { } value
                        ? FakeReply.Json(new JsonObject { ["five_hour"] = new JsonObject { ["utilization"] = value } })
                        : FakeReply.Text("down", 500);
            return null;
        });
}

/// <summary>Exactly these process ids are alive.</summary>
internal sealed class OnlyPids(params long[] pids) : IPidProbe
{
    public bool IsAlive(long pid) => pids.Contains(pid);
    public long? Created(long pid) => null;
    public double? StartedAt(long pid) => null;
    public bool IsClaude(long pid) => true;
}
