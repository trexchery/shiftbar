// tests/test_cli_dispatch.py: command routing, validation, the JSON and exit-code contract. The switcher and
// the modules are stand-ins (CliRoutes).
using System.Text.Json.Nodes;

namespace Cswap.Tests;

internal sealed class MockSwitcher : ICliSwitcher
{
    public List<string> Calls { get; } = [];
    public Func<JsonObject?> Payload { get; set; } = () => null;
    public Action? OnRefuse { get; set; }
    public bool UnclaimedResult { get; set; } = true;
    public List<(string, string, string)> Aliases { get; set; } = [];
    public bool ForceUsageRefresh { get; set; }
    public string BackupDir => Paths.GetBackupRoot();

    private void Call(string name, params object?[] args) =>
        Calls.Add(name + "(" + string.Join(", ", args.Select(a => a is IEnumerable<string> many ? "[" + string.Join(",", many) + "]" : a?.ToString() ?? "null")) + ")");

    public string? CurrentAccountNumber() => null;
    public JsonObject? ListAccounts(bool showTokenStatus = false, bool jsonOutput = false) { Call("list_accounts", showTokenStatus, jsonOutput); return Payload(); }
    public JsonObject? Status(bool jsonOutput = false) { Call("status", jsonOutput); return Payload(); }
    public JsonObject? Switch(string? strategy = null, bool jsonOutput = false, IReadOnlyList<string>? models = null, string? modelSource = null)
    {
        Call("switch", strategy, jsonOutput, models, modelSource);
        return Payload();
    }
    public JsonObject? SwitchTo(string identifier, bool jsonOutput = false, bool force = false, bool exclusive = false)
    {
        Call("switch_to", identifier, jsonOutput, force, exclusive);
        return Payload();
    }
    public void AddAccount(long? slot = null, bool assumeYes = false, string? alias = null) => Call("add_account", slot, alias);
    public void AddAccountFromToken(string token, string? email = null, long? slot = null, bool assumeYes = false) => Call("add_account_from_token", token, email, slot);
    public void RemoveAccount(string identifier, bool assumeYes = false) => Call("remove_account", identifier);
    public void SetAccountDisabled(string identifier, bool disabled) => Call("set_account_disabled", identifier, disabled);
    public void ListMappings() => Call("list_mappings");
    public void MapDirectory(string path, string identifier) => Call("map_directory", path, identifier);
    public bool UnmapDirectory(string path) { Call("unmap_directory", path); return true; }
    public List<(string Number, string Alias, string Email)> ListAliases() => Aliases;
    public string UnsetAlias(string identifier) { Call("unset_alias", identifier); return "2"; }
    public (string Number, string Alias) SetAlias(string identifier, string alias) { Call("set_alias", identifier, alias); return ("2", "work"); }
    public void RefuseSessionShell() => OnRefuse?.Invoke();
    public (long First, long Second) SwapAccounts(string first, string second) { Call("swap_accounts", first, second); return (1, 2); }
    public (long Source, long Slot, bool Swapped) MoveAccount(string account, string target) { Call("move_account", account, target); return (1, 3, false); }
    public bool Unclaimed(string? purgeId = null) { Call("unclaimed", purgeId); return UnclaimedResult; }
    public void Purge() => Call("purge");
}

public class CliDispatchTests : IDisposable
{
    private readonly TestHome _home = new();
    private readonly MockSwitcher _sw = new();
    private readonly List<bool> _recorded = [];
    private CliRoutes Routes => _home.World.Local<CliRoutes>();

    public CliDispatchTests()
    {
        using var use = Sys.Use(_home.World);
        Routes.Switcher = _ => _sw;
        Routes.SealIdleProfiles = _ => { };
        Routes.SwitchRecorded = (_, run, manual) => { _recorded.Add(manual); return run(); };
    }

    public void Dispose() => _home.Dispose();

    private RunResult Run(params string[] argv)
    {
        // xunit runs the constructor and the test in the same home only if it is installed here.
        using var use = Sys.Use(_home.World);
        return _home.Run(argv);
    }

    private T In<T>(Func<T> action)
    {
        using var use = Sys.Use(_home.World);
        return action();
    }

    [Fact]
    public void Version()
    {
        var run = Run("--version");
        Assert.Equal((0, "cswap " + About.Version), (run.Code, run.Out.Trim()));
    }

    [Fact]
    public void NoCommandIsAUsageErrorWithoutATerminal()
    {
        var run = Run();
        Assert.Equal((2, ""), (run.Code, run.Out));
        Assert.Contains("no command given", run.Err);
    }

