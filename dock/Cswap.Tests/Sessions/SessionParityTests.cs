// `run` and `menubar` on both engines. The launches use a made-up claude.cmd that writes down what it was
// given into the current folder, so they are compared on Windows only (elsewhere the engine replaces itself).
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class SessionParityTests
{
    /// <summary>Its arguments and the variables that matter go to seen.txt; `auth status` answers as b@example.com.</summary>
    private static void FakeClaude(TestHome h)
    {
        h.Write(Path.Combine(h.Root, "bin", "claude.cmd"), string.Join("\r\n",
            "@echo off",
            "if \"%~1\"==\"auth\" goto status",
            ">>seen.txt echo args=%*",
            ">>seen.txt echo config=%CLAUDE_CONFIG_DIR%",
            ">>seen.txt echo key=%ANTHROPIC_API_KEY%",
            "exit /b %FAKE_EXIT%",
            ":status",
            "echo {\"loggedIn\": true, \"authMethod\": \"claude.ai\", \"email\": \"b@example.com\", \"orgId\": \"org-2\"}",
            "exit /b 0", ""));
        h.World.Processes = new RealProcesses();
        foreach (var name in new[] { "SystemRoot", "COMSPEC" })
            if (Guard.OriginalEnv.TryGetValue(name, out var v)) h.World.Env[name] = v;
    }

    private static Dictionary<string, string> Exit(int code, string? key = null)
    {
        var env = new Dictionary<string, string> { ["FAKE_EXIT"] = code.ToString() };
        if (key is not null) env["ANTHROPIC_API_KEY"] = key;
        return env;
    }

    private static void Two(TestHome h)
    {
        FakeClaude(h);
        h.Claude.Managed(1, "a@example.com").Managed(2, "b@example.com", org: "org-2").Live("a@example.com");
    }

    private static void Launch(Case c)
    {
        if (OperatingSystem.IsWindows()) Parity.Same(c);
    }

    [Fact]
    public void RunHelpAndUsageErrors() => Parity.Same(new Case(
        ["run", "--help"], ["run", "-h"], ["run", "--bogus"], ["run", "1", "2"], ["run", "--share-history=x"]));

    [Fact]
    public void DashboardHelpAndUsageErrors() => Parity.Same(new Case(
        ["tui", "--help"], ["watch", "--help"], ["tui", "--bogus"], ["watch", "extra"]));

    [Fact]
    public void RunEveryFlagUnmapped() => Launch(new Case(
        ["run", "--debug", "--require-session", "--no-share-history", "--", "-p"], ["run", "--share-history"])
    {
        Seed = FakeClaude, Env = Exit(0),
    });

    [Fact]
    public void RunWithoutClaudeOnPath() => Parity.Same(new Case(["run"], ["run", "1"], ["run", "--", "-p", "hi"]));

    [Fact]
    public void RunUnmappedLaunchesPlainClaude() => Launch(new Case(
        ["run"],
        ["run", "--no-share", "--", "-p", "hi there", "--name=\"q\"", "--no-share", "--", "x y", "", @"c:\dir\", "d e\\"])
    {
        Seed = FakeClaude, Env = Exit(0, "synthetic-key"),
    });

    [Theory]
    [InlineData(3)]
    [InlineData(255)]
    [InlineData(-1073741819)]
    public void RunMirrorsClaudesExitCode(int code) => Launch(new Case(["run", "--", "--resume", "1"])
    {
        Seed = FakeClaude, Env = Exit(code),
    });

    [Fact]
    public void RunRestoresRemoteControlFromTheDefaultLogin() => Launch(new Case(
        ["run", "--restore-rc", "--", "--resume", "1"], ["run", "--restore-rc", "--", "--rc"], ["run", "--", "--resume", "1"])
    {
        Seed = h =>
        {
            FakeClaude(h);
            h.Write(".claude/projects/some-project/s.jsonl", "{\"type\": \"bridge-session\"}\n");
        },
        Env = Exit(0),
    });

    [Fact]
    public void RunInAFolderWhoseAccountIsGone() => Launch(new Case(["run", "--", "-p"])
    {
        Seed = h =>
        {
            Two(h);
            new MappingStore(h.Store()).Set(h.Cwd, "gone@example.com", "");
        },
        Env = Exit(0),
    });

    [Fact]
    public void RunRefusals() => Launch(new Case(["run", "9"], ["run", "nobody@example.com"], ["run", "1", "--share-history"])
    {
        Seed = Two, Env = Exit(0),
    });

    [Fact]
    public void RunWithoutAccounts() => Launch(new Case(["run", "1"], ["run", "a@example.com"]) { Seed = FakeClaude, Env = Exit(0) });

    [Fact]
    public void RunWithDamagedFiles() => Launch(new Case(["run", "1"], ["run"])
    {
        Seed = h =>
        {
            FakeClaude(h);
            h.Write(h.Store("sequence.json"), "{broken");
            h.Write(h.Store("mappings.json"), "{broken");
        },
        Env = Exit(0),
    });

    [Fact]
    public void MenubarOffMacos()
    {
        if (OperatingSystem.IsWindows())
            Parity.Same(new Case(["menubar"], ["menubar", "--install-service"], ["menubar", "--uninstall-service"],
                ["menubar", "--service-status"], ["menubar", "--install-service", "--service-status"], ["menubar", "--bogus"]));
    }

    // ---- need the switcher's credential, refresh and transfer code, which other builders are porting ----

    private const string Joining = "Needs the switcher's account and credential code: enable when the parts are joined";

    [Fact(Skip = Joining)]
    public void RunAsTheActiveAccount() => Launch(new Case(["run", "1", "--", "-p"], ["run", "1", "--require-session"])
    {
        Seed = Two, Env = Exit(0, "synthetic-key"),
    });

    [Fact(Skip = Joining)]
    public void RunAsAnotherAccountMakesAProfile() => Launch(new Case(["run", "2", "--", "-p"], ["run", "2", "--", "-p"])
    {
        Seed = h =>
        {
            Two(h);
            h.Write(".claude/settings.json", "{\"a\": 1}");
            h.Write(".claude/CLAUDE.md", "notes\n");
            h.Write(".claude.json", PyJson.Dumps(new JsonObject
            {
                ["oauthAccount"] = PyJson.Parse(Made.AccountConfig("a@example.com"))!["oauthAccount"]!.DeepClone(),
                ["mcpServers"] = new JsonObject { ["s"] = new JsonObject { ["command"] = "x" } },
            }));
        },
        Env = Exit(7, "synthetic-key"),
    });

    [Fact(Skip = Joining)]
    public void RunWhenTheTokenServerFails() => Launch(new Case(["run", "2"])
    {
        Seed = Two, Routes = s => s.On(Oauth.TokenUrl, _ => FakeReply.Text("down", 500)), Env = Exit(0),
    });

    [Fact(Skip = Joining)]
    public void RunAnAccountWithoutStoredLogin() => Launch(new Case(["run", "2"])
    {
        Seed = h =>
        {
            Two(h);
            File.Delete(h.Store("credentials", ".creds-2-b@example.com.enc"));
        },
        Env = Exit(0),
    });

    [Fact(Skip = Joining)]
    public void RunAnApiKeyAccount() => Launch(new Case(["add-token", "sk-ant-api03-made-up", "--email", "k@example.com"], ["run", "1"])
    {
        Seed = FakeClaude, Env = Exit(0),
    });
}
