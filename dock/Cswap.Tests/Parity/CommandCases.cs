// The commands that already work, on both engines. See Parity.cs for how to add a case.
namespace Cswap.Tests;

public class CommandParityTests
{
    private static void Two(TestHome h) =>
        h.Claude.Managed(1, "a@example.com", alias: "work").Managed(2, "b@example.com", org: "org-2").Live("a@example.com");

    [Fact]
    public void ConfigListBareAndJson() => Parity.Same(new Case(["config"], ["config", "--json"], ["config", "path"]));

    [Fact]
    public void ConfigSetGetUnset() => Parity.Same(new Case(
        ["config", "set", "autoswitch.threshold", "80"], ["config", "set", "autoswitch.switchBufferSeconds", "30"],
        ["config", "set", "autoswitch.includeApiKeyAccounts", "YES"], ["config", "set", "autoswitch.model", " Opus,sonnet "],
        ["config"], ["config", "get", "autoswitch.threshold", "--json"], ["config", "--json", "get", "autoswitch.model"],
        ["config", "unset", "autoswitch.threshold"], ["config", "unset", "autoswitch.threshold"], ["config", "list", "--json"]));

    [Fact]
    public void ConfigRefusals() => Parity.Same(new Case(
        ["config", "get", "nope.key"], ["config", "get", "nope.key", "--json"], ["config", "set", "autoswitch.threshold", "10"],
        ["config", "set", "autoswitch.threshold", "abc"], ["config", "set", "ui.theme", "purple"],
        ["config", "set", "autoswitch.model", " "], ["config", "get"], ["config", "frobnicate"],
        ["config", "set", "ui.theme", "dark", "--json"], ["config", "--help"], ["config", "--bogus"]));

    [Fact]
    public void ConfigWarnsAboutAHandEditedFile() => Parity.Same(new Case(["config"], ["config", "set", "ui.theme", "light"])
    {
        Seed = h => h.Write(".claude-swap-backup/settings.json",
            "{\"ui\": {\"theme\": \"it's new\"}, \"autoswitch\": {\"threshold\": 500, \"unhealthyTicks\": 7.9, \"strategy\": 5}, \"extra\": [1.50, 1e5, \"é\"]}"),
    });

    [Fact]
    public void MapListsNothingThenMapsAndUnmaps() => Parity.Same(new Case(
        ["map"], ["map", "work", "{work}"], ["map"], ["map", "2"], ["map", "1", "{home}/no-such-folder"], ["map"],
        ["unmap", "{work}"], ["unmap", "{work}"], ["unmap"]) { Seed = Two });

    [Fact]
    public void MapRefusals() => Parity.Same(new Case(
        ["map", "9"], ["map", "nobody@example.com"], ["map", "a@example.com", "~/x"]) { Seed = Two });

    [Fact]
    public void MapWithoutAccounts() => Parity.Same(new Case(["map", "1"], ["map"], ["unmap", "x"]));

    [Fact]
    public void Version() => Parity.Same(new Case(["--version"]));

    [Fact]
    public void Help() => Parity.Same(new Case(["help"], ["--help"], ["-h"]));

    [Fact]
    public void UnknownCommandAndNoCommand() => Parity.Same(new Case(["bogus"], [], ["--frob"], ["list", "--strategy", "best"]));

    [Fact]
    public void HelpOfEveryCommand() => Parity.Same(new Case(
        ["list", "--help"], ["switch", "-h"], ["add", "--help"], ["add-token", "--help"], ["export", "--help"],
        ["import-usage", "--help"], ["map", "--help"], ["alias", "--help"], ["swap", "--help"], ["move", "--help"],
        ["rm", "--help"], ["update", "--help"], ["menubar", "--help"]));

    private static Case Upgrade(string tag, int status = 200) => new(["upgrade"], ["update"])
    {
        Routes = s => s.On(UpdateCheck.ReleasesApi, new System.Text.Json.Nodes.JsonObject { ["tag_name"] = tag }, status),
    };

    /// <summary>The one command so far that goes to the network: the requests are compared too.</summary>
    [Fact]
    public void UpgradeFindsANewerRelease() => Parity.Same(Upgrade("v99.0.0"));

    [Fact]
    public void UpgradeUpToDate() => Parity.Same(Upgrade("v0.1.0"));

    [Fact]
    public void UsageErrors() => Parity.Same(new Case(
        ["list", "--json", "--token-status"], ["status", "--token-status"], ["switch", "--model", "opus"],
        ["switch", "2", "--strategy", "best"], ["switch", "--auto"], ["switch", "--strategy", "worst"],
        ["import-usage", "p", "--hold", "-1"], ["import-usage", "p", "--hold", "x"], ["add", "--slot", "x"],
        ["add", "--slot"], ["swap", "1"], ["alias", "--unset"], ["remove"], ["list", "--j=1"]));
}
