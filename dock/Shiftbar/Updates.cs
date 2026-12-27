using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Shiftbar;

/// A version of Shiftbar newer than this one, and this system's download of it.
internal sealed record Release(Version Version, Uri Zip, Uri Checksum, long Size)
{
    /// "0.11", "0.10.2".
    public string Name => Updates.Said(Version);
}

/// A download that was checked and unpacked beside the program, ready to take its place. `Folder`: the new files.
internal sealed record Staged(string Target, string Folder, bool Mac);

/// Why an update did not happen, in words for the person.
internal sealed class UpdateException(string message) : Exception(message);

/// Windows: the files that are Shiftbar's in the folder it runs from, by their paths there: all that is installed, replaced or
/// deleted. What each release has, and what it says itself that it brought (build.ps1 writes that list).
internal static class AppFiles
{
    public const string Exe = "shiftbar.exe", Engine = "engine/cswap.exe", List = "engine/files.txt";
    internal static readonly string[] Always = [Engine, List, "licenses/dotnet-LICENSE.txt", "licenses/dotnet-ThirdPartyNotices.txt", "LICENSE.txt", "README.md", "tabtag.js", Exe];

    public static HashSet<string> In(string folder)
    {
        HashSet<string> named = new(Always, StringComparer.OrdinalIgnoreCase);
        try { named.UnionWith(File.ReadLines(Path.Combine(folder, List)).Where(Updates.Inside)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return named;
    }

    /// Those of `In` by their whole paths, without any that lies behind a link to somewhere else.
    public static List<string> Reach(string folder) => [.. In(folder).Where(f => LinkOnTheWay(folder, f) == null).Select(f => Path.GetFullPath(Path.Combine(folder, f)))];

    /// The first folder between `folder` and its file that is a link to another place; `folder` itself may be one.
    public static string? LinkOnTheWay(string folder, string file)
    {
        var at = folder;
        foreach (var part in file.Split('/')[..^1])
            if (IsLink(at = Path.Combine(at, part))) return at;
        return null;
    }

    public static bool IsLink(string folder) => Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0;
}

/// What Updates.cs reads and writes; named, for the Mac app is built without reflection.
[JsonSerializable(typeof(Updates.Reply))]
[JsonSerializable(typeof(List<Updates.Step>))]
[JsonSerializable(typeof(Updates.Trade))]
internal sealed partial class UpdateJson : JsonSerializerContext;

/// Learns from GitHub that a new version is out, and puts it where this one runs: Windows the folder of shiftbar.exe, macOS the
/// Shiftbar.app bundle. What it trusts is HTTPS from GitHub and a checksum from the same release: not a signature.
internal sealed partial class Updates
{
    public const string Page = "https://github.com/trexchery/shiftbar/releases/latest";
    static readonly Uri Latest = new("https://api.github.com/repos/trexchery/shiftbar/releases/latest");
    const string Downloads = "/trexchery/shiftbar/releases/download/";
    static readonly string[] Api = ["api.github.com"], Files = ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];

    /// The folder beside the program that a new version is unpacked into; the ends of the names of what it replaced, and of files
    /// that were not Shiftbar's and had the name of one that is: those stay.
    internal const string StageName = ".shiftbar-update", Old = ".shiftbar-old", Kept = ".kept";
    const long MostBytes = 500L << 20;
    const int MostFiles = 20_000;

    readonly HttpClient _http;
    readonly string _data;
    readonly Version _own;
    readonly bool _mac;
    readonly Func<bool> _on;
    /// Unpacks a checked Mac archive: `ditto`, which keeps links and permissions.
    internal Action<string, string> Ditto = RunDitto;
    /// The version that the unpacked program itself says it is.
    internal Func<Staged, Version?> VersionOf = ReadVersion;
    /// macOS: why the unpacked app may not take this one's place (it is not whole, or does not run here); null: it may.
    internal Func<string, string?> Examine = OperatingSystem.IsMacOS() ? ExamineMac : _ => null;

    /// The macOS it runs on.
    internal Version MacOS = Environment.OSVersion.Version;

    /// `on`: whether the person wants to be told of new versions. While it says no, nothing is asked and nothing offered.
    public Updates(string dataDir, Version own, bool mac, Func<bool> on, HttpMessageHandler? net = null)
    {
        (_data, _own, _mac, _on) = (dataDir, Three(own), mac, on);
        _http = new(net ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// The newer version GitHub told of last; null: none is known, or the person does not want to be told.
    public Release? Found => _on() ? _found : null;
    Release? _found;
    public string Own => Said(_own);
    string Asset => _mac ? "shiftbar-macos-arm64.zip" : "shiftbar-win-x64.zip";

    static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
    internal static string Said(Version v) => v.Build > 0 ? v.ToString(3) : v.ToString(2);

    [GeneratedRegex(@"^v?\d{1,6}\.\d{1,6}(\.\d{1,6})?$")]
    private static partial Regex Tag();

    // ---- Asking ----

    internal sealed record Reply(string Etag, string Body);
    string KeptPath => Path.Combine(_data, "update.json");

    /// One anonymous question, which says nothing about the person or the computer. A failure of any kind leaves what was known.
    public async Task<Release?> CheckAsync(CancellationToken ct = default)
    {
        if (!_on()) return null;
        try
        {
            Reply? kept = null;
            try { kept = JsonSerializer.Deserialize(File.ReadAllText(KeptPath), UpdateJson.Default.Reply); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            using var reply = await GetAsync(Latest, Api, limit.Token, kept?.Etag);
            string body;
            if (reply.StatusCode == HttpStatusCode.NotModified && kept != null) body = kept.Body;
            else
            {
                reply.EnsureSuccessStatusCode();
                body = System.Text.Encoding.UTF8.GetString(await ReadAsync(reply, 4 << 20, limit.Token));
            }
            _found = Parse(body);
            if (reply.StatusCode != HttpStatusCode.NotModified && reply.Headers.ETag is { } etag)
                AtomicFile.WriteAllText(KeptPath, JsonSerializer.Serialize(new Reply(etag.ToString(), body), UpdateJson.Default.Reply));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException or UpdateException) { }
        return Found;
    }

    /// Drafts, pre-releases, versions that are not newer and releases without this system's download and its checksum: none.
    internal Release? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.GetProperty("draft").GetBoolean() || r.GetProperty("prerelease").GetBoolean()) return null;
        var tag = r.GetProperty("tag_name").GetString() ?? "";
        if (!Tag().IsMatch(tag)) return null;
        var version = Three(Version.Parse(tag.TrimStart('v')));
        if (version <= _own) return null;
        (Uri Url, long Size)? File(string name)
        {
            foreach (var a in r.GetProperty("assets").EnumerateArray())
                if (a.GetProperty("name").GetString() == name && Uri.TryCreate(a.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url)
                    && Allowed(url, ["github.com"]) && url.AbsolutePath.StartsWith(Downloads, StringComparison.Ordinal))
                    return (url, a.GetProperty("size").GetInt64());
            return null;
        }
        return File(Asset) is { Size: > 0 and <= MostBytes } zip && File(Asset + ".sha256") is { } sum ? new(version, zip.Url, sum.Url, zip.Size) : null;
    }

    // ---- The web ----

    static bool Allowed(Uri url, string[] hosts) =>
        url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 && hosts.Contains(url.IdnHost, StringComparer.OrdinalIgnoreCase);

    /// Redirects are followed by hand: each stop must be HTTPS and one of these hosts.
    async Task<HttpResponseMessage> GetAsync(Uri url, string[] hosts, CancellationToken ct, string? etag = null)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            if (!Allowed(url, hosts)) throw new UpdateException("The download led somewhere other than GitHub, so it was refused.");
            using var ask = new HttpRequestMessage(HttpMethod.Get, url);
            ask.Headers.TryAddWithoutValidation("User-Agent", "Shiftbar");
            if (etag != null) ask.Headers.TryAddWithoutValidation("If-None-Match", etag);
            var reply = await _http.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)reply.StatusCode is not (301 or 302 or 303 or 307 or 308)) return reply;
            var to = reply.Headers.Location;
            reply.Dispose();
            url = to == null ? throw new HttpRequestException("A redirect without an address") : new Uri(url, to);
        }
        throw new HttpRequestException("Too many redirects");
    }

    static async Task<byte[]> ReadAsync(HttpResponseMessage reply, int most, CancellationToken ct)
    {
        await using var from = await reply.Content.ReadAsStreamAsync(ct);
        using var all = new MemoryStream();
        var part = new byte[1 << 14];
        for (int n; (n = await from.ReadAsync(part, ct)) > 0;)
        {
            if (all.Length + n > most) throw new HttpRequestException("Far more than was expected");
            all.Write(part, 0, n);
        }
        return all.ToArray();
    }

    // ---- Downloading ----

    const string Wrong = "The download is not what the release says it should be, so nothing was changed.",
        Strange = "The download holds something unexpected, so nothing was changed.";

    /// Downloads, checks and unpacks `release` beside `target`; `percent` as it arrives. The program itself is not touched.
    public async Task<Staged> FetchAsync(Release release, string target, IProgress<int>? percent = null, CancellationToken ct = default)
    {
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var work = Path.Combine(_data, "update");
        var stage = StageOf(target, _mac);
        var folder = Path.Combine(stage, "new");
        var done = false;
        try
        {
            Fresh(work);
            Fresh(stage);
            var zip = Path.Combine(work, Asset);
            // A minute without a byte ends it.
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            void Wait() => stall.CancelAfter(TimeSpan.FromSeconds(60));
            string expected;
            Wait();
            using (var reply = await GetAsync(release.Checksum, Files, stall.Token))
            {
                reply.EnsureSuccessStatusCode();
                var said = System.Text.Encoding.ASCII.GetString(await ReadAsync(reply, 4096, stall.Token)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (said.Length != 2 || said[0].Length != 64 || said[1].TrimStart('*') != Asset) throw new UpdateException(Wrong);
                expected = said[0];
            }
            Wait();
            using (var reply = await GetAsync(release.Zip, Files, stall.Token))
            {
                reply.EnsureSuccessStatusCode();
                await using var from = await reply.Content.ReadAsStreamAsync(stall.Token);
                // Held until it is unpacked, from this very handle: no one can put another file between the checksum and that.
                await using var to = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var part = new byte[1 << 16];
                long got = 0;
                var told = -1;
                for (int n; (n = await from.ReadAsync(part, stall.Token)) > 0;)
                {
                    Wait();
                    if ((got += n) > release.Size) throw new UpdateException(Wrong);
                    hash.AppendData(part, 0, n);
                    await to.WriteAsync(part.AsMemory(0, n), stall.Token);
                    if ((int)(got * 100 / release.Size) is var now && now != told) percent?.Report(told = now);
                }
                if (got != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new UpdateException(Wrong);
                await to.FlushAsync(stall.Token);
                Directory.CreateDirectory(folder);
                await Task.Run(() => Unpack(to, zip, folder), ct);
            }
            var staged = new Staged(target, folder, _mac);
            if (_mac) CheckBundle(Path.Combine(folder, "Shiftbar.app"));
            // Not another version under this one's name: it would be offered again for ever, or be an old one with an old hole.
            if (VersionOf(staged) is not { } inside || Three(inside) != release.Version) throw new UpdateException(Wrong);
            // Started by its path it runs on an older macOS too, but Finder would never open it again.
            if (_mac && PlistNeeds().Match(Plist(Path.Combine(folder, "Shiftbar.app"))).Groups[1].Value is { Length: > 0 } needs && !(Version.TryParse(needs, out var least) && least <= MacOS))
                throw new UpdateException($"The new version needs macOS {needs} or later, so nothing was changed.");
            if (_mac && Examine(Path.Combine(folder, "Shiftbar.app")) is { } why) throw new UpdateException(why);
            done = true;
            return staged;
        }
        catch (Exception e) when (e is HttpRequestException or HttpIOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new UpdateException("The download did not arrive whole. Try again later.");
        }
        catch (InvalidDataException) { throw new UpdateException(Strange); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new UpdateException("The download could not be written to disk, so nothing was changed.");
        }
        finally
        {
            Remove(work);
            if (!done) Remove(stage);
        }
    }

    /// Not one that was there before, or a link to elsewhere.
    static void Fresh(string folder)
    {
        Remove(folder);
        if (Path.Exists(folder)) throw new IOException($"{folder} is in the way.");
        Directory.CreateDirectory(folder);
    }

    /// The same for a download that a person unpacked: Shiftbar's files of the folder `from`, ready to go into `target`. The bytes
    /// alone: not a read-only mark from a disc or a share, nor the mark of a download, over which Windows would ask at every sign-in.
    public static Staged Stage(string from, string target)
    {
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var stage = StageOf(target, mac: false);
        var folder = Path.Combine(stage, "new");
        Mend(target);
        try
        {
            Fresh(stage);
            foreach (var f in AppFiles.In(from).Where(f => File.Exists(Path.Combine(from, f))))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, f))!);
                using var read = new FileStream(Path.Combine(from, f), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var write = new FileStream(Path.Combine(folder, f), FileMode.CreateNew, FileAccess.Write);
                read.CopyTo(write, 1 << 20);
                write.Flush(flushToDisk: true);
            }
            return new(target, folder, Mac: false);
        }
        catch
        {
            Remove(stage);
            throw;
        }
    }

    static string StageOf(string target, bool mac) => Path.Combine(mac ? Path.GetDirectoryName(target)! : target, StageName);

    [GeneratedRegex(@"[<>:""|?*\x00-\x1f]|[. ]$|^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex NoWindowsName();

    /// Whether a path leads to a file inside a folder of Shiftbar's and nowhere else. Names an update itself gives are not for a release to use.
    internal static bool Inside(string path) => path.Length > 0
        && !path.Split('/').Any(p => p is "" or "." or ".." || p.Contains('\\') || NoWindowsName().IsMatch(p) || p.Equals(StageName, StringComparison.OrdinalIgnoreCase) || p.EndsWith(Old, StringComparison.OrdinalIgnoreCase));

    /// Nothing is written anywhere but in `folder`. What a release holds may change from one to the next, so the files are not held
    /// to a list: Windows has its under shiftbar/, macOS in Shiftbar.app, and the program and its engine must be among them.
    void Unpack(Stream file, string zip, string folder)
    {
        var root = _mac ? "Shiftbar.app/" : "shiftbar/";
        using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        List<string> links = [];
        long total = 0;
        if (archive.Entries.Count > MostFiles) throw new UpdateException(Strange);
        foreach (var e in archive.Entries)
        {
            var name = e.FullName.Replace('\\', '/');
            var parts = name.TrimEnd('/').Split('/');
            if ((_mac ? parts.Any(p => p is "" or "." or ".." || p.Contains('\0') || p.Contains(':')) : !Inside(name.TrimEnd('/'))) || (total += e.Length) > 4 * MostBytes)
                throw new UpdateException(Strange);
            if (_mac && parts[0] == "__MACOSX") continue;
            if (name == root) continue;
            if (!name.StartsWith(root, StringComparison.Ordinal)) throw new UpdateException(Strange);
            if (name.EndsWith('/')) continue;
            var inside = name[root.Length..];
            if (!files.TryAdd(inside, e)) throw new UpdateException(Strange);
            if (_mac && (e.ExternalAttributes >> 16 & 0xF000) == 0xA000) links.Add(inside);
        }
        string[] needed = _mac ? ["Contents/Info.plist", "Contents/MacOS/Shiftbar"] : [AppFiles.Exe, AppFiles.Engine];
        if (!needed.All(files.ContainsKey)) throw new UpdateException(Strange);
        // A link may only point within the bundle: up first, then down, and nothing is written through one.
        foreach (var link in links)
        {
            using var read = new StreamReader(files[link].Open());
            var to = read.ReadToEnd().Split('/');
            var up = to.TakeWhile(p => p == "..").Count();
            if (up > link.Count(c => c == '/') || to.Skip(up).Any(p => p is "" or "..") || files.Keys.Any(f => f.StartsWith(link + "/", StringComparison.OrdinalIgnoreCase)))
                throw new UpdateException(Strange);
        }
        if (_mac)
        {
            Ditto(zip, folder);
            return;
        }
        var part = new byte[1 << 16];
        foreach (var (inside, e) in files)
        {
            var path = Path.Combine(folder, inside);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var from = e.Open();
            using var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            long got = 0;
            for (int n; (n = from.Read(part)) > 0;)
            {
                if ((got += n) > e.Length) throw new UpdateException(Strange); // more than it said it would be
                to.Write(part, 0, n);
            }
            to.Flush(flushToDisk: true); // on the disk before it takes the place of what works
        }
    }

    [GeneratedRegex(@"<key>CFBundleShortVersionString</key>\s*<string>([\d.]+)</string>")]
    private static partial Regex PlistVersion();

    [GeneratedRegex(@"<key>CFBundleIdentifier</key>\s*<string>([^<]*)</string>")]
    private static partial Regex PlistId();

    [GeneratedRegex(@"<key>LSMinimumSystemVersion</key>\s*<string>([^<]*)</string>")]
    private static partial Regex PlistNeeds();

    internal const string BundleId = "com.shiftbar.app";

    static string Plist(string app)
    {
        try { return File.ReadAllText(Path.Combine(app, "Contents", "Info.plist")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// "" where there is no app, or none that says it.
    internal static string BundleVersion(string app) => PlistVersion().Match(Plist(app)).Groups[1].Value;

    /// macOS: the unpacked app is Shiftbar's, and no link in it leads out of it.
    static void CheckBundle(string app)
    {
        if (PlistId().Match(Plist(app)).Groups[1].Value != BundleId) throw new UpdateException(Strange);
        var root = Path.GetFullPath(app) + Path.DirectorySeparatorChar;
        Stack<DirectoryInfo> folders = new([new(app)]);
        while (folders.TryPop(out var folder))
            foreach (var entry in folder.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                if (entry.LinkTarget is { } to)
                {
                    if (Path.IsPathRooted(to) || !Path.GetFullPath(to, folder.FullName).StartsWith(root, StringComparison.Ordinal)) throw new UpdateException(Strange);
                }
                else if (entry is DirectoryInfo inner) folders.Push(inner);
    }

    /// The download's mark is taken off (Shiftbar puts none on what it downloads; a mark that came inside the archive would have
    /// macOS refuse an app that is not notarized), the ad hoc signature shows that nothing is missing or changed, and the engine
    /// answers. None of it says who made the app.
    static string? ExamineMac(string app)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(app, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Append(app))
            removexattr(path, "com.apple.quarantine", 1); // of a link itself, not of what it leads to
        if (!Answers("/usr/bin/codesign", "--verify", "--deep", "--strict", app)) return "The new version is not whole, so nothing was changed.";
        // Both programs start here at all (every version must answer `--version`): one that does not would have nothing to put it right.
        var programs = Path.Combine(app, "Contents", "MacOS");
        return Answers(Path.Combine(programs, "cswap"), "--version") && Answers(Path.Combine(programs, "Shiftbar"), "--version") ? null
            : "The new version does not run on this computer, so nothing was changed.";
    }

    [DllImport("libc")] static extern int removexattr([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int options);

    static bool Answers(string file, params string[] args)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (p.WaitForExit(60_000)) return p.ExitCode == 0;
            p.Kill();
            return false;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    static Version? ReadVersion(Staged s)
    {
        if (s.Mac) return Version.TryParse(BundleVersion(Path.Combine(s.Folder, "Shiftbar.app")), out var v) ? v : null;
        var said = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(s.Folder, AppFiles.Exe));
        return said.FileVersion == null ? null : new(said.FileMajorPart, said.FileMinorPart, said.FileBuildPart);
    }

    static void RunDitto(string zip, string to)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/ditto", ["-x", "-k", zip, to]) { UseShellExecute = false })
            ?? throw new IOException("ditto did not start");
        p.WaitForExit();
        if (p.ExitCode != 0) throw new IOException("ditto failed");
    }

    // ---- Putting it in place ----

    /// Why the copy at `target` cannot replace itself (the download page is offered instead); null: it can.
    public static string? CannotInstall(string target, bool mac)
    {
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var release = mac
            ? IsBundle(target) && !target.Replace('\\', '/').Contains("/AppTranslocation/")
            : File.Exists(Path.Combine(target, AppFiles.Exe)) && File.Exists(Path.Combine(target, "engine", "cswap.exe")) && !File.Exists(Path.Combine(target, "shiftbar.dll"));
        for (var at = new DirectoryInfo(target); release && at != null; at = at.Parent)
            release = !File.Exists(Path.Combine(at.FullName, "dock", "Shiftbar", "Shiftbar.csproj"));
        if (!release) return "This copy was not installed from a release.";
        // The folder itself may be reached through a link, but what is put in it may not end up elsewhere.
        if (!mac && AppFiles.In(target).Any(f => AppFiles.LinkOnTheWay(target, f) != null)) return "This copy was not installed from a release.";
        // macOS: only the folder the app is in is written to. Nothing is put into the app itself, not even to try; that the old one
        // can be taken away afterwards is asked of the system.
        if (mac && OperatingSystem.IsMacOS() && access(Path.Combine(target, "Contents"), 2) != 0) return NoWriting;
        foreach (var folder in mac ? [Path.GetDirectoryName(target)!] : new[] { target, Path.Combine(target, "engine") })
            try
            {
                using var probe = new FileStream(Path.Combine(folder, $".shiftbar-probe-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return NoWriting; }
        return mac && OperatingSystem.IsMacOS() && !Trades(Path.GetDirectoryName(target)!) ? "This disk cannot put a new app in the old one's place." : null;
    }

    const string NoWriting = "Shiftbar's folder cannot be written to.";

    [DllImport("libc")] static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    /// Two folders of no one's can change places here.
    static bool Trades(string folder)
    {
        var (one, other) = (Path.Combine(folder, $".shiftbar-probe-{Guid.NewGuid():N}"), Path.Combine(folder, $".shiftbar-probe-{Guid.NewGuid():N}"));
        try
        {
            Directory.CreateDirectory(one);
            Directory.CreateDirectory(other);
            Exchange(one, other);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            Remove(one);
            Remove(other);
        }
    }

    /// One file of a swap, by its path in the program's folder. `Aside`: what the one that was there is called meanwhile; null: there
    /// was none. `Gone`: the new version has it no more.
    internal sealed record Step(string Path, string? Aside, bool Gone = false);

    /// For tests: called between any two changes on the disk.
    internal static Action? Between;

    static string PlanOf(string stage) => Path.Combine(stage, "swap.json");
    static string TriedOf(string stage) => Path.Combine(stage, "tried");

    /// Puts the new files where the old ones are, for an update as for an install. What runs is renamed, never written over, so it
    /// runs on (a terminal opened as one account keeps its engine). All or nothing: a failure puts every file back; what is returned
    /// does that too, afterwards; and a swap that was cut short (the power went) is put back at the next start, from the plan
    /// written first. `tries`: a virus scanner or an indexer may hold a file for a moment.
    public static Action Swap(Staged s, int tries = 1)
    {
        if (s.Mac) return SwapBundle(s);
        var plan = PlanOf(Path.GetDirectoryName(s.Folder)!);
        for (; ; Thread.Sleep(200))
        {
            var (steps, whole) = (Steps(s), true);
            try
            {
                using (var held = new FileStream(plan, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(held, steps, UpdateJson.Default.ListStep);
                    held.Flush(flushToDisk: true);
                    try { foreach (var step in steps) Do(s, step); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        whole = Back(s.Target, s.Folder, steps);
                        throw;
                    }
                }
                return () => { if (Back(s.Target, s.Folder, steps)) Remove(plan); };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (whole) Remove(plan);
                if (!whole || --tries <= 0) throw new UpdateException(InUse);
            }
        }
    }

    static List<Step> Steps(Staged s)
    {
        var mark = $".{DateTime.UtcNow.Ticks}";
        var ours = AppFiles.In(s.Target);
        HashSet<string> brings = new(Directory.GetFiles(s.Folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(s.Folder, f).Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
        if (brings.Union(ours).FirstOrDefault(f => AppFiles.LinkOnTheWay(s.Target, f) != null) is { } link)
            throw new UpdateException($"{AppFiles.LinkOnTheWay(s.Target, link)} is a link to another folder, so nothing was changed.");
        var gone = brings.Contains(AppFiles.List) ? ours.Except(AppFiles.Always, StringComparer.OrdinalIgnoreCase).Where(f => !brings.Contains(f) && File.Exists(Path.Combine(s.Target, f))) : [];
        // The program itself last: until then the old one is what starts, and it puts things right.
        return [.. gone.Select(f => new Step(f, f + mark + Old, Gone: true)), .. brings.OrderBy(f => f.Equals(AppFiles.Exe, StringComparison.OrdinalIgnoreCase))
            .Select(f => new Step(f, File.Exists(Path.Combine(s.Target, f)) ? f + mark + (ours.Contains(f) ? Old : Kept) : null))];
    }

    static void Do(Staged s, Step step)
    {
        var to = Path.Combine(s.Target, step.Path);
        var aside = step.Aside == null ? null : Path.Combine(s.Target, step.Aside);
        Between?.Invoke();
        if (step.Gone) { File.Move(to, aside!); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        Put(Path.Combine(s.Folder, step.Path), to, aside);
    }

    // ---- macOS: the whole app at once ----

    /// What a swap of the app is about to do, written before it does it: the versions of the old one and the new one. Which of the
    /// two is at the app's path says afterwards how far it came.
    internal sealed record Trade(string From, string To);

    internal static bool IsBundle(string target) => target.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
    static string StageOf(string target) => StageOf(target, IsBundle(target));
    /// Where the other app is: the new one before the swap, the old one after it.
    internal static string OtherOf(string target) => Path.Combine(StageOf(target, mac: true), "new", "Shiftbar.app");

    /// The two folders change places in one step: at no moment is there no app, or half of one, at its path. Only macOS can; elsewhere,
    /// for the tests, it is three renames.
    internal static Action<string, string> Exchange = OperatingSystem.IsMacOS() ? ExchangeMac : ExchangeByNames;

    static void ExchangeMac(string one, string other)
    {
        if (renamex_np(one, other, 2) != 0) throw new IOException($"The two could not change places (error {Marshal.GetLastPInvokeError()})."); // RENAME_SWAP
    }

    static void ExchangeByNames(string one, string other)
    {
        Directory.Move(other, other + Old);
        Directory.Move(one, other);
        Directory.Move(other + Old, one);
    }

    [DllImport("libc", SetLastError = true)] static extern int renamex_np([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    static Action SwapBundle(Staged s)
    {
        var (app, stage) = (Path.Combine(s.Folder, "Shiftbar.app"), Path.GetDirectoryName(s.Folder)!);
        try
        {
            Remove(TriedOf(stage));
            using (var plan = new FileStream(PlanOf(stage), FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(plan, new Trade(BundleVersion(s.Target), BundleVersion(app)), UpdateJson.Default.Trade);
                plan.Flush(flushToDisk: true);
            }
            Between?.Invoke();
            Exchange(app, s.Target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Remove(PlanOf(stage));
            throw new UpdateException("The new version could not be put in place, so nothing was changed.");
        }
        return () => PutBack(s.Target);
    }

    static Trade? TradeOf(string target)
    {
        try { return JsonSerializer.Deserialize(File.ReadAllText(PlanOf(StageOf(target))), UpdateJson.Default.Trade); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; } // none, or cut off while written
    }

    static Last HowBundle(string target) => TradeOf(target) is not { } t ? Last.Fine
        : BundleVersion(target) == t.To && BundleVersion(OtherOf(target)) == t.From ? Last.Unproven : Last.CutShort;

    /// The old app and the new one change places again, if they ever did.
    static bool PutBackBundle(string target)
    {
        if (HowBundle(target) == Last.Unproven)
        {
            Between?.Invoke();
            try { Exchange(OtherOf(target), target); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        Between?.Invoke();
        Remove(PlanOf(StageOf(target)));
        Remove(TriedOf(StageOf(target)));
        return true;
    }

    /// Whether a swap still waits for the new version's word, or was cut short.
    public static bool Settled(string target) => !File.Exists(PlanOf(StageOf(target)));

    const string InUse = "A file of Shiftbar is in use or locked, so nothing was changed.";

    /// `from` becomes `to`, and what was there becomes `aside`. Where the disk knows a second name for a file (NTFS), `to` is there
    /// at every moment: never a computer without a shiftbar.exe to start. Elsewhere it is missing for an instant.
    static void Put(string from, string to, string? aside)
    {
        if (aside != null)
        {
            var second = OperatingSystem.IsWindows() && CreateHardLinkW(aside, to, 0);
            Between?.Invoke();
            if (second && Over(from, to)) return;
            if (second) File.Delete(aside);
            File.Move(to, aside);
            Between?.Invoke();
        }
        File.Move(from, to);
    }

    /// Renames over a file in one step, even a program that runs, as long as that has a second name: an ordinary move refuses those.
    static bool Over(string from, string to)
    {
        using var file = CreateFileW(from, 0x110000, 7, 0, 3, 0, 0); // DELETE | SYNCHRONIZE
        if (file.IsInvalid) return false;
        var name = System.Text.Encoding.Unicode.GetBytes(Path.GetFullPath(to));
        var info = new byte[20 + name.Length + 2]; // FILE_RENAME_INFO: flags, a folder's handle (none), the length, the name
        info[0] = 0x43; // REPLACE_IF_EXISTS | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE
        BitConverter.TryWriteBytes(info.AsSpan(16), name.Length);
        name.CopyTo(info, 20);
        return SetFileInformationByHandle(file, 22, info, info.Length); // FileRenameInfoEx
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool CreateHardLinkW(string name, string existing, nint security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint how, uint flags, nint like);
    [DllImport("kernel32.dll")] static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int kind, byte[] info, int size);

    /// Undoes a swap from wherever it stopped, the program first: which files are aside and which are still in `folder` tells how far
    /// it came. False: something could not be put back yet.
    static bool Back(string target, string folder, IReadOnlyList<Step> steps)
    {
        var whole = true;
        foreach (var step in steps.Reverse())
            try
            {
                var (to, fresh, aside) = (Path.Combine(target, step.Path), Path.Combine(folder, step.Path), step.Aside == null ? null : Path.Combine(target, step.Aside));
                Between?.Invoke();
                if (aside == null)
                {
                    if (!File.Exists(fresh) && File.Exists(to)) File.Move(to, fresh);
                }
                else if (!File.Exists(aside)) { }
                else if (!File.Exists(to)) File.Move(aside, to);
                // Stopped in the middle of this one; or the program, whose place tells how far this came: in one step.
                else if ((File.Exists(fresh) || step == steps[^1]) && OperatingSystem.IsWindows() && Over(aside, to)) { }
                else if (File.Exists(fresh)) File.Move(aside, to, overwrite: true);
                else Put(aside, to, fresh);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { whole = false; }
        return whole;
    }

    /// How the last swap in this folder ended. `Unproven`: all of it is in place, and the new version has not said yet that it runs.
    internal enum Last { Fine, CutShort, Unproven }

    static (Last, IReadOnlyList<Step>) How(string target)
    {
        if (IsBundle(target)) return (HowBundle(target), []);
        var stage = StageOf(target, mac: false);
        try
        {
            if (!File.Exists(PlanOf(stage))) return (Last.Fine, []);
            var steps = JsonSerializer.Deserialize(File.ReadAllText(PlanOf(stage)), UpdateJson.Default.ListStep)!; // refused while a swap is under way
            // The program is the last to come and the first to go back.
            var done = steps is [.., var exe] && !File.Exists(Path.Combine(stage, "new", exe.Path)) && (exe.Aside == null || File.Exists(Path.Combine(target, exe.Aside)));
            return (done ? Last.Unproven : Last.CutShort, steps);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (Last.Fine, []); }
        catch (JsonException) { return (Last.Fine, []); } // cut off while it was written: nothing was moved yet
    }

    /// Whether this start has to put the old version back: the swap was cut short, or the new version started before and never said
    /// that it runs. A first start of a new version is written down.
    public static bool Owes(string target)
    {
        var how = How(target).Item1;
        if (how != Last.Unproven) return how == Last.CutShort;
        var tried = TriedOf(StageOf(target));
        if (File.Exists(tried)) return true;
        try { File.WriteAllText(tried, ""); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// Puts the version before the last swap back. False: not all of it could be yet; the next start tries again.
    public static bool PutBack(string target)
    {
        if (IsBundle(target)) return PutBackBundle(target);
        var stage = StageOf(target, mac: false);
        var (how, steps) = How(target);
        if (how == Last.Fine) return true;
        if (!Back(target, Path.Combine(stage, "new"), steps)) return false;
        Remove(PlanOf(stage));
        Remove(TriedOf(stage));
        return true;
    }

    /// Only a swap that was cut short.
    public static void Mend(string target) { if (How(target).Item1 == Last.CutShort) PutBack(target); }

    /// The new version runs: there is no way back from here.
    public static void Proven(string target)
    {
        Remove(PlanOf(StageOf(target)));
        Remove(TriedOf(StageOf(target)));
    }

    /// At a later start: what earlier updates left. What still runs stays until the next one.
    public void Sweep(string target)
    {
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        if (!_mac) { Tidy(target, _data); return; }
        if (!Settled(target)) return; // the old app is still wanted
        Remove(Path.Combine(_data, "update"));
        Remove(StageOf(target, mac: true));
    }

    /// Takes away what replacing files in this folder left behind, and nothing else. `data`: the settings' folder, for a download that was cut short.
    public static void Tidy(string target, string? data = null)
    {
        if (data != null) Remove(Path.Combine(data, "update"));
        Remove(StageOf(target, mac: false));
        foreach (var f in Left(target))
        {
            Remove(f);
            // A folder that only the old version had.
            if (Path.GetDirectoryName(f) is { } folder && folder.Length > target.Length)
                try { if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [GeneratedRegex(@"\.\d{18,19}\.shiftbar-old$")]
    private static partial Regex LeftName();

    /// The files that were replaced while they were in use. Not those behind a link.
    internal static List<string> Left(string target)
    {
        try
        {
            return !Directory.Exists(target) ? [] : [.. Directory.GetFiles(target, "*" + Old, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, AttributesToSkip = FileAttributes.ReparsePoint })
                .Where(f => LeftName().IsMatch(f))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static void Remove(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
