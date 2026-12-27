// tests/test_cli_config.py: `cswap config` against a made-up store, and map/unmap against a made-up roster.
// The alias, unclaimed and remove lines of that file belong to the switcher's tests.
namespace Cswap.Tests;

public class CliConfigTests
{
    [Fact]
    public void ListJsonHasTheShapeTheTrayReads()
    {
        using var home = new TestHome();
        var run = home.Run("config", "--json");
        var document = run.Json;
        Assert.Equal((0, 1L), (run.Code, document["schemaVersion"].Int()));
        Assert.EndsWith("settings.json", document["path"].Str());
        var rows = document["settings"]!.AsArray().ToDictionary(r => r!["key"].Str()!, r => PyJson.Dumps(r));
        Assert.Equal("{\"key\": \"autoswitch.threshold\", \"value\": 90.0, \"isSet\": false}", rows["autoswitch.threshold"]);
        Assert.Contains("\"value\": null", rows["autoswitch.model"]);
        Assert.Equal(10, rows.Count);
        Assert.Contains("ui.theme", rows.Keys);
    }

    [Fact]
    public void SetGetUnsetRoundTrip()
    {
        using var home = new TestHome();
        const string key = "autoswitch.switchBufferSeconds";
        Assert.Equal($"{key} = 30", home.Run("config", "set", key, "30").Out.Trim());
        Assert.Equal("30", home.Run("config", "get", key).Out.Trim());
        Assert.Equal($"{{\"schemaVersion\": 1, \"key\": \"{key}\", \"value\": 30, \"isSet\": true}}",
            PyJson.Dumps(home.Run("config", "get", key, "--json").Json));
        Assert.Equal(30, home.Run("config", "--json", "get", key).Json["value"].Int());
        Assert.Equal($"{key} unset (default: 0)", home.Run("config", "unset", key).Out.Trim());
        var run = home.Run("config", "unset", key);
        Assert.Equal((0, ""), (run.Code, run.Out));
        Assert.Contains("not set; nothing to do", run.Err);
    }

    [Fact]
    public void ListMarksDefaultsAndPadsColumns()
    {
        using var home = new TestHome();
        home.Run("config", "set", "autoswitch.threshold", "75");
        var lines = home.Run("config", "list").Out.Split('\n');
        var set = lines.Single(l => l.StartsWith("autoswitch.threshold ", StringComparison.Ordinal));
        var fallback = lines.Single(l => l.StartsWith("autoswitch.strategy ", StringComparison.Ordinal));
        Assert.DoesNotContain("(default)", set);
        Assert.Equal(["autoswitch.threshold", "75"], set.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(["autoswitch.strategy", "best", "(default)"], fallback.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(home.Run("config").Out, home.Run("config", "list").Out);
    }

    [Fact]
    public void Path()
    {
        using var home = new TestHome();
        Assert.Equal(home.Store("settings.json"), home.Run("config", "path").Out.Trim());
    }

    [Theory]
    [InlineData("set", "autoswitch.threshold", "10")]
    [InlineData("set", "nope.key", "1")]
    [InlineData("get", "nope.key", null)]
    [InlineData("set", "ui.theme", "purple")]
    [InlineData("set", "autoswitch.model", " ")]
    public void StrictValidationIsAnEngineError(string action, string key, string? value)
    {
        using var home = new TestHome();
        var run = home.Run(value is null ? ["config", action, key] : ["config", action, key, value]);
        Assert.Equal((1, ""), (run.Code, run.Out));
        Assert.StartsWith("Error: ", run.Err);
    }

    [Fact]
    public void JsonModeErrorIsTheEnvelope()
    {
        using var home = new TestHome();
        var run = home.Run("config", "get", "nope.key", "--json");
        Assert.Equal((1, ""), (run.Code, run.Err));
        Assert.StartsWith("Unknown setting", run.Json["error"]!["message"].Str());
    }

    [Fact]
    public void MapAndUnmapAgainstARealRoster()
    {
        using var home = new TestHome();
        home.Claude.Managed(1, "a@example.com", alias: "work").Managed(2, "b@example.com");
        var folder = home.In("proj");
        Directory.CreateDirectory(folder);
        var mapped = home.Run("map", "work", folder);
        Assert.StartsWith("Mapped ", mapped.Out);
        Assert.EndsWith("→ Account-1 (a@example.com)", mapped.Out.TrimEnd());
        Assert.Contains("1: a@example.com", home.Run("map").Out);
        Assert.StartsWith("Unmapped ", home.Run("unmap", folder).Out);
        Assert.StartsWith("No mapping for ", home.Run("unmap", folder).Out);
        var unknown = home.Run("map", "9", folder);
        Assert.Equal((1, "Error: Account-9 does not exist\n"), (unknown.Code, unknown.Err));
    }
}
