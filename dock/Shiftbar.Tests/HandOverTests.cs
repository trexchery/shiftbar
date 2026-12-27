using System.Diagnostics;
using System.Text.Json;
using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

/// Carrying a stopped Claude Code window on in the next CLI in that same window: the pure pieces.
public class HandOverTests
{
    static readonly HandOverPlan Plan = new(@"C:\Tools\codex.exe", ["resume", "019a", "Continue the task."], @"C:\code\api", DateTimeOffset.UnixEpoch);

    [Fact]
    public void PowerShellGetsTheFolderAndTheCliQuoted()
    {
        Assert.Equal(@"Set-Location -LiteralPath 'C:\code\api'; & 'C:\Tools\codex.exe' 'resume' '019a' 'Continue the task.'", ConsoleNudge.Line("pwsh", Plan));
        Assert.Equal(ConsoleNudge.Line("pwsh", Plan), ConsoleNudge.Line("powershell", Plan));
        var quote = Plan with { Args = ["it's"] };
        Assert.EndsWith("'it''s'", ConsoleNudge.Line("pwsh", quote));
        Assert.Contains("'C:\\Nick\u2019\u2019s app'", ConsoleNudge.Line("pwsh", Plan with { Cwd = "C:\\Nick\u2019s app" }));
    }

    [Fact]
    public void CmdGetsTheFolderAndTheCliQuotedAndRefusesWhatItWouldExpand()
    {
        Assert.Equal(@"cd /d ""C:\code\api"" && ""C:\Tools\codex.exe"" ""resume"" ""019a"" ""Continue the task.""", ConsoleNudge.Line("cmd", Plan));
        foreach (var bad in new[] { "100%", "say \"hi\"", "a^b", "wow!" })
            Assert.Null(ConsoleNudge.Line("cmd", Plan with { Args = [bad] }));
        Assert.Null(ConsoleNudge.Line("bash", Plan));
        Assert.Null(ConsoleNudge.Line("pwsh", Plan with { Args = ["two\nlines"] }));
    }

    [Fact]
    public void ThePromptIsTheCursorAfterAGreaterThanWithNothingBelow()
    {
        string[] rows = ["Goodbye!", @"PS C:\code\api> ", ""];
        Assert.True(ConsoleNudge.AtPrompt(rows, 1, 16));
        Assert.True(ConsoleNudge.AtPrompt([@"C:\code\api>"], 0, 12));
        Assert.False(ConsoleNudge.AtPrompt(rows, 1, 5), "the cursor mid-prompt");
        Assert.False(ConsoleNudge.AtPrompt([@"PS C:\code\api> git st"], 0, 16), "something typed after it");
        Assert.False(ConsoleNudge.AtPrompt([@"PS C:\code\api> ", "  ? for shortcuts"], 0, 16), "a screen still drawn under it");
        Assert.False(ConsoleNudge.AtPrompt(["Working…"], 0, 8), "no prompt");
    }

    [Fact]
    public void WhatWasTypedIsReadAcrossWrappedRows()
    {
        Assert.Equal("abcdefgh", ConsoleNudge.TypedAfter(["PS> abcd", "efgh    ", ""], 0, 4));
        Assert.Equal("", ConsoleNudge.TypedAfter(["PS> "], 0, 4));
    }

    [Fact]
    public void TheShellIsTheNearestShellAncestorInTheSameConsole()
    {
        var parents = new Dictionary<int, int> { [10] = 9, [9] = 8, [8] = 7, [7] = 1 };
        var names = new Dictionary<int, string> { [10] = "claude", [9] = "cswap", [8] = "pwsh", [7] = "windowsterminal" };
        int? Parent(int p) => parents.TryGetValue(p, out var x) ? x : null;
        string? Name(int p) => names.GetValueOrDefault(p);
        Assert.Equal(8, ConsoleNudge.ShellOf(10, [10, 9, 8], Parent, Name)); // `cswap run` in between
        Assert.Null(ConsoleNudge.ShellOf(10, [10, 9], Parent, Name)); // the shell is in another console
        names[8] = "node";
        Assert.Null(ConsoleNudge.ShellOf(10, [10, 9, 8, 7], Parent, Name)); // no shell: the tab would close
    }

    [Fact]
    public void OnlyTheQuietAndAwayGatesAreWorthWaitingFor()
    {
        Assert.True(ConsoleNudge.HandOverWaits("refused user-active"));
        Assert.True(ConsoleNudge.HandOverWaits("refused recent-activity"));
        Assert.True(ConsoleNudge.HandOverWaits("refused no-stop"));
        Assert.False(ConsoleNudge.HandOverWaits("refused no-shell"));
        Assert.False(ConsoleNudge.HandOverWaits("sent"));
        Assert.False(ConsoleNudge.HandOverWaits("exited no-prompt"));
    }
}