    [Fact]
    public void BareCommandOnATerminalOpensTheTui()
    {
        var calls = new List<string>();
        Routes.Tui = (_, start) => { calls.Add(start); return 4; };
        _home.World.StdinTty = _home.World.StdoutTty = true;
        Assert.Equal(4, Run().Code);
        Assert.Equal(4, Run("watch").Code);
        Assert.Equal(["dashboard", "watch"], calls);
    }

    [Theory]
    [InlineData("codex", "codex")]
    [InlineData("grok", "grok")]
    [InlineData("agy", "antigravity")]
    public void ProviderSubtreesDispatchBeforeAnythingElse(string word, string module)
    {
        var seen = new List<string>();
        Routes.ProviderMain = (m, rest) => { seen.Add(m.Name + " " + string.Join(" ", rest)); return 7; };
        Routes.SetupTheme = _ => Assert.Fail("theme probe before a provider");
        Assert.Equal(7, Run(word, "list", "--json").Code);
        Assert.Equal([module + " list --json"], seen);
    }

    [Theory]
    [InlineData("handoff")]
    [InlineData("transplant")]
    [InlineData("stats-sync")]
    [InlineData("check")]
    [InlineData("machines")]
    public void ModuleCommandsExitWithTheirCode(string word)
    {
        var seen = new List<string>();
        Func<IReadOnlyList<string>, int> fake = rest => { seen.Add(string.Join(" ", rest)); return 3; };
        Routes.Handoff = Routes.Transplant = Routes.StatsSync = Routes.Check = Routes.Machines = fake;
        Assert.Equal(3, Run(word, "--json").Code);
        Assert.Equal(["--json"], seen);
    }

    [Fact]
    public void RunPassesEverythingAfterTheSeparatorUntouched()
    {
        var seen = new List<string>();
        Routes.RunCommand = (rest, _) => seen.AddRange(rest);
        Run("run", "2", "--restore-rc", "--", "--resume", "-x", "it's");
        Assert.Equal(["2", "--restore-rc", "--", "--resume", "-x", "it's"], seen);
    }

    [Fact]
    public void AutoExitCodeIsTheEngines()
    {
        var seen = new List<string>();
        Routes.RunAuto = rest => { seen.AddRange(rest); return 3; };
        Assert.Equal(3, Run("auto", "--once", "--json").Code);
        Assert.Equal(["--once", "--json"], seen);
    }

    [Fact]
    public void HelpListsTheSurface()
    {
        var run = Run("help");
        Assert.Equal(0, run.Code);
        Assert.Contains("Multi-Account Switcher for Claude Code", run.Out);
        Assert.Contains("ls=list  rm=remove  update=upgrade", run.Out);
        foreach (var word in new[] { "list", "switch", "run", "auto", "config", "import-usage", "stats-sync", "menubar", "purge" })
            Assert.Contains("  " + word, run.Out);
    }

    [Fact]
    public void RootIsRefusedExceptForUpgrade()
    {
        _home.World.EUid = () => 0;
        Routes.RunUpgrade = () => 0;
        var run = Run("list");
        Assert.Equal(1, run.Code);
        Assert.Contains("Do not run this script as root", run.Err);
        Assert.Equal(0, Run("upgrade").Code);
    }

    [Theory]
    [InlineData("list --json --refresh", "list_accounts(False, True)")]
    [InlineData("ls --token-status", "list_accounts(True, False)")]
    [InlineData("status --json", "status(True)")]
    [InlineData("add --slot 3 --alias work", "add_account(3, work)")]
    [InlineData("add-token - --email a@example.com", "add_account_from_token(-, a@example.com, null)")]
    [InlineData("remove 2", "remove_account(2)")]
    [InlineData("rm work", "remove_account(work)")]
    [InlineData("disable 2", "set_account_disabled(2, True)")]
    [InlineData("enable 2", "set_account_disabled(2, False)")]
    [InlineData("swap 1 2", "swap_accounts(1, 2)")]
    [InlineData("move 1 3", "move_account(1, 3)")]
    [InlineData("purge", "purge()")]
    public void Verbs(string command, string call)
    {
        var run = Run(command.Split(' '));
        Assert.Equal((0, ""), (run.Code, run.Err));
        Assert.Equal([call], _sw.Calls);
    }

    [Fact]
    public void ListSetsTheRefreshFlag()
    {
        Run("list", "--refresh");
        Assert.True(_sw.ForceUsageRefresh);
    }

