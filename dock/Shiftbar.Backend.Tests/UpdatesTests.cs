using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shiftbar;
using Xunit;

namespace Shiftbar.Backend.Tests;

/// GitHub as far as an update sees it: a real server on this computer, with the addresses the updater asks turned towards it.
sealed class FakeGitHub : IDisposable
{
    public sealed record Answer(int Status, byte[] Body, string? Location = null, string? Etag = null, int Short = 0);

    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public readonly Dictionary<string, Answer> Says = [];
    /// Each request's address and headers.
    public readonly List<(string Url, string Head)> Asked = [];

    public FakeGitHub()
    {
        _listener.Start();
        _ = Task.Run(Serve);
    }

    public void Dispose() => _listener.Stop();

    async Task Serve()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            using (client)
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n") && await stream.ReadAsync(one) == 1) head.Append((char)one[0]);
                var url = "https://" + head.ToString().Split(' ')[1].TrimStart('/');
                lock (Asked) Asked.Add((url, head.ToString()));
                var a = Says.GetValueOrDefault(url) ?? new(404, []);
                if (a.Etag != null && head.ToString().Contains("If-None-Match: " + a.Etag)) a = new(304, []);
                var top = $"HTTP/1.1 {a.Status} x\r\nContent-Length: {a.Body.Length}\r\nConnection: close\r\n"
                    + (a.Location != null ? $"Location: {a.Location}\r\n" : "") + (a.Etag != null ? $"ETag: {a.Etag}\r\n" : "") + "\r\n";
                try
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(top));
                    await stream.WriteAsync(a.Body.AsMemory(0, a.Body.Length - a.Short)); // short of what was promised: cut off
                }
                catch (IOException) { }
            }
        }
    }

    public HttpMessageHandler Handler => new Turn(((IPEndPoint)_listener.LocalEndpoint).Port);

    sealed class Turn(int port) : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage ask, CancellationToken ct)
        {
            ask.RequestUri = new($"http://127.0.0.1:{port}/{ask.RequestUri!.Host}{ask.RequestUri.PathAndQuery}");
            return base.SendAsync(ask, ct);
        }
    }
}

public sealed class UpdatesTests : IDisposable
{
    const string Latest = "https://api.github.com/repos/trexchery/shiftbar/releases/latest",
        Zip = "https://github.com/trexchery/shiftbar/releases/download/v0.11.0/shiftbar-win-x64.zip",
        Stored = "https://release-assets.githubusercontent.com/x/zip";

    readonly string _root = Directory.CreateTempSubdirectory("shiftbar-update-").FullName;
    readonly FakeGitHub _hub = new();
    string Data => Path.Combine(_root, "data");
    string Program => Path.Combine(_root, "program");

