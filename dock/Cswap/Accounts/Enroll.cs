// enroll.py: adopt the login held in a separate Claude config directory.
//
//     CLAUDE_CONFIG_DIR=<tmp> claude auth login
//     cswap enroll <tmp>
//
// The default login, running sessions and activeAccountNumber are never touched. An existing slot for the
// same account is overwritten in place (a re-login is how a dead refresh token is repaired). The caller
// owns <tmp> and must delete it afterwards: it holds a live credential.
using System.Text.Json.Nodes;

namespace Cswap;

internal static class Enroll
{
    /// <summary>One-account export envelope from a Claude Code config directory.</summary>
    public static JsonObject BuildEnvelope(string configDir, long slot)
    {
        var credentials = Session.ReadConfigDirCredentials(configDir, strictKeychain: true);
        if (string.IsNullOrEmpty(credentials))
            throw new TransferError($"no login found in {configDir} (did `claude auth login` finish?)");
        var configPath = Paths.PickGlobalConfig(Paths.Join(configDir, ".config.json"), Paths.Join(configDir, ".claude.json"));
        if (!File.Exists(configPath)) throw new TransferError($"no Claude config found in {configDir}");

        var creds = Transfer.SlimCredentials(Transfer.ParsePayload(credentials, "enrolled credentials"));
        if (creds.Get("claudeAiOauth") is not JsonObject)
            throw new TransferError("enrolled credentials carry no Claude OAuth login");
        var config = Transfer.SlimConfig(Transfer.ParsePayload(FsUtil.ReadText(configPath), "enrolled config"), "enrolled config");
        var account = config.Get("oauthAccount");
        var email = account.Get("emailAddress").Str();
        if (string.IsNullOrEmpty(email)) throw new TransferError("enrolled login has no email address");
        JsonNode? Text(string key) => account.Get(key).Truthy() ? account.Get(key)!.DeepClone() : "";
        return new JsonObject
        {
            ["version"] = Transfer.FormatVersion,
            ["exportedAt"] = Models.GetTimestamp(),
            ["encrypted"] = false,
            ["activeAccountNumber"] = null,
            ["accounts"] = PyJson.Arr([new JsonObject
            {
                ["number"] = slot,
                ["email"] = email,
                ["uuid"] = Text("accountUuid"),
                ["organizationUuid"] = Text("organizationUuid"),
                ["organizationName"] = Text("organizationName"),
                ["added"] = Models.GetTimestamp(),
                ["credentials"] = creds,
                ["config"] = config,
            }]),
        };
    }

    /// <summary>enroll(switcher, config_dir): imports the login; returns the enrolled email.</summary>
    public static string Run(ClaudeAccountSwitcher switcher, string configDir)
    {
        var root = Paths.RealPath(Paths.ExpandUser(Paths.Normalize(configDir)));
        var data = switcher.GetSequenceData() ?? new JsonObject();
        var envelope = BuildEnvelope(root, long.Parse(switcher.GetNextAccountNumber(data), System.Globalization.CultureInfo.InvariantCulture));
        var email = envelope.Get("accounts")!.AsArray()[0].Get("email").Str()!;
        Transfer.ImportAccounts(switcher, "<enroll>", force: true, text: PyJson.Dumps(envelope));
        return email;
    }
}
