using Shiftbar.Mac;
using Xunit;

namespace Shiftbar.Mac.Tests;

/// The login item, the older name's carry-over, the Terminal scripts, the shell's PATH and the calls to the engine.
public class SystemTests
{
    static LaunchAgent Agent(Temp t, string program, List<string>? ran = null) =>
        new(t.Path, program, 501, (file, args) => { ran?.Add($"{file} {string.Join(' ', args)}"); return 0; });

    [Fact]
    public void TheLoginItemNamesTheProgramAsItIs()
    {
        var text = LaunchAgent.Plist("/opt/a&b/<bin>/Shiftbar", "/Users/me");
        using var t = new Temp();
        Assert.Equal(["/opt/a&b/<bin>/Shiftbar", "menubar"], LaunchAgent.Starts(t.Put("item.plist", text))!);
        Assert.Contains("<key>Label</key><string>com.shiftbar.app</string>", text);
        Assert.Contains("<key>SuccessfulExit</key><false/>", text);
        Assert.Contains("<string>/opt/a&amp;b/&lt;bin&gt;:/Users/me/.local/bin:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin</string>", text);
        System.Xml.Linq.XDocument.Parse(text.Replace("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">", ""));
    }

    /// A sign-in that was killed leaves a live login in its folder; one that may still run is left alone.
    [Fact]
    public void WhatAKilledSignInLeftIsTakenAway()
    {
        using var t = new Temp();
        var old = Path.GetDirectoryName(t.Put(Path.Combine("enroll", "old", "auth.json"), "{}"))!;
        var now = Path.GetDirectoryName(t.Put(Path.Combine("enroll", "now", "auth.json"), "{}"))!;
        Directory.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        List<string> forgotten = [];
        SignIn.Sweep(Path.Combine(t.Path, "enroll"), forgotten.Add);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(now));
        Assert.EndsWith("old", Assert.Single(forgotten));
        SignIn.Sweep(Path.Combine(t.Path, "none"), forgotten.Add);
    }

    [Fact]
    public void StartAtLoginIsWrittenAndTakenAwayWithoutEndingThisProcess()
    {
        using var t = new Temp();
        List<string> ran = [];
        var agent = Agent(t, "/Applications/Shiftbar.app/Contents/MacOS/Shiftbar", ran);
        agent.Set(true);
        Assert.True(agent.On);
        agent.Set(false);
        agent.Set(false); // it is off already
        Assert.False(agent.On);
        Assert.Equal(["/bin/launchctl enable gui/501/com.shiftbar.app", "/bin/launchctl disable gui/501/com.shiftbar.app", "/bin/launchctl disable gui/501/com.shiftbar.app"], ran);
    }

    /// An update from the Python app: its entry, as plistlib wrote it, comes to name the new program; one that is off stays off.
    [Fact]
    public void TheOlderAppsLoginItemComesToNameTheNewProgram()
    {
        using var t = new Temp();
        var program = "/Users/me/Applications/Shiftbar.app/Contents/MacOS/Shiftbar";
        var agent = Agent(t, program);
        agent.Follow();
        Assert.False(agent.On);
        var item = t.Put(Path.Combine("Library", "LaunchAgents", "com.shiftbar.app.plist"),
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n<dict>\n\t<key>Label</key>\n\t<string>com.shiftbar.app</string>\n\t<key>ProgramArguments</key>\n\t<array>\n\t\t<string>/old/Shiftbar.app/Contents/MacOS/python</string>\n\t\t<string>menubar</string>\n\t</array>\n</dict>\n</plist>\n");
        foreach (var passing in new[] { "/Volumes/Shiftbar/Shiftbar.app/Contents/MacOS/Shiftbar", "/private/var/folders/x/AppTranslocation/y/Shiftbar.app/Contents/MacOS/Shiftbar", "/Users/me/code/shiftbar/dock/Shiftbar.Mac/bin/Shiftbar" })
            Agent(t, passing).Follow();
        Assert.Contains("/old/", File.ReadAllText(item));
        agent.Follow();
        Assert.Equal([program, "menubar"], LaunchAgent.Starts(item)!);
        var written = File.GetLastWriteTimeUtc(item);
        agent.Follow();
        Assert.Equal(written, File.GetLastWriteTimeUtc(item));
        File.WriteAllText(item, "bplist00 not ours to read");
        agent.Follow();
        Assert.Equal("bplist00 not ours to read", File.ReadAllText(item));
    }

    static string OldInstall(Temp t, string? agent = "com.patch-goblins.menubar")
    {
        var old = t["Library", "Application Support", "patch-goblins"];
        t.Put(Path.Combine(old, "settings.json"), """{"AutoPrime": true}""");
        t.Put(Path.Combine(old, "auto-prime", "ledger.json"), "{}");
        if (agent != null) t.Put(Path.Combine("Library", "LaunchAgents", agent + ".plist"), "old");
        return old;
    }

    [Fact]
    public void PatchGoblinsDataAndLoginItemMoveOver()
    {
        using var t = new Temp();
        var old = OldInstall(t);
        var scripts = t.Put(Path.Combine("Library", "Application Support", "Patch Goblins", "terminal", "session-1.command"), "#!/bin/bash");
        var login = Agent(t, "/a/Shiftbar");
        Migration.FromPatchGoblins(t.Path, _ => false, login);
        var now = t["Library", "Application Support", "shiftbar"];
        Assert.False(Directory.Exists(old));
        Assert.False(File.Exists(scripts));
        Assert.Equal("""{"AutoPrime": true}""", File.ReadAllText(Path.Combine(now, "settings.json")));
        Assert.True(File.Exists(Path.Combine(now, "auto-prime", "ledger.json")));
        Assert.False(File.Exists(t["Library", "LaunchAgents", "com.patch-goblins.menubar.plist"]));
        Assert.True(login.On);
        Migration.FromPatchGoblins(t.Path, _ => throw new InvalidOperationException("nothing left to carry over"), login);
    }

    [Fact]
    public void WhatShiftbarHasWinsAndStartAtLoginStaysOff()
    {
        using var t = new Temp();
        var old = OldInstall(t, null);
        var mine = t.Put(Path.Combine("Library", "Application Support", "shiftbar", "settings.json"), "{}");
        var login = Agent(t, "/a/Shiftbar");
        Migration.FromPatchGoblins(t.Path, _ => false, login);
        Assert.Equal("{}", File.ReadAllText(mine));
        Assert.True(File.Exists(t["Library", "Application Support", "shiftbar", "auto-prime", "ledger.json"]));
        Assert.True(File.Exists(Path.Combine(old, "settings.json"))); // the clash stays behind, untouched
        Assert.False(login.On);
    }

    [Fact]
    public void TheRetiredAgentsStayWhereGitKnowsThem()
    {
        using var t = new Temp();
        var old = OldInstall(t, null);
        Directory.CreateDirectory(Path.Combine(old, "agents", "repo-1"));
        Migration.FromPatchGoblins(t.Path, _ => false, Agent(t, "/a"));
        Assert.True(Directory.Exists(Path.Combine(old, "agents", "repo-1")));
        Assert.False(Directory.Exists(t["Library", "Application Support", "shiftbar", "agents"]));
        Migration.FromPatchGoblins(t.Path, _ => throw new InvalidOperationException("only the agents are left"), Agent(t, "/a"));
    }

    [Fact]
    public void NothingIsCarriedOverWhilePatchGoblinsRuns()
    {
        using var t = new Temp();
        var old = OldInstall(t, "com.patchgoblins.app");
        var said = Assert.Throws<EngineException>(() => Migration.FromPatchGoblins(t.Path, path => path == old, Agent(t, "/a")));
        Assert.Contains("still running", said.Message);
        Assert.True(File.Exists(Path.Combine(old, "settings.json")));
        Assert.False(Directory.Exists(t["Library", "Application Support", "shiftbar"]));
    }

    [Fact]
    public void ALockAnotherHoldsIsSeen()
    {
        using var t = new Temp();
        Assert.False(Migration.Held(t["backend.lock"]));
        using (var one = Instance.Take(t.Path)) Assert.NotNull(one);
        using var first = Instance.Take(t.Path);
        Assert.NotNull(first);
        Assert.Null(Instance.Take(t.Path));
        Assert.True(Migration.Held(t["app.lock"]));
        Assert.NotEqual(Instance.Name("show", t.Path), Instance.Name("show", t["other"]));
    }

    /// The settings file, the folder pins and the accounts stay where the Python app had them: the new app reads them there.
    [Fact]
    public void AnUpdateFindsTheSettingsAndTheFolderPinsWhereTheyWere()
    {
        using var t = new Temp();
        var settings = DockSettings.Load(t.Put("settings.json", """{"AutoSwitch":true,"AutoPrime":true,"ShowAgents":false,"Browser":"edge","TerminalFolder":"/Users/me/code","SetUp":true,"Arrangement":{}}"""));
        Assert.Equal((true, true, false, "edge", "/Users/me/code", true), (settings.AutoSwitch, settings.AutoPrime, settings.ShowAgents, settings.Browser, settings.TerminalFolder, settings.SetUp));
        var folder = t["project"];
        var maps = t.Put("mappings.json", "{\"mappings\":{\"" + folder.Replace("\\", "\\\\") + "\":{\"email\":\"a@x.com\",\"organizationUuid\":\"\"}}}");
        Assert.Equal("a@x.com", ProjectMap.AccountFor(Path.Combine(folder, "deep"), [new(1, "a@x.com", true, "ok", null)], ProjectMap.Load(maps))?.Email);
    }

    [Fact]
    public void ATerminalScriptQuotesPathsAndDeletesItself()
    {
        var text = TerminalScript.Text(["/app/My Apps/Shiftbar", "--engine", "run", "2"], "/a folder's $dir", [("PATH", "/x:/y")]);
        Assert.Equal("#!/bin/bash\nset -e\nrm -- \"$0\"\ncd -- '/a folder'\"'\"'s $dir'\nexport PATH=/x:/y\nexec '/app/My Apps/Shiftbar' --engine run 2\n", text);
        Assert.Equal("''", TerminalScript.Quote(""));
        using var t = new Temp();
        var file = TerminalScript.Write(t.Path, text);
        Assert.Equal((t["terminal"], ".command", text), (Path.GetDirectoryName(file), Path.GetExtension(file), File.ReadAllText(file)));
    }

    [Fact]
    public void TheShellsPathIsReadFromAmongWhatItsStartUpFilesPrint()
    {
        Assert.Equal("/Users/a/.nvm/bin:/usr/bin", ShellPath.Read("welcome\n<<not it\n<</Users/a/.nvm/bin:/usr/bin>>\nbye"));
        Assert.Equal("/Users/a/.bun/bin:/usr/bin", ShellPath.Read("<</Users/a/.bun/bin /usr/bin>>")); // fish
        Assert.Equal("", ShellPath.Read("nothing"));
        Assert.Equal("/h/.local/bin:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/n", ShellPath.Join("/h", "/usr/bin:/opt/homebrew/bin", "/n:relative:/usr/bin"));
    }

    static EngineCli Cli(int code, string stdout, string stderr = "", List<(string[], string?)>? asked = null) =>
        new((args, input, _) => { asked?.Add((args, input)); return Task.FromResult(new EngineResult(code, stdout, stderr)); });

    [Fact]
    public async Task TheEnginesOwnWordsAreTold()
    {
        Assert.Equal("No such account.", (await Assert.ThrowsAsync<EngineException>(() => Cli(1, """{"error":{"type":"SwitchError","message":"No such account."}}""").Ask(["list"]))).Message);
        Assert.Equal("Claude Code is not signed in.", (await Assert.ThrowsAsync<EngineException>(() => Cli(1, "", "warming\nError: Claude Code is not signed in.\n").Call(["loud"]))).Message);
        Assert.Equal("That did not work.", (await Assert.ThrowsAsync<EngineException>(() => Cli(1, "").Call(["x"]))).Message);
        Assert.Equal("The engine gave no answer.", (await Assert.ThrowsAsync<EngineException>(() => Cli(0, "nothing").Ask(["x"]))).Message);
        List<(string[] Args, string?)> asked = [];
        Assert.True((await Cli(0, """{"switched":true}""", asked: asked!).Ask(["switch", "2"])).GetProperty("switched").GetBoolean());
        Assert.Equal(["switch", "2", "--json"], asked[0].Args);
    }

    [Fact]
    public void ASignInHasItsOwnProfileAndNoKeyThatOutranksIt()
    {
        var env = new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = "SYNTHETIC-api-key", ["CLAUDE_CODE_OAUTH_TOKEN"] = "SYNTHETIC-token", ["PATH"] = "/x" };
        using var t = new Temp();
        var profile = SignIn.Isolate(t.Path, env);
        Assert.Equal(["CLAUDE_CONFIG_DIR", "CLAUDE_SECURESTORAGE_CONFIG_DIR", "PATH"], env.Keys.Order(StringComparer.Ordinal));
        Assert.All(new[] { env["CLAUDE_CONFIG_DIR"], env["CLAUDE_SECURESTORAGE_CONFIG_DIR"] }, v => Assert.Equal(profile, v));
        // The same name the Python app gave: sha256 of the folder's path.
        Assert.Equal("Claude Code-credentials-9a3e1d5b".Length, SignIn.KeychainService("/tmp/x").Length);
        Assert.Equal("Claude Code-credentials-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("/tmp/x"u8)).ToLowerInvariant()[..8], SignIn.KeychainService("/tmp/x"));
    }

    [Theory]
    [InlineData(1, 2, true)] // the login moved to the new account: switched back
    [InlineData(1, 1, false)]
    public async Task AnotherClisSignInKeepsTheLoginThatWasHereAndTheOneInUse(int before, int after, bool back)
    {
        List<string> asked = [];
        var now = before;
        var lists = 0;
        var engine = new EngineCli((args, _, _) =>
        {
            asked.Add(string.Join(' ', args));
            var accounts = args[1] == "list" && lists++ > 0 ? $$"""[{"number":{{before}},"email":"a@x","active":true,"usageStatus":"ok"}]""" : "[]";
            return Task.FromResult(new EngineResult(0, args[1] == "list" ? $$"""{"schemaVersion":1,"activeAccountNumber":{{now}},"accounts":{{accounts}}}""" : "{}", ""));
        });
        Assert.Equal("new", await SignIn.ProviderAsync(engine, "codex", _ => { asked.Add("login"); now = after; return Task.FromResult("new"); }));
        Assert.Equal(["codex list --json", "codex add-current --json", "codex list --json", "login", "codex list --json", .. back ? new[] { $"codex switch {before} --json" } : []], asked);
    }

    [Fact]
    public async Task ASignInThatDidNotFinishAddsNothingAndAnUnknownCliIsRefused()
    {
        List<(string[], string?)> asked = [];
        var engine = Cli(0, """{"schemaVersion":1,"accounts":[]}""", asked: asked);
        await Assert.ThrowsAsync<EngineException>(() => SignIn.ProviderAsync(engine, "codex", _ => throw new EngineException("Login was not completed.")));
        Assert.DoesNotContain(asked, a => a.Item1.Contains("enroll"));
        Assert.Equal("Unknown CLI: nope", (await Assert.ThrowsAsync<EngineException>(() => SignIn.ProviderAsync(engine, "nope", Task.FromResult))).Message);
    }

    [Fact]
    public void TheTestsWriteOnlyToTheirOwnFolders()
    {
        Assert.StartsWith(Isolation.Root, DockSettings.Dir);
        Assert.StartsWith(Isolation.Root, StoreSecurity.UserProfile);
        Program.Log("made-up");
        Assert.Contains("made-up", File.ReadAllText(Path.Combine(DockSettings.Dir, "shiftbar.log")));
    }

    [Fact]
    public async Task AStoppedBackendAnswersNothingAndSaysSo()
    {
        var link = new BackendLink(_ => { }, act => act());
        await Assert.ThrowsAsync<InvalidOperationException>(() => link.Status());
        link.Stop();
    }
}
