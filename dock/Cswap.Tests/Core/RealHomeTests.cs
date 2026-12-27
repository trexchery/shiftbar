// Nothing touches the real profile. Three fences: the run's own environment points elsewhere (Rig/Guard),
// every World refuses a real path, and only Core/Sys.cs may ask the system where things are.
using System.Text.RegularExpressions;

namespace Cswap.Tests;

public class RealHomeTests
{
    [Fact]
    public void TheGuardRefusesTheRealStores()
    {
        Assert.NotEmpty(Guard.RealHomes);
        foreach (var real in Guard.RealHomes)
        {
            foreach (var store in new[] { ".claude", ".codex", ".grok", ".gemini", ".claude-swap-backup" })
                Assert.True(Guard.IsReal(Path.Combine(real, store, "x.json")), store);
            Assert.True(Guard.IsReal(Path.Combine(real, ".claude.json")));
            Assert.False(Guard.IsReal(Path.Combine(Guard.TempRoot, "home", ".claude")));
        }
        // This process's own variables were moved off the real profile before any test ran.
        foreach (var name in new[] { "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA" })
            Assert.StartsWith(Guard.TempRoot, Environment.GetEnvironmentVariable(name));
    }

    [Fact]
    public void AHomeThatPointsAtTheRealProfileFailsTheTest()
    {
        var home = new TestHome();
        var real = Guard.RealHomes[0];
        home.World.Env["HOME"] = home.World.Env["USERPROFILE"] = real;
        Assert.Throws<InvalidOperationException>(() => Paths.GetBackupRoot());
        home.World.Env["CLAUDE_CONFIG_DIR"] = Path.Combine(real, ".claude");
        Assert.Throws<InvalidOperationException>(() => Paths.GetClaudeConfigHome());
        Assert.NotEmpty(home.Violations);
        Assert.Throws<InvalidOperationException>(home.Dispose);
    }

    [Fact]
    public void ATestWithoutAHomeReachesNothing()
    {
        Assert.ThrowsAny<InvalidOperationException>(() => Paths.GetBackupRoot());
        Assert.ThrowsAny<IOException>(() => Sys.World.Processes.Run(new ProcessSpec("claude")));
    }

    [Fact]
    public void TheWorkingCommandsStayInTheirHome()
    {
        using var home = new TestHome();
        home.Claude.Managed(1, "a@example.com").Live("a@example.com");
        foreach (var argv in new[]
                 {
                     new[] { "config" }, ["config", "set", "ui.theme", "dark"], ["config", "--json"], ["map", "1", home.Cwd], ["map"],
                     ["unmap", home.Cwd], ["help"], ["--version"], ["bogus"],
                 })
            home.Run(argv);
        Assert.Empty(home.Violations);
    }

    [Fact]
    public void OnlyTheWorldAsksTheSystemWhereThingsAre()
    {
        var engine = Path.Combine(Python.Repository, "dock", "Cswap");
        var forbidden = new Regex(
            @"Environment\.(GetFolderPath|GetEnvironmentVariable|ExpandEnvironmentVariables|SpecialFolder|CurrentDirectory|UserName)" +
            @"|SpecialFolder\.|Directory\.GetCurrentDirectory|Path\.GetTempPath|Path\.GetTempFileName|Process\.Start\(|new HttpClient\b" +
            @"|Console\.(Out|Error|In|Write|WriteLine|Read|ReadLine|ReadKey)\b");
        // Core/Sys.cs builds the real World; Core/Processes.cs and Core/Http.cs are its seams.
        var allowed = new[] { "Sys.cs", "Processes.cs" };
        var found = Directory.EnumerateFiles(engine, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !allowed.Contains(Path.GetFileName(f)))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: Path.GetFileName(f), Line: i + 1, Text: line)))
            .Where(l => !l.Text.TrimStart().StartsWith("//", StringComparison.Ordinal) && forbidden.IsMatch(l.Text))
            .Where(l => !(l.File == "Cli.cs" && l.Text.Contains("Console.CancelKeyPress")))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}").ToList();
        Assert.Empty(found);
    }
}
