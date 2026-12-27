using System.Text.Json;
using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

public sealed class BrowserBackendTests
{
    static void Apply(DockSettings settings, params (string Name, object? Value)[] values)
    {
        foreach (var (name, value) in values) BackendCore.Apply(settings, name, value);
    }

    [Fact]
    public void BrowserSettingsApplyAndOverridesStayCaseInsensitive()
    {
        var settings = new DockSettings();
        Apply(settings, ("browserFollowsAccount", true), ("closeOldBrowserWindows", false), ("openBrowserMinimized", false), ("browser", "Chrome-Canary"));
        Assert.True(settings.BrowserFollowsAccount);
        Assert.False(settings.CloseOldBrowserWindows);
        Assert.False(settings.OpenBrowserMinimized);
        Assert.Equal("chrome-canary", settings.Browser);
        var before = settings.BrowserProfiles;
        Apply(settings, ("browserProfile", new ProfilePick("Synthetic@Example.com", "Profile 2")));
        Assert.Equal("Profile 2", settings.BrowserProfiles["synthetic@example.com"]);
        Assert.Empty(before); // replaced, never edited in place: the browser step may be reading it
        Apply(settings, ("browserProfile", new ProfilePick("synthetic@example.com", null)));
        Assert.Empty(settings.BrowserProfiles);
        Assert.Throws<EngineException>(() => Apply(settings, ("browser", "netscape")));
        Assert.Throws<EngineException>(() => Apply(settings, ("agentVisitors", true))); // a setting of an older version
        Assert.Throws<EngineException>(() => Apply(settings, ("autoSwitch", "yes")));
        Assert.Equal("chrome-canary", settings.Browser);
    }

    [Fact]
    public void What_was_dragged_is_kept_and_told()
    {
        var settings = new DockSettings();
        Apply(settings, ("arrangement", new Arrangement { Machines = ["here", "mini"], Accounts = ["claude:3"] }));
        Assert.Equal(["here", "mini"], settings.Arrangement.Machines);
        Assert.Empty(settings.Arrangement.Apps);
        Assert.Contains("\"arrangement\":{\"apps\":[],\"accounts\":[\"claude:3\"],\"machines\":[\"here\",\"mini\"]}", JsonSerializer.Serialize(settings, Json.Options));
    }

    [Fact]
    public void The_order_is_saved_as_known_CLIs_and_the_yes_to_auto_switch_covers_them_all()
    {
        var settings = new DockSettings();
        Apply(settings, ("providerOrder", "codex, antigravity, nonsense, codex"), ("autoSwitch", true), ("autoSwitchPolicyAccepted", true));
        Assert.Equal("codex, agy", settings.ProviderOrder);
        Assert.True(settings is { AutoSwitch: true, AutoSwitchPolicyAccepted: true, AutoSwitchAnyCliAccepted: true });
    }

    [Fact]
    public void What_an_accounts_row_has_no_place_for_is_told_beside_it()
    {
        var now = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.FromHours(1)); // a Wednesday
        Window at(double pct, double hours, string? name = null) => new(pct, now.AddHours(hours), name);
        var a = Account(1, "a@example.com") with
        {
            Alias = "Work", Usage = new(at(34, 4), at(71, 48), [at(88, 72, "Opus"), at(12, 72, "Sonnet")], new(12, 50, 24, "USD", null)), LoginExpiresAt = now.AddDays(2), Plan = "plus",
        };
        Assert.Equal(["Sonnet 12% resets Sat 10:00", "extra usage 12.00 of 50.00 USD", "login expires Fri 10:00", "Plus"], AgentsReport.More(a, now));
        Assert.Empty(AgentsReport.More(Account(2, "b@example.com") with { Usage = new(at(1, 1), at(2, 9), null, null) }, now));
        var agy = Account(3, "c@example.com") with { Provider = "agy", Usage = new(null, null, [at(22, 2, "Gemini models \u00b7 5-hour"), at(5, 3, "Other models \u00b7 5-hour")], null) };
        Assert.Equal(["Other \u00b7 5-hour 5% resets 13:00"], AgentsReport.More(agy, now)); // the busiest is on the row
        Assert.Equal(["14:00", "Thu 09:00", "2 Jan", "", ""], new double?[] { 4, 23, 240, -1, null }.Select(h => AgentsReport.Until(h is { } n ? now.AddHours(n) : null, now)));

        var told = JsonSerializer.SerializeToElement(AgentsReport.Accounts([("claude", [a])], now, [new("/x/api", "a@example.com", ""), new("/x/other", "z@example.com", "")]), Json.Options)[0].GetProperty("accounts")[0];
        Assert.Equal(("Work", "a@example.com", "Sat 10:00"), (told.GetProperty("alias").GetString(), told.GetProperty("email").GetString(), told.GetProperty("hotUntil").GetString()));
        Assert.Equal(["/x/api"], told.GetProperty("folders").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(["14:00", "Fri 10:00"], told.GetProperty("meters").EnumerateArray().Select(m => m.GetProperty("until").GetString()));
    }

    [Fact]
    public void BrowserInfoResolvesEachAccount()
    {
        var settings = new DockSettings { BrowserPicked = true, BrowserProfiles = new() { ["b@example.com"] = "Profile 9" } };
        IReadOnlyList<BrowserProfile> profiles = [new("Default", "a@example.com", ""), new("Profile 9", "Work", "")];
        Snapshot snap = new(1, 1, [Account(1, "A@example.com"), Account(2, "b@example.com"), Account(3, "c@example.com")]);
        var info = JsonSerializer.SerializeToElement(BackendCore.BrowserInfo(settings, snap, _ => (profiles, new HashSet<string>())), Json.Options);
        Assert.Equal("chrome", info.GetProperty("browser").GetString());
        Assert.Equal(2, info.GetProperty("profiles").GetArrayLength());
        Assert.Equal("Work", info.GetProperty("profiles")[1].GetProperty("name").GetString());
        var resolved = info.GetProperty("resolved");
        Assert.Equal("Default", resolved.GetProperty("A@example.com").GetString()); // keys keep the account's own spelling
        Assert.Equal("Profile 9", resolved.GetProperty("b@example.com").GetString());
        Assert.Equal(JsonValueKind.Null, resolved.GetProperty("c@example.com").ValueKind);
    }

