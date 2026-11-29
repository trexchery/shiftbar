using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

/// Codex / Grok / Antigravity on the desktop backend, against a fake engine script that answers with synthetic accounts.
public sealed class BackendProvidersTests
{
    const string Listing = """
        {"schemaVersion":1,"accounts":[
          {"number":1,"email":"synthetic1@example.invalid","active":true,"plan":"team","usageStatus":"ok","usage":{"fiveHour":{"pct":96,"resetsAt":"2099-01-01T00:00:00Z"},"sevenDay":{"pct":20,"resetsAt":"2099-01-02T00:00:00Z"}}},
          {"number":2,"email":"synthetic2@example.invalid","active":false,"plan":"plus","usageStatus":"ok","usage":{"fiveHour":{"pct":10,"resetsAt":"2099-01-01T00:00:00Z"},"sevenDay":{"pct":5,"resetsAt":"2099-01-02T00:00:00Z"}}}]}
        """;

    [Fact]
    public async Task AnOtherClisActiveAccountAtItsLineMovesToOneWithRoomAndSaysSo()
    {
        if (OperatingSystem.IsWindows()) return; // The backend runs on macOS; CI also runs it on Linux.
        using var tmp = new TempDir();
        using var loop = new Loop();
        var oldHome = Environment.GetEnvironmentVariable("HOME");
        var oldXdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var oldData = Environment.GetEnvironmentVariable("SHIFTBAR_DATA");
        Environment.SetEnvironmentVariable("HOME", tmp.Path);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(tmp.Path, "xdg"));
        Environment.SetEnvironmentVariable("SHIFTBAR_DATA", Path.Combine(tmp.Path, "desktop"));
        try
        {
            // Enrolled earlier is enough for the CLI to be polled.
            var store = Path.Combine(StoreSecurity.BackupRoot, "providers", "codex");
            Directory.CreateDirectory(store);
            File.WriteAllText(Path.Combine(store, "accounts.json"), "{}");
            var engine = Path.Combine(tmp.Path, "engine.sh");
            File.WriteAllText(engine, "#!/bin/sh\n" +
                "case \"$*\" in\n" +
                "  \"codex list\"*) cat <<'JSON'\n" + Listing + "\nJSON\n    ;;\n" +
                "  \"codex auto\"*) echo '{\"event\":\"switch\",\"from\":{\"number\":1,\"email\":\"synthetic1@example.invalid\"},\"to\":{\"number\":2,\"email\":\"synthetic2@example.invalid\"},\"trigger\":\"threshold\"}' ;;\n" +
                "  *) exit 1 ;;\n" +
                "esac\n");
            File.SetUnixFileMode(engine, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var claude = new Snapshot(1, 1, [new(1, "synthetic0@example.invalid", true, "ok", new Usage(new Window(5, DateTimeOffset.Now.AddHours(2)), null, null, null))]);
            var notices = new List<string>();
            await loop.Run(async () =>
            {
                using var upkeep = new BackendUpkeep(new Engine(engine), new DockSettings { AutoSwitch = true },
                    () => claude, (title, text) => notices.Add(title + " | " + text), () => Task.CompletedTask, followsLogins: false);
                await upkeep.RefreshOthersAsync();
                var codex = Assert.Contains("codex", upkeep.Others);
                Assert.Equal(["team", "plus"], codex.Accounts.Select(a => a.Plan));
                await upkeep.OthersAutoAsync();
                return true;
            });
            var notice = Assert.Single(notices);
            Assert.StartsWith("Account switched | Codex: synthetic1@example.invalid switched out", notice);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", oldHome);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", oldXdg);
            Environment.SetEnvironmentVariable("SHIFTBAR_DATA", oldData);
        }
    }
}
