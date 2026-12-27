using Xunit;

namespace Shiftbar.Tests;

/// Which browser the switch opens, and what it says when it cannot.
public class BrowserChoiceTests
{
    static BrowserKind Kind(string id) => BrowserProfiles.Find(id)!;
    static Func<BrowserPlace> Place(string? def, params string[] installed) =>
        () => new([.. installed.Select(Kind)], def is null ? null : Kind(def));

    [Fact]
    public void Until_one_is_picked_it_is_the_default_else_the_first_installed()
    {
        var s = new DockSettings { BrowserPicked = false };
        Assert.Equal("brave", BrowserProfiles.Chosen(s, Place("brave", "chrome", "brave")));
        Assert.Equal("edge", BrowserProfiles.Chosen(s, Place(null, "edge", "brave"))); // the default is another one
        Assert.Equal("edge", BrowserProfiles.Chosen(s, Place("chrome", "edge"))); // the default is not where browsers are installed
        Assert.Equal("", BrowserProfiles.Chosen(s, Place(null)));
        BrowserProfiles.Pick(s, "chrome");
        Assert.Equal("chrome", BrowserProfiles.Chosen(s, Place("edge", "edge"))); // picked: it stays, installed or not
    }

    [Theory]
    [InlineData(true, "chrome", true)] // the switch is on: kept exactly
    [InlineData(true, "edge", true)]
    [InlineData(false, "chrome", false)] // what every older file says
    [InlineData(false, "chrome-canary", true)]
    public void An_older_files_browser_is_kept_where_it_was_chosen(bool on, string browser, bool picked)
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "settings.json");
        File.WriteAllText(file, $$"""{ "BrowserFollowsAccount": {{(on ? "true" : "false")}}, "Browser": "{{browser}}" }""");
        var s = DockSettings.Load(file);
        Assert.Equal((picked, browser), (s.BrowserPicked, s.Browser));
    }

    [Fact]
    public void Turning_the_switch_on_does_not_pick_a_browser()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "settings.json");
        var s = DockSettings.Load(file);
        Assert.False(s.BrowserPicked);
        s.BrowserFollowsAccount = true;
        s.Save(file);
        Assert.False(DockSettings.Load(file).BrowserPicked);
    }

    [Fact]
    public void The_systems_default_is_told_by_its_program_or_its_bundle()
    {
        BrowserKind[] here = [Kind("chrome"), Kind("chrome-canary"), Kind("edge")];
        string Exe(BrowserKind b) => $@"C:\Apps\{b.Id}\run.exe";
        Assert.Equal("chrome-canary", BrowserProfiles.OfCommand("\"C:\\apps\\chrome-canary\\run.exe\" --single-argument %1", here, Exe)?.Id);
        Assert.Equal("edge", BrowserProfiles.OfCommand(@"C:\Apps\edge\run.exe -- %1", here, Exe)?.Id);
        Assert.Null(BrowserProfiles.OfCommand("\"C:\\Program Files\\Mozilla Firefox\\firefox.exe\" -url %1", here, Exe));
        Assert.Null(BrowserProfiles.OfCommand("", here, Exe));
        Assert.Null(BrowserProfiles.OfCommand("\"broken", here, Exe));
        var mac = """[{"LSHandlerContentType":"public.html","LSHandlerRoleAll":"com.apple.safari"},{"LSHandlerURLScheme":"https","LSHandlerRoleAll":"com.microsoft.edgemac"}]""";
        Assert.Equal("edge", BrowserProfiles.OfHandlers(mac, here)?.Id);
        Assert.Null(BrowserProfiles.OfHandlers("[]", here)); // Safari leaves no entry
        Assert.Null(BrowserProfiles.OfHandlers("nonsense", here));
    }

    [Fact]
    public void It_says_which_accounts_have_no_profile_and_never_guesses()
    {
        BrowserProfile[] profiles = [new("Default", "a@example.com", ""), new("Profile 1", "Work", "c@example.com"), new("Profile 2", "c@example.com", "")];
        var s = new DockSettings { BrowserFollowsAccount = true, BrowserPicked = false };
        BrowserRow Row(params string[] mails) => BrowserProfiles.Row(s, mails, Place("edge", "edge"), _ => profiles);
        Assert.Equal(("edge", ""), (Row("a@example.com").Id, Row("a@example.com").Says));
        Assert.Equal("No Edge profile is set for b@example.com. Name one after the address, or pick one under the account's Browser tile.", Row("a@example.com", "b@example.com").Says);
        // Two candidates are as none; a key without an address is no account to name a profile after.
        Assert.Equal("No Edge profile is set for b@example.com, c@example.com. Name one after each address, or pick one under the account's Browser tile.",
            Row("b@example.com", "c@example.com", "api-key").Says);
        s.BrowserProfiles["c@example.com"] = "Profile 2";
        Assert.Equal("", Row("c@example.com").Says);
        s.BrowserFollowsAccount = false;
        Assert.Equal("", Row("b@example.com").Says);
    }

    [Fact]
    public void A_picked_browser_that_is_gone_is_said_and_not_replaced()
    {
        var s = new DockSettings { BrowserFollowsAccount = true, Browser = "brave", BrowserPicked = true };
        var row = BrowserProfiles.Row(s, ["a@example.com"], Place("edge", "edge"), _ => []);
        Assert.Equal(("brave", "Brave Browser is not installed here. Pick another browser."), (row.Id, row.Says));
    }
}
