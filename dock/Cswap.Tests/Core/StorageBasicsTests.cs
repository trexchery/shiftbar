// tests/test_storage_basics.py: paths, fsutil, locking, models, mappings, logging.
using System.Diagnostics;

namespace Cswap.Tests;

public class StorageBasicsTests
{
    [Fact]
    public void ConfigHomeDefaultOverrideAndEmpty()
    {
        using var home = new TestHome();
        var alt = Path.Combine(home.Root, "alt");
        Assert.Equal(home.In(".claude"), Paths.GetClaudeConfigHome());
        home.World.Env["CLAUDE_CONFIG_DIR"] = alt;
        Assert.Equal(alt, Paths.GetClaudeConfigHome());
        Assert.Equal(home.In(".claude"), Paths.GetDefaultClaudeConfigHome());
        Assert.Equal(Path.Combine(alt, ".credentials.json"), Paths.GetCredentialsPath());
        home.World.Env["CLAUDE_CONFIG_DIR"] = "";
        Assert.Equal(home.In(".claude"), Paths.GetClaudeConfigHome());
    }

    [Fact]
    public void GlobalConfigDefaultAndEnv()
    {
        using var home = new TestHome();
        var alt = Path.Combine(home.Root, "alt");
        Assert.Equal(home.In(".claude.json"), Paths.GetGlobalConfigPath());
        home.World.Env["CLAUDE_CONFIG_DIR"] = alt;
        Assert.Equal(Path.Combine(alt, ".claude.json"), Paths.GetGlobalConfigPath());
        Assert.Equal(home.In(".claude.json"), Paths.GetDefaultGlobalConfigPath());
    }

    [Fact]
    public void PickGlobalConfigRules()
    {
        using var home = new TestHome();
        var legacy = home.In(".config.json");
        var modern = home.In(".claude.json");
        Assert.Equal(modern, Paths.PickGlobalConfig(legacy, modern));
        File.WriteAllText(legacy, "{}");
        Assert.Equal(legacy, Paths.PickGlobalConfig(legacy, modern));
        File.WriteAllText(legacy, "");
        Assert.Equal(legacy, Paths.PickGlobalConfig(legacy, modern));
        File.WriteAllText(modern, "{}");
        Assert.Equal(modern, Paths.PickGlobalConfig(legacy, modern));
        File.SetAttributes(legacy, FileAttributes.ReadOnly);
        File.Delete(modern);
        Assert.Equal(modern, Paths.PickGlobalConfig(legacy, modern));
        File.SetAttributes(legacy, FileAttributes.Normal);
        File.Delete(legacy);
        Directory.CreateDirectory(legacy);
        Assert.Equal(modern, Paths.PickGlobalConfig(legacy, modern));
    }

    [Fact]
    public void BackupRootIsNotCreated()
    {
        using var home = new TestHome();
        Assert.Equal(home.In(".claude-swap-backup"), Paths.GetBackupRoot());
        Assert.False(Directory.Exists(Paths.GetBackupRoot()));
    }

    private static IOException Contention(int code) => new("busy", unchecked((int)0x80070000) | code);

    [Theory]
    [InlineData(5)]
    [InlineData(32)]
    [InlineData(33)]
    public void RetriesWindowsContention(int code)
    {
        using var home = new TestHome(Platform.Windows);
        var calls = 0;
        FsUtil.WithRetry(() => ++calls < 3 ? throw Contention(code) : 0);
        Assert.Equal(3, calls);
        Assert.Equal([0.002, 0.004], home.Clock.Sleeps);
    }

    [Fact]
    public void RetryBudgetExhaustionRethrowsAndDelayIsCapped()
    {
        using var home = new TestHome(Platform.Windows);
        Assert.Throws<IOException>(() => FsUtil.WithRetry<int>(() => throw Contention(32), attempts: 12));
        Assert.Equal(0.25, home.Clock.Sleeps.Max());
        Assert.Equal(11, home.Clock.Sleeps.Count);
    }