    [Fact]
    public void TheMenuIsToldTheWorkedOutBrowserAndWhatIsMissing()
    {
        var settings = new DockSettings { BrowserFollowsAccount = true, BrowserPicked = false };
        Snapshot snap = new(1, 1, [Account(1, "a@example.com"), Account(2, "b@example.com")]);
        var info = BackendCore.BrowserInfo(settings, snap, _ => ([new("Default", "a@example.com", "")], new HashSet<string>()),
            () => new([BrowserProfiles.Find("edge")!], null));
        Assert.Equal("edge", info.Browser);
        Assert.StartsWith("No Edge profile is set for b@example.com.", info.Says);
        Assert.False(settings.BrowserPicked);
        Apply(settings, ("browser", "brave"));
        Assert.Equal((true, "brave"), (settings.BrowserPicked, settings.Browser));
    }

    [Fact]
    public void OnlyOneBackendKeepsADataFolder()
    {
        using var tmp = new TempDir();
        var was = Environment.GetEnvironmentVariable("SHIFTBAR_DATA");
        Environment.SetEnvironmentVariable("SHIFTBAR_DATA", tmp.Path);
        try
        {
            Exception? second = null;
            HostContext.Host(async () =>
            {
                second = await Task.Run(() => Record.Exception(() => HostContext.Host(() => Task.CompletedTask)));
            });
            Assert.IsAssignableFrom<IOException>(second);
            HostContext.Host(() => Task.CompletedTask); // it is free again
        }
        finally { Environment.SetEnvironmentVariable("SHIFTBAR_DATA", was); }
    }

    sealed class Runner
    {
        public readonly List<(string Exe, IReadOnlyList<string> Args)> Calls = [];
        public (int, string, string) Result = (0, "", "");
        public (int, string, string) Run(string exe, IReadOnlyList<string> args) { Calls.Add((exe, args)); return Result; }
    }

    static readonly BrowserKind Canary = BrowserProfiles.Find("chrome-canary")!;

    [Fact]
    public void MacHostLaunchesAndChecksTheExactAppWithArgvOnly()
    {
        var runner = new Runner();
        var host = new MacBrowserHost(Canary, "/Applications/Google Chrome Canary.app", _ => { }, runner.Run);
        host.Launch("Profile 2", minimized: true);
        Assert.Equal("-gjna", runner.Calls[0].Args[0]); // behind, and hidden where it starts
        runner.Calls.Clear();
        host.Launch("Profile 2", minimized: false);
        Assert.Equal("/usr/bin/open", runner.Calls[0].Exe);
        Assert.Equal(["-na", "/Applications/Google Chrome Canary.app", "--args", "--profile-directory=Profile 2"], runner.Calls[0].Args.ToArray());
        Assert.True(host.Running());
        Assert.Equal("/usr/bin/pgrep", runner.Calls[1].Exe);
        Assert.Equal(["-f", @"^/Applications/Google Chrome Canary\.app/Contents/MacOS/Google Chrome Canary"], runner.Calls[1].Args.ToArray());
        runner.Result = (1, "", "");
        Assert.False(host.Running());
        Assert.Throws<InvalidOperationException>(() => host.Launch("Default", false)); // BrowserFollow logs it
    }

    [Fact]
    public void MacHostPassesTheProfileNameAsAnArgumentAndHintsAccessibilityOnce()
    {
        var runner = new Runner { Result = (0, "2\n", "") };
        var logs = new List<string>();
        var host = new MacBrowserHost(Canary, "/Applications/Google Chrome Canary.app", logs.Add, runner.Run);
        const string name = "a\" & do shell script \"x";
        Assert.Equal(2, host.CloseWindows(name));
        var (exe, args) = runner.Calls[0];
        Assert.Equal("/usr/bin/osascript", exe);
        Assert.Equal([name, "Google Chrome Canary"], args.TakeLast(2).ToArray());
        Assert.DoesNotContain(args.SkipLast(2), a => a.Contains(name));
        Assert.Contains("repeat with t in (get toolbars of w)", args); // never the page: it may name the old profile
        Assert.DoesNotContain(args, a => a.Contains("entire contents of w"));
        runner.Result = (1, "", "execution error: System Events got an error: osascript is not allowed assistive access. (-1719)");
        Assert.Equal(0, host.CloseWindows("Work"));
        Assert.Equal(0, host.CloseWindows("Work"));
        Assert.Contains("Accessibility", Assert.Single(logs));
    }

    [Fact]
    public void TheDefaultLoginMapsToAnEmailOrToUnknown()
    {
        Snapshot snap = new(1, 1, [Account(1, "a@example.com"), Account(2, "b@example.com")]);
        Assert.Equal("b@example.com", BackendUpkeep.LoginEmail((2, DateTime.UtcNow), snap));
        Assert.Null(BackendUpkeep.LoginEmail((null, DateTime.MaxValue), snap)); // sequence.json unreadable
        Assert.Null(BackendUpkeep.LoginEmail((7, DateTime.UtcNow), snap)); // not listed yet
    }

    static Account Account(int n, string email) => new(n, email, n == 1, "ok", null);
}
