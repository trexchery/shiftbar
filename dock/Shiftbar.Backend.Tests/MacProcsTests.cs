using System.Text;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Backend.Tests;

public sealed class MacProcsTests
{
    [Theory]
    [InlineData("claude", "/Users/me/.local/share/claude/versions/2.1.9", "claude", "claude")]
    [InlineData("2.1.9", "/Users/me/.local/share/claude/versions/2.1.9", "claude --resume", "claude")]
    [InlineData("node", "/opt/homebrew/bin/node", "node /opt/homebrew/bin/codex", "codex")]
    [InlineData("node", "/opt/homebrew/bin/node", "node /opt/lib/node_modules/@anthropic-ai/claude-code/cli.js", "claude")]
    [InlineData("zsh", "/bin/zsh", "-zsh", "zsh")]
    [InlineData("node", "/opt/homebrew/bin/node", "node server.js", "node")]
    public void A_program_is_called_what_a_person_calls_it(string called, string path, string args, string name) =>
        Assert.Equal(name, MacProcs.Name(called, path, args.Split(' ')));

    [Fact]
    public void The_systems_block_is_taken_apart()
    {
        byte[] raw = [.. BitConverter.GetBytes(2), .. Encoding.UTF8.GetBytes("/bin/zsh\0\0\0\0zsh\0-c\0A=1\0B=2\0\0")];
        var (path, args, env) = MacProcs.Strings(raw);
        Assert.Equal("/bin/zsh", path);
        Assert.Equal(["zsh", "-c"], args);
        Assert.Equal(["A=1", "B=2"], env);
    }

    /// On a Mac, this very process is there with all that is asked of it.
    [Fact]
    public void A_shell_that_becomes_a_cli_is_its_window_and_one_that_becomes_a_command_stays_what_was_asked()
    {
        MacProcs.Seen Was(string name) => new(DateTime.UnixEpoch, name, name, null, [name]);
        Assert.Equal("codex", MacProcs.Became(Was("zsh"), Was("codex")).Name);
        var kept = MacProcs.Became(Was("zsh"), Was("sleep"));
        Assert.Equal(("zsh", "sleep"), (kept.Name, kept.Called));
        Assert.Equal("node", MacProcs.Became(Was("env"), Was("node")).Name);
    }

    [Fact]
    public void This_process_is_found_on_a_Mac()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var procs = new MacProcs();
        var me = procs.List()[Environment.ProcessId];
        Assert.InRange((DateTime.UtcNow - me.StartedUtc).TotalMinutes, 0, 60);
        Assert.Equal(Environment.CurrentDirectory.Replace("/private", ""), procs.Folder(me.Pid)?.Replace("/private", ""), ignoreCase: true);
        Assert.True(procs.Used(me.Pid) > TimeSpan.Zero);
        Assert.NotEmpty(procs.CommandLine(me.Pid)!);
        var here = new LocalMachine().Read();
        Assert.True(here is { Cores: > 0, RamTotal: > 1e9, DiskTotal: > 1e9 }, here.ToString());
    }
}
