// Made-up accounts of all four CLIs, written byte for byte in the Python engine's formats and without the
// engine modules that are still to come. Every token is made up.
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

internal static class Made
{
    public const long Far = 4102444800000; // year 2100, in ms
    public const string Added = "2026-01-01T00:00:00Z";

    public static string Jwt(JsonObject claims) =>
        Part(new JsonObject { ["alg"] = "none" }) + "." + Part(claims) + ".c2ln";

    private static string Part(JsonObject o) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(PyJson.Dumps(o, compact: true))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A Claude Code credential.</summary>
    public static string Creds(string tag, long expiresAt = Far) => PyJson.Dumps(new JsonObject
    {
        ["claudeAiOauth"] = new JsonObject
        {
            ["accessToken"] = $"at-{tag}", ["refreshToken"] = $"rt-{tag}", ["expiresAt"] = expiresAt,
            ["scopes"] = PyJson.Strings(["user:inference"]),
        },
    });

    public static string AccountConfig(string email, string org = "", string? uuid = null) => PyJson.Dumps(new JsonObject
    {
        ["oauthAccount"] = new JsonObject
        {
            ["emailAddress"] = email, ["accountUuid"] = uuid ?? "uuid-" + email,
            ["organizationUuid"] = org, ["organizationName"] = "",
        },
    });

    /// <summary>Append or replace a numbered entry of a provider's accounts.json.</summary>
    public static void Roster(TestHome home, string provider, JsonObject entry)
    {
        var path = home.Store("providers", provider, "accounts.json");
        var accounts = File.Exists(path) ? (JsonArray)PyJson.Parse(home.Read(path))!["accounts"]!.DeepClone() : new JsonArray();
        accounts.Add((JsonNode)entry);
        home.Write(path, PyJson.Dumps(new JsonObject { ["accounts"] = accounts }, indent: 2));
    }

    public static void Sealed(TestHome home, string path, string text) =>
        ProviderCredentials.Write(path, text, (p, t) => home.Write(p, t));
}

internal sealed class ClaudeRig(TestHome home)
{
    /// <summary>The login Claude Code itself holds now.</summary>
    public ClaudeRig Live(string email, string org = "", string? credentials = null)
    {
        var text = credentials ?? Made.Creds("live-" + email);
        if (home.Platform == Platform.MacOS) home.Keychain.Data[("Claude Code-credentials", "tester")] = text;
        else home.Write(".claude/.credentials.json", text);
        home.Write(".claude.json", Made.AccountConfig(email, org));
        return this;
    }

    /// <summary>A managed slot: roster record, backup credential and config copy.</summary>
    public ClaudeRig Managed(int number, string email, string org = "", string? alias = null, string? tag = null, bool active = false)
    {
        var path = home.Store("sequence.json");
        var data = File.Exists(path) ? (JsonObject)PyJson.Parse(home.Read(path))! : new JsonObject
        {
            ["activeAccountNumber"] = null, ["lastUpdated"] = Made.Added, ["sequence"] = new JsonArray(), ["accounts"] = new JsonObject(),
        };
        var record = new JsonObject
        {
            ["email"] = email, ["uuid"] = "uuid-" + email, ["organizationUuid"] = org, ["organizationName"] = "", ["added"] = Made.Added,
        };
        if (alias is not null) record["alias"] = alias;
        var accounts = (JsonObject)data["accounts"]!;
        accounts[number.ToString()] = record;
        data["sequence"] = PyJson.Numbers(accounts.Select(p => long.Parse(p.Key)).Order());
        if (active) data["activeAccountNumber"] = number;
        home.Write(path, PyJson.Dumps(data, indent: 2));

        var credentials = Made.Creds(tag ?? number.ToString());
        if (home.Platform == Platform.MacOS) home.Keychain.Data[("claude-swap", $"account-{number}-{email}")] = credentials;
        else home.Write(home.Store("credentials", $".creds-{number}-{email}.enc"), Dpapi.Seal(credentials));
        home.Write(home.Store("configs", $".claude-config-{number}-{email}.json"), Made.AccountConfig(email, org));
        return this;
    }
}