    public void Dispose()
    {
        _hub.Dispose();
        Updates.Between = null;
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    bool _on = true;
    /// The made-up programs are text: a Mac bundle's own list is read for its version, of the others it is told here.
    Updates New(string own = "0.10.1", bool mac = false, string inside = "0.11.0")
    {
        var u = new Updates(Data, Version.Parse(own), mac, () => _on, _hub.Handler);
        if (!mac) u.VersionOf = _ => Version.Parse(inside);
        return u;
    }

    static byte[] Pack(params (string Name, string Text)[] files)
    {
        using var all = new MemoryStream();
        using (var zip = new ZipArchive(all, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files)
            {
                var e = zip.CreateEntry(name);
                // "->" first: a link, as a Mac archive holds one.
                if (text.StartsWith("->")) e.ExternalAttributes = unchecked((int)0xA1ED0000);
                using var w = new StreamWriter(e.Open());
                w.Write(text.StartsWith("->") ? text[2..] : text);
            }
        return all.ToArray();
    }

    static byte[] Good => Pack(("shiftbar/shiftbar.exe", "new app"), (@"shiftbar\engine\cswap.exe", "new engine"), ("shiftbar/LICENSE.txt", "new licence"),
        ("shiftbar/licenses/dotnet-LICENSE.txt", "dotnet"));

    static string Release(string tag, long size, string asset = "shiftbar-win-x64.zip", bool draft = false, bool pre = false, string? url = null) => JsonSerializer.Serialize(new
    {
        tag_name = tag, draft, prerelease = pre,
        assets = new[]
        {
            new { name = asset, size, browser_download_url = url ?? $"https://github.com/trexchery/shiftbar/releases/download/{tag}/{asset}" },
            new { name = asset + ".sha256", size = 90L, browser_download_url = $"https://github.com/trexchery/shiftbar/releases/download/{tag}/{asset}.sha256" },
        },
    });

    /// Version 0.11.0 is out, its download the way GitHub serves it: a redirect to where the file lies.
    void Publish(byte[] zip, string? sum = null, string asset = "shiftbar-win-x64.zip", int cut = 0)
    {
        var url = $"https://github.com/trexchery/shiftbar/releases/download/v0.11.0/{asset}";
        _hub.Says[Latest] = new(200, Encoding.UTF8.GetBytes(Release("v0.11.0", zip.Length, asset)), Etag: "\"a1\"");
        _hub.Says[url] = new(302, [], Stored);
        _hub.Says[Stored] = new(200, zip, Short: cut);
        _hub.Says[url + ".sha256"] = new(200, Encoding.ASCII.GetBytes($"{sum ?? Convert.ToHexString(SHA256.HashData(zip)).ToLower()}  {asset}\n"));
    }

    /// The shipped layout, of the old version.
    void Install()
    {
        foreach (var (file, text) in new[] { ("shiftbar.exe", "old app"), ("engine/cswap.exe", "old engine"), ("LICENSE.txt", "old licence") })
        {
            var path = Path.Combine(Program, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
    }

    string Says(string file) => File.ReadAllText(Path.Combine(Program, file));
    void Untouched()
    {
        Assert.Equal(("old app", "old engine", "old licence"), (Says("shiftbar.exe"), Says("engine/cswap.exe"), Says("LICENSE.txt")));
        Assert.False(Directory.Exists(Path.Combine(Program, ".shiftbar-update")));
        Assert.False(Directory.Exists(Path.Combine(Data, "update")));
    }

    async Task<string> Refused(Updates u)
    {
        var release = await u.CheckAsync();
        Assert.NotNull(release);
        var why = (await Assert.ThrowsAsync<UpdateException>(() => u.FetchAsync(release!, Program))).Message;
        Untouched();
        return why;
    }

    [Theory]
    [InlineData("v0.11.0", "0.10.1", "0.11")]
    [InlineData("v0.10.2", "0.10.1", "0.10.2")]
    [InlineData("1.0", "0.10.1", "1.0")]
    [InlineData("v0.10.1", "0.10.1", null)]
    [InlineData("v0.9.9", "0.10.1", null)]
    [InlineData("v0.10", "0.10.0", null)]
    [InlineData("v0.11.0-rc1", "0.10.1", null)]
    [InlineData("nightly", "0.10.1", null)]
    public async Task Only_a_newer_release_is_told(string tag, string own, string? told)
    {
        _hub.Says[Latest] = new(200, Encoding.UTF8.GetBytes(Release(tag, 10)));
        Assert.Equal(told, (await New(own).CheckAsync())?.Name);
    }

    [Fact]
    public void Drafts_prereleases_other_systems_and_foreign_addresses_are_not_offered()
    {
        var u = New();
        Assert.NotNull(u.Parse(Release("v0.11.0", 10)));
        Assert.Null(u.Parse(Release("v0.11.0", 10, draft: true)));
        Assert.Null(u.Parse(Release("v0.11.0", 10, pre: true)));
        Assert.Null(u.Parse(Release("v0.11.0", 10, asset: "shiftbar-macos-arm64.zip")));
        Assert.NotNull(New(mac: true).Parse(Release("v0.11.0", 10, asset: "shiftbar-macos-arm64.zip")));
        Assert.Null(u.Parse(Release("v0.11.0", 10, url: "https://example.com/trexchery/shiftbar/releases/download/v0.11.0/shiftbar-win-x64.zip")));
        Assert.Null(u.Parse(Release("v0.11.0", 10, url: "http://github.com/trexchery/shiftbar/releases/download/v0.11.0/shiftbar-win-x64.zip")));
        Assert.Null(u.Parse(Release("v0.11.0", 10, url: "https://github.com/someone/else/releases/download/v0.11.0/shiftbar-win-x64.zip")));
    }

    [Fact]
    public async Task The_question_says_nothing_of_the_person_and_is_asked_again_with_the_tag()
    {
        Publish(Good);
        Assert.Equal("0.11", (await New().CheckAsync())!.Name);
        Assert.Equal("0.11", (await New().CheckAsync())!.Name); // after a restart, from "not modified"
        Assert.Equal(2, _hub.Asked.Count);
        Assert.Contains("If-None-Match: \"a1\"", _hub.Asked[1].Head);
        var sent = _hub.Asked[0].Head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(h => h.Split(':')[0]).Order();
        Assert.Equal(["Host", "User-Agent"], sent);
        Assert.Contains("User-Agent: Shiftbar\r\n", _hub.Asked[0].Head);
    }

    [Theory]
    [InlineData(500, "")]
    [InlineData(200, "not json")]
    [InlineData(200, "{}")]
    [InlineData(302, "")]
    public async Task A_failed_question_is_quiet(int status, string body)
    {
        _hub.Says[Latest] = new(status, Encoding.UTF8.GetBytes(body), status == 302 ? "https://example.com/" : null);
        Assert.Null(await New().CheckAsync());
        Assert.Single(_hub.Asked);
    }

    [Fact]
    public async Task With_the_setting_off_nothing_is_asked_and_nothing_offered()
    {
        Publish(Good);
        var u = New();
        _on = false;
        Assert.Null(await u.CheckAsync());
        Assert.Empty(_hub.Asked);
        Assert.False(File.Exists(Path.Combine(Data, "update.json")));
        _on = true;
        Assert.Equal("0.11", (await u.CheckAsync())!.Name);
        _on = false; // learned before, and still not offered
        Assert.Null(u.Found);
        Assert.Null(await u.CheckAsync());
        Assert.Single(_hub.Asked);
    }

    [Fact]
    public async Task No_network_is_quiet()
    {
        var u = New();
        _hub.Dispose();
        Assert.Null(await u.CheckAsync());
    }

    [Fact]
    public async Task A_new_version_takes_the_old_ones_place_and_the_rest_is_swept_later()
    {
        Install();
        Publish(Good);
        var u = New();
        var percent = new List<int>();
        var staged = await u.FetchAsync((await u.CheckAsync())!, Program, new Now(percent.Add));
        Assert.Equal(100, percent[^1]);
        Assert.Equal("old app", Says("shiftbar.exe")); // nothing is touched before the swap
        Updates.Swap(staged);
        Assert.Equal(("new app", "new engine", "new licence", "dotnet"), (Says("shiftbar.exe"), Says("engine/cswap.exe"), Says("LICENSE.txt"), Says("licenses/dotnet-LICENSE.txt")));
        Assert.Equal(3, Directory.GetFiles(Program, "*.shiftbar-old", SearchOption.AllDirectories).Length);
        u.Sweep(Program);
        Assert.Empty(Directory.GetFiles(Program, "*.shiftbar-old", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Path.Combine(Program, ".shiftbar-update")));
    }

    sealed class Now(Action<int> then) : IProgress<int> { public void Report(int v) => then(v); }

    [Fact]
    public async Task A_swap_can_be_taken_back()
    {
        Install();
        Publish(Good);
        var u = New();
        Updates.Swap(await u.FetchAsync((await u.CheckAsync())!, Program))();
        Assert.Equal(("old app", "old engine", "old licence"), (Says("shiftbar.exe"), Says("engine/cswap.exe"), Says("LICENSE.txt")));
        Assert.False(File.Exists(Path.Combine(Program, "licenses", "dotnet-LICENSE.txt")));
    }

    [Fact]
    public async Task A_program_that_runs_is_renamed_but_a_locked_file_undoes_everything()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere a held file does not stop a rename
        Install();
        Publish(Good);
        var u = New();
        var staged = await u.FetchAsync((await u.CheckAsync())!, Program);
        // The program itself goes last: the others are already in place when it refuses.
        using (new FileStream(Path.Combine(Program, "shiftbar.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Contains("in use", Assert.Throws<UpdateException>(() => Updates.Swap(staged)).Message);
        Assert.Equal(("old app", "old engine", "old licence"), (Says("shiftbar.exe"), Says("engine/cswap.exe"), Says("LICENSE.txt")));
        Assert.Empty(Directory.GetFiles(Program, "*.shiftbar-old", SearchOption.AllDirectories));
        // As a running program holds its file: it may be renamed.
        using (new FileStream(Path.Combine(Program, "engine", "cswap.exe"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            Updates.Swap(staged);
            Assert.Equal("new engine", Says("engine/cswap.exe"));
        }
    }

    [Fact]
    public async Task A_wrong_checksum_changes_nothing()
    {
        Install();
        Publish(Good, sum: new string('0', 64));
        Assert.Contains("not what the release says", await Refused(New()));
    }

    [Fact]
    public async Task A_download_cut_off_changes_nothing()
    {
        Install();
        Publish(Good, cut: 20);
        Assert.Contains("did not arrive whole", await Refused(New()));
    }

    [Fact]
    public async Task A_download_of_another_size_changes_nothing()
    {
        Install();
        Publish(Good);
        _hub.Says[Stored] = new(200, [.. Good, 0]);
        Assert.Contains("not what the release says", await Refused(New()));
    }

    [Theory]
    [InlineData("https://example.com/zip")]
    [InlineData("http://objects.githubusercontent.com/zip")]
    public async Task A_redirect_elsewhere_is_refused_and_not_followed(string to)
    {
        Install();
        Publish(Good);
        _hub.Says[Zip] = new(302, [], to);
        Assert.Contains("other than GitHub", await Refused(New()));
        Assert.DoesNotContain(_hub.Asked, a => a.Url.Contains("/zip"));
    }

    [Theory]
    [InlineData("shiftbar/../evil.exe")]
    [InlineData("../evil.exe")]
    [InlineData("shiftbar/engine/../../evil.exe")]
    [InlineData("C:/evil.exe")]
    [InlineData("/evil.exe")]
    [InlineData("other/evil.exe")]
    [InlineData("shiftbar/evil.exe:hidden")]
    [InlineData("shiftbar/evil.exe.")]
    [InlineData("shiftbar/NUL")]
    [InlineData("shiftbar/com1.txt")]
    [InlineData("shiftbar//evil.exe")]
    [InlineData("shiftbar/.shiftbar-update/evil.exe")]
    [InlineData("shiftbar/evil.exe.1.shiftbar-old")]
    [InlineData("shiftbar/SHIFTBAR.EXE")]
    public async Task A_zip_that_reaches_elsewhere_changes_nothing(string name)
    {
        Install();
        Publish(Pack(("shiftbar/shiftbar.exe", "new app"), ("shiftbar/engine/cswap.exe", "new engine"), (name, "evil")));
        Assert.Contains("unexpected", await Refused(New()));
        Assert.Empty(Directory.GetFiles(_root, "evil.exe", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_later_release_may_bring_files_no_one_knows_yet()
    {
        Install();
        Publish(Pack(("shiftbar/shiftbar.exe", "new app"), ("shiftbar/engine/cswap.exe", "new engine"), ("shiftbar/helper.dll", "helper"), ("shiftbar/lib/deep/er/x.dll", "x"),
            ("shiftbar/engine/files.txt", "helper.dll\nlib/deep/er/x.dll\n")));
        var u = New();
        Updates.Swap(await u.FetchAsync((await u.CheckAsync())!, Program));
        Assert.Equal(("new app", "helper", "x"), (Says("shiftbar.exe"), Says("helper.dll"), Says("lib/deep/er/x.dll")));
        // And the one after that knows them as Shiftbar's.
        Updates.Swap(await u.FetchAsync(u.Found!, Program));
        u.Sweep(Program);
        Assert.Equal(["shiftbar.exe", "helper.dll", "LICENSE.txt"], Directory.GetFiles(Program).Select(Path.GetFileName).OrderByDescending(f => f, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_file_that_is_not_Shiftbars_is_never_lost()
    {
        Install();
        File.WriteAllText(Path.Combine(Program, "notes.txt"), "mine");
        File.WriteAllText(Path.Combine(Program, "helper.dll"), "mine too");
        Publish(Pack(("shiftbar/shiftbar.exe", "new app"), ("shiftbar/engine/cswap.exe", "new engine"), ("shiftbar/helper.dll", "helper")));
        var u = New();
        Updates.Swap(await u.FetchAsync((await u.CheckAsync())!, Program));
        u.Sweep(Program);
        Assert.Equal(("mine", "helper"), (Says("notes.txt"), Says("helper.dll")));
        Assert.Equal("mine too", File.ReadAllText(Directory.GetFiles(Program, "helper.dll.*.kept").Single()));
    }

    [Theory]
    [InlineData("0.10.1")]
    [InlineData("0.9.0")]
    [InlineData("0.12.0")]
    public async Task Another_version_than_the_release_says_changes_nothing(string inside)
    {
        Install();
        Publish(Good);
        Assert.Contains("not what the release says", await Refused(New(inside: inside)));
    }

    [Fact]
    public async Task No_one_can_put_another_download_in_the_place_of_the_checked_one()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere a file is not held against its own person
        Install();
        Publish(Good);
        var u = New();
        var zip = Path.Combine(Data, "update", "shiftbar-win-x64.zip");
        var tries = 0;
        var staged = await u.FetchAsync((await u.CheckAsync())!, Program, new Now(_ =>
        {
            tries++;
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(zip, "evil"));
            Assert.ThrowsAny<IOException>(() => File.Delete(zip));
            Assert.ThrowsAny<IOException>(() => File.Move(zip, zip + ".x"));
        }));
        Assert.True(tries > 0);
        Assert.Equal("new app", File.ReadAllText(Path.Combine(staged.Folder, "shiftbar.exe")));
    }

    [Fact]
    public async Task A_link_in_the_way_is_not_written_through()
    {
        if (!OperatingSystem.IsWindows()) return;
        Install();
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "keep"), "keep");
        void Link(string at) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", at, elsewhere]) { CreateNoWindow = true, RedirectStandardOutput = true })!.WaitForExit();
        Directory.CreateDirectory(Data);
        Link(Path.Combine(Program, ".shiftbar-update"));
        Link(Path.Combine(Data, "update"));
        Publish(Good);
        var u = New();
        await u.FetchAsync((await u.CheckAsync())!, Program);
        u.Sweep(Program);
        Assert.Equal([Path.Combine(elsewhere, "keep")], Directory.GetFileSystemEntries(elsewhere));
        Directory.Delete(Path.Combine(Program, "engine"), recursive: true);
        File.WriteAllText(Path.Combine(elsewhere, "cswap.exe"), "");
        Link(Path.Combine(Program, "engine"));
        Assert.Contains("not installed", Updates.CannotInstall(Program, mac: false));
    }

    sealed class Killed : Exception;

    /// Stopped dead between any two changes on the disk, in the swap or in its undoing: the next start finds one whole version.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_swap_cut_short_is_put_back_at_the_next_start(bool undoing)
    {
        Publish(Good);
        var u = New();
        await u.CheckAsync();
        var (stopped, olds, news) = (0, 0, 0);
        for (var at = 0; ; at++)
        {
            if (Directory.Exists(Program)) Directory.Delete(Program, recursive: true);
            Install();
            var staged = await u.FetchAsync(u.Found!, Program);
            var left = at;
            void Count() { if (left-- == 0) throw new Killed(); }
            var killed = false;
            try
            {
                if (!undoing) Updates.Between = Count;
                var undo = Updates.Swap(staged);
                Updates.Mend(Program); // the new version started, before it failed
                Updates.Between = Count;
                if (undoing) undo();
            }
            catch (Killed) { killed = true; }
            Updates.Between = null;
            if (!killed) break;
            stopped++;
            if (OperatingSystem.IsWindows()) Assert.True(File.Exists(Path.Combine(Program, "shiftbar.exe")), $"no program after {at}");
            Updates.Mend(Program);
            var now = (Says("shiftbar.exe"), Says("engine/cswap.exe"), Says("LICENSE.txt"));
            if (now == ("old app", "old engine", "old licence"))
            {
                olds++;
                Assert.False(File.Exists(Path.Combine(Program, "licenses", "dotnet-LICENSE.txt")));
            }
            else
            {
                news++;
                Assert.Equal(("new app", "new engine", "new licence"), now);
                Assert.True(undoing);
            }
            u.Sweep(Program);
            Assert.False(Directory.Exists(Path.Combine(Program, ".shiftbar-update")));
            Assert.Empty(Directory.GetFiles(Program, "*.shiftbar-old", SearchOption.AllDirectories));
        }
        Assert.True(stopped >= 5 && olds >= 4 && (undoing || news == 0), $"{stopped} {olds} {news}");
    }

    /// What each start asks: does the version before have to come back?
    [Fact]
    public async Task A_new_version_that_never_said_it_runs_gives_way_at_its_second_start()
    {
        Install();
        Publish(Good);
        var u = New();
        Assert.False(Updates.Owes(Program));
        Updates.Swap(await u.FetchAsync((await u.CheckAsync())!, Program));
        Assert.False(Updates.Owes(Program)); // its first start
        Assert.True(Updates.Owes(Program));
        Assert.True(Updates.PutBack(Program));
        Assert.Equal(("old app", "old engine", "old licence"), (Says("shiftbar.exe"), Says("engine/cswap.exe"), Says("LICENSE.txt")));
        Assert.False(Updates.Owes(Program));
        Updates.Swap(await u.FetchAsync(u.Found!, Program));
        Assert.False(Updates.Owes(Program));
        Updates.Proven(Program); // it said so
        Assert.False(Updates.Owes(Program));
        Assert.Equal("new app", Says("shiftbar.exe"));
    }

    [Fact]
    public async Task A_zip_without_the_program_changes_nothing()
    {
        Install();
        Publish(Pack(("shiftbar/shiftbar.exe", "new app")));
        Assert.Contains("unexpected", await Refused(New()));
    }

    [Fact]
    public void A_build_tree_or_a_locked_folder_cannot_update_itself()
    {
        Install();
        Assert.Null(Updates.CannotInstall(Program, mac: false));
        File.WriteAllText(Path.Combine(Program, "shiftbar.dll"), "");
        Assert.Contains("not installed", Updates.CannotInstall(Program, mac: false));
        File.Delete(Path.Combine(Program, "shiftbar.dll"));
        Directory.CreateDirectory(Path.Combine(_root, "dock", "Shiftbar"));
        File.WriteAllText(Path.Combine(_root, "dock", "Shiftbar", "Shiftbar.csproj"), "");
        Assert.Contains("not installed", Updates.CannotInstall(Program, mac: false));
        Assert.Contains("not installed", Updates.CannotInstall("/private/var/x/AppTranslocation/y/Shiftbar.app", mac: true));
    }

    // ---- The Mac's bundle, unpacked by the tests where `ditto` would ----

    const string MacAsset = "shiftbar-macos-arm64.zip";
    static (string, string)[] Bundle => [("Shiftbar.app/Contents/Info.plist", "<key>CFBundleIdentifier</key><string>com.shiftbar.app</string>\n\t<key>CFBundleShortVersionString</key>\n\t<string>0.11.0</string>"), ("Shiftbar.app/Contents/MacOS/Shiftbar", "new app"),
        ("Shiftbar.app/Contents/Frameworks/P/Versions/3/P", "lib"), ("Shiftbar.app/Contents/Frameworks/P/Versions/Current", "->3"),
        ("Shiftbar.app/Contents/Frameworks/P/P", "->Versions/Current/P"), ("__MACOSX/Shiftbar.app/Contents/._x", "")];

    [Fact]
    public async Task A_bundle_is_swapped_whole_and_swept_later()
    {
        var app = Path.Combine(_root, "Applications", "Shiftbar.app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "gone-with-the-old"), "old");
        Publish(Pack(Bundle), asset: MacAsset);
        var u = New(mac: true);
        u.Examine = _ => null; // made of words, it is neither signed nor a program; UpdateTests of the Mac app look at real ones
        u.Ditto = (zip, to) => // the download is still held, which `ditto` does not mind
        {
            using var archive = new ZipArchive(new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            archive.ExtractToDirectory(to);
        };
        var staged = await u.FetchAsync((await u.CheckAsync())!, app);
        var undo = Updates.Swap(staged);
        Assert.Equal("new app", File.ReadAllText(Path.Combine(app, "Contents", "MacOS", "Shiftbar")));
        Assert.False(File.Exists(Path.Combine(app, "gone-with-the-old")));
        undo();
        Assert.Equal("old", File.ReadAllText(Path.Combine(app, "gone-with-the-old")));
        staged = await u.FetchAsync(u.Found!, app);
        Updates.Swap(staged);
        u.Sweep(app); // the new one has not said yet that it runs: the old app is still wanted
        Assert.True(Directory.Exists(Updates.OtherOf(app)));
        Updates.Proven(app);
        u.Sweep(app);
        Assert.Equal([app], Directory.GetFileSystemEntries(Path.GetDirectoryName(app)!));
    }

    [Theory]
    [InlineData("Shiftbar.app/Contents/out", "->../../..")]
    [InlineData("Shiftbar.app/Contents/out", "->/etc/passwd")]
    [InlineData("Shiftbar.app/Contents/out", "->MacOS/../../..")]
    [InlineData("Shiftbar.app/Contents/Frameworks/P/Versions/Current/in", "written through a link")]
    [InlineData("Elsewhere.app/x", "another app")]
    public async Task A_bundle_that_reaches_outside_is_refused(string name, string text)
    {
        var app = Path.Combine(_root, "Applications", "Shiftbar.app");
        Directory.CreateDirectory(app);
        Publish(Pack([.. Bundle, (name, text)]), asset: MacAsset);
        var u = New(mac: true);
        u.Ditto = (_, _) => Assert.Fail("unpacked");
        var release = await u.CheckAsync();
        Assert.Contains("unexpected", (await Assert.ThrowsAsync<UpdateException>(() => u.FetchAsync(release!, app))).Message);
        Assert.Equal([app], Directory.GetFileSystemEntries(Path.GetDirectoryName(app)!));
        Assert.Empty(Directory.GetFileSystemEntries(app));
    }
}
