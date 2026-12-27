// tests/test_cli_update_appearance.py: update check (faked HTTP) and theme resolution.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class UpdateCheckTests
{
    [Theory]
    [InlineData("0.28.0", "0.27.2", true)]
    [InlineData("0.27.2", "0.27.2", false)]
    [InlineData("0.27", "0.27.0", false)]
    [InlineData("0.27.0.1", "0.27", true)]
    [InlineData("0.28.0b1", "0.27.2", false)]
    [InlineData("0.28.0b2", "0.28.0b1", true)]
    [InlineData("0.28.0", "0.28.0rc1", true)]
    [InlineData("0.28.0rc1", "0.28.0b3", true)]
    [InlineData("0.28.0a1", "0.28.0b1", false)]
    [InlineData("v1.0", "0.9.9", true)]
    [InlineData("nonsense", "1.0", false)]
    [InlineData("1.0", "nonsense", false)]
    public void IsNewer(string latest, string current, bool newer) => Assert.Equal(newer, UpdateCheck.IsNewer(latest, current));

    [Fact]
    public void NoticeTextNamesBothVersionsAndTheReleasesPage() =>
        Assert.Equal("A newer version of Shiftbar is available (0.30.0). You are using 0.27.2. " +
                     "Download it from https://github.com/trexchery/shiftbar/releases/latest", UpdateCheck.NoticeText("0.30.0", "0.27.2"));

    [Fact]
    public void FetchLatestStripsTheVAndWrapsFailures()
    {
        using var home = new TestHome();
        home.Server.On(UpdateCheck.ReleasesApi, new JsonObject { ["tag_name"] = "v0.30.1" });
        Assert.Equal("0.30.1", UpdateCheck.FetchLatest());
        var sent = home.Server.Requests[0];
        Assert.Equal(("GET", "application/vnd.github+json", "shiftbar-update-check"), (sent.Method, sent.Header("Accept"), sent.Header("User-Agent")));
        foreach (var answer in new[] { FakeReply.Text("not json"), FakeReply.Json(new JsonObject { ["tag_name"] = 5 }), FakeReply.Text("", 500) })
        {
            home.Server.On(UpdateCheck.ReleasesApi, _ => answer);
            Assert.Contains("could not check for updates", Assert.Throws<UpdateCheckError>(UpdateCheck.FetchLatest).Message);
        }
        home.Http.Offline = true;
        Assert.Throws<UpdateCheckError>(UpdateCheck.FetchLatest);
    }

    [Fact]
    public void NoticeNeedsBothStreamsToBeTerminals()
    {
        using var home = new TestHome();
        var calls = 0;
        string Fetch() { calls++; return "9.0.0"; }
        UpdateCheck.MaybeNotify(home.In("s"), "1.0.0", Fetch);
        Assert.Equal((0, ""), (calls, home.Stderr));
        home.World.StdoutTty = home.World.StderrTty = true;
        UpdateCheck.MaybeNotify(home.In("s"), "1.0.0", Fetch);
        Assert.StartsWith("\n", home.Stderr);
        Assert.Contains("9.0.0", home.Stderr);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void AnswerIsCachedForADayIncludingFailures()
    {
        using var home = new TestHome();
        home.World.StdoutTty = home.World.StderrTty = true;
        var calls = 0;
        string Fetch() { calls++; throw new ClaudeSwitchError("offline"); }
        for (var i = 0; i < 3; i++) UpdateCheck.MaybeNotify(home.In("s"), "1.0", Fetch);
        Assert.Equal(1, calls);
        home.Clock.Advance(UpdateCheck.CacheTtlS + 1);
        UpdateCheck.MaybeNotify(home.In("s"), "1.0", Fetch);
        Assert.Equal(2, calls);
        Assert.Null(PyJson.ParseObject(home.Read(home.In("s", "cache", "update_check.json")))!["latest"]);
        Assert.Equal("", home.Stderr);
    }

    [Fact]
    public void UpgradeReportsWithoutDownloading()
    {
        using var home = new TestHome();
        Assert.Equal(0, UpdateCheck.RunUpgrade("1.0.0", () => "1.0.0"));
        Assert.Equal("Shiftbar 1.0.0 is up to date.\n", home.Stdout);
        home.ClearOutput();
        Assert.Equal(0, UpdateCheck.RunUpgrade("1.0.0", () => "1.1.0"));
        Assert.Contains("1.1.0", home.Stdout);
        Assert.Throws<ClaudeSwitchError>(() => UpdateCheck.RunUpgrade(fetch: () => throw new ClaudeSwitchError("could not check for updates: x")));
    }
}

public class AppearanceTests
{
    [Fact]
    public void ResolveThemeTruthTable()
    {
        Assert.Equal("dark", Appearance.ResolveTheme("dark", () => "light"));
        Assert.Equal("light", Appearance.ResolveTheme("light", () => throw new InvalidOperationException("asked")));
        Assert.Equal("light", Appearance.ResolveTheme("auto", () => "light"));
        Assert.Equal("dark", Appearance.ResolveTheme("auto", () => null));
    }

    [Fact]
    public void ProbeAndThemePolicy()
    {
        Assert.True(Appearance.CliShouldProbe(["list"], true));
        Assert.False(Appearance.CliShouldProbe(["list"], false));
        Assert.False(Appearance.CliShouldProbe(["run", "2"], true));
        Assert.False(Appearance.CliShouldProbe(["list", "--json"], true));
        Assert.Equal("dark", Appearance.CliTheme("auto", false, () => throw new InvalidOperationException("asked")));
        Assert.Equal("light", Appearance.CliTheme("auto", true, () => "light"));
    }

    [Theory]
    [InlineData("\x1b]11;rgb:ffff/ffff/ffff\x1b\\\x1b[?62;c", "light")]
    [InlineData("\x1b]11;rgb:00/00/00\x07", "dark")]
    [InlineData("\x1b]11;rgb:fa/f7/f2\x1b\\", "light")]
    [InlineData("\x1b]11;#141414\x07", "dark")]
    [InlineData("\x1b]11;#faf7f2\x07", "light")]
    [InlineData("\x1b]11;rgb:0000/ffff/0000\x07", "light")]
    [InlineData("\x1b[?62;c", null)]
    [InlineData("", null)]
    public void ClassifyReply(string reply, string? theme) => Assert.Equal(theme, Appearance.ClassifyReply(reply));

    [Fact]
    public void NoProbeWithoutATerminal()
    {
        using var home = new TestHome(Platform.MacOS);
        Assert.Null(Appearance.DetectTerminalTheme());
        Assert.Equal("", home.Stdout);
    }

    [Fact]
    public void ColoursFollowTheEnvironment()
    {
        using var home = new TestHome();
        Assert.Equal("x", Printer.Accent("x"));
        using (Printer.ForceColor()) Assert.Equal("\x1b[38;5;173mx\x1b[0m", Printer.Accent("x"));
        Assert.Equal("x", Printer.Accent("x"));
        using var other = new TestHome();
        other.World.Env["FORCE_COLOR"] = "1";
        Printer.SetTheme("light");
        Assert.Equal("\x1b[38;2;149;76;42mx\x1b[0m", Printer.Accent("x"));
    }
}