    [Fact]
    public void OtherErrorsAndPosixDoNotRetry()
    {
        using var home = new TestHome(Platform.Windows);
        var calls = 0;
        Assert.Throws<FileNotFoundException>(() => FsUtil.WithRetry<int>(() => { calls++; throw new FileNotFoundException("gone"); }));
        home.World.Platform = Platform.MacOS;
        Assert.Throws<IOException>(() => FsUtil.WithRetry<int>(() => { calls++; throw Contention(32); }));
        Assert.Equal(2, calls);
        Assert.Throws<ValueError>(() => FsUtil.ReadTextWithRetry(home.In("x"), attempts: 0));
        Assert.Throws<ValueError>(() => FsUtil.ReplaceWithRetry(home.In("x"), home.In("y"), attempts: 0));
    }

    [Fact]
    public void ReadTextIsStrictUtf8WithUniversalNewlines()
    {
        using var home = new TestHome();
        var path = home.In("f.txt");
        File.WriteAllBytes(path, [0xef, 0xbb, 0xbf, (byte)'a', 13, 10, (byte)'b', 13, 0xc3, 0xa9]);
        Assert.Equal("﻿a\nb\né", FsUtil.ReadText(path));
        File.WriteAllBytes(path, [0xff, 0xfe]);
        Assert.ThrowsAny<ValueError>(() => FsUtil.ReadTextWithRetry(path));
    }

