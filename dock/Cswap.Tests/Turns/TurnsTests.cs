// tests/test_turns.py: `cswap check`: shares, waiting, exit codes, history and the agents' instruction files.
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class TurnsTests
{
    private const long GB = 1L << 30;

    private sealed class Checks : IDisposable
    {
        public RealHome Real { get; } = new();
        public Queue Queue { get; }
        public TestHome Home => Real.Home;

        public Checks()
        {
            Home.World.Local<TurnsHooks>().Reading = () => (20 * GB, 32 * GB);
            Queue = new Queue(cores: 12);
        }

        public JsonObject Put(string name, double queued, int workers = 0, bool waiting = false, long? pid = null)
        {
            var record = new JsonObject
            {
                ["id"] = name, ["pid"] = pid ?? Environment.ProcessId, ["queued"] = queued, ["start"] = queued, ["workers"] = workers, ["waiting"] = waiting,
            };
            Queue.Hold(record);
            Queue.Write(record);
            return record;
        }

        public int Run(string command, int? workers = null, double timeout = 3600, double maxWait = 600, string? why = null) =>
            Turns.Run(command, why, workers, timeout, queue: Queue, maxWait: maxWait);

        public void Dispose() => Real.Dispose();
    }

    private static Func<(long, long)?> Plenty => () => (20 * GB, 32 * GB);

    [Fact]
    public void SomeCoresAlwaysStayFree() =>
        Assert.Equal([1, 1, 3, 6, 10, 20], new[] { 1, 2, 4, 8, 12, 24 }.Select(n => Turns.Budget(n)).ToArray());

    [Fact]
    public void ALoneCheckLeavesRoomForTheNext()
    {
        using var c = new Checks();
        var first = c.Put("a", 1, waiting: true);
        Assert.Equal(4, c.Queue.Grant(first, reading: Plenty)); // never seen: most commands keep one core busy
        c.Put("a", 1, workers: 6);
        Assert.Equal(4, c.Queue.Grant(c.Put("b", 2, waiting: true), reading: Plenty));
        c.Put("b", 2, workers: 4);
        Assert.Equal(0, c.Queue.Grant(c.Put("c", 3, waiting: true), reading: Plenty));
    }

    [Fact]
    public void FirstComeFirstServedAndTheFreeShareIsSplit()
    {
        using var c = new Checks();
        var first = c.Put("a", 1, waiting: true);
        var second = c.Put("b", 2, waiting: true);
        Assert.Equal(0, c.Queue.Grant(second, reading: Plenty));
        Assert.Equal(4, c.Queue.Grant(first, reading: Plenty));
        c.Put("z", 0, workers: 6);
        Assert.Equal(2, c.Queue.Grant(first, reading: Plenty));
        Assert.Equal(2, c.Queue.Grant(first, most: 2, reading: Plenty));
    }

    [Fact]
    public void ACheckCountsForWhatItUses()
    {
        using var c = new Checks(); // 10 of 12 cores
        var now = Sys.Time();
        var a = c.Put("a", now - 20, workers: 9);
        a["uses"] = 1.0;
        c.Queue.Write(a);
        var next = c.Put("b", now, waiting: true);
        Assert.Equal(0, c.Queue.Grant(next, reading: Plenty)); // it may only be warming up
        a["start"] = now - 60;
        c.Queue.Write(a);
        Assert.Equal(4, c.Queue.Grant(next, reading: Plenty));
        a["uses"] = 11.0; // it does not keep to its share
        c.Queue.Write(a);
        Assert.Equal(0, c.Queue.Grant(next, reading: Plenty));
    }

    [Fact]
    public void AKnownCommandGetsWhatItCanUse()
    {
        using var c = new Checks();
        var first = c.Put("a", 1, waiting: true);
        Queue.Offer Of(Known known, int? most = null) => c.Queue.Here(first, most, Plenty, known);
        Assert.Equal(new(6, 6), Of(new(100, 3.8, 4))); // kept all four busy: more
        Assert.Equal(new(4, 1), Of(new(100, 0.9, 4))); // may wait on many things at once, but takes one core
        Assert.Equal(new(6, 2), Of(new(100, 1.4, 8)));
        Assert.Equal(new(3, 3), Of(new(100, 3.8, 4), most: 3));
        c.Put("z", 0, workers: 9);
        Assert.Equal(new(4, 1), Of(new(100, 0.9, 4))); // one core is left, and one is all it needs
        Assert.Equal(new(0, 0), Of(new(100, 3.8, 4)));
    }

    [Fact]
    public void ASmallCheckPassesOnlyWhereNobodyWaitsLongerForIt()
    {
        using var c = new Checks();
        var now = Sys.Time();
        var long_ = c.Put("a", now - 10, workers: 9);
        c.Put("b", now - 5, waiting: true); // needs two cores, one is free
        var small = c.Put("c", now, waiting: true);
        var known = new Known(20, 0.9, 4);
        Assert.Equal(0, c.Queue.Here(small, null, Plenty, known).Jobs); // nobody knows when the long one ends
        long_["estimate"] = 25.0;
        c.Queue.Write(long_);
        Assert.Equal(0, c.Queue.Here(small, null, Plenty, known).Jobs); // in 15 s: too soon
        long_["estimate"] = 60.0;
        c.Queue.Write(long_);
        Assert.Equal(1, c.Queue.Here(small, null, Plenty, known).Holds);
        Assert.Equal(0, c.Queue.Here(small, null, Plenty, new(20, 3.9, 4)).Jobs);
        long_["workers"] = 8;
        c.Queue.Write(long_);
        Assert.Equal(0, c.Queue.Here(small, null, Plenty, known).Jobs); // two are free: it is the other's turn
        long_["workers"] = 9;
        c.Queue.Write(long_);
        Assert.Equal(1, c.Queue.Here(small, null, Plenty, known).Holds);
        var other = c.Put("b", now - 5, waiting: true);
        other["one"] = true;
        c.Queue.Write(other);
        Assert.Equal(0, c.Queue.Here(small, null, Plenty, known).Jobs); // one core is all the other needs too
    }

    [Fact]
    public void ABigCheckWaitsForCoresThatComeFreeSoon()
    {
        using var c = new Checks();
        var now = Sys.Time();
        var other = c.Put("a", now, workers: 8);
        var big = c.Put("b", now, waiting: true);
        int Jobs(Known known) => c.Queue.Here(big, null, Plenty, known).Jobs;
        var known = new Known(100, 3.9, 4);
        Assert.Equal(2, Jobs(known)); // nobody knows when the other one ends
        other["estimate"] = 5.0;
        c.Queue.Write(other);
        Assert.Equal(0, Jobs(known)); // in 5 s there are six workers for it instead of two
        Assert.Equal(2, Jobs(new(4, 3.9, 4))); // over before that pays
        Assert.True(Jobs(new(100, 0.9, 4)) > 0); // one core is all it takes
        other["estimate"] = 300.0;
        c.Queue.Write(other);
        Assert.Equal(2, Jobs(known));
    }

    [Fact]
    public void ABigCheckNeverStartsWithASliverAmongOthersOfUnknownSize()
    {
        using var c = new Checks();
        var now = Sys.Time();
        var big = c.Put("a", now, waiting: true);
        for (var i = 0; i < 7; i++) c.Put($"b{i}", now + 1 + i, waiting: true); // ran only on another computer: nobody knows their size
        var known = new Known(13.3, 10.55, 13);
        Queue.Offer Offer() => c.Queue.Here(big, null, Plenty, known);
        Assert.True(Offer().Jobs >= 4, $"{Offer().Jobs}");
        var other = c.Put("z", now, workers: 8);
        other["estimate"] = 10.0;
        c.Queue.Write(other);
        Assert.Equal(0, Offer().Jobs); // two are free now, more in 10 s
        Assert.Equal(140, known.Lasts(1), 0);
        Assert.Equal(13.3, known.Lasts(12), 0);
        Assert.True(known.Lasts(26) < 13.3);
    }

    [Fact]
    public void TheFiguresOfACommandBelongToOneRun()
    {
        using var c = new Checks();
        var history = new History(c.Queue.Base);
        for (var i = 0; i < 4; i++) history.Record("k", 100, 4, (3.8, 100));
        history.Record("k", 55, 8, (7.5, 300));
        Assert.Equal(new Known(55, 7.5, 8, 300), history.Known("k"));
        Assert.Equal(new Known(55, 7.5, 8, 300), new History(c.Queue.Base).Known("k"));
        new History(c.Queue.Base).Record("k", 30, 16, (15, 400)); // another check's: read again
        Assert.Equal(new Known(30, 15, 16, 400), history.Known("k"));
    }

    [Fact]
    public void OtherProgramsAndThePersonCount()
    {
        using var c = new Checks();
        var hooks = c.Home.World.Local<TurnsHooks>();
        var (busy, idle) = (0.0, 0.0);
        (hooks.Busy, hooks.Idle) = (() => busy, () => idle);
        var first = c.Put("a", 1, waiting: true);
        var wide = new Known(100, 12, 12);
        int Jobs() => c.Queue.Here(first, null, Plenty, wide).Jobs;
        Assert.Equal(5, Jobs()); // 8 of 12 while someone is here
        busy = 4;
        Assert.Equal(5, Jobs()); // what is kept free covers it
        busy = 7;
        Assert.Equal(5, Jobs());
        busy = 12;
        Assert.Equal(4, Jobs()); // half the room is always for checks: they give way by their low priority
        (busy, idle) = (0, 3600);
        Assert.Equal(8, Jobs()); // nobody here: all 12
        c.Put("z", 0, workers: 4);
        busy = 12;
        Assert.Equal(2, Jobs());
        c.Put("y", 0, workers: 5);
        Assert.Equal(0, Jobs());
    }

    [Fact]
    public void ABigCheckGetsMoreThanTheSmallOnesBesideIt()
    {
        using var c = new Checks();
        var big = c.Put("a", 1, waiting: true);
        foreach (var i in Enumerable.Range(0, 5))
        {
            var small = c.Put($"b{i}", 2 + i, waiting: true);
            small["work"] = 5.0;
            c.Queue.Write(small);
        }
        Assert.Equal(6, c.Queue.Here(big, null, Plenty, new(12, 4, 4)).Jobs); // 48 of 73 core seconds, and never more than 0.6 of the room
        Assert.Equal(4, c.Queue.Here(big, null, Plenty, new(12)).Jobs); // of unknown size: taken for a middling one
    }

    [Fact]
    public void MemoryACheckIsKnownToTakeIsKeptForIt()
    {
        using var c = new Checks();
        Func<(long, long)?> some = () => (8 * GB, 32 * GB);
        var a = c.Put("a", Sys.Time(), workers: 2);
        var b = c.Put("b", Sys.Time() + 1, waiting: true);
        Assert.Equal(4, c.Queue.Grant(b, reading: some));
        a["mb"] = 6000.0; // it will take six and has hardly begun
        c.Queue.Write(a);
        Assert.Equal(0, c.Queue.Grant(b, reading: some));
        a["mbNow"] = 5900.0; // now the reading has it
        c.Queue.Write(a);
        Assert.Equal(4, c.Queue.Grant(b, reading: some));
        Assert.Equal(0, c.Queue.Here(b, null, some, new(9, 1, 1, 5000)).Jobs);
    }

    [Fact]
    public void WhatACheckUsesIsMeasuredToldAndRemembered()
    {
        using var c = new Checks();
        var hooks = c.Home.World.Local<TurnsHooks>();
        var began = Stopwatch.StartNew();
        (hooks.Meter, hooks.MeterEvery) = (() => (began.Elapsed.TotalSeconds * 3, 512), 100);
        JsonObject? seen = null;
        hooks.Spawn = (_, _, _, _) =>
        {
            Thread.Sleep(1300);
            seen = c.Queue.Records().Single();
            return 0;
        };
        Assert.Equal(0, c.Run("x"));
        Assert.InRange(seen!["uses"].Num()!.Value, 2.5, 4);
        Assert.Equal(512, seen["mbNow"].Num());
        var known = new History(c.Queue.Base).Known(Turns.HistoryKey(c.Home.Cwd, "x"))!;
        Assert.InRange(known.Cores!.Value, 2.5, 3.5);
        Assert.Equal((4, 512, true), (known.Workers, known.Mb, known.Scales));
    }

    [Fact]
    public void ProcessesAreCountedWithAllBelowThem()
    {
        var (cores, mb) = Meter.Under("  1 0 1024 1.0\n 10 1 2048 50,5\n 11 10 1024 100.0\n 12 11 1024 99.5\n 13 1 9999 400\n junk\n", 10);
        Assert.Equal((1.995, 2.0), (Math.Round(cores, 3), mb));
    }

    [Fact]
    public void AFullMemoryHoldsEvenAnOldCheckWhileOthersRun()
    {
        using var c = new Checks();
        var free = GB / 2;
        c.Home.World.Local<TurnsHooks>().Reading = () => (free, 32 * GB);
        var a = c.Put("a", 1, workers: 1);
        var b = c.Put("b", 2, waiting: true);
        Assert.True(c.Queue.Critical(b));
        free = 2 * GB;
        Assert.False(c.Queue.Critical(b));
        free = 0;
        c.Queue.Drop(a);
        Assert.False(c.Queue.Critical(b));
    }

    [Fact]
    public void ShortMemoryHoldsASecondCheckButNeverTheOnlyOne()
    {
        using var c = new Checks();
        Func<(long, long)?> little = () => (GB, 32 * GB);
        var first = c.Put("a", 1, waiting: true);
        Assert.Equal(4, c.Queue.Grant(first, reading: little));
        c.Put("a", 1, workers: 2);
        Assert.Equal(0, c.Queue.Grant(c.Put("b", 2, waiting: true), reading: little));
    }

    [Fact]
    public void ARecordWhoseProcessIsGoneFreesItsShare()
    {
        using var c = new Checks();
        using var gone = Process.Start(new ProcessStartInfo("git", "--version") { RedirectStandardOutput = true })!;
        gone.WaitForExit();
        c.Put("a", 1, workers: 10, pid: gone.Id);
        Assert.Equal(4, c.Queue.Grant(c.Put("b", 2, waiting: true), reading: Plenty));
        Assert.False(File.Exists(Paths.Join(c.Queue.Live, "a.json")));
    }

    [Fact]
    public void ExitCodeShareAndRecordWhileItRuns()
    {
        using var c = new Checks();
        c.Home.World.Env["CLAUDE_CODE_SESSION_ID"] = "made-up-chat";
        c.Home.World.Env["OMP_NUM_THREADS"] = "2";
        var folder = c.Real.Folder("seen").Replace('\\', '/');
        Assert.Equal(7, c.Run($"cp \"$SHIFTBAR_CHECKS\"/live/*.json '{folder}/record'; echo \"$CHECK_JOBS $OMP_NUM_THREADS\" > '{folder}/jobs'; exit 7", why: "Unit tests"));
        var record = PyJson.ParseObject(File.ReadAllText(folder + "/record"))!;
        Assert.Equal(("Unit tests", "claude", "made-up-chat", 4L, false),
            (record["label"].Str()!, record["cli"].Str()!, record["session"].Str()!, record["workers"].Int()!.Value, record["waiting"].Truthy()));
        Assert.Equal("4 2", File.ReadAllText(folder + "/jobs").Trim());
        Assert.Empty(c.Queue.Records());
        Assert.False(File.Exists(Paths.Join(c.Queue.Base, "times.json"))); // a failed run says nothing about how long it takes
    }

    [Fact]
    public void ACheckWaitsForTheOneBeforeIt()
    {
        using var c = new Checks();
        var marks = Paths.Join(c.Home.Root, "marks");
        c.Home.World.Local<TurnsHooks>().Spawn = (_, _, env, _) =>
        {
            File.WriteAllText(marks, env["CHECK_JOBS"]);
            return 0;
        };
        var blocker = c.Put("a", 1, workers: 10);
        var code = -1;
        var running = new Thread(() => code = c.Run("x"));
        running.Start();
        for (var i = 0; i < 300 && c.Queue.Records().Count < 2; i++) Thread.Sleep(100);
        Thread.Sleep(1200);
        Assert.False(File.Exists(marks));
        Assert.Equal([false, true], c.Queue.Records().Select(r => r["waiting"].Truthy()).ToArray());
        c.Queue.Drop(blocker);
        Assert.True(running.Join(20000));
        Assert.Equal(0, code);
        Assert.True(File.Exists(marks));
        Assert.Contains("waiting for a turn", c.Home.Stderr);
    }

    [Fact]
    public void ItStartsInTheEndEvenWhenNoRoomComes()
    {
        using var c = new Checks();
        c.Put("a", 1, workers: 10);
        c.Home.World.Local<TurnsHooks>().Spawn = (_, _, env, _) => int.Parse(env["CHECK_JOBS"]) + 40;
        Assert.Equal(41, c.Run("x", maxWait: 0.1));
    }

    [Fact]
    public void ACheckInsideACheckRunsAtOnce()
    {
        using var c = new Checks();
        c.Put("a", 1, workers: 10);
        c.Home.World.Env[Turns.Nested] = "a";
        Assert.Equal(3, c.Run("exit 3"));
    }

    [Fact]
    public void ACheckIsStoppedAtItsTimeLimit()
    {
        using var c = new Checks();
        var started = Stopwatch.StartNew();
        Assert.Equal(124, c.Run("sleep 30", timeout: 1));
        Assert.True(started.Elapsed.TotalSeconds < 15);
        Assert.Contains("stopped after", c.Home.Stderr);
    }

    [Fact]
    public void TimesAreKeptByHashOnly()
    {
        using var c = new Checks();
        Assert.Equal(0, c.Run("echo secretword"));
        Assert.Equal("secretword", c.Home.Stdout.Trim());
        var text = File.ReadAllText(Paths.Join(c.Queue.Base, "times.json"));
        Assert.DoesNotContain("secretword", text);
        Assert.NotNull(new History(c.Queue.Base).Estimate(Turns.HistoryKey(c.Home.Cwd, "echo secretword")));
    }

    /// <summary>A real `cswap check`, stopped hard: the command under it must not live on.</summary>
    [Fact]
    public void EverythingItStartedEndsWithIt()
    {
        if (!OperatingSystem.IsWindows() || RealHome.Program() is not { } program) return; // needs Cswap.Cli built
        using var c = new Checks();
        var beat = Paths.Join(c.Home.Root, "beat").Replace('\\', '/');
        var info = new ProcessStartInfo(program[0]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = c.Home.Cwd };
        foreach (var argument in new[] { program[1], "check", $"while :; do echo x >> '{beat}'; sleep 0.1; done" }) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var (k, v) in c.Home.World.Env) info.Environment[k] = v;
        using var check = Process.Start(info)!;
        try
        {
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(beat) && deadline.Elapsed.TotalSeconds < 30) Thread.Sleep(100);
            Assert.True(File.Exists(beat));
        }
        finally
        {
            check.Kill();
            check.WaitForExit(10000);
        }
        Thread.Sleep(1000);
        var size = new FileInfo(beat).Length;
        Thread.Sleep(1000);
        Assert.Equal(size, new FileInfo(beat).Length);
    }

    // ---- the agents' instructions

    private sealed class Clis : IDisposable
    {
        public TestHome Home { get; } = new();
        public string Root { get; }

        public Clis()
        {
            Root = Paths.Join(Home.Root, "clis");
            foreach (var name in new[] { ".claude", ".codex", ".gemini" }) Directory.CreateDirectory(Paths.Join(Root, name));
        }

        public string File_(string cli) => Turns.InstructionFiles(Root).First(f => f.Cli == cli).File;
        public void Dispose() => Home.Dispose();
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void SetupThenUndoLeavesEveryFileAsItWas()
    {
        using var c = new Clis();
        var mine = Bytes("# My rules\r\n\r\nBe brief. Ünïcode stays.\r\n");
        var claude = Paths.Join(c.Root, ".claude", "CLAUDE.md");
        File.WriteAllBytes(claude, mine);
        Assert.False(Turns.IsSetUp(c.Root));
        var (changed, left) = Turns.SetUp(true, c.Root, "C:/x/cswap.exe");
        Assert.Empty(left);
        Assert.Equal([".claude", ".codex", ".gemini"], changed.Select(f => Paths.Name(Paths.Parent(f))).Order().ToArray()); // Grok is not installed here
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(claude));
        Assert.StartsWith("# My rules\r\n", text);
        Assert.Contains("'C:/x/cswap.exe' check 'npm test'", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        Assert.True(Turns.IsSetUp(c.Root));
        var again = Turns.SetUp(true, c.Root, "C:/x/cswap.exe");
        Assert.Equal((0, 0), (again.Changed.Count, again.Left.Count)); // nothing new to say
        Turns.SetUp(true, c.Root, "C:/moved/cswap.exe");
        Assert.Equal(1, File.ReadAllText(claude).Split(Turns.BeginMark).Length - 1);
        Turns.SetUp(false, c.Root);
        Assert.Equal(mine, File.ReadAllBytes(claude));
        Assert.False(File.Exists(Paths.Join(c.Root, ".codex", "AGENTS.md"))); // it held only our part
    }

    [Fact]
    public void TextAddedAfterOurPartSurvivesTheUndo()
    {
        using var c = new Clis();
        Turns.SetUp(true, c.Root, "cswap");
        var file = Paths.Join(c.Root, ".codex", "AGENTS.md");
        File.AppendAllText(file, "\nMine, later.\n");
        Turns.SetUp(false, c.Root);
        Assert.Equal("Mine, later.", File.ReadAllText(file).Trim());
    }

    [Fact]
    public void AFileThatIsNotTextIsLeftAlone()
    {
        using var c = new Clis();
        var file = Paths.Join(c.Root, ".codex", "AGENTS.md");
        byte[] raw = [0xff, 0xfe, 0x00, (byte)'b', (byte)'a', (byte)'d'];
        File.WriteAllBytes(file, raw);
        var (_, left) = Turns.SetUp(true, c.Root, "cswap");
        Assert.Equal(raw, File.ReadAllBytes(file));
        Assert.Contains(left, why => why.EndsWith("it is not plain text"));
    }

    [Fact]
    public void StatusListsTheChecks()
    {
        using var c = new Checks();
        var record = new JsonObject
        {
            ["id"] = "a", ["pid"] = Environment.ProcessId, ["queued"] = 1, ["start"] = Sys.Time() - 5, ["workers"] = 3, ["label"] = "Unit tests",
        };
        c.Queue.Hold(record);
        c.Queue.Write(record);
        Assert.Equal(0, Turns.Main(["--status"]));
        Assert.Contains("Unit tests  (3 workers, 5s)", c.Home.Stdout);
        c.Home.ClearOutput();
        Turns.Main(["--status", "--json"]);
        Assert.Equal("a", PyJson.ParseObject(c.Home.Stdout)!["runs"]![0]!["id"].Str());
        c.Queue.Drop(record);
    }

    [Theory]
    [InlineData(Turns.BeginMark)]
    [InlineData(Turns.EndMark)]
    public void WithOneMarkerGoneNothingOfThePersonsIsTouched(string missing)
    {
        using var c = new Clis();
        var file = c.File_("claude");
        Turns.SetUp(true, c.Root, "cswap");
        File.WriteAllText(file, File.ReadAllText(file).Replace(missing, "") + "\nMy own notes.\n", new UTF8Encoding(false));
        var before = File.ReadAllBytes(file);
        foreach (var on in new[] { true, true, false })
        {
            var (_, left) = Turns.SetUp(on, c.Root, "cswap");
            Assert.Contains(left, why => why.Contains(file));
            Assert.Equal(before, File.ReadAllBytes(file));
        }
    }

    [Fact]
    public void EveryCopyOfOurPartGoes()
    {
        using var c = new Clis();
        var file = c.File_("claude");
        var part = Turns.Instructions("cswap");
        File.WriteAllBytes(file, Bytes($"\n\n{part}\n\nbetween\n\n{part}\n"));
        Turns.SetUp(false, c.Root, "cswap");
        var after = File.ReadAllText(file);
        Assert.DoesNotContain(Turns.BeginMark, after);
        Assert.Contains("between", after);
    }

    [Theory]
    [InlineData("\u00ef\u00bb\u00bf# Mine\r\none\ntwo")]
    [InlineData("# Mine\n\n\n\n")]
    [InlineData("no end of line")]
    [InlineData("a\r\nb\r\n")]
    public void TheUndoGivesBackEveryByte(string bytes)
    {
        using var c = new Clis();
        var file = c.File_("claude");
        var raw = Encoding.Latin1.GetBytes(bytes);
        File.WriteAllBytes(file, raw);
        Turns.SetUp(true, c.Root, "cswap");
        Assert.NotEqual(raw, File.ReadAllBytes(file));
        Turns.SetUp(false, c.Root, "cswap");
        Assert.Equal(raw, File.ReadAllBytes(file));
    }

    [Fact]
    public void AFileThatCannotBeWrittenStopsNoneOfTheOthers()
    {
        if (!OperatingSystem.IsWindows()) return; // a read-only file is replaced all the same elsewhere
        using var c = new Clis();
        var first = c.File_("claude");
        File.WriteAllText(first, "mine\n");
        File.SetAttributes(first, FileAttributes.ReadOnly);
        try
        {
            var (changed, left) = Turns.SetUp(true, c.Root, "cswap");
            Assert.DoesNotContain(first, changed);
            Assert.Single(left);
            Assert.True(changed.Count >= 1);
        }
        finally { File.SetAttributes(first, FileAttributes.Normal); }
    }

    [Fact]
    public void ARecordLeftByAKilledCheckDoesNotCountThoughItsNumberLives()
    {
        using var c = new Checks();
        var stale = new JsonObject { ["id"] = "z", ["pid"] = Environment.ProcessId, ["queued"] = 0, ["start"] = 0, ["workers"] = 0, ["waiting"] = true };
        c.Queue.Write(stale); // nobody holds its lock
        Assert.True(c.Queue.Grant(c.Put("a", 1, waiting: true), reading: Plenty) > 0);
    }

    [Fact]
    public void WithoutAQueueFolderTheCommandStillRuns()
    {
        using var c = new Checks();
        var file = Paths.Join(c.Home.Root, "file");
        File.WriteAllText(file, "x");
        c.Home.World.Env["SHIFTBAR_CHECKS"] = Paths.Join(file, "checks");
        Assert.Equal(7, Turns.Run("exit 7", queue: new Queue(cores: 12)));
        Assert.Contains("without a turn", c.Home.Stderr);
    }

    [Theory]
    [InlineData(@"printf '%s\n' 'a\\b'")]
    [InlineData(@"printf %s\\n a b")]
    [InlineData("echo one\necho two")]
    [InlineData("echo \"a 'b' $((1+2))\"")]
    [InlineData("echo 'x  y' | cat")]
    public void ACommandReachesTheShellAsWritten(string command)
    {
        using var c = new Checks();
        var (start, _, _) = Turns.ShellCommand("true");
        if (start is null) return; // no bash here
        var script = Paths.Join(c.Home.Root, "same.sh");
        File.WriteAllBytes(script, Bytes(command));
        var want = Sys.World.Processes.Run(new ProcessSpec(start[0], script.Replace('\\', '/'))).Stdout;
        Assert.Equal(0, c.Run(command));
        Assert.Equal(want, c.Home.Stdout.Replace("\r\n", "\n"));
    }

    [Fact]
    public void WhatIgnoresTheFirstSignalIsEndedAllTheSame()
    {
        if (OperatingSystem.IsWindows()) return; // signals
        using var c = new Checks();
        var mark = Paths.Join(c.Home.Root, "mark");
        Assert.Equal(124, c.Run($"trap '' TERM; (trap '' TERM; while :; do date > {mark}; sleep 0.1; done) & wait", timeout: 1));
        Thread.Sleep(300);
        File.Delete(mark);
        Thread.Sleep(500);
        Assert.False(File.Exists(mark));
        Assert.Equal(139, c.Run("kill -SEGV $$"));
    }

    [Fact]
    public void TheUndoNeverJoinsTwoOfThePersonsLines()
    {
        using var c = new Clis();
        var file = c.File_("claude");
        File.WriteAllBytes(file, Bytes("above"));
        Turns.SetUp(true, c.Root, "/x/cswap");
        File.WriteAllBytes(file, Bytes(File.ReadAllText(file).TrimEnd('\n') + "\nbelow\n"));
        Turns.SetUp(false, c.Root, "/x/cswap");
        Assert.Equal(Bytes("above\nbelow\n"), File.ReadAllBytes(file));
    }

    [Fact]
    public void APathWithAnApostropheIsQuotedForBothShells()
    {
        using var home = new TestHome();
        var said = Turns.Instructions("/Users/o'neil/cswap");
        Assert.Contains("'/Users/o'\\''neil/cswap' check", said);
        Assert.Contains("& '/Users/o''neil/cswap' check", said);
    }

    [Fact]
    public void ASecretInACommandIsNotInTheQueue()
    {
        using var c = new Checks();
        var seen = new List<string>();
        c.Home.World.Local<TurnsHooks>().Spawn = (_, _, _, _) =>
        {
            seen.AddRange(c.Queue.Records().Select(r => r["command"].Str()!));
            return 0;
        };
        c.Run("MY_TOKEN=" + "abc12345 true");
        Assert.Equal(["MY_TOKEN=*** true"], seen);
    }

    [Fact]
    public void TwoCopiesOfOurPartLeaveTheLinesApart()
    {
        using var c = new Clis();
        var file = c.File_("claude");
        var part = Turns.Instructions("/x/cswap");
        File.WriteAllBytes(file, Bytes($"Rule A\n{part}\n{part}\nRule B\n"));
        Turns.SetUp(false, c.Root, "/x/cswap");
        Assert.Equal(Bytes("Rule A\nRule B\n"), File.ReadAllBytes(file));
    }
}
