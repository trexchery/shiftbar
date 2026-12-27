using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shiftbar.Mac;
using Xunit;

namespace Shiftbar.Mac.Tests;

/// What GitHub would answer, out of memory.
sealed class Published : HttpMessageHandler
{
    public byte[] Zip = [];
    public string? Sum, Version = "0.11.0";
    public int Asked;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage ask, CancellationToken ct)
    {
        Asked++;
        const string Asset = "shiftbar-macos-arm64.zip";
        var at = $"https://github.com/trexchery/shiftbar/releases/download/v{Version}/";
        HttpContent content = ask.RequestUri!.Host == "api.github.com" ? new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = "v" + Version, draft = false, prerelease = false,
                assets = new[] { new { name = Asset, size = (long)Zip.Length, browser_download_url = at + Asset }, new { name = Asset + ".sha256", size = 90L, browser_download_url = at + Asset + ".sha256" } },
            }))
            : ask.RequestUri.AbsolutePath.EndsWith(".sha256") ? new StringContent($"{Sum ?? Convert.ToHexString(SHA256.HashData(Zip))}  {Asset}\n")
            : new ByteArrayContent(Zip);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}

/// Two apps of text in a folder of their own: the one installed, and the one released.
sealed class Apps : IDisposable
{
    public readonly Temp T = new();
    public readonly Published Hub = new();
    public string Data => T["data"];
    public string App => T["apps", "Shiftbar.app"];

    public Apps()
    {
        foreach (var (file, text) in Files("0.10.1")) Write(Path.Combine(App, file), text);
        Hub.Zip = Pack(Files("0.11.0"));
    }

    static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public static (string, string)[] Files(string version, string id = "com.shiftbar.app") =>
    [
        ("Contents/Info.plist", $"<key>CFBundleIdentifier</key><string>{id}</string>\n<key>CFBundleShortVersionString</key><string>{version}</string>"),
        ("Contents/MacOS/Shiftbar", "app " + version), ("Contents/MacOS/cswap", "engine " + version),
    ];

