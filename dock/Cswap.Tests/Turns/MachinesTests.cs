// tests/test_machines.py: checks on the person's other computers: what may travel, what comes back, and when.
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

/// <summary>A made-up home with a Git project "shop" and the checks' folder.</summary>
internal sealed class Shop : IDisposable
{
    public const string Passes = "import unittest\nclass T(unittest.TestCase):\n    def test(self): pass\n";
    public RealHome Real { get; } = new();
    public TestHome Home => Real.Home;
    public string Repo { get; }
    public string Base => Real.Checks.Replace('/', Path.DirectorySeparatorChar);

    public Shop(bool repo = true)
    {
        Repo = Real.Folder("shop");
        if (!repo) return;
        RealHome.Git(Repo, "init", "-q");
        Put("test_ok.py", Passes);
        Put(".gitignore", "ignored.txt\n__pycache__/\n");
        RealHome.Git(Repo, "add", "-A");
        RealHome.Git(Repo, "commit", "-q", "-m", "one");
    }

    public void Put(string name, string text) => RealHome.Put(Repo, name, text);
    public string At(string name) => Paths.Join(Repo, name);
    public string Read(string name) => File.ReadAllText(At(name)).Replace("\r\n", "\n"); // as Python reads text
    public void Add() => RealHome.Git(Repo, "add", "-f", "-A");
    public Project Project() => new(Repo, Base);
    public string Tree(Project project) => Encoding.UTF8.GetString(project.Git(["ls-tree", "-r", "--name-only", project.Take().Tree]));
    public void Dispose() => Real.Dispose();
}