/// The hand-over against a real console: a hidden cmd window runs a fake Claude Code (PowerShell drawing its box), stopped at
/// a usage limit per a synthetic session record. The helper types /exit, waits for cmd's prompt, and starts the next "CLI"
/// (PowerShell writing a file) in that same console.
[Collection("own process")]
public class HandOverIntegrationTests
{
    const string Fake = """
        param([string]$Out, [string]$Ready)
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        $rule = [string]::new([char]0x2500, [Console]::WindowWidth - 1)
        [Console]::Clear()
        [Console]::WriteLine("You've hit your limit")
        [Console]::WriteLine('')
        [Console]::WriteLine($rule)
        $row = [Console]::CursorTop
        [Console]::WriteLine('> ')
        [Console]::WriteLine($rule)
        [Console]::SetCursorPosition(2, $row)
        [IO.File]::WriteAllText($Ready, "$PID")
        $line = [Console]::ReadLine()
        [IO.File]::WriteAllText($Out, $line)
        [Console]::Clear()
        """;

    static string Helper => Path.Combine(AppContext.BaseDirectory.Replace(
        $"{Path.DirectorySeparatorChar}Shiftbar.Tests{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
        $"{Path.DirectorySeparatorChar}Shiftbar{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"), "shiftbar.exe");

    [Theory]
    [InlineData("cmd", false)]
    [InlineData("powershell", false)]
    [InlineData("powershell", true)]
    public async Task ExitsClaudeAndStartsTheNextCliInTheSameConsole(string shellName, bool kept)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var t = new TempDir();
        var script = Path.Combine(t.Path, "fake.ps1");
        File.WriteAllText(script, Fake);
        var (outFile, ready, handed) = (Path.Combine(t.Path, "out.txt"), Path.Combine(t.Path, "ready.txt"), Path.Combine(t.Path, "handed.txt"));
        var fakeLine = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Out \"{outFile}\" -Ready \"{ready}\"";
        var shell = Process.Start(new ProcessStartInfo(shellName + ".exe",
            shellName == "cmd" ? "/k " + fakeLine : $"-NoProfile -NoExit -ExecutionPolicy Bypass -Command \"& {{ {fakeLine.Replace("\"", "'")} }}\"")
        { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = t.Path })!;
        try
        {
            for (var i = 0; i < 200 && !File.Exists(ready); i++) await Task.Delay(100);
            Assert.True(File.Exists(ready), "the fake Claude Code never drew its box");
            await Task.Delay(200);
            using var fake = Process.GetProcessById(int.Parse(File.ReadAllText(ready).Trim()));
            var home = Path.Combine(t.Path, "home");
            var claude = Path.Combine(home, ".claude");
            Directory.CreateDirectory(Path.Combine(claude, "sessions"));
            var cwd = t.Path;
            File.WriteAllText(Path.Combine(claude, "sessions", $"{fake.Id}.json"), JsonSerializer.Serialize(new
            {
                pid = fake.Id, sessionId = "s1", cwd, status = "idle", kind = "interactive",
                procStart = fake.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(),
            }));
            var project = Path.Combine(claude, "projects", System.Text.RegularExpressions.Regex.Replace(cwd, "[^A-Za-z0-9]", "-"));
            Directory.CreateDirectory(project);
            var transcript = Path.Combine(project, "s1.jsonl");
            // Its own turn stopped at the limit after it started; nothing since; quiet for five minutes.
            var at = DateTimeOffset.UtcNow;
            var stamp = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            // `kept`: no stop, only an idle window whose owner wants it on its own account.
            File.WriteAllText(transcript, kept ? JsonSerializer.Serialize(new
            {
                type = "assistant", timestamp = stamp, message = new { role = "assistant", stop_reason = "end_turn", content = new[] { new { type = "text", text = "Done." } } },
            }) + "\n" : JsonSerializer.Serialize(new
            {
                type = "assistant", timestamp = stamp, apiError = "usage_limit_reached", isApiErrorMessage = true,
                apiErrorParams = new { rate_limit_info = new { status = "rejected", resetsAt = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds(), rateLimitType = "five_hour" } },
                message = new { role = "assistant", model = "<synthetic>", content = new[] { new { type = "text", text = "You've hit your 5-hour limit" } } },
            }) + "\n");
            File.SetLastWriteTimeUtc(transcript, DateTime.UtcNow.AddMinutes(-5));
            var plan = new HandOverPlan(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                ["-NoProfile", "-Command", $"Set-Content -LiteralPath '{handed}' -Value handed"], cwd, kept ? null : DateTimeOffset.Parse(stamp), kept ? Path.Combine(t.Path, "profile") : null);
            var result = await ConsoleNudge.HandOverAsync(Helper, fake.Id, "s1", plan, manual: true,
                new Dictionary<string, string> { ["USERPROFILE"] = home }, Path.Combine(t.Path, "plans"));
            Assert.Equal("sent", result);
            Assert.Equal("/exit", File.ReadAllText(outFile));
            for (var i = 0; i < 100 && !File.Exists(handed); i++) await Task.Delay(100);
            Assert.True(File.Exists(handed), "the next CLI never ran in that console");
            Assert.False(shell.HasExited, "the window stays open: its shell took it back");
            Assert.Empty(Directory.GetFiles(Path.Combine(t.Path, "plans")));
            if (kept) Assert.Equal(File.ReadAllText(transcript), File.ReadAllText(Path.Combine(t.Path, "profile", "projects", Path.GetFileName(project), "s1.jsonl")));
        }
        finally
        {
            try { shell.Kill(entireProcessTree: true); shell.WaitForExit(5000); } catch (InvalidOperationException) { }
            shell.Dispose();
        }
    }
}
