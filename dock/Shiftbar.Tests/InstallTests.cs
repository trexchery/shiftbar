using System.Diagnostics;
using Microsoft.Win32;
using Xunit;

namespace Shiftbar.Tests;

/// Installing, updating and removing, on a made-up computer: a temp folder, a test registry key and names of its own.
public sealed class InstallTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "shiftbar-install-" + Guid.NewGuid().ToString("N")[..10]);
    readonly string _key = @"Software\ShiftbarTest\" + Guid.NewGuid().ToString("N");
    readonly List<Process> _mine = [];
    readonly Places _at;
    static readonly Version New = new(2, 0, 0), Old = new(1, 0, 0);

    public InstallTests() => _at = new(Path.Combine(_root, "Programs", "shiftbar"), Path.Combine(_root, "Start menu"), _key + @"\Uninstall", _key + @"\RunOnce",
        Path.Combine(_root, "Local", "shiftbar"), Path.Combine(_root, "shiftbar-removed"), "test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var p in _mine) { try { p.Kill(); p.WaitForExit(); } catch (InvalidOperationException) { } p.Dispose(); }
        Registry.CurrentUser.DeleteSubKeyTree(_key, throwOnMissingSubKey: false);
        try { Registry.CurrentUser.DeleteSubKey(@"Software\ShiftbarTest", throwOnMissingSubKey: false); } catch (InvalidOperationException) { } // another test's key is still in it
        try { Directory.Delete(_root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static string Write(string file, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    /// The download as it is unzipped, with `says` as the content of its programs.
    string Download(string says = "new", string name = "Downloads")
    {
        var at = Path.Combine(_root, name, "shiftbar");
        foreach (var f in AppFiles.Always) Write(Path.Combine(at, f), f == AppFiles.List ? string.Join("\n", AppFiles.Always) + "\n#" + says : says);
        return at;
    }

    void AllSay(string what) => Assert.All(AppFiles.Always, f => Assert.EndsWith(what, File.ReadAllText(Path.Combine(_at.Home, f))));

    sealed class Ui : IInstallUi
    {
        public Answer Says = Answer.Install;
        public bool Again;
        public readonly List<string> Told = [];
        public Action OnRetry = () => { };
        public Answer Ask(Arrival step, Version? installed, Version version) { Told.Add($"ask {step} {installed}>{version}"); return Says; }
        public bool Retry() { Told.Add("retry"); OnRetry(); return Again; }
        public void Tell(string text) => Told.Add("tell " + text);
        public void Start(string exe) => Told.Add("start " + exe);
    }

    bool Arrive(string from, Ui ui, Version? there = null) =>
        Install.Arrive(from, New, _at, _root, ui, _ => there ?? Old, TimeSpan.FromSeconds(5));

    [Fact]
    public void Only_a_copy_that_came_from_outside_is_asked_about()
    {
        Arrival Of(string folder) => Install.Decide(folder, New, _at, _root, _ => Old);
        Assert.Equal(Arrival.Offer, Of(Download()));
        Assert.Equal(Arrival.Run, Of(_at.Home));
        Assert.Equal(Arrival.Run, Of(_at.Home.ToUpperInvariant() + "\\"));
        var built = Path.Combine(_root, "work", "bin", "Release", "net8.0-windows");
        Directory.CreateDirectory(built);
        Assert.Equal(Arrival.Run, Of(built));
        var checkout = Download(name: "checkout");
        Write(Path.Combine(_root, "checkout", ".git"), "gitdir: elsewhere");
        Assert.Equal(Arrival.Run, Of(checkout));
        var alone = Path.GetDirectoryName(Write(Path.Combine(_root, "Temp1_shiftbar-win-x64.zip", "shiftbar", "shiftbar.exe")))!;
        Assert.Equal(Arrival.NotUnpacked, Of(alone));
        var ui = new Ui();
        Assert.True(Arrive(alone, ui));
        Assert.Contains("Extract All", Assert.Single(ui.Told));
        Assert.False(Directory.Exists(_at.Home));
    }

    [Fact]
    public void Installing_copies_its_own_files_and_nothing_else_and_tells_Windows()
    {
        var from = Download();
        Write(Path.Combine(from, "a letter.txt"), "not ours");
        var ui = new Ui();
        Assert.True(Arrive(from, ui));
        Assert.Equal(["ask Offer >2.0.0", "start " + _at.Exe], ui.Told);
        Assert.Equal(["LICENSE.txt", "README.md", @"engine\cswap.exe", @"engine\files.txt", @"licenses\dotnet-LICENSE.txt", @"licenses\dotnet-ThirdPartyNotices.txt", "shiftbar.exe", "tabtag.js"],
            Directory.EnumerateFiles(_at.Home, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_at.Home, f)).Order(StringComparer.Ordinal));
        Assert.Equal(_at.Exe, Install.Target(_at.Shortcut), ignoreCase: true);
        using var key = Registry.CurrentUser.OpenSubKey(_at.UninstallKey)!;
        Assert.Equal(("Shiftbar", "2.0.0", "trexchery", $"\"{_at.Exe}\" --uninstall"),
            ((string)key.GetValue("DisplayName")!, (string)key.GetValue("DisplayVersion")!, (string)key.GetValue("Publisher")!, (string)key.GetValue("UninstallString")!));
        Assert.Equal(_at.Exe + ",0", key.GetValue("DisplayIcon"));
        Assert.IsType<int>(key.GetValue("EstimatedSize"));
    }

    [Fact]
    public void Run_it_here_is_asked_once_and_closing_the_question_does_nothing()
    {
        var from = Download();
        var ui = new Ui { Says = Answer.Closed };
        Assert.True(Arrive(from, ui));
        ui.Says = Answer.Here;
        Assert.False(Arrive(from, ui));
        Assert.False(Arrive(from, ui));
        // The next version in the same folder, also beside an installed one: that was answered.
        Assert.Equal(Arrival.Run, Install.Decide(from, new(3, 0, 0), _at, _root, _ => Old));
        Assert.Equal(2, ui.Told.Count);
        Assert.False(Directory.Exists(_at.Home));
    }

    [Fact]
    public void One_installed_already_is_updated_when_older_and_opened_when_not()
    {
        Arrive(Download("old"), new Ui());
        var newer = Download("new", "Downloads2");
        var same = new Ui();
        Assert.True(Arrive(newer, same, there: New));
        Assert.Equal(["start " + _at.Exe], same.Told);
        Assert.Equal("old", File.ReadAllText(_at.Exe));
        var ui = new Ui();
        Assert.True(Arrive(newer, ui));
        Assert.Equal("ask Update 1.0.0>2.0.0", ui.Told[0]);
        Assert.Equal("new", File.ReadAllText(_at.Exe));
    }

    [Fact]
    public void An_update_that_cannot_be_put_in_place_opens_the_version_that_was_there()
    {
        Arrive(Download("old"), new Ui());
        var ui = new Ui();
        using (File.Open(_at.Exe, FileMode.Open, FileAccess.Read, FileShare.None)) // as a virus scanner holds it
            Assert.True(Arrive(Download("new", "Downloads2"), ui));
        Assert.Contains("could not be updated", ui.Told[1]);
        Assert.Equal("start " + _at.Exe, ui.Told[2]);
        AllSay("old");
        Assert.Equal(AppFiles.Always.Length, Directory.GetFiles(_at.Home, "*", SearchOption.AllDirectories).Length);
    }

    sealed class Killed : Exception;

    /// Stopped dead between any two changes on the disk: the same download is offered again, and leaves one whole version and no more.
    [Fact]
    public void A_swap_cut_short_is_offered_again_and_leaves_nothing_behind()
    {
        var newer = Download("new", "Downloads2");
        for (var at = 0; ; at++)
        {
            Updates.Swap(Updates.Stage(Download("old"), _at.Home));
            Updates.Tidy(_at.Home);
            var staged = Updates.Stage(newer, _at.Home);
            var left = at;
            Updates.Between = () => { if (left-- == 0) throw new Killed(); };
            try { Updates.Swap(staged); }
            catch (Killed) { left = -9; }
            finally { Updates.Between = null; }
            if (left != -9) { Assert.True(at > 8); break; }
            Assert.Equal("old", File.ReadAllText(_at.Exe)); // the program is the last: it still has the old version's number
            Assert.Equal(Arrival.Update, Install.Decide(newer, New, _at, _root, _ => Old));
            Arrive(newer, new Ui());
            AllSay("new");
            Assert.Equal(AppFiles.Always.Length, Directory.GetFiles(_at.Home, "*", SearchOption.AllDirectories).Length);
        }
    }

    [Fact]
    public async Task What_a_later_version_no_longer_has_goes_and_what_it_brings_is_known()
    {
        var first = Download("old");
        Write(Path.Combine(first, "lib", "helper.dll"));
        File.AppendAllLines(Path.Combine(first, AppFiles.List), ["", "lib/helper.dll", "../../outside.txt", "C:/outside.txt", "engine", ".shiftbar-update/x"]);
        var outside = Write(Path.Combine(_root, "outside.txt"), "theirs");
        Arrive(first, new Ui());
        Assert.True(File.Exists(Path.Combine(_at.Home, "lib", "helper.dll")));
        var second = Download("new", "Downloads2");
        Write(Path.Combine(second, "other.dll"));
        File.AppendAllLines(Path.Combine(second, AppFiles.List), ["", "other.dll"]);
        Arrive(second, new Ui());
        Assert.False(Directory.Exists(Path.Combine(_at.Home, "lib")));
        Assert.True(File.Exists(Path.Combine(_at.Home, "other.dll")));
        await Uninstall.Run(_at, new Things(), false, own: null, _root);
        Assert.False(Directory.Exists(_at.Home));
        Assert.Equal("theirs", File.ReadAllText(outside));
    }

    [Fact]
    public async Task Removing_takes_what_an_update_left_and_keeps_a_file_that_was_set_aside()
    {
        Arrive(Download(), new Ui());
        Write(Path.Combine(_at.Home, Updates.StageName, "new", "shiftbar.exe"));
        Write(Path.Combine(_at.Home, "engine", "cswap.exe.638712345678901234" + Updates.Old));
        var theirs = Write(Path.Combine(_at.Home, "helper.dll.638712345678901234" + Updates.Kept));
        await Uninstall.Run(_at, new Things(), false, own: null, _root);
        Assert.Equal([theirs], Directory.GetFileSystemEntries(_at.Home));
    }

    [Fact]
    public void What_is_installed_has_neither_the_mark_of_a_download_nor_that_of_a_disc()
    {
        var from = Download();
        var exe = Path.Combine(from, "shiftbar.exe");
        File.WriteAllText(exe + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3");
        File.SetAttributes(exe, FileAttributes.ReadOnly);
        Arrive(from, new Ui());
        File.SetAttributes(exe, FileAttributes.Normal);
        Assert.False(File.Exists(_at.Exe + ":Zone.Identifier"));
        Assert.Equal((FileAttributes)0, File.GetAttributes(_at.Exe) & FileAttributes.ReadOnly);
    }

    [Fact]
    public void Two_at_once_never_change_the_files_together()
    {
        var from = Download();
        using var held = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        var other = new Thread(() => { using (Install.Alone(_at, TimeSpan.Zero)) { held.Set(); done.Wait(); } });
        other.Start();
        held.Wait();
        var ui = new Ui();
        Assert.True(Install.Arrive(from, New, _at, _root, ui, _ => Old, TimeSpan.Zero));
        Assert.Contains("already", ui.Told[^1]);
        Assert.False(Directory.Exists(_at.Home));
        Write(_at.Exe);
        Install.Complete(_at, New, _root); // a start meanwhile waits for nothing
        Assert.False(File.Exists(_at.Shortcut));
        done.Set();
        other.Join();
        Assert.True(Arrive(from, ui, there: New)); // the first of the two did it: opened, not put in place again
        Assert.Equal("start " + _at.Exe, ui.Told[^1]);
    }

    [Fact]
    public void Quietly_it_installs_repairs_and_goes_back_and_starts_only_what_ran()
    {
        var said = new List<string>();
        int Quiet(string from, Version version) => Install.Quietly(from, version, _at, _root, said.Add, exe => said.Add("start " + exe), TimeSpan.FromSeconds(5));
        Assert.Equal(0, Quiet(Download("new"), New));
        Assert.Empty(said);
        Assert.Equal(0, Quiet(Download("old", "Downloads2"), Old));
        Assert.Equal("old", File.ReadAllText(_at.Exe));
        using (var key = Registry.CurrentUser.OpenSubKey(_at.UninstallKey)!)
            Assert.Equal(("1.0.0", $"\"{_at.Exe}\" --uninstall --quiet"), ((string)key.GetValue("DisplayVersion")!, (string)key.GetValue("QuietUninstallString")!));

        var held = new Mutex(false, _at.Mutex);
        Assert.Equal(1, Quiet(Download("new"), New)); // an older one, which only its own Exit ends
        Assert.Equal("old", File.ReadAllText(_at.Exe));
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, _at.QuitEvent);
        var tray = new Thread(() => { quit.WaitOne(); held.Dispose(); });
        tray.Start();
        said.Clear();
        Assert.Equal(0, Quiet(Download("new"), New));
        tray.Join();
        Assert.Equal(["start " + _at.Exe], said);

        var built = Path.Combine(_root, "bin", "Release");
        Write(Path.Combine(built, "engine", "cswap.exe"));
        Assert.Equal(1, Quiet(built, New));
    }

    /// A program of the test's own that runs from `file`, as a window opened as one account runs the engine.
    Process Running(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), file, overwrite: true);
        // It waits at its input until the test ends it.
        var p = Process.Start(new ProcessStartInfo(file, "/d /q /k") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        _mine.Add(p);
        return p;
    }

    [Fact]
    public void A_program_in_use_is_replaced_and_keeps_running()
    {
        var p = Running(Path.Combine(_at.Home, "engine", "cswap.exe"));
        Write(_at.Exe, "old");
        Assert.True(Arrive(Download(), new Ui()));
        Assert.False(p.HasExited);
        Assert.Equal("new", File.ReadAllText(Path.Combine(_at.Home, "engine", "cswap.exe")));
        Assert.Single(Directory.GetFiles(Path.Combine(_at.Home, "engine"), "*" + Updates.Old));
    }

    [Fact]
    public void The_running_tray_is_asked_to_leave_and_an_older_one_is_left_to_the_person()
    {
        var held = new Mutex(false, _at.Mutex);
        Assert.False(Install.AskToQuit(_at, TimeSpan.Zero)); // it has no ear for it
        var ui = new Ui { Again = true };
        ui.OnRetry = held.Dispose; // the person chose Exit
        Assert.True(Arrive(Download(), ui));
        Assert.Contains("retry", ui.Told);

        held = new Mutex(false, _at.Mutex);
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, _at.QuitEvent);
        var tray = new Thread(() => { quit.WaitOne(); held.Dispose(); });
        tray.Start();
        Assert.True(Install.AskToQuit(_at, TimeSpan.FromSeconds(10)));
        tray.Join();
    }

    [Fact]
    public void A_copy_at_home_quietly_adds_what_is_missing()
    {
        Write(_at.Exe);
        Install.Complete(_at, New, _root);
        Assert.True(File.Exists(_at.Shortcut));
        using var key = Registry.CurrentUser.OpenSubKey(_at.UninstallKey)!;
        Assert.Equal("2.0.0", key.GetValue("DisplayVersion"));
    }

    /// The person's shortcut, and files in the folder that only look like leftovers.
    [Fact]
    public void A_later_start_changes_nothing_a_person_did()
    {
        Write(_at.Exe);
        var theirs = new[] { "shiftbar.exe.old-20261227083620", "notes.old-20261227", @"engine\cswap.exe.old-20261227114034", "tabtag-watch.ps1", "my.shiftbar-old" }
            .Select(n => Write(Path.Combine(_at.Home, n))).ToList();
        Write(_at.Shortcut, "made by hand");
        Install.Complete(_at, New, _root);
        Updates.Tidy(_at.Home);
        Assert.Equal("made by hand", File.ReadAllText(_at.Shortcut));
        File.Delete(_at.Shortcut);
        Install.Complete(_at, New, _root);
        Install.Complete(_at, new(3, 0, 0), _root); // after an update from within
        Assert.False(File.Exists(_at.Shortcut));
        using var key = Registry.CurrentUser.OpenSubKey(_at.UninstallKey)!;
        Assert.Equal("3.0.0", key.GetValue("DisplayVersion"));
        Assert.All(theirs, f => Assert.True(File.Exists(f), f));
    }

    [Fact]
    public void A_copy_looked_at_elsewhere_does_not_take_the_place_of_the_installed_one_at_sign_in()
    {
        Write(_at.Exe);
        Assert.True(Startup.Keeps($"\"{_at.Exe}\" --minimized", _at.Exe));
        Assert.False(Startup.Keeps(@"""C:\Downloads\shiftbar\shiftbar.exe"" --minimized", _at.Exe));
        File.Delete(_at.Exe);
        Assert.False(Startup.Keeps($"\"{_at.Exe}\" --minimized", _at.Exe));
    }

    sealed class Things : IPutThere
    {
        public readonly List<string> Did = [];
        public bool AccountsStay;
        public IPutThere? Engine; // the real one, without an engine
        public Task<IReadOnlyList<string>> TurnsOff() { if (Engine != null) return Engine.TurnsOff(); Did.Add("turns"); return Task.FromResult<IReadOnlyList<string>>([]); }
        public Task<bool> CodexOff() { if (Engine != null) return Engine.CodexOff(); Did.Add("codex"); return Task.FromException<bool>(new EngineException("codex says no")); }
        public Task<IReadOnlyList<string>> RemoveComputers() { if (Engine != null) return Engine.RemoveComputers(); Did.Add("computers"); return Task.FromResult<IReadOnlyList<string>>([]); }
        public Task<bool> DeleteAccounts() { if (Engine != null) return Engine.DeleteAccounts(); Did.Add("accounts"); return Task.FromResult(!AccountsStay); }
        public void StartOff() => Did.Add("start");
        public void TabNames() => Did.Add("tabs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_undoes_each_thing_and_one_that_fails_stops_none(bool delete)
    {
        Arrive(Download(), new Ui());
        Write(Path.Combine(_at.Data, "settings.json"), "{}");
        var things = new Things();
        var notes = await Uninstall.Run(_at, things, delete, own: null, _root);
        Assert.Equal(delete ? ["turns", "codex", "computers", "accounts", "start", "tabs"] : ["turns", "codex", "computers", "start", "tabs"], things.Did);
        Assert.Contains("codex says no", Assert.Single(notes));
        Assert.False(Directory.Exists(_at.Home));
        Assert.False(File.Exists(Path.Combine(_at.Data, "settings.json")));
        Assert.False(Directory.Exists(_at.Data));
        Assert.False(File.Exists(_at.Shortcut));
        Assert.Null(Registry.CurrentUser.OpenSubKey(_at.UninstallKey));
    }

    [Fact]
    public async Task Removing_leaves_the_persons_files_and_what_is_in_use_goes_at_the_next_sign_in()
    {
        Arrive(Download(), new Ui());
        var p = Running(Path.Combine(_at.Home, "engine", "cswap.exe"));
        var theirs = Write(Path.Combine(_at.Home, "notes.txt"), "mine");
        var notes = await Uninstall.Run(_at, new Things { AccountsStay = true }, true, own: _at.Exe, _root);
        Assert.False(p.HasExited);
        Assert.Contains(notes, n => n.Contains(".claude-swap-backup"));
        Assert.Contains(notes, n => n.Contains("next sign in"));
        Assert.True(File.Exists(_at.Exe)); // the running program goes last
        Uninstall.Leave(_at, _at.Exe);
        Assert.Equal([theirs], Directory.GetFiles(_at.Home, "*", SearchOption.AllDirectories));
        Assert.Equal(2, Directory.GetFiles(_at.Removed).Length);
        using var once = Registry.CurrentUser.OpenSubKey(_at.RunOnceKey)!;
        var says = Assert.IsType<string>(once.GetValue("ShiftbarRemove"));
        Assert.Equal($"cmd.exe /c for %i in (1 2 6) do @if exist \"{_at.Removed}\" (ping -n %i 127.0.0.1 >nul & rmdir /s /q \"{_at.Removed}\")", says);
    }

    static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public async Task Removing_never_goes_through_a_link_or_takes_a_file_that_is_not_its_own()
    {
        Arrive(Download(), new Ui());
        var elsewhere = Path.Combine(_root, "Documents");
        string[] theirs =
        [
            Write(Path.Combine(elsewhere, "cswap.exe")), Write(Path.Combine(elsewhere, "x.old-12345678")), Write(Path.Combine(elsewhere, "cswap.exe.638712345678901234" + Updates.Old)),
            Write(Path.Combine(elsewhere, "_internal", "a")), Write(Path.Combine(_at.Home, "licenses", "my licence.txt")), Write(Path.Combine(_at.Home, "a.old-20261227")),
            Write(Path.Combine(_at.Data, "notes", "a.txt")), Write(Path.Combine(_at.Data, "backup.zip")),
            Write(Path.Combine(_root, "Downloads2", "shiftbar", "shiftbar.exe")), // another copy
        ];
        Directory.Delete(Path.Combine(_at.Home, "engine"), recursive: true);
        Junction(Path.Combine(_at.Home, "engine"), elsewhere);
        Junction(Path.Combine(_at.Home, "docs"), elsewhere);
        Write(Path.Combine(_at.Data, "settings.json"));
        Junction(Path.Combine(_at.Data, "prime"), elsewhere);
        Install.Complete(_at, New, _root);
        await Uninstall.Run(_at, new Things(), false, own: null, _root);
        Assert.All(theirs, f => Assert.True(File.Exists(f), f));
        Assert.False(File.Exists(_at.Exe));
        Assert.False(File.Exists(Path.Combine(_at.Data, "settings.json")));
        Updates.Tidy(_at.Home);
        Assert.All(theirs, f => Assert.True(File.Exists(f), f));
        Assert.Contains("a link", Assert.Throws<UpdateException>(() => Install.Put(Download(), _at, New)).Message); // nor is anything put there through one
        foreach (var link in new[] { "engine", "docs" }) Directory.Delete(Path.Combine(_at.Home, link));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData("")]
    [InlineData(@"Programs\shiftbar")]
    [InlineData(@"C:\Users\me")]
    [InlineData(@"C:\Users")]
    public async Task Without_its_own_folder_nothing_is_removed(string home)
    {
        var things = new Things();
        foreach (var at in new[] { _at with { Home = home }, _at with { Data = home }, _at with { Removed = home } })
        {
            Assert.Single(await Uninstall.Run(at, things, true, null, @"C:\Users\me"));
            Assert.Equal(Arrival.Run, Install.Decide(Download(), New, at, @"C:\Users\me", _ => Old));
        }
        Assert.Empty(things.Did);
        Assert.False((_at with { Home = @"C:\Users\shiftbar" }).Sound(@"C:\Users\shiftbar"));
        Assert.True((_at with { Home = @"C:\Users\shiftbar\AppData\Local\Programs\shiftbar" }).Sound(@"C:\Users\shiftbar"));
    }

    [Fact]
    public async Task Without_its_engine_it_can_still_be_removed()
    {
        Arrive(Download(), new Ui());
        var things = new Things { Engine = new PutThere(null) };
        var notes = await Uninstall.Run(_at, things, true, null, _root);
        Assert.False(Directory.Exists(_at.Home));
        Assert.Equal(["start", "tabs"], things.Did);
        Assert.Contains(notes, n => n.Contains("Install it once more"));
        Assert.Contains(notes, n => n.Contains(".claude-swap-backup"));
    }

    /// Whatever the program comes to keep in its data folder has to be on the list an uninstall goes by.
    [Fact]
    public void An_uninstall_knows_every_file_the_program_keeps()
    {
        var kept = Directory.GetFiles(Path.Combine(Repo(), "dock", "Shiftbar"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\"))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"Path\.Combine\((?:DockSettings\.)?(?:Dir|Data), ""([^""]+)""")).Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.True(kept.Count > 12, string.Join(' ', kept));
        Assert.All(kept, k => Assert.Contains(k, Uninstall.Data));
    }

    [Theory]
    [InlineData("--preload=C:/Users/AB~1/shiftbar/tabtag.js", null)]
    [InlineData("--preload \"C:/a b/tabtag.js\"", null)]
    [InlineData("--smol --preload=D:/x/tabtag.js --preload=D:/mine.js", "--smol --preload=D:/mine.js")]
    public void Only_our_part_of_BUN_OPTIONS_is_taken_out(string was, string? left) => Assert.Equal(left, Uninstall.WithoutTabTag(was));

    [Fact]
    public void The_release_build_puts_in_the_zip_what_an_install_copies()
    {
        var build = File.ReadAllText(Path.Combine(Repo(), "dock", "build.ps1"));
        foreach (var item in AppFiles.Always.Where(i => !i.EndsWith(".exe"))) Assert.Contains($"'{item.Replace('/', '\\')}'", build);
    }

    static string Repo()
    {
        var at = new DirectoryInfo(AppContext.BaseDirectory);
        while (at != null && !File.Exists(Path.Combine(at.FullName, "dock", "build.ps1"))) at = at.Parent;
        return at!.FullName;
    }
}