internal sealed class CodexRig(TestHome home)
{
    public static JsonObject Auth(string email, string accountId = "acct-1", string plan = "plus") => new()
    {
        ["tokens"] = new JsonObject
        {
            ["id_token"] = Made.Jwt(new JsonObject
            {
                ["email"] = email,
                ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = accountId, ["chatgpt_plan_type"] = plan },
            }),
            ["access_token"] = "codex-at-" + email, ["refresh_token"] = "codex-rt-" + email, ["account_id"] = accountId,
        },
        ["last_refresh"] = Made.Added,
    };

    public CodexRig Live(string email, string accountId = "acct-1")
    {
        home.Write(".codex/auth.json", PyJson.Dumps(Auth(email, accountId), indent: 2));
        return this;
    }

    public CodexRig Managed(int number, string email, string accountId = "acct-1")
    {
        Made.Roster(home, "codex", new JsonObject { ["number"] = number, ["email"] = email, ["accountId"] = accountId, ["plan"] = "plus" });
        Made.Sealed(home, home.Store("providers", "codex", "creds", $"{number}.enc"), PyJson.Dumps(Auth(email, accountId)));
        return this;
    }
}

internal sealed class GrokRig(TestHome home)
{
    public const string Scope = "https://auth.x.ai::b1a00492-073a-47ea-816f-4c329264a828";

    public static JsonObject Login(string email, string userId) => new()
    {
        ["key"] = "grok-at-" + userId, ["user_id"] = userId, ["email"] = email, ["refresh_token"] = "grok-rt-" + userId,
        ["expires_at"] = "2100-01-01T00:00:00Z", ["auth_mode"] = "oidc",
    };

    public GrokRig Live(string email, string userId = "user-1")
    {
        home.Write(".grok/auth.json", PyJson.Dumps(new JsonObject { [Scope] = Login(email, userId) }, indent: 2));
        return this;
    }

    public GrokRig Managed(int number, string email, string userId = "user-1")
    {
        Made.Roster(home, "grok", new JsonObject { ["number"] = number, ["email"] = email, ["userId"] = userId, ["scope"] = Scope });
        Made.Sealed(home, home.Store("providers", "grok", "creds", $"{number}.enc"),
            PyJson.Dumps(new JsonObject { ["scope"] = Scope, ["record"] = Login(email, userId) }));
        return this;
    }
}

internal sealed class AgyRig(TestHome home)
{
    public static JsonObject Blob(string email) => new()
    {
        ["token"] = new JsonObject
        {
            ["access_token"] = "agy-at-" + email, ["token_type"] = "Bearer", ["refresh_token"] = "agy-rt-" + email,
            ["expiry"] = "2100-01-01T00:00:00Z",
        },
        ["auth_method"] = "consumer",
        ["id_token_email"] = email,
    };

    /// <summary>The login agy signs in with: the OS credential store, and its token file.</summary>
    public AgyRig Live(string email)
    {
        var text = PyJson.Dumps(Blob(email), compact: true);
        if (home.Platform == Platform.MacOS)
            home.Keychain.Data[("gemini", "antigravity")] = "go-keyring-base64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        else home.WinCredentials.Data["gemini:antigravity"] = Encoding.UTF8.GetBytes(text);
        home.Write(".gemini/antigravity-cli/antigravity-oauth-token", text);
        return this;
    }

    public AgyRig Managed(int number, string email)
    {
        Made.Roster(home, "agy", new JsonObject { ["number"] = number, ["email"] = email, ["authMethod"] = "consumer" });
        Made.Sealed(home, home.Store("providers", "agy", "creds", $"{number}.enc"),
            PyJson.Dumps(new JsonObject { ["blob"] = Blob(email) }));
        return this;
    }
}