public class SnapshotTests
{
    [Fact]
    public void OurCopyOfAProjectIsTidiedOnceAWeekAndThenForgotten()
    {
        using var shop = new Shop();
        var project = shop.Project();
        project.Take();
        shop.Put("notes.pem", "made up");
        Assert.Equal("notes.pem", Assert.Throws<Stays>(() => project.Take()).Name);
        var blob = Encoding.UTF8.GetString(project.Git(["hash-object", "notes.pem"])).Trim();
        bool There() => Sys.World.Processes.Run(new ProcessSpec("git", ["--git-dir", project.Side, "cat-file", "-e", blob]) { TimeoutS = 60 }).ExitCode == 0;
        Assert.True(There());
        File.Delete(shop.At("notes.pem"));
        var old = DateTime.UtcNow.AddDays(-40);
        var other = Paths.Join(Paths.Parent(project.Side), "0123456789abcdef.git");
        foreach (var file in Directory.GetFiles(project.Side, "*", SearchOption.AllDirectories))
        {
            var copy = Paths.Join(other, Path.GetRelativePath(project.Side, file));
            Directory.CreateDirectory(Paths.Parent(copy));
            File.Copy(file, copy);
        }
        File.SetLastWriteTimeUtc(Paths.Join(other, "tidied"), old);
        File.SetLastWriteTimeUtc(Paths.Join(project.Side, "tidied"), old);
        foreach (var loose in Directory.GetFiles(Paths.Join(project.Side, "objects"), "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(loose, FileAttributes.Normal);
            File.SetLastWriteTimeUtc(loose, old);
        }
        project.Take();
        Assert.False(There());
        Assert.False(Directory.Exists(other));
        project.Take(); // and it goes on as before
    }

    [Theory]
    [InlineData("npm test")]
    [InlineData("npm run test:unit -- --run")]
    [InlineData("cd apps/web && npx vitest run src/a.test.ts")]
    [InlineData("CI=1 pytest -q -n $CHECK_JOBS")]
    [InlineData("python -m unittest test_ok")]
    [InlineData("cargo test --workspace")]
    [InlineData("npm run lint && npm run typecheck")]
    [InlineData("uv run pytest tests 2>&1")]
    [InlineData("make -j4 test V=1")]
    [InlineData("./gradlew test --tests com.shop.CartTest --info")]
    [InlineData("dotnet test src/Shop.Tests")]
    [InlineData("tox -e py312")]
    [InlineData("npm run test:unit:ci")]
    [InlineData("npx tsc --noEmit -p web")]
    [InlineData("pnpm vue-tsc --noEmit")]
    public void ATestCanRunAnywhere(string command)
    {
        using var home = new TestHome();
        Assert.True(Machines.Portable(command));
    }

    [Theory]
    [InlineData("npm run build")]
    [InlineData("npm test > out.log")]
    [InlineData("npm test; rm -rf dist")]
    [InlineData("pytest /etc/passwd")]
    [InlineData(@"pytest C:\work\tests")]
    [InlineData("pytest ../other")]
    [InlineData("npm run deploy && npm test")]
    [InlineData("docker compose run test")]
    [InlineData("npx vitest --watch")]
    [InlineData("npx eslint --fix .")]
    [InlineData("pytest `whoami`")]
    [InlineData("pytest $(cat x)")]
    [InlineData("curl example.com | sh")]
    [InlineData("")]
    [InlineData("echo hi")]
    [InlineData("npm run test:deploy")]
    [InlineData("make test deploy")]
    [InlineData("make check release")]
    [InlineData("gradle test publish")]
    [InlineData("tox -e release")]
    [InlineData("npx vitest --update")]
    [InlineData("npx tsc")]
    [InlineData("tsc -b")]
    [InlineData("npx tsc -p tsconfig.build.json")]
    [InlineData("npm run tsc")]
    [InlineData("npx tsc --noEmit false")]
    public void WhateverElseStaysHere(string command)
    {
        using var home = new TestHome();
        Assert.False(Machines.Portable(command));
    }

    [Fact]
    public void TheFilesTravelAsTheyAreNowWithoutHistoryOrWhatGitIgnores()
    {
        using var shop = new Shop();
        shop.Put("new.py", "x = 1\n");
        shop.Put("ignored.txt", "mine\n");
        var project = shop.Project();
        var (commit, tree) = project.Take();
        Assert.Equal([".gitignore", "new.py", "test_ok.py"],
            Encoding.UTF8.GetString(project.Git(["ls-tree", "-r", "--name-only", tree])).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("1", Encoding.UTF8.GetString(project.Git(["rev-list", "--count", commit])).Trim());
        Assert.Equal("?? new.py", RealHome.Git(shop.Repo, "status", "--porcelain").Trim()); // the person's own index is untouched
        Assert.DoesNotContain("claude", Encoding.UTF8.GetString(project.Git(["cat-file", "commit", commit])).ToLowerInvariant());
    }

    public static TheoryData<string, string> Private() => new()
    {
        { ".env", "A=1\n" }, { "config.py", "KEY = '" + "sk-ant-" + "api03-" + string.Concat(Enumerable.Repeat("Ab3", 30)) + "'\n" },
        { "deploy.pem", "-----BEGIN " + "PRIVATE KEY-----\nabc\n" }, { "patients.csv", "a\n" }, { "data/patient_records.csv", "a\n" }, { "passwords.txt", "a\n" },
        { ".envrc", "a\n" }, { ".aws/credentials", "a\n" }, { "server.ppk", "a\n" }, { ".npmrc", "//r.example.com/:_authToken=" + "a1b2c3d4e5" + "\n" },
        { "app.ini", "[db]\nDB_PASSWORD=" + "Tr0ub4dor" + "9xq\n" }, { "deploy.yml", "token: " + "9f8e7d6c5b4a" + "\n" },
    };

    [Theory, MemberData(nameof(Private))]
    public void OnePrivateFileKeepsTheWholeProjectHere(string name, string text)
    {
        using var shop = new Shop();
        shop.Put(name, text);
        shop.Add();
        Assert.Throws<Stays>(() => shop.Project().Take());
    }

    [Theory]
    [InlineData("app.py", "password = config.password1\ntoken = next_token(2)\n")]
    [InlineData("ci.yml", "password: ${{ secrets.DB_1 }}\nsecretName: my-app-tls-2\n")]
    [InlineData(".env.example", "DB_PASSWORD=change-me-12345\n")]
    [InlineData("src/PatientList.tsx", "export {}\n")]
    [InlineData("password.test.ts", "x\n")]
    [InlineData("emails/reset-password.txt", "Hello\n")]
    [InlineData(".docker/Dockerfile", "FROM scratch\n")]
    [InlineData("locales/patient.json", "{}\n")]
    [InlineData(".npmrc", "registry=https://r.example.com\n//r.example.com/:_authToken=${NPM}\n")]
    public void OrdinaryCodeMayGo(string name, string text)
    {
        using var shop = new Shop();
        shop.Put(name, text);
        shop.Add();
        shop.Project().Take();
    }

    [Fact]
    public void AFileIgnoredSinceTheLastCheckNoLongerGoes()
    {
        using var shop = new Shop();
        shop.Put("notes.txt", "one\n");
        var project = shop.Project();
        Assert.Contains("notes.txt", shop.Tree(project));
        shop.Put(".gitignore", "notes.txt\n");
        shop.Put("notes.txt", "mine alone\n");
        Assert.DoesNotContain("notes.txt", shop.Tree(project));
    }

    [Fact]
    public void WhatThePersonsOwnGitSettingsIgnoreStaysWhateverTheFoldersName()
    {
        using var shop = new Shop();
        var mine = shop.Real.Folder("Jos\u00e9");
        RealHome.Put(mine, "ignore", "diary.txt\n");
        shop.Home.World.Env["GIT_CONFIG_GLOBAL"] = Paths.Join(shop.Home.Root, "gitconfig");
        RealHome.Git(shop.Repo, "config", "--global", "core.excludesFile", Paths.Join(mine, "ignore").Replace('\\', '/'));
        shop.Put("diary.txt", "mine\n");
        Assert.DoesNotContain("diary.txt", shop.Tree(shop.Project()));
    }

    [Fact]
    public void ALineFineInCodeIsReadAgainAsASetting()
    {
        using var shop = new Shop();
        var line = "password: " + "Tr0ub4dor9xq" + "\n";
        shop.Put("z.js", line);
        var project = shop.Project();
        project.Take();
        shop.Put("a.conf", line);
        Assert.Throws<Stays>(() => project.Take());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMarkedFolderKeepsTheProjectHere(bool ignored)
    {
        using var shop = new Shop();
        shop.Put("a/b/x.txt", "x\n");
        shop.Put("a/" + Snapshot.Markers[0], "");
        if (ignored) shop.Put(".gitignore", Snapshot.Markers[0] + "\n");
        Assert.Throws<Stays>(() => shop.Project().Take());
    }

    [Fact]
    public void AMarkedProjectStays()
    {
        using var shop = new Shop();
        shop.Put(Snapshot.Markers[0], "");
        Assert.Throws<Stays>(() => shop.Project());
    }

    public static TheoryData<string, string> Hidden() => new()
    {
        { "settings.json", "{\"db\": {\"password\": \"" + "Tr0ub4dor" + "9xq\"}}\n" }, { "config.json", "{\"token\":\"" + "9f8e7d6c5b4a" + "\"}\n" },
        { "settings.py", "SECRET_KEY = '" + "k3J9sQ2mX7vB4nR8tY1w" + "z6'\n" }, { "db.py", "URL = 'postgres://" + "admin:Tr0ub4dor9" + "@db:5432/shop'\n" },
        { "a.py", "SECRET_KEY: str = \"" + "k3J9sQ2mX7vB4nR8tY1w" + "z6\"\n" }, { "b.ts", "const token: string = \"" + "k3J9sQ2mX7vB4nR8tY1w" + "z6\"\n" },
        { "c.py", "K = os.environ.get(\"SECRET_KEY\", \"" + "k3J9sQ2mX7vB4nR8tY1w" + "z6\")\n" },
        { "appsettings.json", "{\"Default\": \"Server=db;User Id=sa;Password=" + "Tr0ub4dor" + "9xq;\"}\n" }, { ".dev.vars", "A=1\n" }, { "cookies.txt", "a\n" },
        { "site.har", "{}\n" },
    };

    [Theory, MemberData(nameof(Hidden))]
    public void MorePlacesASecretHidesIn(string name, string text)
    {
        using var shop = new Shop();
        shop.Put(name, text);
        shop.Add();
        Assert.Throws<Stays>(() => shop.Project().Take());
    }

    [Fact]
    public void ASecretInUtf16IsSeen()
    {
        using var shop = new Shop();
        File.WriteAllText(shop.At("app.ini"), "DB_PASSWORD=" + "Tr0ub4dor" + "9xq\n", Encoding.Unicode);
        RealHome.Git(shop.Repo, "add", "-A");
        Assert.Throws<Stays>(() => shop.Project().Take());
    }

    [Theory]
    [InlineData("passport.jpg")]
    [InlineData("scan.png")]
    [InlineData("notes.pages")]
    [InlineData("dump.sql")]
    [InlineData("voice.m4a")]
    public void ANewFileThatIsNoSourceKeepsTheProjectHereUntilGitTracksIt(string name)
    {
        using var shop = new Shop();
        shop.Put(name, "x");
        var project = shop.Project();
        Assert.Throws<Stays>(() => project.Take());
        RealHome.Git(shop.Repo, "add", "-A");
        project.Take();
    }

    [Fact]
    public void ACheckStartedByAGitHookReadsThisProjectNotTheHooks()
    {
        using var shop = new Shop();
        var other = shop.Real.Folder("other");
        RealHome.Git(other, "init", "-q");
        shop.Put("ignored.txt", "mine\n");
        shop.Home.World.Env["GIT_DIR"] = Paths.Join(other, ".git");
        shop.Home.World.Env["GIT_WORK_TREE"] = other;
        shop.Home.World.Env["GIT_INDEX_FILE"] = Paths.Join(other, ".git", "index");
        var project = shop.Project();
        Assert.Equal(Paths.RealPath(shop.Repo), project.Root);
        Assert.DoesNotContain("ignored.txt", shop.Tree(project));
    }

    [Theory]
    [InlineData(".gitattributes")]
    [InlineData(".git/info/attributes")]
    public void FilesKeptOutsideGitKeepTheProjectHere(string where)
    {
        using var shop = new Shop();
        shop.Put(where, "*.py filter=lfs\n");
        Assert.Throws<Stays>(() => shop.Project().Take());
    }

    [Theory]
    [InlineData("--skip-worktree")]
    [InlineData("--assume-unchanged")]
    public void AChangeHiddenFromGitKeepsTheProjectHere(string flag)
    {
        using var shop = new Shop();
        RealHome.Git(shop.Repo, "update-index", flag, "test_ok.py");
        Assert.Throws<Stays>(() => shop.Project().Take());
    }

    [Fact]
    public void ASparseCheckoutHidesNothing()
    {
        using var shop = new Shop();
        shop.Put("app/x.py", "x = 1\n");
        shop.Put("docs/x.py", "x = 1\n");
        RealHome.Git(shop.Repo, "add", "-A");
        RealHome.Git(shop.Repo, "commit", "-qm", "more");
        RealHome.Git(shop.Repo, "sparse-checkout", "set", "app");
        Assert.False(Directory.Exists(shop.At("docs")));
        shop.Project().Take();
    }

    [Fact]
    public void ATrackedTranslationNamedCookiesMayGo()
    {
        using var shop = new Shop();
        shop.Put("cookies.json", "{\"accept\": \"Accept\"}\n");
        var project = shop.Project();
        Assert.Throws<Stays>(() => project.Take());
        RealHome.Git(shop.Repo, "add", "-A");
        project.Take();
    }

    [Theory]
    [InlineData(".claude./settings.json")]
    [InlineData("CLAUDE~1/settings.json")]
    [InlineData("git.exe.")]
    [InlineData("CLAUDE.md ")]
    [InlineData("a/.vscode /tasks.json")]
    public void WindowsOtherSpellingsDoNotComeBack(string name)
    {
        if (!OperatingSystem.IsWindows()) return; // Windows drops these endings
        using var shop = new Shop();
        var project = shop.Project();
        var (sent, _) = project.Take();
        Directory.CreateDirectory(shop.At(".claude"));
        var tree = Encoding.UTF8.GetString(project.Git(["hash-object", "-w", "--stdin"], data: "x\n"u8.ToArray())).Trim();
        var first = true;
        foreach (var part in name.Split('/').Reverse())
        {
            tree = Encoding.UTF8.GetString(project.Git(["mktree"], data: Encoding.UTF8.GetBytes($"{(first ? "100644 blob" : "040000 tree")} {tree}\t{part}\n"))).Trim();
            first = false;
        }
        var made = Encoding.UTF8.GetString(project.Git(["commit-tree", tree, "-m", "result"])).Trim();
        List<string> Files() => [.. Directory.EnumerateFileSystemEntries(shop.Repo, "*", SearchOption.AllDirectories)
            .Where(p => !p.Replace('\\', '/').Contains(".git/"))];
        var before = Files();
        project.BringBack(sent, made);
        Assert.Empty(Files().Except(before));
    }

    [Fact]
    public void WhatAKilledCheckLeftDoesNotStopTheNext()
    {
        using var shop = new Shop();
        var project = shop.Project();
        project.Take();
        File.WriteAllText(project.Index + ".lock", "");
        shop.Put("new.py", "x = 2\n");
        project.Take();
    }

    [Theory]
    [InlineData("DB_PASSWORD=" + "hunter22 npm test", "DB_PASSWORD=*** npm test")]
    [InlineData("npm test --token=" + "abc12345", "npm test --token=***")]
    [InlineData("pytest --api-key " + "abc12345 -q", "pytest --api-key *** -q")]
    [InlineData("URL=postgres://me:" + "pw@db/x pytest", "URL=postgres://me:***@db/x pytest")]
    [InlineData("X_TOKEN='a b' pytest", "X_TOKEN=*** pytest")]
    [InlineData("DB_PASS=" + "hunter2secret9 npm test", "DB_PASS=*** npm test")]
    [InlineData("ENCRYPTION_KEY=" + "k9vq2h7wm4 npm test", "ENCRYPTION_KEY=*** npm test")]
    [InlineData("npm test -- --pass " + "hunter2secret9", "npm test -- --pass ***")]
    [InlineData("npm test -- --auth=bob:" + "hunter2secret9", "npm test -- --auth=***")]
    [InlineData("authToken=" + "abcd1234 pytest", "authToken=*** pytest")]
    public void ASecretInTheCommandStaysHereAndIsNotWrittenDown(string command, string shown)
    {
        using var home = new TestHome();
        Assert.Equal(shown, Turns.Masked(command));
        Assert.False(Machines.Portable(command));
    }

    [Theory]
    [InlineData("npm test")]
    [InlineData("pytest tests/test_token.py -q")]
    [InlineData("npx vitest run src/password.test.ts")]
    [InlineData("cargo test secret_store")]
    [InlineData("TOKENIZERS_PARALLELISM=false pytest -q")]
    [InlineData("MAX_TOKENS=4096 npm test")]
    [InlineData("pytest --no-secrets tests")]
    [InlineData("SORT_KEY=name pytest")]
    [InlineData("AUTH=none pytest")]
    public void AnOrdinaryCommandIsWrittenAsItIs(string command) => Assert.Equal(command, Turns.Masked(command));

    // ---- what comes back

    /// <summary>A commit with the files as the other computer left them (null: deleted).</summary>
    internal static string Result(Project project, Shop shop, params (string Name, string? Text)[] files)
    {
        var before = files.ToDictionary(f => f.Name, f => File.Exists(shop.At(f.Name)) ? File.ReadAllBytes(shop.At(f.Name)) : null);
        foreach (var (name, text) in files)
        {
            if (text is null) File.Delete(shop.At(name));
            else shop.Put(name, text);
        }
        project.Git(["add", "-A", "--", project.Root]);
        var tree = Encoding.UTF8.GetString(project.Git(["write-tree"])).Trim();
        var made = Encoding.UTF8.GetString(project.Git(["commit-tree", tree, "-m", "result"])).Trim();
        foreach (var (name, data) in before)
        {
            if (data is null) File.Delete(shop.At(name));
            else File.WriteAllBytes(shop.At(name), data);
        }
        return made;
    }

    [Fact]
    public void ChangesComeBackAndAnEditMadeHereMeanwhileIsKept()
    {
        using var shop = new Shop();
        shop.Put("a.txt", "a\n");
        shop.Put("b.txt", "b\n");
        var project = shop.Project();
        var (sent, _) = project.Take();
        var made = Result(project, shop, ("a.txt", "from there\n"), ("b.txt", "from there\n"), ("c.txt", "new\n"));
        shop.Put("b.txt", "edited here\n");
        Assert.Equal([("b.txt", "b.txt.result")], project.BringBack(sent, made).Kept);
        Assert.Equal(["from there\n", "edited here\n", "from there\n", "new\n"],
            new[] { "a.txt", "b.txt", "b.txt.result", "c.txt" }.Select(shop.Read).ToArray());
    }

    [Fact]
    public void AResultThatCannotBeWrittenLeavesTheFileWhole()
    {
        using var shop = new Shop();
        shop.Put("a.txt", "a\n");
        var project = shop.Project();
        var (sent, _) = project.Take();
        var made = Result(project, shop, ("a.txt", "from there\n"), ("b.txt", "new\n"));
        Directory.CreateDirectory(shop.At("a.txt.shiftbar-new")); // nothing can be written under this name
        Assert.Contains("a.txt", Assert.Throws<IOException>(() => project.BringBack(sent, made)).Message);
        Assert.Equal("new\n", shop.Read("b.txt")); // the others came back all the same
        Assert.Equal("a\n", shop.Read("a.txt"));
        Directory.Delete(shop.At("a.txt.shiftbar-new"));
        project.BringBack(sent, made);
        Assert.Equal("from there\n", shop.Read("a.txt"));
        Assert.False(File.Exists(shop.At("a.txt.shiftbar-new")));
    }

    [Fact]
    public void ThePersonsOwnFilesNamedLikeACopyAreKeptAndWhatTheyIgnoreStaysAway()
    {
        using var shop = new Shop();
        shop.Put("b.txt", "b\n");
        var project = shop.Project();
        var (sent, _) = project.Take();
        var made = Result(project, shop, ("b.txt", "from there\n"), ("junk.log", "noise\n"));
        shop.Put("b.txt", "edited here\n");
        shop.Put("b.txt.result", "mine\n");
        File.WriteAllText(Paths.Join(project.Side, "info", "exclude"), "*.log\n");
        project.Git(["rm", "--cached", "-q", "--ignore-unmatch", "junk.log"]);
        for (var i = 0; i < 2; i++) // the same copy is not made twice
            Assert.Equal([("b.txt", "b.txt.result2")], project.BringBack(sent, made).Kept);
        Assert.Equal(("mine\n", "from there\n"), (shop.Read("b.txt.result"), shop.Read("b.txt.result2")));
        Assert.False(File.Exists(shop.At("junk.log")));
        Assert.False(File.Exists(shop.At("b.txt.result3")));
    }

    [Theory]
    [InlineData("../out.txt")]
    [InlineData(".git/hooks/pre-commit")]
    [InlineData("a/../../out.txt")]
    [InlineData(".GIT/config")]
    [InlineData("sub/.git/config")]
    [InlineData("")]
    [InlineData("git~1/hooks/post-checkout")]
    [InlineData("GIT~1/config")]
    [InlineData("sub/git~2/x")]
    [InlineData(".g\u200cit/config")]
    [InlineData(".git./config")]
    public void NothingThatComesBackLandsOutsideTheProject(string name)
    {
        using var shop = new Shop();
        Assert.Null(shop.Project().Inside(name));
    }

    [Theory]
    [InlineData(".claude/settings.json")]
    [InlineData(".mcp.json")]
    [InlineData(".vscode/tasks.json")]
    [InlineData(".husky/pre-commit")]
    [InlineData(".github/workflows/x.yml")]
    [InlineData("CLAUDE.md")]
    [InlineData("docs/AGENTS.md")]
    [InlineData("run.exe")]
    [InlineData("tools/go.ps1")]
    [InlineData("x.lnk")]
    [InlineData("shop.code-workspace")]
    [InlineData(".envrc")]
    [InlineData(".npmrc")]
    [InlineData("site.pth")]
    public void NothingThatActsByItselfComesBack(string name)
    {
        using var shop = new Shop();
        var project = shop.Project();
        var (sent, _) = project.Take();
        var made = Result(project, shop, (name, "x\n"), ("snap.txt", "1\n"));
        var (written, kept, refused) = project.BringBack(sent, made);
        Assert.Equal(["snap.txt"], written);
        Assert.Empty(kept);
        Assert.Equal([name], refused);
        Assert.False(File.Exists(shop.At(name)));
    }

    [Fact]
    public void AFloodOfFilesIsNotTakenOver()
    {
        using var shop = new Shop();
        var project = shop.Project();
        var (sent, _) = project.Take();
        var made = Result(project, shop, ("a.txt", new string('x', 50)), ("b.txt", new string('y', 60)));
        SnapshotHooks.Now.MostBack = 100;
        Assert.Throws<Stays>(() => project.BringBack(sent, made));
        SnapshotHooks.Now.MostBack = 1000;
        SnapshotHooks.Now.MostFilesBack = 1;
        Assert.Throws<Stays>(() => project.BringBack(sent, made));
        Assert.False(File.Exists(shop.At("a.txt")));
    }
}

public class MachinesTests
{
    /// <summary>Another computer whose checks end with the codes, one after the other.</summary>
    private sealed class There
    {
        private readonly Queue<object> _codes;
        public List<(string Host, string Command, IReadOnlyDictionary<string, string> Jobs)> Ran { get; } = [];

        public There(params object[] codes)
        {
            _codes = new Queue<object>(codes);
            MachinesHooks.Now.RunThere = (machine, _, command, jobs, _, _, _, phase, _) =>
            {
                Ran.Add((machine["host"].Str()!, command, jobs));
                phase(null);
                return _codes.Dequeue() is int code ? new Outcome(code, Started: true) : new Outcome(null, "unreachable: gone");
            };
        }
    }

    private static void Listed(Shop shop, params string[] hosts) => new Machines(shop.Base).Write(new JsonObject
    {
        ["client"] = new string('c', 16),
        ["machines"] = PyJson.Arr(hosts.Select(h => (JsonNode?)new JsonObject
        {
            ["host"] = h, ["name"] = h == "mini" ? "Mini" : h, ["cores"] = 12, ["system"] = "Darwin arm64",
        }).ToList()),
    });

    /// <summary>This computer busy, and one other ("mini") to go to.</summary>
    private static Queue Two(Shop shop)
    {
        Listed(shop, "mini");
        shop.Home.World.Local<TurnsHooks>().Reading = () => (20L << 30, 32L << 30);
        var queue = new Queue(cores: 4);
        var busy = new JsonObject { ["id"] = "other", ["pid"] = Environment.ProcessId, ["queued"] = 1, ["start"] = 1, ["workers"] = 3, ["waiting"] = false };
        queue.Hold(busy);
        queue.Write(busy);
        return queue;
    }

    private static int Go(Queue queue, Shop shop, string command = "python -m unittest test_ok", bool here = false) =>
        Turns.Run(command, queue: queue, cwd: shop.Repo, maxWait: 0.1, here: here);

    [Fact]
    public void ACheckGoesElsewhereWhileThisComputerIsBusy()
    {
        using var shop = new Shop();
        var queue = Two(shop);
        var there = new There(0);
        Assert.Equal(0, Go(queue, shop));
        var (host, command, jobs) = there.Ran[0];
        Assert.Equal(("mini", "python -m unittest test_ok"), (host, command));
        Assert.Equal("4", jobs["CHECK_JOBS"]);
        Assert.True(jobs.ContainsKey(Turns.Nested));
    }

    /// <summary>Sends it where it is over first: (this one takes, room here in, that one takes, the way there) and whether it goes.</summary>
    [Theory]
    [InlineData(100, 0, 40, 10, true)]
    [InlineData(100, 0, 90, 20, false)] // quicker there, but not with the way
    [InlineData(30, 5, 40, 10, false)] // a short wait here is less than the way
    [InlineData(30, 60, 40, 10, true)]
    public void ItGoesWhereItIsOverFirst(double here, double wait, double there, double way, bool goes)
    {
        using var shop = new Shop();
        var queue = Two(shop);
        var other = queue.Records().Single();
        if (wait > 0) (other["start"], other["estimate"]) = (Sys.Time(), wait);
        else other["workers"] = 1;
        queue.Write(other);
        var history = new History(queue.Base);
        var project = new Project(shop.Repo, queue.Base);
        const string command = "python -m unittest test_ok";
        history.Record(Turns.HistoryKey(shop.Repo, command), here);
        history.Record(Turns.HistoryKey($"{project.Key}/{project.Rel}", command) + "@mini", there, 4);
        history.Record($"trip@{project.Key}@mini", way);
        var ran = new There(0);
        Assert.Equal(0, Go(queue, shop));
        Assert.Equal(goes ? 1 : 0, ran.Ran.Count);
    }

    [Fact]
    public void NothingStaysOfAComputerThatWasRemoved()
    {
        using var shop = new Shop();
        Two(shop);
        Listed(shop, "attic", "mini");
        var machines = new Machines(shop.Base);
        var facts = new JsonObject { ["load"] = 1.0, ["cores"] = 12 };
        machines.Saw("attic", facts);
        Assert.NotNull(machines.Seen("attic"));
        machines.Drop("attic");
        Assert.Null(machines.Seen("attic"));
        machines.Saw("attic", facts); // the line to it was still open
        Assert.False(File.Exists(Path.Join(shop.Base, "seen-attic.json")));
    }

    [Fact]
    public void WhatWasSentSinceAComputerSpokeIsNotInItsLoad()
    {
        using var shop = new Shop();
        var queue = Two(shop);
        Listed(shop, "attic");
        var machines = new Machines(shop.Base);
        var now = Sys.Time();
        var sent = new JsonObject { ["id"] = "sent", ["pid"] = Environment.ProcessId, ["machine"] = "attic", ["workers"] = 4, ["start"] = now - 60 };
        queue.Hold(sent);
        queue.Write(sent);
        machines.Saw("attic", new JsonObject { ["load"] = 8.0, ["cores"] = 12 });
        Queue.Offer Offer() => queue.There(new JsonObject { ["id"] = "new" }, machines.All().Single(), null, null, machines.Seen("attic"));
        var before = Offer().Jobs;
        sent["start"] = now + 60;
        queue.Write(sent);
        Assert.True(Offer().Jobs < before, $"{Offer().Jobs} {before}"); // those 8 are all of other programs
        queue.Drop(sent);
    }

    [Fact]
    public void ABusyComputerIsNotSentMore()
    {
        using var shop = new Shop();
        var queue = Two(shop);
        Listed(shop, "attic", "mini");
        var machines = new Machines(shop.Base);
        var record = new JsonObject { ["id"] = "new" };
        Queue.Offer Offer(string host) => queue.There(record, machines.All().Single(m => m["host"].Str() == host), null, null, machines.Seen(host));
        Assert.Equal(4, Offer("attic").Jobs); // nothing known of it
        machines.Saw("attic", new JsonObject { ["load"] = 11.5, ["cores"] = 12 });
        Assert.Equal(0, Offer("attic").Jobs);
        machines.Saw("attic", new JsonObject { ["load"] = 1.0, ["cores"] = 12, ["ramTotal"] = 16e9, ["ramUsed"] = 15.5e9 });
        Assert.Equal(0, Offer("attic").Jobs);
        machines.Saw("attic", new JsonObject { ["load"] = 11.5, ["cores"] = 12 });
        var there = new There(0);
        Assert.Equal(0, Go(queue, shop));
        Assert.Equal("mini", there.Ran.Single().Host);
    }

    [Fact]
    public void AFailureWhereItNeverPassedIsCheckedHere()
    {
        using var shop = new Shop();
        var queue = Two(shop);
        var there = new There(1, 0);
        Assert.Equal(0, Go(queue, shop)); // it passes here: that computer lacks something
        Assert.Equal(0, Go(queue, shop));
        Assert.Single(there.Ran); // and is not asked again
        Assert.Contains("never passed before", shop.Home.Stderr);
    }

    [Fact]
    public void AFailureWhereItPassedBeforeIsBelieved()
    {
        using var shop = new Shop();
        var queue = Two(shop);
        var there = new There(0, 1);
        Assert.Equal((0, 1), (Go(queue, shop), Go(queue, shop)));
        Assert.Equal(2, there.Ran.Count);
    }

    [Fact]
    public void AFailureInBothPlacesProvesNothingAboutTheOtherOne()
    {
        using var shop = new Shop();
        var queue = Two(shop);
        shop.Put("test_ok.py", "import unittest\nclass T(unittest.TestCase):\n    def test(self): self.fail()\n");
        var there = new There(1, 1);
        Assert.Equal(1, Go(queue, shop));
        shop.Put("test_ok.py", Shop.Passes);
        Assert.Equal(0, Go(queue, shop)); // it still fails there, for its own reason, and is not believed
        Assert.Equal(2, there.Ran.Count);
    }

    [Fact]
    public void AfterAFailureThereItRunsHereNotOnAThirdOne()
    {
        using var shop = new Shop();
        var queue = Two(shop);
        Listed(shop, "mini", "attic");
        var there = new There(1);
        Assert.Equal(0, Go(queue, shop));
        Assert.Equal(["mini"], there.Ran.Select(r => r.Host).ToArray());
    }

    [Fact]
    public void OneThatDoesNotAnswerIsLeftAloneForAWhile()
    {
        using var shop = new Shop();
        var queue = Two(shop);
        var there = new There("unreachable: gone", 0);
        Assert.Equal((0, 0), (Go(queue, shop), Go(queue, shop)));
        Assert.Single(there.Ran);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePersonCanKeepItHere(bool flag)
    {
        using var shop = new Shop();
        var queue = Two(shop);
        var there = new There();
        if (!flag) shop.Home.World.Env["SHIFTBAR_HERE"] = "1";
        Assert.Equal(0, Go(queue, shop, here: flag));
        Assert.Empty(there.Ran);
    }

    private static string Python(string script, Shop shop)
    {
        var path = Paths.Join(shop.Home.Root, $"s{Guid.NewGuid():N}.py");
        File.WriteAllText(path, script);
        return path;
    }

    [Fact]
    public void ACheckIsOverWhenItSaysSoAlthoughSomethingItStartedHoldsTheLine()
    {
        using var shop = new Shop();
        var there = shop.Real.Folder("there");
        var ssh = Python("""
            import sys, time
            text = ''
            while 'main\n' not in text[-6:]: text += sys.stdin.readline()
            nonce = text.split("N='")[1].split("'")[0]
            print(chr(30) + nonce + ' started', file=sys.stderr, flush=True); print(chr(30) + nonce + ' exit 0 -', file=sys.stderr, flush=True)
            time.sleep(60)
            """, shop);
        // what Git pushes through: a stand-in for ssh that runs the far side's command in a folder of this computer
        var push = Paths.Join(shop.Home.Root, "ssh.sh");
        File.WriteAllText(push, $"#!/bin/sh\nfor last; do :; done\ncd '{there.Replace('\\', '/')}' && exec sh -c \"$last\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(push, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var project = shop.Project();
        RealHome.Git(there, "init", "-q", "--bare", $".shiftbar/remote/c/{project.Key}/git");
        MachinesHooks.Now.Ssh = () => push.Replace('\\', '/');
        MachinesHooks.Now.SshCommand = (_, _) => [Tests.Python.Exe, ssh];
        var begun = Stopwatch.StartNew();
        var done = Machines.RunThere(new JsonObject { ["host"] = "mini", ["name"] = "Mini" }, project, "true", new Dictionary<string, string>(), "1-a", "c", 30, _ => { });
        Assert.Equal((0, ""), (done.Code, done.Why));
        Assert.True(begun.Elapsed.TotalSeconds < 25);
    }

    [Fact]
    public void WhatNobodyReadsDoesNotLoseHowTheCheckEnded()
    {
        using var home = new TestHome();
        var heard = new List<string>();
        Machines.Filter(new MemoryStream(Encoding.UTF8.GetBytes("one\n\u001eN1 exit 0 -\n")), _ => throw new IOException("broken pipe"), "N1", heard.Add);
        Assert.Equal(["exit 0 -"], heard);
    }

    [Fact]
    public void MarkedLinesAreTakenOutOfWhatTheCheckSays()
    {
        using var home = new TestHome();
        var said = new MemoryStream();
        var heard = new List<string>();
        Machines.Filter(new MemoryStream(Encoding.UTF8.GetBytes("one\n\u001eN1 started\ntwo \u001eother\n\u001eN1 exit 0 -\n")), d => said.Write(d), "N1", heard.Add);
        Assert.Equal("one\ntwo \u001eother\n", Encoding.UTF8.GetString(said.ToArray()));
        Assert.Equal(["started", "exit 0 -"], heard);
    }

    [Fact]
    public void ARemovedComputerThatDoesNotAnswerIsTold()
    {
        using var shop = new Shop(repo: false);
        MachinesHooks.Now.Script = (_, _, _) => throw new Unreachable("gone");
        Listed(shop, "mini");
        var mine = new Machines(shop.Base);
        Assert.Contains("still there: ~/.shiftbar/remote/" + new string('c', 16), mine.Remove("mini"));
        Assert.Empty(mine.All());
        Assert.Null(mine.Remove("mini"));
    }

    [Fact]
    public void AListThatCannotBeReadJustNowIsNotOverwritten()
    {
        if (!OperatingSystem.IsWindows()) return; // only there does an open file keep others out
        using var home = new TestHome();
        var mine = new Machines(Paths.Join(home.Root, "checks"));
        mine.Write(new JsonObject { ["client"] = "aa", ["machines"] = PyJson.Arr([new JsonObject { ["host"] = "mini" }]) });
        var before = File.ReadAllBytes(mine.FilePath);
        using (new FileStream(mine.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => mine.Client());
        Assert.Equal(before, File.ReadAllBytes(mine.FilePath));
    }

    [Fact]
    public void ComputersAreFoundInTheSshSettingsAndNoneIsContacted()
    {
        using var home = new TestHome();
        MachinesHooks.Now.Script = (_, _, _) => throw new InvalidOperationException("contacted");
        home.Write(".ssh/config", "Host github.com\n  User git\nHost mini studio\nHost *\n  User me\nInclude more\n");
        home.Write(".ssh/more", "Host=attic\n");
        Assert.Equal(["mini", "studio", "attic"], Machines.FromSshConfig(home.Home));
    }

    [Theory]
    [InlineData("-oProxyCommand=x")]
    [InlineData("a b")]
    [InlineData("a;b")]
    [InlineData("")]
    [InlineData("$(x)")]
    public void ANameThatIsNoNameReachesNoCommandLine(string host)
    {
        using var home = new TestHome();
        Assert.Throws<ValueError>(() => Machines.SshCommand(host));
    }

    [Theory]
    [InlineData("pass", 0)]
    [InlineData("self.fail()", 1)]
    public void TheWholeWayThereAndBack(string body, int code)
    {
        if (OperatingSystem.IsWindows()) return; // the other computer is a POSIX one
        using var shop = new Shop();
        var far = shop.Real.Folder("far-home");
        var fake = Paths.Join(shop.Home.Root, "ssh");
        File.WriteAllText(fake, $"#!/bin/sh\nfor last; do :; done\ncd {far} && HOME={far} exec sh -c \"$last\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        MachinesHooks.Now.Ssh = () => fake;
        shop.Put("test_ok.py", $"import os, unittest\nclass T(unittest.TestCase):\n    def test(self):\n        open('made.txt', 'w').write(os.environ['CHECK_JOBS'])\n        {body}\n");
        var store = new Machines(shop.Base);
        var phases = new List<string?>();
        var began = Stopwatch.StartNew();
        var jobs = Turns.JobVars.ToDictionary(n => n, _ => "3");
        var done = Machines.RunThere(new JsonObject { ["host"] = "far", ["name"] = "Far", ["cores"] = 8 }, shop.Project(), "python3 -m unittest test_ok", jobs, "12-ab",
            store.Client(), 60, phases.Add);
        Assert.Equal((code, ""), (done.Code, done.Why));
        Assert.Equal("3", shop.Read("made.txt"));
        Assert.Equal([null, "Bringing results back"], phases.TakeLast(2));
        Assert.True(began.Elapsed.TotalSeconds < 60);
        Assert.DoesNotContain("\u001e", shop.Home.Stderr);
        MachinesHooks.Now.Probe = (_, _) => new JsonObject { ["cores"] = 8, ["system"] = "Linux" };
        store.Add("far", null);
        Assert.NotNull(store.Remove("far"));
        Assert.False(Directory.Exists(Paths.Join(far, ".shiftbar")));
    }

    [Theory]
    [InlineData(false, "good")]
    [InlineData(true, "bad")]
    public void WhatAFailureChangedThereComesBackOnlyWhereTheCommandHasPassedBefore(bool proved, string left)
    {
        if (OperatingSystem.IsWindows()) return; // the other computer is a POSIX one
        using var shop = new Shop();
        var far = shop.Real.Folder("far-home");
        var fake = Paths.Join(shop.Home.Root, "ssh");
        File.WriteAllText(fake, $"#!/bin/sh\nfor last; do :; done\ncd {far} && HOME={far} exec sh -c \"$last\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        MachinesHooks.Now.Ssh = () => fake;
        shop.Put("snap.txt", "good");
        RealHome.Git(shop.Repo, "add", "snap.txt");
        var phases = new List<string?>();
        var done = Machines.RunThere(new JsonObject { ["host"] = "far", ["name"] = "Far" }, shop.Project(), "printf bad > snap.txt; exit 1",
            new Dictionary<string, string>(), "13-ab", new string('c', 16), 60, phases.Add, proved);
        Assert.Equal((1, left, proved), (done.Code, shop.Read("snap.txt"), phases.Contains("Bringing results back")));
    }

    [Fact]
    public void TheAddedComputersAreToldOfAsTheyComeAndGo()
    {
        using var shop = new Shop(repo: false);
        var box = Python("""
            import sys, time
            sys.stdin.read()
            sys.stdout.write("system Linux x86_64\nname box\nram 5 10\ncores 8\nload 2,00 1 1\ndisk 3 9\ntold\n")
            sys.stdout.flush()
            time.sleep(60)
            """, shop);
        var gone = Python("raise SystemExit(255)", shop);
        MachinesHooks.Now.SshCommand = (host, _) => [Tests.Python.Exe, host == "box" ? box : gone];
        var mine = new Machines(shop.Base);
        mine.Write(PyJson.ParseObject("""{"client": "c", "machines": [{"host": "box", "name": "Box", "cores": 8}, {"host": "attic", "name": "Attic", "cores": 4}]}""")!);
        const string Attic = """{"id": "attic", "name": "Attic", "up": false, "cores": 4}""";
        var watcher = new Watcher(mine);
        try
        {
            Assert.Equal($$"""[{"id": "box", "name": "Box", "up": false, "cores": 8}, {{Attic}}]""", PyJson.Dumps(watcher.Report()["machines"]));
            var end = Stopwatch.StartNew();
            while (watcher.Answered == 0 && end.Elapsed.TotalSeconds < 20) Thread.Sleep(50);
            Assert.Equal($$"""[{"id": "box", "name": "Box", "up": true, "cores": 8, "ramUsed": 5, "ramTotal": 10, "diskFree": 3, "diskTotal": 9, "cpu": 25}, {{Attic}}]""",
                PyJson.Dumps(watcher.Report()["machines"]));
            var ssh = watcher.Connection("box")!;
            mine.Write(PyJson.ParseObject("""{"client": "c", "machines": []}""")!);
            Assert.Equal("""{"machines": [], "runs": []}""", PyJson.Dumps(watcher.Report()));
            Assert.True(ssh.WaitForExit(10000)); // its connection is closed
        }
        finally { watcher.Close(); }
    }
}