    [Fact]
    public void TransferCommands()
    {
        var calls = new List<string>();
        Routes.ExportAccounts = (_, path, account, full) => calls.Add($"export {path} {account} {full}");
        Routes.ImportAccounts = (_, path, force) => calls.Add($"import {path} {force}");
        Routes.ImportUsage = (_, path, hold) => calls.Add($"usage {path} {hold?.ToString() ?? "none"}");
        Run("export", "out.json", "--account", "1", "--full");
        Run("import", "in.json", "--force");
        Run("import-usage", "-", "--hold", "30");
        Run("import-usage", "-");
        Assert.Equal(["export out.json 1 True", "import in.json True", "usage - 30", "usage - none"], calls);
    }

    [Fact]
    public void UpdateAliasRoutesToUpgrade()
    {
        Routes.RunUpgrade = () => { Sys.Print("Shiftbar 1 is up to date."); return 0; };
        Assert.Contains("up to date", Run("update").Out);
    }

    [Fact]
    public void UnclaimedUnknownIdExits1()
    {
        _sw.UnclaimedResult = false;
        Assert.Equal(1, Run("unclaimed", "--purge", "nope").Code);
        Assert.Equal(["unclaimed(nope)"], _sw.Calls);
    }

    [Fact]
    public void EnrollPrintsTheEmailAndRefusesInASessionShell()
    {
        Routes.Enroll = (_, _) => "a@example.com";
        Assert.Equal("Enrolled a@example.com", Run("enroll", "somewhere").Out.Trim());
        _sw.OnRefuse = () => throw new SwitchError("inside a session");
        var run = Run("enroll", "somewhere");
        Assert.Equal(1, run.Code);
        Assert.Contains("inside a session", run.Err);
    }

    [Fact]
    public void MapListsWithNoAccountAndMapsTheCurrentFolderByDefault()
    {
        var x = Path.Combine(_home.Cwd, "x");
        Run("map");
        Run("map", "2");
        Run("map", "work", x);
        Run("unmap", x);
        var (cwd, sub) = In(() => (MappingStore.NormalizePath(_home.Cwd), MappingStore.NormalizePath(x)));
        Assert.Equal(["list_mappings()", $"map_directory({cwd}, 2)", $"map_directory({sub}, work)", $"unmap_directory({sub})"], _sw.Calls);
    }

    [Fact]
    public void AliasRoundTripLines()
    {
        Assert.Equal("No aliases set", Run("alias").Out.Trim());
        _sw.Aliases = [("2", "work", "b@example.com")];
        Assert.Equal("Aliases:\n  2: work (b@example.com)\n", Run("alias").Out);
        Assert.Equal("Set alias 'work' for Account 2", Run("alias", "2", "Work").Out.Trim());
        Assert.Equal("Removed alias for Account 2", Run("alias", "2", "--unset").Out.Trim());
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("list --json --token-status")]
    [InlineData("list --strategy best")]
    [InlineData("status --token-status")]
    [InlineData("switch --model opus")]
    [InlineData("switch 2 --strategy best")]
    [InlineData("switch --auto")]
    [InlineData("switch --force")]
    [InlineData("add --email a@example.com")]
    [InlineData("add-token --alias x")]
    [InlineData("export p --force")]
    [InlineData("import p --full")]
    [InlineData("import-usage p --hold -1")]
    [InlineData("import-usage p --hold nan")]
    [InlineData("import-usage p --hold x")]
    [InlineData("alias --unset")]
    [InlineData("alias 2")]
    [InlineData("alias 2 x --unset")]
    [InlineData("list --install-service")]
    [InlineData("menubar --install-service --service-status")]
    [InlineData("config set ui.theme dark --json")]
    [InlineData("config get")]
    [InlineData("config frobnicate")]
    [InlineData("swap 1")]
    public void UsageErrorsExit2(string command)
    {
        var run = Run(command.Split(' '));
        Assert.Equal((2, ""), (run.Code, run.Out));
        Assert.Contains("error:", run.Err);
    }

    [Fact]
    public void SwitchRotationIsManualAndRecorded()
    {
        Assert.Equal(0, Run("switch").Code);
        Assert.Equal(["switch(null, False, [], null)"], _sw.Calls);
        Assert.Equal([true], _recorded);
    }

    [Fact]
    public void SwitchTargetPrintsThePayloadIndented()
    {
        _sw.Payload = () => new JsonObject { ["schemaVersion"] = 1, ["reason"] = "switched" };
        var run = Run("switch", "2", "--json", "--exclusive");
        Assert.Equal((0, "{\n  \"schemaVersion\": 1,\n  \"reason\": \"switched\"\n}\n"), (run.Code, run.Out));
        Assert.Equal(["switch_to(2, True, False, True)"], _sw.Calls);
    }

