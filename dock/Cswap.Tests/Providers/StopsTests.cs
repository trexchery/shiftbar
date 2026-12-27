// tests/test_provider_stops.py: sessions stopped at a usage limit, from made-up CLI records only.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class StopsTests : IDisposable
{
    private readonly TestHome _home;
    private readonly IDisposable _use;
    private static readonly double Now = new DateTimeOffset(2026, 11, 28, 22, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    public StopsTests()
    {
        _home = new TestHome();
        _use = Sys.Use(_home.World);
    }

    public void Dispose()
    {
        _use.Dispose();
        _home.Dispose();
    }

    private static string Iso(double ts) =>
        DateTime.UnixEpoch.AddSeconds(ts).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static DateTime Recent => DateTime.UnixEpoch.AddSeconds(Now - 60);

    private string Rollout(params JsonNode[] lines)
    {
        _home.World.Env["CODEX_HOME"] = _home.In("codex");
        var file = _home.In("codex", "sessions", "2026", "11", "28", "rollout-2026-11-28T20-00-00-sess1.jsonl");
        var meta = new JsonObject
        {
            ["timestamp"] = Iso(Now - 3600), ["type"] = "session_meta",
            ["payload"] = new JsonObject { ["session_id"] = "sess-1", ["cwd"] = @"C:\work\proj" },
        };
        Kit.Jsonl(file, [meta, .. lines], Recent);
        return file;
    }

    private static JsonObject Limit(double ts) => new()
    {
        ["timestamp"] = Iso(ts), ["type"] = "event_msg",
        ["payload"] = new JsonObject
        {
            ["type"] = "task_complete",
            ["error"] = new JsonObject { ["message"] = "Your workspace is out of credits.", ["codex_error_info"] = "usage_limit_exceeded" },
        },
    };

    [Fact]
    public void CodexStopFoundAndDeadWhenNoCliRuns()
    {
        var file = Rollout(Limit(Now - 120));
        var stop = Assert.Single(ProviderStops.ScanCodex(Now, cmdlines: () => []));
        Assert.Equal("sess-1", stop.Str("sessionId"));
        Assert.Equal(@"C:\work\proj", stop.Str("cwd"));
        Assert.False(stop.Flag("live"));
        Assert.Equal(file, stop.Str("transcript"));
    }

    [Fact]
    public void CodexStopLiveWhenACliNamesItUnknownOtherwise()
    {
        Rollout(Limit(Now - 120));
        Assert.True(ProviderStops.ScanCodex(Now, cmdlines: () => ["codex resume sess-1"])[0]["live"].Bool());
        Assert.Null(ProviderStops.ScanCodex(Now, cmdlines: () => ["codex"])[0]["live"]);
        Assert.Null(ProviderStops.ScanCodex(Now, cmdlines: () => null)[0]["live"]);
    }

    [Fact]
    public void CodexStopClearedByALaterTurn()
    {
        Rollout(Limit(Now - 120), new JsonObject
        {
            ["timestamp"] = Iso(Now - 60), ["type"] = "event_msg",
            ["payload"] = new JsonObject { ["type"] = "user_message", ["message"] = "go on" },
        });
        Assert.Empty(ProviderStops.ScanCodex(Now, cmdlines: () => []));
    }

    [Fact]
    public void CodexOldStopSkipsTheProcessListing()
    {
        Rollout(Limit(Now - 7200));
        var stops = ProviderStops.ScanCodex(Now, cmdlines: () => throw new InvalidOperationException("only for stops the tray may act on"),
            since: Now - 600);
        Assert.Null(Assert.Single(stops)["live"]);
    }

    [Fact]
    public void CodexProcessesAreListedWithoutTheDesktopHelpers()
    {
        _home.World.Platform = Platform.Windows;
        _home.Processes.Answer = _ => new(0, "codex.exe resume abc\ncodex.exe app-server\ncodex.exe mcp\n\n", "");
        Assert.Equal(["codex.exe resume abc"], ProviderStops.CodexCliCmdlines());
        _home.World.Platform = Platform.MacOS;
        _home.Processes.Answer = _ => new(0, "/usr/local/bin/codex resume abc\n/bin/zsh\ncodex app-server\n", "");
        Assert.Equal(["/usr/local/bin/codex resume abc"], ProviderStops.CodexCliCmdlines());
        _home.Processes.Answer = _ => throw new ProcessTimeout("ps", 10);
        Assert.Null(ProviderStops.CodexCliCmdlines());
    }

    private void Grok(params JsonNode[] records)
    {
        _home.World.Env["GROK_HOME"] = _home.In("grok");
        Kit.Jsonl(_home.In("grok", "logs", "unified.jsonl"), records);
        _home.Write(_home.In("grok", "sessions", "C%3A%5Cwork%5Cg", "gsid", "chat_history.jsonl"), "{}\n");
    }

    private static JsonObject Fail(double ts) => new()
    {
        ["ts"] = Iso(ts), ["lvl"] = "error", ["sid"] = "gsid", ["pid"] = 4242, ["msg"] = "shell.turn.inference_failed",
        ["ctx"] = new JsonObject
        {
            ["status_code"] = 402, ["message"] = "API error (status 402 Payment Required): Grok Build usage balance exhausted",
        },
    };

    [Fact]
    public void GrokStopWithPidLivenessAndCwdFromTheSessionDir()
    {
        Grok(Fail(Now - 100));
        Assert.True(ProviderStops.ScanGrok(Now, alive: _ => true)[0]["live"].Bool());
        var dead = ProviderStops.ScanGrok(Now, alive: _ => false)[0];
        Assert.False(dead.Flag("live"));
        Assert.Equal(@"C:\work\g", dead.Str("cwd"));
        Assert.EndsWith("chat_history.jsonl", dead.Str("transcript"));
    }

    [Fact]
    public void GrokStopClearedByALaterSuccessfulTurn()
    {
        Grok(Fail(Now - 100), new JsonObject
        {
            ["ts"] = Iso(Now - 50), ["lvl"] = "info", ["sid"] = "gsid", ["pid"] = 4242, ["msg"] = "shell.turn.inference_done",
            ["ctx"] = new JsonObject(),
        });
        Assert.Empty(ProviderStops.ScanGrok(Now, alive: _ => false));
    }

    private void Agy(string text)
    {
        var file = _home.In(".gemini", "antigravity-cli", "log", "cli-20261128_150000.log");
        _home.Write(file, text);
        File.SetLastWriteTimeUtc(file, Recent);
    }

    private static string Glog(double ts) =>
        PyCompat.LocalFromUnix(ts).ToString("'I'MMdd HH:mm:ss'.000000'", CultureInfo.InvariantCulture);

    private const string Cascade = "0b1c2d3e-0000-4000-8000-00000000abcd";

    [Fact]
    public void AgyStopWithCascadeWorkspaceResetAndLock()
    {
        var t = Now - 300;
        Agy($"{Glog(t - 60)} 1 x.go:1] workspace C:\\work\\a\n"
            + $"{Glog(t - 30)} 1 x.go:1] cascade_id:{Cascade}\n"
            + $"W{Glog(t)[1..]} 1 x.go:1] transport error (ResourceExhausted, HTTP 429): Individual quota reached. Resets in 2h0m0s.: RESOURCE_EXHAUSTED\n");
        var stop = Assert.Single(ProviderStops.ScanAgy(Now, held: _ => false));
        Assert.Equal(Cascade, stop.Str("sessionId"));
        Assert.Equal(@"C:\work\a", stop.Str("cwd"));
        Assert.False(stop.Flag("live"));
        Assert.NotNull(stop["resetsAt"]);
    }

    [Fact]
    public void AgyStopDroppedOnceTheQuotaResetPassed()
    {
        var t = Now - 3 * 3600;
        Agy($"{Glog(t)} 1 x.go:1] workspace C:\\work\\a\n{Glog(t)} 1 x.go:1] cascade_id:{Cascade}\n"
            + $"W{Glog(t)[1..]} 1 x.go:1] RESOURCE_EXHAUSTED (code 429): Individual quota reached. Resets in 1h0m0s.\n");
        Assert.Empty(ProviderStops.ScanAgy(Now, held: _ => false));
    }

    [Fact]
    public void AHeldPresenceLockReadsAsRunning()
    {
        var path = _home.In("presence.lock");
        Assert.False(ProviderStops.LockHeld(path));
        _home.Write(path, "");
        Assert.False(ProviderStops.LockHeld(path));
        Assert.True(File.Exists(path));
        using (var held = OperatingSystem.IsWindows() ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            if (held is not null) Assert.True(ProviderStops.LockHeld(path));
    }

    [Fact]
    public void AnUnknownProviderHasNoStops() => Assert.Empty((JsonArray)ProviderStops.CmdStops("nope")["stops"]!);
}
