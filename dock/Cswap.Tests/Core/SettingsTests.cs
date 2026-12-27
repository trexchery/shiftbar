// tests/test_storage_settings.py
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class SettingsTests
{
    private static string Root(TestHome h) => h.In("store");
    private static void Write(TestHome h, string text) => h.Write(Settings.SettingsPath(Root(h)), text);
    private static JsonObject Read(TestHome h) => PyJson.ParseObject(File.ReadAllText(Settings.SettingsPath(Root(h))))!;

    [Fact]
    public void DefaultsForMissingCorruptAndWrongTypes()
    {
        using var home = new TestHome();
        Assert.Equal(new AutoSwitchSettings(), Settings.LoadSettings(Root(home)));
        foreach (var junk in new[] { "{nope", "[]", "{\"autoswitch\": []}", "{\"autoswitch\": {\"threshold\": \"high\"}}" })
        {
            Write(home, junk);
            Assert.Equal(new AutoSwitchSettings(), Settings.LoadSettings(Root(home)));
        }
        Assert.Equal(new UiSettings(), Settings.LoadUiSettings(Root(home)));
    }

    [Theory]
    [InlineData("threshold", 1, 500, 50.0, 99.9)]
    [InlineData("intervalSeconds", 1, 99999, 15.0, 3600.0)]
    [InlineData("cooldownSeconds", -5, 1000000000, 0.0, 86400.0)]
    [InlineData("switchBufferSeconds", -1, 9999, 0, 300)]
    [InlineData("hysteresisPct", -1, 80, 0.0, 50.0)]
    [InlineData("unhealthyTicks", 0, 1000, 1, 100)]
    public void NumbersAreClampedAtBothBounds(string key, long low, long high, double expectedLow, double expectedHigh)
    {
        using var home = new TestHome();
        double Value() => Convert.ToDouble(Settings.EffectiveSettings(Root(home)).Single(r => r.Spec.Key == "autoswitch." + key).Value);
        Write(home, $"{{\"autoswitch\": {{\"{key}\": {low}}}}}");
        Assert.Equal(expectedLow, Value());
        Write(home, $"{{\"autoswitch\": {{\"{key}\": {high}}}}}");
        Assert.Equal(expectedHigh, Value());
    }

    [Fact]
    public void BoolIsNotANumberAndKindsCoerce()
    {
        using var home = new TestHome();
        Write(home, "{\"autoswitch\": {\"threshold\": true, \"unhealthyTicks\": 7.9, \"includeApiKeyAccounts\": 1, \"model\": \"  \", \"strategy\": \"nope\"}}");
        var loaded = Settings.LoadSettings(Root(home));
        Assert.Equal((90.0, 7L, true, null, "best"),
            (loaded.Threshold, loaded.UnhealthyTicks, loaded.IncludeApiKeyAccounts, loaded.Model, loaded.Strategy));
        Assert.Contains("strategy", home.Stderr);
        Write(home, "{\"ui\": {\"theme\": \"neon\"}}");
        Assert.Equal("auto", Settings.LoadUiSettings(Root(home)).Theme);
        Write(home, "{\"ui\": {\"theme\": \"dark\"}}");
        Assert.Equal("dark", Settings.LoadUiSettings(Root(home)).Theme);
    }

    [Fact]
    public void SetWritesOnlyItsKeyAndKeepsUnknownContent()
    {
        using var home = new TestHome();
        Write(home, "{\"schemaVersion\": 3, \"future\": {\"x\": 1}, \"autoswitch\": {\"extra\": true}}");
        Assert.Equal(80.0, Settings.SetSetting(Root(home), "autoswitch.threshold", "80"));
        Assert.Equal("{\"schemaVersion\": 3, \"future\": {\"x\": 1}, \"autoswitch\": {\"extra\": true, \"threshold\": 80.0}}",
            PyJson.Dumps(Read(home)));
        Settings.SetSetting(Root(home), "ui.theme", "light");
        Assert.Equal("{\"theme\": \"light\"}", PyJson.Dumps(Read(home)["ui"]));
    }

    [Fact]
    public void SetOnAbsentFileAddsSchemaVersionOnly()
    {
        using var home = new TestHome();
        Settings.SetSetting(Root(home), "autoswitch.includeApiKeyAccounts", "YES");
        Assert.Equal("{\"schemaVersion\": 1, \"autoswitch\": {\"includeApiKeyAccounts\": true}}", PyJson.Dumps(Read(home)));
    }

    [Fact]
    public void SetRefusesCorruptOrNonObjectFile()
    {
        using var home = new TestHome();
        foreach (var junk in new[] { "{broken", "[1]" })
        {
            Write(home, junk);
            Assert.Throws<ConfigError>(() => Settings.SetSetting(Root(home), "autoswitch.threshold", "80"));
            Assert.Equal(junk, File.ReadAllText(Settings.SettingsPath(Root(home))));
            Assert.Throws<ConfigError>(() => Settings.UnsetSetting(Root(home), "autoswitch.threshold"));
        }
    }

    [Theory]
    [InlineData("autoswitch.threshold", "49")]
    [InlineData("autoswitch.threshold", "abc")]
    [InlineData("autoswitch.threshold", "nan")]
    [InlineData("autoswitch.switchBufferSeconds", "1.5")]
    [InlineData("autoswitch.includeApiKeyAccounts", "maybe")]
    [InlineData("autoswitch.strategy", "Best")]
    [InlineData("autoswitch.model", "   ")]
    [InlineData("ui.theme", "blue")]
    [InlineData("nope.key", "1")]
    public void StrictParseErrors(string key, string raw)
    {
        using var home = new TestHome();
        Assert.Throws<ConfigError>(() => Settings.SetSetting(Root(home), key, raw));
        Assert.False(File.Exists(Settings.SettingsPath(Root(home))));
    }

    [Fact]
    public void EmptyStringErrorPointsAtUnset()
    {
        using var home = new TestHome();
        Assert.Contains("unset", Assert.Throws<ConfigError>(() => Settings.SetSetting(Root(home), "autoswitch.model", " ")).Message);
    }

    [Fact]
    public void UnsetRemovesEmptySectionAndSkipsWriteWhenAbsent()
    {
        using var home = new TestHome();
        Settings.SetSetting(Root(home), "autoswitch.threshold", "80");
        Assert.True(Settings.UnsetSetting(Root(home), "autoswitch.threshold"));
        Assert.False(Read(home).ContainsKey("autoswitch"));
        var before = File.GetLastWriteTimeUtc(Settings.SettingsPath(Root(home)));
        Assert.False(Settings.UnsetSetting(Root(home), "autoswitch.threshold"));
        Assert.Equal(before, File.GetLastWriteTimeUtc(Settings.SettingsPath(Root(home))));
        Assert.False(Settings.UnsetSetting(Path.Combine(Root(home), "missing"), "ui.theme"));
    }

    [Fact]
    public void EffectiveSettingsMarksExplicitEqualDefault()
    {
        using var home = new TestHome();
        Settings.SetSetting(Root(home), "autoswitch.threshold", "90");
        var rows = Settings.EffectiveSettings(Root(home)).ToDictionary(r => r.Spec.Key, r => (r.Value, r.Explicit));
        Assert.Equal((90.0, true), rows["autoswitch.threshold"]);
        Assert.Equal((null, false), rows["autoswitch.model"]);
        Assert.Equal(10, rows.Count);
        Assert.Equal(10, Settings.Specs.Length);
    }

    [Fact]
    public void FormatAndParseModelNames()
    {
        Assert.Equal(["(none)", "true", "false", "60", "99.9", "best", "3"],
            new object?[] { null, true, false, 60.0, 99.9, "best", 3L }.Select(Settings.FormatSettingValue));
        Assert.Equal(["Opus", "sonnet"], Settings.ParseModelNames(" Opus, sonnet ,opus,, "));
        Assert.Empty(Settings.ParseModelNames(null));
    }

    [Fact]
    public void MergedWithCliOverridesAndClamps()
    {
        var basis = new AutoSwitchSettings();
        Assert.Same(basis, Settings.MergedWithCli(basis, new CliOverrides()));
        var merged = Settings.MergedWithCli(basis, new CliOverrides(Threshold: 10.0, Interval: 20, SwitchBuffer: 999,
            IncludeApiKeyAccounts: true, Model: "opus", Strategy: "consume-first"));
        Assert.Equal((50.0, 20.0, 300.0), (merged.Threshold, merged.IntervalSeconds, merged.CooldownSeconds));
        Assert.Equal((300L, "opus", "consume-first"), (merged.SwitchBufferSeconds, merged.Model, merged.Strategy));
        Assert.True(merged.IncludeApiKeyAccounts);
    }

    [Fact]
    public void PosixPermissions()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX modes
        using var home = new TestHome();
        Settings.SetSetting(Root(home), "ui.theme", "dark");
        Assert.Equal(FsUtil.Private, File.GetUnixFileMode(Settings.SettingsPath(Root(home))));
        Assert.Equal(FsUtil.PrivateDir, File.GetUnixFileMode(Root(home)));
    }

    [Fact]
    public void SymlinkedSettingsFileStaysALink()
    {
        using var home = new TestHome();
        var target = home.In("elsewhere.json");
        home.Write(target, "{\"keep\": 1}");
        Directory.CreateDirectory(Root(home));
        try { File.CreateSymbolicLink(Settings.SettingsPath(Root(home)), target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // symlinks unavailable
        Settings.SetSetting(Root(home), "autoswitch.threshold", "70");
        Assert.NotNull(new FileInfo(Settings.SettingsPath(Root(home))).LinkTarget);
        var data = PyJson.ParseObject(File.ReadAllText(target))!;
        Assert.Equal(70.0, data["autoswitch"]!["threshold"].Num());
        Assert.Equal(1, data["keep"].Int());
    }
}