    public static byte[] Pack(params (string Name, string Text)[] files)
    {
        using var all = new MemoryStream();
        using (var zip = new ZipArchive(all, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
                using (var w = new StreamWriter(zip.CreateEntry("Shiftbar.app/" + name).Open())) w.Write(text);
        return all.ToArray();
    }

    public Updates New(Func<string, string?>? examine = null) => new(Data, new Version(0, 10, 1), mac: true, () => true, Hub)
    {
        Ditto = (zip, to) =>
        {
            using var read = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            ZipFile.ExtractToDirectory(read, to);
        },
        Examine = examine ?? (_ => null),
    };

    public async Task<Staged> Fetch()
    {
        var u = New();
        return await u.FetchAsync((await u.CheckAsync())!, App);
    }

    public string Version => Updates.BundleVersion(App);
    public bool Whole => File.ReadAllText(Path.Combine(App, "Contents", "MacOS", "Shiftbar")) == "app " + Version
        && File.ReadAllText(Path.Combine(App, "Contents", "MacOS", "cswap")) == "engine " + Version;

    public void Dispose()
    {
        Updates.Between = null;
        T.Dispose();
    }
}

sealed class Fake(Func<bool> exited) : IStarted
{
    public bool Killed;
    public bool Exited => Killed || exited();
    public void Kill() => Killed = true;
}

/// An update on a Mac: what is checked, how the two apps change places, and what brings the old one back. On a real Mac the two
/// change places in one call (renamex_np); elsewhere these stand in three renames for it.
public sealed class UpdateTests : IDisposable
{
    readonly Apps a = new();
    readonly List<string> started = [], logged = [];
    readonly Func<string, string[], IStarted?> _start = MacHandover.Start;
    readonly TimeSpan _patience = MacHandover.Patience;

    public void Dispose()
    {
        (MacHandover.Start, MacHandover.Patience) = (_start, _patience);
        Environment.SetEnvironmentVariable("SHIFTBAR_UPDATE_SAID", null);
        a.Dispose();
    }

    /// Each start takes the next of `how`: what the started app does.
    void Starts(params Func<IStarted?>[] how)
    {
        var n = 0;
        MacHandover.Start = (program, _) =>
        {
            started.Add($"{a.Version} {Environment.GetEnvironmentVariable("SHIFTBAR_UPDATE_SAID")}".Trim());
            return n < how.Length ? how[n++]() : new Fake(() => false);
        };
    }

    bool Go(Staged s, bool others = false) => MacHandover.Go(s, [], () => others, logged.Add);

    [Fact]
    public async Task A_good_update_takes_the_old_ones_place_once_it_says_that_it_runs()
    {
        var staged = await a.Fetch();
        Assert.Equal("0.10.1", a.Version); // nothing is touched before the swap
        Starts(() =>
        {
            Assert.False(MacHandover.Undone(a.App, [], () => { }, logged.Add)); // the new one's own first start
            MacHandover.Up(a.App);
            return new Fake(() => false);
        });
        Assert.True(Go(staged));
        Assert.Equal("0.11.0", a.Version);
        Assert.True(a.Whole);
        a.New().Sweep(a.App);
        Assert.False(Directory.Exists(a.T["apps", ".shiftbar-update"]));
        Assert.False(MacHandover.Undone(a.App, [], () => { }, logged.Add));
    }

    [Fact]
    public async Task A_new_version_that_dies_is_put_back_and_the_old_one_says_why()
    {
        var staged = await a.Fetch();
        Starts(() => new Fake(() => true));
        Assert.False(Go(staged));
        Assert.Equal(["0.11.0", "0.10.1 The new version did not start, so this one is back."], started);
        Assert.True(a.Whole);
    }

    [Fact]
    public async Task A_new_version_that_hangs_is_ended_and_put_back()
    {
        var staged = await a.Fetch();
        var hangs = new Fake(() => false);
        MacHandover.Patience = TimeSpan.FromMilliseconds(500);
        Starts(() => hangs);
        Assert.False(Go(staged));
        Assert.True(hangs.Killed);
        Assert.Equal("0.10.1", a.Version);
    }

    [Fact]
    public async Task One_that_the_person_started_in_the_same_moment_speaks_for_both()
    {
        var staged = await a.Fetch();
        MacHandover.Patience = TimeSpan.FromSeconds(1);
        Starts(() => new Fake(() => true));
        Assert.True(Go(staged, others: true));
        Assert.Equal("0.11.0", a.Version);
    }

    [Fact]
    public async Task A_new_version_that_started_before_and_never_said_so_is_put_back_at_the_next_start()
    {
        Updates.Swap(await a.Fetch()); // and the old one was ended before it heard anything
        Starts();
        var let = 0;
        Assert.False(MacHandover.Undone(a.App, [], () => let++, logged.Add)); // its first start
        Assert.True(MacHandover.Undone(a.App, [], () => let++, logged.Add));
        Assert.Equal((1, "0.10.1"), (let, a.Version));
        Assert.Equal(["0.10.1 The new version did not start, so this one is back."], started);
        Assert.True(a.Whole);
    }

    [Fact]
    public async Task A_download_of_a_folder_that_someone_replaced_meanwhile_is_left_alone()
    {
        Updates.Swap(await a.Fetch());
        File.WriteAllText(Path.Combine(a.App, "Contents", "Info.plist"), "<key>CFBundleShortVersionString</key><string>0.12.0</string>"); // dragged over by hand
        Starts();
        Assert.False(MacHandover.Undone(a.App, [], () => { }, logged.Add));
        Assert.Equal("0.12.0", a.Version);
        Assert.True(Updates.Settled(a.App));
    }

    sealed class Killed : Exception;

    /// Stopped dead at any step of the swap or of its undoing: there is one whole app at the path, and the next starts find the way.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cut_short_at_every_step_the_app_stays_whole(bool undoing)
    {
        var cuts = 0;
        for (var at = 0; ; at++)
        {
            using var b = new Apps();
            var staged = await b.Fetch();
            var left = at;
            Action count = () => { if (left-- == 0) throw new Killed(); };
            var whole = false;
            try
            {
                Updates.Between = undoing ? null : count;
                var undo = Updates.Swap(staged);
                Updates.Between = count;
                if (undoing) undo();
                whole = true;
            }
            catch (Killed) { cuts++; }
            Updates.Between = null;
            Assert.True(b.Whole, $"at {at}: {b.Version}");
            MacHandover.Start = (_, _) => new Fake(() => false);
            // The next start, and, where that was the new version's first and it says nothing, the one after.
            if (!MacHandover.Undone(b.App, [], () => { }, logged.Add)) MacHandover.Undone(b.App, [], () => { }, logged.Add);
            Assert.True(b.Whole, $"at {at}: {b.Version}");
            Assert.Equal("0.10.1", b.Version);
            Assert.True(Updates.Settled(b.App));
            if (whole) break;
        }
        Assert.Equal(undoing ? 2 : 1, cuts);
    }

    async Task<string> Refused(Updates u)
    {
        var release = await u.CheckAsync();
        Assert.NotNull(release);
        var why = (await Assert.ThrowsAsync<UpdateException>(() => u.FetchAsync(release!, a.App))).Message;
        Assert.Equal("0.10.1", a.Version);
        Assert.False(Directory.Exists(a.T["apps", ".shiftbar-update"]));
        return why;
    }

    [Fact]
    public async Task Another_checksum_another_version_or_another_app_changes_nothing()
    {
        a.Hub.Sum = new string('0', 64);
        Assert.Contains("not what the release says", await Refused(a.New()));
        a.Hub.Sum = null;
        a.Hub.Zip = Apps.Pack(Apps.Files("0.12.0"));
        Assert.Contains("not what the release says", await Refused(a.New()));
        a.Hub.Zip = Apps.Pack(Apps.Files("0.11.0", id: "com.example.other"));
        Assert.Contains("unexpected", await Refused(a.New()));
    }

    [Fact]
    public async Task A_version_for_a_newer_macOS_changes_nothing()
    {
        var files = Apps.Files("0.11.0");
        files[0].Item2 += "\n<key>LSMinimumSystemVersion</key><string>14.0</string>";
        a.Hub.Zip = Apps.Pack(files);
        var u = a.New();
        u.MacOS = new(13, 7, 1);
        Assert.Equal("The new version needs macOS 14.0 or later, so nothing was changed.", await Refused(u));
        u.MacOS = new(14, 0, 0);
        await u.FetchAsync((await u.CheckAsync())!, a.App);
    }

    [Fact]
    public async Task An_app_that_is_not_whole_or_does_not_run_changes_nothing() =>
        Assert.Equal("The new version is not whole, so nothing was changed.", await Refused(a.New(_ => "The new version is not whole, so nothing was changed.")));

    [Fact]
    public async Task A_link_that_leads_out_of_the_app_is_refused()
    {
        var outside = a.T.Put("secret", "s");
        var u = a.New();
        var ditto = u.Ditto;
        var made = true;
        u.Ditto = (zip, to) =>
        {
            ditto(zip, to);
            try { File.CreateSymbolicLink(Path.Combine(to, "Shiftbar.app", "Contents", "out"), outside); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { made = false; } // Windows without the right to
        };
        var release = await u.CheckAsync();
        try { await u.FetchAsync(release!, a.App); Assert.False(made); }
        catch (UpdateException e) { Assert.Contains("unexpected", e.Message); }
    }

    [Fact]
    public void Where_the_app_cannot_replace_itself_the_download_page_is_offered()
    {
        if (OperatingSystem.IsMacOS()) return; // there the disk is asked too
        Assert.Null(Updates.CannotInstall(a.App, mac: true));
        Assert.Contains("not installed", Updates.CannotInstall("/private/var/folders/x/AppTranslocation/y/d/Shiftbar.app", mac: true));
        Assert.Contains("not installed", Updates.CannotInstall(a.T["apps"], mac: true)); // outside a bundle
        Assert.Contains("cannot be written", Updates.CannotInstall(a.T["nowhere", "Shiftbar.app"], mac: true));
        a.T.Put("dock/Shiftbar/Shiftbar.csproj", ""); // a build tree
        Assert.Contains("not installed", Updates.CannotInstall(a.App, mac: true));
    }
}
