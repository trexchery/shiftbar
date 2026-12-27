// tests/test_ui_launch_agent.py: the pure helpers and the launchctl-backed functions with a fake launchctl.
namespace Cswap.Tests;

public class LaunchAgentTests
{
    [Fact]
    public void PathsAndTargets()
    {
        using var home = new TestHome();
        var root = home.In("h");
        Assert.Equal(Path.Combine(root, "Library", "LaunchAgents", "x.y.plist"), LaunchAgent.PlistPath("x.y", root));
        Assert.Equal((Path.Combine(root, "Library", "Logs", "x.y.log"), Path.Combine(root, "Library", "Logs", "x.y.err")),
            LaunchAgent.LogPaths("x.y", root));
        Assert.Equal("gui/501/x.y", LaunchAgent.ServiceTarget("x.y", 501));
        Assert.Equal("gui/501", LaunchAgent.DomainTarget(501));
        Assert.StartsWith(home.Home, LaunchAgent.PlistPath());
    }

    /// <summary>The same bytes as plistlib writes, for names that need escaping too.</summary>
    [Theory]
    [InlineData("/opt/a&b/<bin>/cswap", "/Users/me")]
    [InlineData("cswap", "/Users/me")]
    [InlineData("/usr/local/bin/cswap", "/Users/jos\u00e9 \"q\"")]
    public void ThePlistIsPythonsByteForByte(string program, string user)
    {
        using var home = new TestHome();
        var said = Recorded.Said($"{nameof(ThePlistIsPythonsByteForByte)} {program} {user}", () =>
        {
            var python = Python.Run(["-c", """
            import base64, sys
            from claude_swap import launch_agent as la
            sys.stdout.write(base64.b64encode(la.build_plist([sys.argv[1], "--x"], "com.test.app", sys.argv[2])).decode())
            """, program, user], TestHome.Environment(home.Root, home.Home), home.Cwd);
            Assert.True(python.Code == 0, python.Err);
            return python.Out;
        });
        Assert.Equal(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(said)),
            System.Text.Encoding.UTF8.GetString(LaunchAgent.BuildPlist([program, "--x"], "com.test.app", user)));
    }

    [Fact]
    public void ResolveProgramPrefersTheCswapScriptThenPathThenItself()
    {
        using var home = new TestHome();
        var script = home.In("cswap");
        File.WriteAllText(script, "");
        home.World.Argv0 = script;
        Assert.Equal([script], LaunchAgent.ResolveProgram());
        home.World.Argv0 = home.In("other");
        home.Processes.Found["cswap"] = script;
        Assert.Equal([script], LaunchAgent.ResolveProgram());
        home.Processes.Found.Clear();
        home.World.Local<LaunchHost>().ProcessPath = () => "/Applications/Shiftbar.app/Contents/MacOS/cswap";
        Assert.Equal(["/Applications/Shiftbar.app/Contents/MacOS/cswap"], LaunchAgent.ResolveProgram());
        home.World.Argv0 = home.In("cswap.dll");
        home.World.Local<LaunchHost>().ProcessPath = () => "/usr/local/share/dotnet/dotnet";
        Assert.Equal(["/usr/local/share/dotnet/dotnet", home.In("cswap.dll")], LaunchAgent.ResolveProgram());
    }

    [Fact]
    public void StatefulFunctionsRefuseOffMacos()
    {
        using var home = new TestHome(Platform.Windows);
        foreach (var call in new Action[] { () => LaunchAgent.IsLoaded(), () => LaunchAgent.Status(), () => LaunchAgent.Install(),
                     () => LaunchAgent.Uninstall() })
            Assert.Contains("only available on macOS", Assert.Throws<ClaudeSwitchError>(call).Message);
    }

    /// <summary>Answers `print` from a loaded flag; bootstrap/bootout flip it.</summary>
    private sealed class FakeLaunchctl
    {
        public bool Loaded;
        public string PrintOut = "";
        public int BootstrapCode, UnloadAfter;
        public List<List<string>> Calls { get; } = [];
        private int _printsSinceBootout;

        public ProcessOutcome Run(ProcessSpec spec)
        {
            var verb = spec.Args[0];
            Calls.Add([.. spec.Args]);
            var (code, text, error) = (0, "", "");
            if (verb == "print")
            {
                if (Calls.Any(c => c[0] == "bootout") && ++_printsSinceBootout > UnloadAfter) Loaded = false;
                (code, text) = Loaded ? (0, PrintOut) : (113, "");
            }
            else if (verb == "bootstrap")
            {
                (code, error) = (BootstrapCode, BootstrapCode != 0 ? "Bootstrap failed: 5" : "");
                Loaded = BootstrapCode == 0;
            }
            return new ProcessOutcome(code, text, error);
        }
    }

    private static (TestHome, FakeLaunchctl) Mac(bool loaded = false)
    {
        var home = new TestHome(Platform.MacOS);
        var fake = new FakeLaunchctl { Loaded = loaded };
        home.Processes.Found["launchctl"] = "/bin/launchctl";
        home.Processes.Answer = fake.Run;
        home.World.EUid = () => 501;
        return (home, fake);
    }

    [Fact]
    public void InstallWritesThePlistAndBootsOutALoadedJobFirst()
    {
        var (home, fake) = Mac(loaded: true);
        using var _ = home;
        fake.UnloadAfter = 1;
        var info = LaunchAgent.Install("com.t.app", home.In("h"), ["/bin/cswap"]);
        Assert.True(File.Exists(info.Plist));
        Assert.Equal(["/bin/cswap", "menubar"], info.Program);
        Assert.True(Directory.Exists(Path.GetDirectoryName(info.StdoutLog)));
        var verbs = fake.Calls.Select(c => c[0]).ToList();
        Assert.True(verbs.IndexOf("bootout") < verbs.IndexOf("bootstrap"));
        Assert.Equal(["bootstrap", "gui/501", info.Plist], fake.Calls[^1]);
    }

    [Fact]
    public void InstallReportsABootstrapFailureWithItsDetail()
    {
        var (home, fake) = Mac();
        using var _ = home;
        fake.BootstrapCode = 5;
        var error = Assert.Throws<ClaudeSwitchError>(() => LaunchAgent.Install("com.t.app", home.In("h"), ["/bin/cswap"]));
        Assert.Contains("bootstrap failed (exit 5): Bootstrap failed: 5", error.Message);
    }

    [Fact]
    public void UninstallHandlesEveryPartialState()
    {
        var (home, fake) = Mac(loaded: true);
        using var _ = home;
        var plist = LaunchAgent.PlistPath("com.t.app", home.In("h"));
        home.Write(plist, "x");
        Assert.Equal(new LaunchRemoval("com.t.app", true, true), LaunchAgent.Uninstall("com.t.app", home.In("h")));
        Assert.False(File.Exists(plist));
        fake.Loaded = false;
        Assert.Equal(new LaunchRemoval("com.t.app", false, false), LaunchAgent.Uninstall("com.t.app", home.In("h")));
    }

    [Fact]
    public void StatusReadsOnlyTheTopLevelStateAndPid()
    {
        var (home, fake) = Mac(loaded: true);
        using var _ = home;
        fake.PrintOut = "gui/501/com.t.app = {\n\tstate = running\n\tpid = 4242\n\tinner = {\n\t\tstate = waiting\n\t\tpid = 7\n\t}\n}\n";
        var info = LaunchAgent.Status("com.t.app", home: home.In("h"));
        Assert.Equal((true, false, "running", 4242L), (info.Loaded, info.Installed, info.State, info.Pid));
        fake.Loaded = false;
        info = LaunchAgent.Status("com.t.app", home: home.In("h"));
        Assert.Equal((false, (string?)null, (long?)null), (info.Loaded, info.State, info.Pid));
        home.Processes.Found.Clear();
        Assert.Contains("launchctl not found", Assert.Throws<ClaudeSwitchError>(() => LaunchAgent.Status()).Message);
    }

    [Fact]
    public void TheMenuBarStartsThePythonAppInThisProcess()
    {
        var (home, _) = Mac();
        using var __ = home;
        var started = new List<string>();
        home.World.Local<SessionHost>().Exec = (program, argv, _) => started.AddRange([program, .. argv]);
        home.World.Local<LaunchHost>().ProcessPath = () => home.In("app", "Contents", "Resources", "engine", "cswap");
        Assert.Contains("not found", Assert.Throws<ClaudeSwitchError>(LaunchAgent.StartMenubar).Message);
        home.Processes.Found["shiftbar"] = "/usr/local/bin/shiftbar";
        LaunchAgent.StartMenubar();
        Assert.Equal(["/usr/local/bin/shiftbar", "/usr/local/bin/shiftbar", "menubar"], started);
        var bundled = home.In("app", "Contents", "MacOS", "Shiftbar");
        home.Write(bundled, "");
        Directory.CreateDirectory(home.In("app", "Contents", "Resources", "engine"));
        started.Clear();
        LaunchAgent.StartMenubar();
        Assert.Equal(Path.GetFullPath(bundled), started[0]);
    }

    [Fact]
    public void AFrameworkPythonIsWarnedAboutOnMacos26()
    {
        var (home, _) = Mac();
        using var __ = home;
        var script = home.In("shiftbar");
        home.Write(script, "#!/opt/venv/bin/python3\nimport sys\n");
        home.Processes.Found["shiftbar"] = script;
        home.Processes.Found["sw_vers"] = "/usr/bin/sw_vers";
        var (version, framework) = ("26.1", "Python");
        home.Processes.Answer = spec => new ProcessOutcome(0, spec.FileName == "/usr/bin/sw_vers" ? version : framework, "");
        Assert.StartsWith("This Python is a framework build", LaunchAgent.FrameworkBuildWarning());
        framework = "";
        Assert.Null(LaunchAgent.FrameworkBuildWarning());
        (version, framework) = ("15.5", "Python");
        Assert.Null(LaunchAgent.FrameworkBuildWarning());
    }
}