    [Fact]
    public void SwitchAutoIsNotAManualChoice()
    {
        Run("switch", "work", "--auto");
        Assert.Equal([false], _recorded);
    }

    [Fact]
    public void SwitchBestReportsTheModelsItCounted()
    {
        _sw.Payload = () => new JsonObject { ["schemaVersion"] = 1 };
        var document = Run("switch", "--strategy", "best", "--model", "Opus, Sonnet", "--json").Json;
        Assert.Equal("[\"Opus\", \"Sonnet\"]", PyJson.Dumps(document["models"]));
        Assert.Equal("cli", document["modelSource"].Str());
        Assert.Equal(["switch(best, True, [Opus,Sonnet], --model)"], _sw.Calls);
    }

    [Fact]
    public void SwitchBestFallsBackToTheSavedModelSetting()
    {
        In(() => Settings.SetSetting(Paths.GetBackupRoot(), "autoswitch.model", "all"));
        _sw.Payload = () => new JsonObject { ["schemaVersion"] = 1 };
        var document = Run("switch", "--strategy", "best", "--json").Json;
        Assert.Equal("[\"all\"]", PyJson.Dumps(document["models"]));
        Assert.Equal("autoswitch.model", document["modelSource"].Str());
        Assert.False(Run("switch", "--json").Json.ContainsKey("models"));
    }

    [Fact]
    public void JsonErrorGoesToStdoutAsTheEnvelope()
    {
        _sw.Payload = () => throw new ClaudeSwitchError("boom");
        var run = Run("status", "--json");
        Assert.Equal((1, ""), (run.Code, run.Err));
        Assert.Equal("{\"schemaVersion\": 1, \"error\": {\"type\": \"ClaudeSwitchError\", \"message\": \"boom\"}}", PyJson.Dumps(run.Json));
    }

    [Fact]
    public void HumanErrorIsOneStderrLine()
    {
        _sw.Payload = () => throw new ClaudeSwitchError("boom");
        var run = Run("status");
        Assert.Equal((1, "", "Error: boom\n"), (run.Code, run.Out, run.Err));
    }

    [Theory]
    [InlineData("status", "out", "Operation cancelled")]
    [InlineData("status --json", "err", "Operation cancelled")]
    [InlineData("upgrade", "out", "Upgrade cancelled")]
    public void CtrlC(string command, string stream, string text)
    {
        _sw.Payload = () => throw new KeyboardInterrupt();
        Routes.RunUpgrade = () => throw new KeyboardInterrupt();
        var run = Run(command.Split(' '));
        Assert.Equal(130, run.Code);
        Assert.Contains(text, stream == "out" ? run.Out : run.Err);
    }

    [Fact]
    public void ProgramNameComesFromArgv0()
    {
        foreach (var (typed, expected) in new[]
                 {
                     (Path.Combine("x", "claude-swap.exe"), "claude-swap"), ("/u/bin/cswap", "cswap"), ("__main__.py", "cswap"),
                     ("python", "cswap"), ("", "cswap"), (Path.Combine("x", "cswap.dll"), "cswap"),
                 })
        {
            _home.World.Argv0 = typed;
            Assert.Equal(expected, In(Cli.Prog));
        }
    }

    [Fact]
    public void MenubarIsMacOnly()
    {
        _home.World.Platform = Platform.Windows;
        var run = Run("menubar", "--service-status");
        Assert.Equal(1, run.Code);
        Assert.Contains("only available on macOS", run.Err);
    }

    [Fact]
    public void MenubarServiceFlagsOnMacOs()
    {
        _home.World.Platform = Platform.MacOS;
        var started = 0;
        Routes.MenubarStart = () => started++;
        Routes.InstallService = () => new LaunchInstall("L", "/p.plist", [], "/o", "/e");
        Routes.UninstallService = () => new LaunchRemoval("L", false, false);
        Routes.ServiceStatus = () => new LaunchStatus("L", true, true, "running", 12, "/p.plist");
        Assert.StartsWith("Menu bar service installed (L).\n  plist: /p.plist\n  logs:  /e\n", Run("menubar", "--install-service").Out);
        Assert.Equal("Menu bar service was not installed.", Run("menubar", "--uninstall-service").Out.Trim());
        Assert.StartsWith("Menu bar service: running (pid 12)\n  plist: /p.plist\n", Run("menubar", "--service-status").Out);
        Run("menubar");
        Assert.Equal(1, started);
    }

    [Fact]
    public void AnUnexpectedFailureIsOneLineAndExit1()
    {
        _sw.Payload = () => throw new IOException("disk gone");
        var run = Run("status");
        Assert.Equal((1, "OSError: disk gone\n"), (run.Code, run.Err));
    }
}