    [Fact]
    public void AtomicWriteThroughASymlink()
    {
        using var home = new TestHome();
        var real = home.In("real", "data.json");
        home.Write(real, "old");
        var link = home.In("link.json");
        try { File.CreateSymbolicLink(link, real); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // symlinks unavailable
        FsUtil.AtomicWriteText(link, "new", prefix: ".x-");
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal("new", File.ReadAllText(real));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(real)!, "*.tmp"));
    }

    [Fact]
    public void AtomicWriteLeavesNoTempBehindOnFailure()
    {
        using var home = new TestHome(Platform.Windows);
        var target = home.In("d", "f.json");
        Directory.CreateDirectory(target);
        Assert.ThrowsAny<Exception>(() => FsUtil.AtomicWriteText(target, "x", prefix: ".y-"));
        Assert.Empty(Directory.GetFiles(home.In("d")));
    }

    [Fact]
    public void FileLockBasicCycle()
    {
        using var home = new TestHome();
        var path = home.In("deep", "x.lock");
        var first = new FileLock(path, 0.2);
        var second = new FileLock(path, 0.2);
        Assert.True(first.Acquire());
        Assert.True(File.Exists(path));
        Assert.False(second.Acquire());
        first.Release();
        first.Release();
        Assert.True(second.Acquire());
        second.Release();
    }

    [Fact]
    public void FileLockEnterThrowsLockError()
    {
        using var home = new TestHome();
        var path = home.In("x.lock");
        using (var held = new FileLock(path, 0).Enter())
        {
            var error = Assert.Throws<LockError>(() => new FileLock(path, 0.1).Enter());
            Assert.Contains("another instance", error.Message);
            Assert.Contains("within 0.1s", error.Message);
        }
        using var again = new FileLock(path, 0).Enter();
    }

    [Fact]
    public void TimestampShapeAndAliasRules()
    {
        using var home = new TestHome();
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", Models.GetTimestamp());
        Assert.Equal("work.main_1", Models.NormalizeAlias("  Work.Main_1 "));
        foreach (var bad in new[] { "", "  ", "123", "-x", "a b", "é", "a/b" })
            Assert.Throws<ValueError>(() => Models.NormalizeAlias(bad));
    }

    [Fact]
    public void ExceptionHierarchyAndNames()
    {
        Assert.IsAssignableFrom<LockError>(new ClaudeCodeLockTimeout("x"));
        Assert.IsAssignableFrom<ClaudeSwitchError>(new LockError("x"));
        Assert.Equal("ClaudeCodeLockTimeout", Errors.PyName(new ClaudeCodeLockTimeout("x")));
        Assert.Equal("JSONDecodeError", Errors.PyName(new JsonError("x", "", 0)));
        Assert.Equal("ValueError", Errors.PyName(new ValueError("x")));
    }

    [Fact]
    public void MappingRoundTripResolveAndPrune()
    {
        using var home = new TestHome();
        var store = new MappingStore(home.In("store"));
        var project = home.In("proj");
        Directory.CreateDirectory(Path.Combine(project, "sub", "deep"));
        Directory.CreateDirectory(home.In("proj-other"));
        Assert.Empty(store.Load());
        Assert.Null(store.Get(project));
        store.Set(project, "a@example.com", "");
        store.Set(Path.Combine(project, "sub"), "b@example.com", "org-1");
        Assert.Equal("a@example.com", store.Get(project)!["email"].Str());
        Assert.Equal("b@example.com", store.Resolve(Path.Combine(project, "sub", "deep"))!.Value.Entry["email"].Str());
        Assert.Equal("a@example.com", store.Resolve(project)!.Value.Entry["email"].Str());
        Assert.Null(store.Resolve(home.In("proj-other")));
        store.Set(project, "c@example.com", "");
        Assert.Equal("c@example.com", store.Get(project)!["email"].Str());
        Assert.Equal(1, store.PruneAccount("b@example.com", "org-1"));
        Assert.Equal(1, store.PruneAccount("c@example.com", null));
        Assert.False(store.Remove(project));
        Assert.Empty(store.Load());
    }

    [Fact]
    public void MappingFileShapeAndTolerance()
    {
        using var home = new TestHome();
        var store = new MappingStore(home.In("store"));
        store.Set(home.In("p"), "a@example.com", "");
        var data = PyJson.ParseObject(File.ReadAllText(store.Path))!;
        Assert.Equal(1, data["schemaVersion"].Int());
        var entry = data["mappings"]![MappingStore.NormalizePath(home.In("p"))]!;
        Assert.Equal("", entry["organizationUuid"].Str());
        Assert.EndsWith("Z", entry["added"].Str());
        foreach (var junk in new[] { "not json", "[]", "{\"mappings\": []}" })
        {
            File.WriteAllText(store.Path, junk);
            Assert.Empty(store.Load());
        }
    }

    [Fact]
    public void NormalizePathExpandsHomeAndFoldsCase()
    {
        using var home = new TestHome();
        Assert.Equal(Paths.NormCase(Paths.RealPath(home.In("x"))), MappingStore.NormalizePath("~/x"));
        if (OperatingSystem.IsWindows()) Assert.Equal(MappingStore.NormalizePath(home.In("X")), MappingStore.NormalizePath(home.In("x")));
    }

    [Fact]
    public void LoggingIsLazyAndRotates()
    {
        using var home = new TestHome();
        var directory = home.In("store");
        Log.SetupLogging(directory);
        Assert.False(Directory.Exists(directory));
        Log.Debug("unseen");
        Log.Info("hello");
        var file = Path.Combine(directory, Log.LogName);
        Assert.Contains("INFO - hello", File.ReadAllText(file));
        Assert.DoesNotContain("unseen", File.ReadAllText(file));
        Log.SetupLogging(directory, debug: true);
        Log.Debug("seen");
        Assert.Contains("DEBUG: seen", home.Stderr);
        Log.SetupLogging(directory);
        File.AppendAllText(file, new string('x', (int)Log.MaxBytes));
        Log.Info("after");
        Assert.True(File.Exists(file + ".1"));
        Assert.Contains("after", File.ReadAllText(file));
    }

    [Fact]
    public void BeforeSetupWarningsGoToStderr()
    {
        using var home = new TestHome();
        Log.Info("quiet");
        Log.Warning("loud");
        Assert.Equal("loud\n", home.Stderr);
    }
}
