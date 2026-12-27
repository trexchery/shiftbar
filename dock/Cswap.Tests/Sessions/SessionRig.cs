// The switcher stand-in and the `claude auth status` emulation of the session tests (tests/_session_rig.py).
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

/// <summary>Raised by the fake exec, which on POSIX never returns.</summary>
internal sealed class Execed(string binary, IReadOnlyList<string> argv, IReadOnlyDictionary<string, string> env) : Exception("exec")
{
    public string Binary { get; } = binary;
    public List<string> Argv { get; } = [.. argv];
    public Dictionary<string, string> Env { get; } = new(env);
}

internal sealed class FakeSessionSwitcher : ISessionSwitcher
{
    public static readonly (string Email, string Org) Alice = ("alice@example.com", "org-a");
    public static readonly (string Email, string Org) Bob = ("bob@example.com", "org-b");

    public Platform Platform { get; set; } = Platform.Other;
    public string BackupDir { get; }
    public string LockFile => Paths.Join(BackupDir, ".lock");
    public Dictionary<string, JsonObject> Accounts { get; } = new();
    public Dictionary<(string, string), string> Backups { get; } = new();
    public Dictionary<(string, string), string> Configs { get; } = new();
    public (string Email, string Org)? Current { get; set; }
    public (string? Slot, string? Email) Mapping { get; set; }
    public List<(string, string)> ConsumeCalls { get; } = [];
    public RefreshOutcome? ConsumeResult { get; set; }
    public Func<string, string, string, bool?> Adopt { get; set; } = (_, _, _) => false;
    public Func<string, string, (string, bool)>? ReadEx { get; set; }

    public FakeSessionSwitcher(TestHome home)
    {
        BackupDir = Paths.Join(home.Root, "home", "backup");
        Directory.CreateDirectory(BackupDir);
        Add(1, Alice, "a");
        Add(2, Bob, "b");
    }

    public static string Creds(string tag) => Made.Creds(tag);
    public static string Config((string Email, string Org) identity) => Made.AccountConfig(identity.Email, identity.Org);

    public void Add(int num, (string Email, string Org) identity, string tag)
    {
        var key = num.ToString();
        Accounts[key] = new JsonObject { ["email"] = identity.Email, ["organizationUuid"] = identity.Org };
        Backups[(key, identity.Email)] = Creds(tag);
        Configs[(key, identity.Email)] = Config(identity);
    }

    public (string Slot, string Email, string Org) ResolveAccount(string identifier)
    {
        foreach (var (num, record) in Accounts)
            if (identifier == num || identifier == record["email"].Str())
                return (num, record["email"].Str()!, record["organizationUuid"].Str()!);
        throw new AccountNotFoundError($"Account not found: {identifier}");
    }

    public string AccountKind(string num) => Accounts[num]["kind"].Str() ?? "oauth";
    public (string Email, string Org)? GetCurrentAccount() => Current;
    public (string? Slot, string? Email) SlotForDirectory(string directory) => Mapping;
    public (string Value, bool Unreadable) ReadAccountCredentialsEx(string num, string email) =>
        ReadEx?.Invoke(num, email) ?? (Backups.GetValueOrDefault((num, email), ""), false);
    public string ReadAccountConfig(string num, string email) => Configs.GetValueOrDefault((num, email), "");
    public void WriteBackup(string num, string email, string credentials) => Backups[(num, email)] = credentials;

    public RefreshOutcome ConsumeBackupGrant(string num, string email, string credentials)
    {
        ConsumeCalls.Add((num, email));
        return ConsumeResult ?? new RefreshOutcome(credentials, null);
    }

    public bool? AdoptSessionCredential(string num, string email, string org) => Adopt(num, email, org);

    public JsonObject? GetSequenceData()
    {
        var accounts = new JsonObject();
        foreach (var (num, record) in Accounts) accounts[num] = record.DeepClone();
        return new JsonObject { ["accounts"] = accounts };
    }

    public JsonObject? OauthData(string credentials) => PyJson.ParseObject(credentials).Get("claudeAiOauth") as JsonObject;
    public string? Fingerprint(string credentials) => OauthData(credentials).Get("refreshToken").Str() ?? credentials;

    /// <summary>A switcher whose adopt step copies the profile's (newer) login into the backup, as the real gate does.</summary>
    public void Adopting() => Adopt = (num, email, _) =>
    {
        Backups[(num, email)] = File.ReadAllText(Path.Combine(Profile(num, email), ".credentials.json"));
        return true;
    };

    public string Profile(string num, string email) => Session.SessionDirFor(BackupDir, num, email);
    public string Profile(int num) => Profile(num.ToString(), Accounts[num.ToString()]["email"].Str()!);
}

internal static class SessionRig
{
    /// <summary>A home where claude is found, answers `auth status --json` from the profile's files, and exec raises.</summary>
    public static FakeSessionSwitcher Set(TestHome home)
    {
        home.Processes.Found["claude"] = "claude-bin";
        home.Processes.Answer = FakeStatus;
        home.World.Local<SessionHost>().Exec = (binary, argv, env) => throw new Execed(binary, argv, env);
        return new FakeSessionSwitcher(home);
    }

    public static ProcessOutcome FakeStatus(ProcessSpec spec)
    {
        var root = spec.Env!["CLAUDE_CONFIG_DIR"];
        var status = new JsonObject { ["loggedIn"] = false, ["authMethod"] = "none" };
        var config = Path.Combine(root, ".claude.json");
        if (File.Exists(config) && PyJson.ParseObject(File.ReadAllText(config)).Get("oauthAccount") is JsonObject account
            && File.Exists(Path.Combine(root, ".credentials.json")))
            status = new JsonObject
            {
                ["loggedIn"] = true, ["authMethod"] = "claude.ai", ["email"] = account["emailAddress"].Str(),
                ["orgId"] = account["organizationUuid"].Str(),
            };
        return new ProcessOutcome(0, PyJson.Dumps(status), "");
    }

    public static Execed Launched(this FakeSessionSwitcher sw, string? identifier, string[]? args = null, bool share = true,
        bool requireSession = false, bool restoreRc = false, bool shareHistory = false) =>
        Assert.Throws<Execed>(() => new SessionManager(sw).Run(identifier, args ?? [], share, shareHistory, requireSession, restoreRc));

    /// <summary>A real process that only ends with the code, standing in for claude on the Windows path.</summary>
    public static Process Exits(int code)
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe", $"/c exit {code}")
            : new ProcessStartInfo("/bin/sh", ["-c", $"exit {code}"]);
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        return Process.Start(info)!;
    }

    /// <summary>Make the profile count as in use; delete the returned file to free it.</summary>
    public static string Occupy(string profile)
    {
        var path = Path.Combine(profile, "sessions", "7.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{broken"); // an unreadable record counts as somebody there
        return path;
    }
}
