using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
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

/// A download that was checked and unpacked beside the program, ready to take its place. `Folder`: the new files.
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

    /// The folder beside the program that a new version is unpacked into; the ends of the names of what it replaced, and of files
    /// that were not Shiftbar's and had the name of one that is: those stay.
    const string Stage = ".shiftbar-update", Old = ".shiftbar-old", Kept = ".kept";
    const string Exe = "shiftbar.exe";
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

    sealed record Reply(string Etag, string Body);
    string KeptPath => Path.Combine(_data, "update.json");

    /// One anonymous question, which says nothing about the person or the computer. A failure of any kind leaves what was known.
    public async Task<Release?> CheckAsync(CancellationToken ct = default)
    {
        if (!_on()) return null;
        try
        {
            Reply? kept = null;
            try { kept = JsonSerializer.Deserialize<Reply>(File.ReadAllText(KeptPath)); }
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
                AtomicFile.WriteAllText(KeptPath, JsonSerializer.Serialize(new Reply(etag.ToString(), body)));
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
            foreach (var fresh in new[] { work, stage }) // neither may be one that was there before, or a link to elsewhere
            {
                Remove(fresh);
                if (Path.Exists(fresh)) throw new IOException("Still there");
                Directory.CreateDirectory(fresh);
            }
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
            // Not another version under this one's name: it would be offered again for ever, or be an old one with an old hole.
            if (VersionOf(staged) is not { } inside || Three(inside) != release.Version) throw new UpdateException(Wrong);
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

    static string StageOf(string target, bool mac) => Path.Combine(mac ? Path.GetDirectoryName(target)! : target, Stage);

    [GeneratedRegex(@"[<>:""|?*\x00-\x1f]|[. ]$|^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)]
    private static partial Regex NoWindowsName();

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
            if (parts.Any(p => p is "" or "." or ".." || p.Contains('\0') || (_mac ? p.Contains(':') : NoWindowsName().IsMatch(p))) || (total += e.Length) > 4 * MostBytes)
                throw new UpdateException(Strange);
            if (_mac && parts[0] == "__MACOSX") continue;
            if (name == root) continue;
            if (!name.StartsWith(root, StringComparison.Ordinal)) throw new UpdateException(Strange);
            if (name.EndsWith('/')) continue;
            var inside = name[root.Length..];
            // Names an update itself gives files are not for a release to use.
            if (!_mac && parts.Any(p => p.Equals(Stage, StringComparison.OrdinalIgnoreCase) || p.EndsWith(Old, StringComparison.OrdinalIgnoreCase))) throw new UpdateException(Strange);
            if (!files.TryAdd(inside, e)) throw new UpdateException(Strange);
            if (_mac && (e.ExternalAttributes >> 16 & 0xF000) == 0xA000) links.Add(inside);
        }
        string[] needed = _mac ? ["Contents/Info.plist", "Contents/MacOS/Shiftbar"] : [Exe, "engine/cswap.exe"];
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

    static Version? ReadVersion(Staged s)
    {
        if (s.Mac) return Version.TryParse(PlistVersion().Match(File.ReadAllText(Path.Combine(s.Folder, "Shiftbar.app", "Contents", "Info.plist"))).Groups[1].Value, out var v) ? v : null;
        var said = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(s.Folder, Exe));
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
            ? target.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && !target.Replace('\\', '/').Contains("/AppTranslocation/")
            : File.Exists(Path.Combine(target, Exe)) && File.Exists(Path.Combine(target, "engine", "cswap.exe")) && !File.Exists(Path.Combine(target, "shiftbar.dll"));
        for (var at = new DirectoryInfo(target); release && at != null; at = at.Parent)
            release = !File.Exists(Path.Combine(at.FullName, "dock", "Shiftbar", "Shiftbar.csproj"));
        if (!release) return "This copy was not installed from a release.";
        // The folder itself may be reached through a link, but what is put in it may not end up elsewhere.
        if (!mac && new[] { "engine", "licenses" }.Any(f => new DirectoryInfo(Path.Combine(target, f)).LinkTarget != null)) return "This copy was not installed from a release.";
        foreach (var folder in mac ? [Path.GetDirectoryName(target)!, target] : new[] { target, Path.Combine(target, "engine") })
            try
            {
                using var probe = new FileStream(Path.Combine(folder, $".shiftbar-probe-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "Shiftbar's folder cannot be written to."; }
        return null;
    }

    /// One file of a swap, by its path in the program's folder. `Aside`: what the one it replaces is called meanwhile; null: there was none.
    internal sealed record Step(string Path, string? Aside);

    /// For tests: called between any two changes on the disk.
    internal static Action? Between;

    static string PlanOf(string stage) => Path.Combine(stage, "swap.json");

    /// Puts the new files where the old ones are. What runs is renamed, never written over, so it runs on (a terminal opened as one
    /// account keeps its engine). All or nothing: a failure puts every file back; what is returned does that too, afterwards; and
    /// a swap that was cut short (the power went) is put back by `Mend` at the next start, from the plan written first.
    public static Action Swap(Staged s)
    {
        var mark = $".{DateTime.UtcNow.Ticks}";
        if (s.Mac)
        {
            var (app, old) = (Path.Combine(s.Folder, "Shiftbar.app"), s.Target + mark + Old);
            try { Directory.Move(s.Target, old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new UpdateException(InUse); }
            try { Directory.Move(app, s.Target); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Directory.Move(old, s.Target);
                throw new UpdateException(InUse);
            }
            return () =>
            {
                Directory.Move(s.Target, app);
                Directory.Move(old, s.Target);
            };
        }
        var ours = Ours(s.Target);
        // The program itself last: until then the old one is what starts, and it puts things right.
        List<Step> steps = [.. Directory.GetFiles(s.Folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(s.Folder, f).Replace('\\', '/')).OrderBy(f => f == Exe)
            .Select(f => new Step(f, File.Exists(Path.Combine(s.Target, f)) ? f + mark + (ours(f) ? Old : Kept) : null))];
        var plan = PlanOf(Path.GetDirectoryName(s.Folder)!);
        try
        {
            using var held = new FileStream(plan, FileMode.Create, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(held, steps);
            held.Flush(flushToDisk: true);
            try
            {
                foreach (var step in steps)
                {
                    var to = Path.Combine(s.Target, step.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    Between?.Invoke();
                    Put(Path.Combine(s.Folder, step.Path), to, step.Aside == null ? null : Path.Combine(s.Target, step.Aside));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Back(s.Target, s.Folder, steps);
                throw;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException(InUse);
        }
        return () => Back(s.Target, s.Folder, steps);
    }

    const string InUse = "A file of Shiftbar is in use or locked, so nothing was changed.";

    /// Whether a file in the program's folder is Shiftbar's: what the release there says it brought (build.ps1 lists it), and what
    /// every release has brought.
    static Func<string, bool> Ours(string target)
    {
        HashSet<string> named = new([Exe, "LICENSE.txt", "README.md", "tabtag.js"], StringComparer.OrdinalIgnoreCase);
        try { named.UnionWith(File.ReadAllLines(Path.Combine(target, "engine", "files.txt"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return f => named.Contains(f) || f.StartsWith("engine/", StringComparison.OrdinalIgnoreCase) || f.StartsWith("licenses/", StringComparison.OrdinalIgnoreCase);
    }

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

    /// Undoes a swap from wherever it stopped, the program first. The new files go back to `folder`: which of them are there tells how
    /// far it came.
    static void Back(string target, string folder, IReadOnlyList<Step> steps)
    {
        foreach (var step in steps.Reverse())
            try
            {
                var (to, fresh) = (Path.Combine(target, step.Path), Path.Combine(folder, step.Path));
                Between?.Invoke();
                if (step.Aside == null)
                {
                    if (!File.Exists(fresh) && File.Exists(to)) File.Move(to, fresh);
                }
                else if (Path.Combine(target, step.Aside) is var aside && File.Exists(aside))
                {
                    if (!File.Exists(fresh)) Put(aside, to, fresh);
                    else if (!OperatingSystem.IsWindows() || !Over(aside, to)) File.Move(aside, to, overwrite: true); // stopped in the middle of this one
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// At each start of the Windows app: a swap that was cut short is put back.
    public static void Mend(string target)
    {
        var stage = StageOf(target, mac: false);
        try
        {
            if (!File.Exists(PlanOf(stage))) return;
            var steps = JsonSerializer.Deserialize<List<Step>>(File.ReadAllText(PlanOf(stage)))!; // refused while a swap is under way
            var folder = Path.Combine(stage, "new");
            // The program is the last: without it here, the swap went all the way. The plan stays then, as the old version may yet undo it.
            if (!File.Exists(Path.Combine(folder, Exe))) return;
            Back(target, folder, steps);
            File.Delete(PlanOf(stage));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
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
                foreach (var f in Directory.GetFiles(target, "*" + Old, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, AttributesToSkip = FileAttributes.ReparsePoint })) Remove(f);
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
