using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shiftbar;

/// A version of Shiftbar newer than this one, and this system's download of it.
internal sealed record Release(Version Version, Uri Zip, Uri Checksum, long Size)
{
    /// "0.11", "0.10.2".
    public string Name => Updates.Said(Version);
}

/// A download that was checked and unpacked beside the program, ready to take its place.
internal sealed record Staged(string Target, string Folder, bool Mac);

/// Why an update did not happen, in words for the person.
internal sealed class UpdateException(string message) : Exception(message);

/// Learns from GitHub that a new version is out, and puts it where this one runs: Windows the folder of shiftbar.exe, macOS the
/// Shiftbar.app bundle. What it trusts is HTTPS from GitHub and a checksum from the same release: not a signature.
internal sealed partial class Updates
{
    public const string Page = "https://github.com/trexchery/shiftbar/releases/latest";
    static readonly Uri Latest = new("https://api.github.com/repos/trexchery/shiftbar/releases/latest");
    const string Downloads = "/trexchery/shiftbar/releases/download/";
    static readonly string[] Api = ["api.github.com"], Files = ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];

    /// The folder beside the program that a new version is unpacked into, and the end of the names of what it replaced.
    const string Stage = ".shiftbar-update", Old = ".shiftbar-old";
    const long MostBytes = 500L << 20;

    readonly HttpClient _http;
    readonly string _data;
    readonly Version _own;
    readonly bool _mac;
    /// Unpacks a checked Mac archive: `ditto`, which keeps links and permissions.
    internal Action<string, string> Ditto = RunDitto;

    public Updates(string dataDir, Version own, bool mac, HttpMessageHandler? net = null)
    {
        (_data, _own, _mac) = (dataDir, Three(own), mac);
        _http = new(net ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// The newer version GitHub told of last; null: none is known.
    public Release? Found { get; private set; }
    public string Own => Said(_own);
    string Asset => _mac ? "shiftbar-macos-arm64.zip" : "shiftbar-win-x64.zip";

    static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
    internal static string Said(Version v) => v.Build > 0 ? v.ToString(3) : v.ToString(2);

    [GeneratedRegex(@"^v?\d{1,6}\.\d{1,6}(\.\d{1,6})?$")]
    private static partial Regex Tag();

    // ---- Asking ----

    sealed record Kept(string Etag, string Body);
    string KeptPath => Path.Combine(_data, "update.json");

    /// One anonymous question, which says nothing about the person or the computer. A failure of any kind leaves what was known.
    public async Task<Release?> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            Kept? kept = null;
            try { kept = JsonSerializer.Deserialize<Kept>(File.ReadAllText(KeptPath)); }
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
            Found = Parse(body);
            if (reply.StatusCode != HttpStatusCode.NotModified && reply.Headers.ETag is { } etag)
                AtomicFile.WriteAllText(KeptPath, JsonSerializer.Serialize(new Kept(etag.ToString(), body)));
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
        var done = false;
        try
        {
            Remove(work);
            Remove(stage);
            Directory.CreateDirectory(work);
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
                await using var to = new FileStream(zip, FileMode.CreateNew, FileAccess.Write);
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
            }
            Directory.CreateDirectory(stage);
            Unpack(zip, stage);
            done = true;
            return new(target, stage, _mac);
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

    static string StageOf(string target, bool mac) => Path.Combine(mac ? Path.GetDirectoryName(target)! : target, Stage);

    /// Only what a release holds, and nothing anywhere but in `stage`. Windows: the files under shiftbar/; macOS: Shiftbar.app.
    void Unpack(string zip, string stage)
    {
        var root = _mac ? "Shiftbar.app/" : "shiftbar/";
        using (var archive = ZipFile.OpenRead(zip))
        {
            var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            List<string> links = [];
            long total = 0;
            foreach (var e in archive.Entries)
            {
                var name = e.FullName.Replace('\\', '/');
                var parts = name.TrimEnd('/').Split('/');
                if (parts.Any(p => p is "" or "." or ".." || p.Contains(':') || p.Contains('\0') || !_mac && p != p.TrimEnd('.', ' ')) || (total += e.Length) > 4 * MostBytes)
                    throw new UpdateException(Strange);
                if (_mac && parts[0] == "__MACOSX") continue;
                if (name == root) continue;
                if (!name.StartsWith(root, StringComparison.Ordinal)) throw new UpdateException(Strange);
                if (name.EndsWith('/')) continue;
                var inside = name[root.Length..];
                if (!_mac && !Expected(inside) || !files.TryAdd(inside, e)) throw new UpdateException(Strange);
                if (_mac && (e.ExternalAttributes >> 16 & 0xF000) == 0xA000) links.Add(inside);
            }
            string[] needed = _mac ? ["Contents/Info.plist", "Contents/MacOS/Shiftbar"] : ["shiftbar.exe", "engine/cswap.exe"];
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
            if (!_mac)
                foreach (var (inside, e) in files)
                {
                    var path = Path.Combine(stage, inside);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    e.ExtractToFile(path, overwrite: false);
                }
        }
        if (_mac) Ditto(zip, stage);
    }

    static bool Expected(string inside) => inside.Split('/') switch
    {
        [var file] => file is "shiftbar.exe" or "LICENSE.txt" or "README.md" or "tabtag.js",
        ["engine" or "licenses", _] => true,
        _ => false,
    };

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
            ? target.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && !target.Replace('\\', '/').Contains("/AppTranslocation/")
            : File.Exists(Path.Combine(target, "shiftbar.exe")) && File.Exists(Path.Combine(target, "engine", "cswap.exe")) && !File.Exists(Path.Combine(target, "shiftbar.dll"));
        for (var at = new DirectoryInfo(target); release && at != null; at = at.Parent)
            release = !File.Exists(Path.Combine(at.FullName, "dock", "Shiftbar", "Shiftbar.csproj"));
        if (!release) return "This copy was not installed from a release.";
        foreach (var folder in mac ? [Path.GetDirectoryName(target)!, target] : new[] { target, Path.Combine(target, "engine") })
            try
            {
                using var probe = new FileStream(Path.Combine(folder, $".shiftbar-probe-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "Shiftbar's folder cannot be written to."; }
        return null;
    }

    /// Puts the new files where the old ones are. What runs is renamed, never written over, so it runs on (a terminal opened as one
    /// account keeps its engine). All or nothing: a failure puts every file back. What is returned does that too, afterwards.
    public static Action Swap(Staged s)
    {
        List<Action> back = [];
        var mark = $".{DateTime.UtcNow.Ticks}{Old}";
        void Undo()
        {
            for (var i = back.Count - 1; i >= 0; i--)
                try { back[i](); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            back.Clear();
        }
        try
        {
            if (s.Mac)
            {
                var app = Path.Combine(s.Folder, "Shiftbar.app");
                Directory.Move(s.Target, s.Target + mark);
                back.Add(() => Directory.Move(s.Target + mark, s.Target));
                Directory.Move(app, s.Target);
                back.Add(() => Directory.Move(s.Target, app));
                return Undo;
            }
            // The program itself last: it is missing for the shortest time.
            foreach (var from in Directory.GetFiles(s.Folder, "*", SearchOption.AllDirectories).OrderBy(f => Path.GetFileName(f) == "shiftbar.exe"))
            {
                var to = Path.Combine(s.Target, Path.GetRelativePath(s.Folder, from));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (File.Exists(to))
                {
                    File.Move(to, to + mark);
                    back.Add(() => File.Move(to + mark, to));
                }
                File.Move(from, to);
                back.Add(() => File.Move(to, from));
            }
            return Undo;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Undo();
            throw new UpdateException("A file of Shiftbar is in use or locked, so nothing was changed.");
        }
    }

    /// At a later start: what earlier updates left. What still runs stays until the next one.
    public void Sweep(string target)
    {
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        Remove(Path.Combine(_data, "update"));
        Remove(StageOf(target, _mac));
        try
        {
            if (_mac)
                foreach (var d in Directory.GetDirectories(Path.GetDirectoryName(target)!, Path.GetFileName(target) + ".*" + Old)) Remove(d);
            else
                foreach (var folder in new[] { target, Path.Combine(target, "engine"), Path.Combine(target, "licenses") }.Where(Directory.Exists))
                    foreach (var f in Directory.GetFiles(folder, "*" + Old)) Remove(f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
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
