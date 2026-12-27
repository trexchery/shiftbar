// snapshot.py: a project's files as one Git commit, for a check that runs on another of the person's
// computers; and its results back.
//
// The commit is made in a side repository of ours, so the project's own .git is never written. It has no
// parent (no history goes along), holds what `git add -A` would (nothing ignored), and is refused when a
// file's name or content looks private.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>This project's check stays on this computer; the text says why, Name which file is the reason.</summary>
internal sealed class Stays(string message, string? name = null) : Exception(message)
{
    public string? Name { get; } = name;
}

internal sealed class SnapshotHooks
{
    public long MostBack = 100L << 20;
    public int MostFilesBack = 2000; // a check that changes more than this is not a check

    public static SnapshotHooks Now => Sys.World.Local<SnapshotHooks>();
}

/// <summary>The Git project around folder.</summary>
internal sealed class Project
{
    public string Root { get; }
    public string Rel { get; }
    public string Key { get; } // shared by the project's worktrees
    public string Side { get; }
    public string Index { get; }
    public FileLock Lock { get; }
    private readonly string _base, _objects, _exclude;
    private readonly List<string> _options = [];

    private static readonly (string, string)[] Identity =
    [
        ("GIT_AUTHOR_NAME", "shiftbar"), ("GIT_AUTHOR_EMAIL", "shiftbar@localhost"), ("GIT_COMMITTER_NAME", "shiftbar"),
        ("GIT_COMMITTER_EMAIL", "shiftbar@localhost"), ("GIT_AUTHOR_DATE", "@0 +0000"), ("GIT_COMMITTER_DATE", "@0 +0000"),
    ];

    public Project(string folder, string baseDir)
    {
        folder = Paths.RealPath(folder);
        for (var parent = folder;;)
        {
            if (Snapshot.Markers.Any(name => Paths.Exists(Paths.Join(parent, name))))
                throw new Stays("the project is marked to stay on this computer");
            var above = Paths.Parent(parent);
            if (above == parent || above == ".") break;
            parent = above;
        }
        Root = Paths.RealPath(Utf8(Run(["rev-parse", "--show-toplevel"], folder)).Trim());
        var common = Paths.Normalize(Utf8(Run(["rev-parse", "--path-format=absolute", "--git-common-dir"], folder)).Trim());
        _objects = Paths.Join(common, "objects");
        _exclude = Paths.Join(common, "info", "exclude");
        Rel = Relative(Root, folder);
        Key = Turns.Sha256Hex(Paths.NormCase(common))[..16];
        Side = Paths.Join(baseDir, "projects", $"{Key}.git");
        _base = baseDir;
        Lock = new FileLock(Paths.Join(baseDir, "projects", $"{Key}.lock"), 120);
        Index = Paths.Join(Side, $"index-{Turns.Sha256Hex(Paths.NormCase(Root))[..12]}");
        foreach (var name in new[] { "core.autocrlf", "core.eol", "core.excludesFile" })
        {
            var (code, output) = Execute(["config", "--get", name], Root, Plain(), null, 20);
            var value = Utf8(output).Replace("\r\n", "\n").Trim();
            if (code == 0 && value.Length > 0) _options.AddRange(["-c", $"{name}={value}"]);
        }
        _options.AddRange(["-c", "core.safecrlf=false", "-c", "core.hooksPath=/dev/null", "-c", "gc.auto=0"]);
    }

    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    /// <summary>Path(path).relative_to(root).as_posix(); ValueError when it is not under it.</summary>
    internal static string Relative(string root, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(root, path, comparison)) return ".";
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, comparison)) throw new ValueError($"'{path}' is not in the subpath of '{root}'");
        return path[prefix.Length..].Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>
    /// The environment without Git's own variables: a check may be started by a Git hook, whose GIT_DIR points
    /// elsewhere.
    /// </summary>
    private static Dictionary<string, string> Plain()
    {
        var comparison = Sys.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var env = new Dictionary<string, string>(Sys.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (k, v) in Sys.World.Env)
            if (!k.StartsWith("GIT_", comparison) || k.ToUpperInvariant() is "GIT_CONFIG_GLOBAL" or "GIT_CONFIG_SYSTEM" or "GIT_CONFIG_NOSYSTEM")
                env[k] = v;
        return env;
    }

    /// <summary>`git ...` with its input and output as bytes; OSError or ProcessTimeout as subprocess.run.</summary>
    private static (int Code, byte[] Output) Execute(IReadOnlyList<string> args, string cwd, Dictionary<string, string> env, byte[]? data,
        double timeout)
    {
        var found = Sys.World.Processes.Which("git");
        var info = new ProcessStartInfo(found is not null && (!OperatingSystem.IsWindows() || found.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) ? found : "git")
        {
            UseShellExecute = false, WorkingDirectory = cwd, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in args) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var (k, v) in env) info.Environment[k] = v;
        using var process = Sys.World.Processes.Start(info);
        var output = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var writing = Task.Run(() =>
        {
            try
            {
                if (data is not null) process.StandardInput.BaseStream.Write(data);
                process.StandardInput.BaseStream.Close();
            }
            catch (IOException) { } // it ended without reading
        });
        if (!process.WaitForExit((int)(timeout * 1000)))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw new ProcessTimeout("git", timeout);
        }
        Task.WaitAll([reading, errors, writing], TimeSpan.FromSeconds(30));
        return (process.ExitCode, output.ToArray());
    }

    private static byte[] Run(IReadOnlyList<string> args, string cwd, Dictionary<string, string>? env = null, byte[]? data = null,
        double timeout = 120, IReadOnlyList<int>? fine = null)
    {
        int code;
        byte[] output;
        try { (code, output) = Execute(["--no-replace-objects", .. args], cwd, env ?? Plain(), data, timeout); }
        catch (Exception e) when (Errors.IsOs(e) || e is ProcessTimeout) { throw new Stays("Git did not answer"); }
        if (!(fine ?? [0]).Contains(code)) throw new Stays($"git {args[0]} did not work here");
        return output;
    }

    /// <summary>git on the side repository, with the project as its work tree.</summary>
    public byte[] Git(IReadOnlyList<string> args, byte[]? data = null, IDictionary<string, string>? env = null,
        double timeout = 120, IReadOnlyList<int>? fine = null)
    {
        var all = Plain();
        all["GIT_DIR"] = Side;
        all["GIT_WORK_TREE"] = Root;
        all["GIT_INDEX_FILE"] = Index;
        foreach (var (k, v) in Identity) all[k] = v;
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) all[k] = v;
        return Run([.. _options, .. args], Root, all, data, timeout, fine);
    }

    private string Text(params string[] args) => Utf8(Git(args)).Trim();

    private void Open()
    {
        if (!Paths.Exists(Paths.Join(Side, "HEAD")))
        {
            FsUtil.MakeDirs(Paths.Parent(Side));
            Run(["init", "-q", "--bare", Side], Root);
            Run(["--git-dir", Side, "config", "core.bare", "false"], Root);
        }
        Sys.CheckPath(Side);
        File.WriteAllBytes(Paths.Join(Side, "objects", "info", "alternates"), Encoding.UTF8.GetBytes(_objects.Replace('\\', '/') + "\n"));
        Directory.CreateDirectory(Paths.Join(Side, "info"));
        File.WriteAllBytes(Paths.Join(Side, "info", "exclude"), File.Exists(_exclude) ? FsUtil.ReadBytes(_exclude) : []);
    }

    /// <summary>Once a week: what no check needs any more goes, and so do the copies of projects unused for a month.</summary>
    private void Tidy()
    {
        var mark = Paths.Join(Side, "tidied");
        bool Within(string path, int days) => File.Exists(path) && Sys.Time() - (File.GetLastWriteTimeUtc(path) - DateTime.UnixEpoch).TotalSeconds < days * 86400;
        if (Within(mark, 7)) return;
        if (!File.Exists(mark)) File.Create(mark).Dispose();
        else File.SetLastWriteTimeUtc(mark, DateTime.UtcNow);
        foreach (var index in Directory.GetFiles(Side, "index-*")) // they name files by what is about to go; the next check writes them anew
            FsUtil.Unlink(index);
        try { Git(["gc", "-q", "--prune=1.day.ago"], timeout: 300); }
        catch (Exception e) when (e is Stays || Errors.IsOs(e)) { } // the check does not need it, and next week it is tried again
        foreach (var other in Directory.GetDirectories(Paths.Parent(Side), "*.git"))
        {
            if (Paths.NormCase(other) == Paths.NormCase(Side) || Within(Paths.Join(other, "tidied"), 30)) continue;
            using var theirs = new FileLock(Path.ChangeExtension(other, ".lock"), 0);
            if (!theirs.Acquire()) continue;
            try { Remove(other); }
            catch (Exception e) when (Errors.IsOs(e)) { }
        }
    }

    /// <summary>A folder and all in it: Git keeps its files read-only, which Windows does not delete.</summary>
    private static void Remove(string folder)
    {
        Sys.CheckPath(folder);
        var every = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        if (OperatingSystem.IsWindows())
            foreach (var file in Directory.EnumerateFiles(folder, "*", every))
                File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(folder, recursive: true);
    }

    private HashSet<string> Allowed()
    {
        try { return [.. FsUtil.ReadText(Paths.Join(_base, "allowed.txt")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)]; }
        catch (Exception e) when (Errors.IsOs(e)) { return []; }
    }

    private static List<string> Names(byte[] raw) => [.. Parts(raw).Where(p => p.Length > 0).Select(Utf8)];

    /// <summary>bytes.split(b"\0")</summary>
    private static List<byte[]> Parts(byte[] raw)
    {
        var parts = new List<byte[]>();
        var at = 0;
        while (true)
        {
            var end = Array.IndexOf(raw, (byte)0, at);
            if (end < 0) break;
            parts.Add(raw[at..end]);
            at = end + 1;
        }
        parts.Add(raw[at..]);
        return parts;
    }

    private static bool LExists(string path) => Paths.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private string At(string name) => Paths.Join(Root, name.Split('/'));

    /// <summary>(commit, tree) of the files as they are now; throws Stays for any doubt.</summary>
    public (string Commit, string Tree) Take()
    {
        using var held = Lock.Enter();
        Open();
        Tidy();
        foreach (var left in new[] { $"{Index}.lock", Paths.Join(Side, "refs", "shiftbar", "last.lock") }) // of a check that was killed: ours is held now
            FsUtil.Unlink(left);
        if (Run(["ls-files", "-ci", "--exclude-standard", "-z"], Root).Length > 0)
            throw new Stays("the project tracks files that it also ignores");
        var tracked = new HashSet<string>(Names(Run(["ls-files", "-z"], Root)), StringComparer.Ordinal);
        // A sparse checkout marks what it leaves out the same way; only a file that is here can hide a change.
        foreach (var row in Parts(Run(["ls-files", "-v", "-z"], Root)))
            if (row.Length > 2 && (row[0] == (byte)'S' || char.IsAsciiLetterLower((char)row[0])) && LExists(At(Utf8(row[2..]))))
                throw new Stays("the project hides changed files from Git (skip-worktree or assume-unchanged)");
        // Git itself says which files pass a filter, wherever that is set: in the project, in .git/info or in the person's settings.
        var every = Run(["ls-files", "-co", "--exclude-standard", "-z"], Root);
        if (every.Length > 0)
        {
            var said = Parts(Run(["check-attr", "-z", "--stdin", "filter"], Root, data: every));
            for (var i = 2; i < said.Count; i += 3)
                if (Utf8(said[i]) is not ("unspecified" or "unset"))
                    throw new Stays("the project keeps files outside Git (LFS or another filter)");
        }
        Git(["add", "-A", "--", Root]);
        // This index lives on from check to check, and Git keeps what an index has: a file ignored since is taken out of it.
        var ignored = Git(["ls-files", "-ci", "--exclude-standard", "-z"]);
        if (ignored.Length > 0) Git(["update-index", "--force-remove", "-z", "--stdin"], data: ignored);
        var tree = Text("write-tree");
        try { Inspect(tree, tracked); }
        catch (Stays why) when (why.Name is not null)
        {
            // what looks private does not lie about in our copy: the next tidying takes it
            Git(["update-index", "--force-remove", "--", why.Name], fine: [0, 128]);
            throw;
        }
        var commit = Text("commit-tree", tree, "-m", "check");
        Git(["update-ref", "refs/shiftbar/last", commit]);
        return (commit, tree);
    }

    private void Inspect(string tree, HashSet<string> tracked)
    {
        var allowed = Allowed();
        var cleanFile = Paths.Join(Side, $"clean-{Snapshot.Rules}");
        var clean = new HashSet<string>(File.Exists(cleanFile)
            ? FsUtil.ReadText(cleanFile).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : [], StringComparer.Ordinal);
        var look = new List<string>();
        var sizes = new Dictionary<string, (string Name, long Size)>(StringComparer.Ordinal);
        long total = 0;
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var rows = Parts(Git(["ls-tree", "-r", "-l", "-z", tree]));
        foreach (var row in rows.Take(rows.Count - 1))
        {
            var tab = Array.IndexOf(row, (byte)'\t');
            var info = Utf8(row[..tab]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var (mode, oid, size) = (info[0], info[2], info[3]);
            var name = Utf8(row[(tab + 1)..]);
            if (mode == "160000") throw new Stays($"{name} is a repository of its own");
            var bytes = long.Parse(size, CultureInfo.InvariantCulture);
            total += bytes;
            var folder = name[..Math.Max(0, name.LastIndexOf('/'))];
            while (folder.Length > 0 && folders.Add(folder)) folder = folder[..Math.Max(0, folder.LastIndexOf('/'))];
            if (allowed.Contains(oid)) continue;
            if (Snapshot.Private().IsMatch(name)) throw new Stays($"{name} looks private", name);
            if (!tracked.Contains(name) && (!Snapshot.Source().IsMatch(name) || Snapshot.Cookies().IsMatch(name)))
                throw new Stays($"{name} is not tracked by Git, and may be private", name);
            var key = oid + (Snapshot.Settings().IsMatch(name) ? "s" : "") + (Snapshot.Fields().IsMatch(name) ? "f" : ""); // as settings it is read more strictly
            if (clean.Contains(key)) continue;
            if (!sizes.ContainsKey(key)) look.Add(key);
            sizes[key] = (name, bytes);
        }
        foreach (var folder in folders) // on disk, not in the tree: the mark itself may be ignored
            if (Snapshot.Markers.Any(mark => LExists(Paths.Join(At(folder), mark))))
                throw new Stays($"{folder} is marked to stay on this computer");
        if (total > Snapshot.MostBytes) throw new Stays("the project is too large to send");
        if (look.Count == 0) return;
        var data = Git(["cat-file", "--batch"], data: Encoding.ASCII.GetBytes(string.Concat(look.Select(k => Oid(k) + "\n"))));
        var at = 0;
        foreach (var key in look)
        {
            var (name, size) = sizes[key];
            var end = Array.IndexOf(data, (byte)'\n', at);
            var head = end < 0 ? [] : Utf8(data[at..end]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (head.Length != 3 || head[0] != Oid(key) || head[1] != "blob" || head[2] != size.ToString(CultureInfo.InvariantCulture))
                throw new Stays("the project changed while it was read");
            if (Snapshot.LooksSecret(data[(end + 1)..(int)Math.Min(data.Length, end + 1 + size)], name))
                throw new Stays($"{name} looks like it holds a password or key", name);
            at = (int)(end + 1 + size + 1);
        }
        var lines = string.Concat(look.Select(k => k + "\n"));
        if (Sys.IsWindows) lines = lines.Replace("\n", "\r\n");
        File.AppendAllText(cleanFile, lines, Encoding.ASCII);
    }

    private static string Oid(string key) => Snapshot.ObjectId().Match(key).Value;

    // ---- results ---------------------------------------------------------------------------

    /// <summary>
    /// Writes what the check changed there into the project. A file edited here meanwhile is kept, and the
    /// other copy put beside it as `name.result`. Returns (files written, files kept, each with the name of
    /// the copy beside it, files refused: what an agent, an editor or the system would act on by itself is
    /// never written from another computer).
    /// </summary>
    public (List<string> Written, List<(string Name, string Copy)> Kept, List<string> Refused) BringBack(string sent, string result)
    {
        var hooks = SnapshotHooks.Now;
        var rows = Parts(Git(["diff-tree", "-r", "-z", "--no-renames", sent, result]));
        rows.RemoveAt(rows.Count - 1);
        var written = new List<string>();
        var kept = new List<(string, string)>();
        var refused = new List<string>();
        var failed = new List<string>();
        var names = rows.Where((_, i) => i % 2 == 1).ToList();
        if (names.Count > hooks.MostFilesBack) throw new Stays("it changed too many files");
        var infos = rows.Where((_, i) => i % 2 == 0).Select(r => Utf8(r).TrimStart(':').Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        var asked = string.Concat(infos.Select(i => i[3]).Where(oid => oid.Any(c => c != '0')).Select(oid => oid + "\n"));
        var sizes = Utf8(Git(["cat-file", "--batch-check=%(objectsize)"], data: Encoding.ASCII.GetBytes(asked)))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (sizes.Where(s => s.All(char.IsAsciiDigit)).Sum(s => long.Parse(s, CultureInfo.InvariantCulture)) > hooks.MostBack)
            throw new Stays("it changed too much");
        // A new file this computer ignores (in the person's own settings, which the other does not have) is not wanted here.
        var unwanted = new HashSet<string>(StringComparer.Ordinal);
        if (names.Count > 0)
        {
            var input = new MemoryStream();
            for (var i = 0; i < names.Count; i++)
            {
                if (i > 0) input.WriteByte(0);
                input.Write(names[i]);
            }
            foreach (var each in Parts(Git(["check-ignore", "-z", "--stdin"], data: input.ToArray(), fine: [0, 1]))) unwanted.Add(Utf8(each));
        }
        for (var n = 0; n < Math.Min(infos.Count, names.Count); n++)
        {
            var (mode, before, after) = (infos[n][1], infos[n][2], infos[n][3]);
            var name = Utf8(names[n]);
            var target = Inside(name);
            if (unwanted.Contains(name) || target is null || mode is not ("100644" or "100755" or "000000")) continue;
            if (Snapshot.Acts().IsMatch(name) || Snapshot.Acts().IsMatch(Where(target)))
            {
                refused.Add(name);
                continue;
            }
            var here = File.Exists(target) ? Text("hash-object", "--path", name, "--", target) : new string('0', before.Length);
            if (here == after) continue;
            var same = here == before;
            if (mode == "000000")
            {
                if (same && File.Exists(target))
                {
                    FsUtil.Unlink(target);
                    written.Add(name);
                }
                continue;
            }
            var content = Git(["cat-file", "--filters", $"{result}:{name}"]);
            if (!same)
            {
                var beside = Enumerable.Range(1, 99).Select(i => $"{target}.result{(i == 1 ? "" : i.ToString(CultureInfo.InvariantCulture))}");
                var copy = beside.FirstOrDefault(f => !LExists(f)
                    || (new FileInfo(f).LinkTarget is null && File.Exists(f) && FsUtil.ReadBytes(f).AsSpan().SequenceEqual(content)));
                if (copy is null) continue;
                target = copy;
                kept.Add((name, Paths.Name(target)));
            }
            Sys.CheckPath(target);
            try
            {
                FsUtil.MakeDirs(Paths.Parent(target));
                Put(target, content);
            }
            catch (Exception e) when (Errors.IsOs(e)) // the others still come back
            {
                failed.Add($"{name}: {e.Message}");
                continue;
            }
            if (mode == "100755" && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
                    | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            if (same) written.Add(name);
        }
        if (failed.Count > 0) throw new IOException($"could not be written here: {string.Join("; ", failed)}");
        return (written, kept, refused);
    }

    /// <summary>Written beside the file and then renamed, so a full disk never leaves the person's file cut short.</summary>
    private static void Put(string target, byte[] content)
    {
        if (!File.Exists(target) || new FileInfo(target).LinkTarget is not null)
        {
            File.WriteAllBytes(target, content);
            return;
        }
        var beside = target + ".shiftbar-new";
        try
        {
            File.WriteAllBytes(beside, content);
            if (OperatingSystem.IsWindows()) File.Replace(beside, target, null, ignoreMetadataErrors: true); // it keeps who may read it
            else
            {
                File.SetUnixFileMode(beside, File.GetUnixFileMode(target));
                File.Move(beside, target, overwrite: true);
            }
        }
        catch
        {
            try { FsUtil.Unlink(beside); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            throw;
        }
    }

    /// <summary>The name the file system really gives a file: links followed, and Windows' other spellings undone.</summary>
    private string Where(string target) => Relative(Root, Paths.RealPath(target));

    /// <summary>Where name belongs, or null for a path that could land outside the project or in Git's own files.</summary>
    internal string? Inside(string name)
    {
        var parts = name.Split('/');
        var windows = OperatingSystem.IsWindows();
        if (parts.Any(p => Snapshot.GitsOwn(p) || p.TrimEnd('.', ' ').Length == 0 || p.Contains('\\')
                || (windows && p.Any(c => c < 0x20 || ":*?\"<>|".Contains(c))))) return null;
        if (windows && parts.Any(p => p[^1] is '.' or ' ' || Snapshot.ShortName().IsMatch(p))) return null; // Windows writes these under another name
        var target = Paths.Join(Root, parts);
        var real = Paths.RealPath(Paths.Parent(target));
        string under;
        try { under = Relative(Root, real); }
        catch (ValueError) { return null; }
        if (new FileInfo(target).LinkTarget is not null || (under != "." && under.Split('/').Any(Snapshot.GitsOwn))) return null;
        return target;
    }
}

internal static partial class Snapshot
{
    public const int Rules = 5; // part of the name of the list of files found clean: raise it when the rules below change
    public const long MostBytes = 200L << 20;
    public static readonly string[] Markers = [".shiftbar-local", ".any-check-local"]; // a file by this name in a folder keeps everything under it here

    // The patterns of snapshot.py, unchanged.
    private const RegexOptions Verbose = RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant;
    private const RegexOptions AnyCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"(?:^|/)(?:
    \.env(?:\.(?!example$|sample$|template$|dist$)[^/]*)? | [^/]+\.env | \.envrc | \.dev\.vars[^/]* | [^/]*cookies?\.(?:txt|sqlite3?|db) | [^/]+\.har | \.netrc | \.pypirc | \.git-credentials | \.htpasswd |
    id_(?:rsa|dsa|ecdsa|ed25519)[^/]* | [^/]*\.(?:pem|key|p12|pfx|ppk|jks|keystore|kdbx|ovpn|dcm|dicom) | [^/]*\.tfstate(?:\.backup)? |
    (?:.*/)?\.(?:aws|ssh|gnupg|kube)/.+ | (?:.*/)?\.docker/config\.json | credentials? |
    (?:[^/]*(?:passwords|passwd|logins)[^/]*|password)\.(?:txt|csv|tsv|xlsx?|md|docx?) |
    [^/]*(?:patients|patient[-_]?(?:records?|data|list|export|info)|medical[-_]?records?)[^/]*\.(?:csv|tsv|txt|json|ndjson|jsonl|xml|hl7|xlsx?|pdf|docx?|sql|db|sqlite3?|parquet|zip) |
    [^/]*(?:credentials?|secrets?|keypair|wallet|service[-_]?account)[^/]*\.(?:json|ya?ml|toml|txt|csv) |
    (?:patients?|medical[-_]?records?|private[-_]?data)/.+ )$", Verbose | RegexOptions.IgnoreCase)]
    internal static partial Regex Private();

    // A file Git does not track yet goes only when it is plainly part of the program; anything else (a scan, a photo, a dump) may be private.
    [GeneratedRegex(@"(?:^|/)[^/.]+$ | (?:^|/)\.[\w-]+(?:rc|ignore|attributes|config|keep|version|modules)$ | \.(?:
    py[iwx]? | pxd | ipy | toml | config | cfg | ini | json[c5]? | ya?ml | [cm]?[jt]sx? | vue | svelte | astro | html? | css | s[ac]ss | less | styl | graphqls? | gql | proto | prisma |
    c | h | cc | cpp | cxx | hh | hpp | hxx | inl | m | mm | cs | csx | csproj | fs | fsx | fsproj | vb | vbproj | sln | slnx | props | targets | resx | xaml | razor | cshtml |
    go | mod | sum | rs | lock | swift | kts? | java | scala | sbt | groovy | gradle | clj[sc]? | edn | ex | exs | eex | heex | erl | hrl | elm | hs | cabal | ml | mli | dart | lua |
    r | jl | nim | zig | v | vh | sv | svh | vhdl? | sol | vy | move | cairo | lean | coq | agda | idr | thy | f | f90 | f95 | for | pas | d | cr | php | phtml | twig | blade | rb | rake | gemspec | erb | haml | slim | pl | pm | t |
    sh | bash | zsh | fish | ps1 | psm1 | psd1 | bat | cmd | awk | sed | mk | make | cmake | bazel | bzl | nix | tf | hcl | dockerfile | md | mdx | rst | adoc | tex | txt | snap | golden | feature | tmpl | tpl | j2 | mustache | hbs | ejs | pug |
    wgsl | glsl | hlsl | metal | vert | frag | comp | cl | cu | cuh | s | asm | ll | wat | xml | xsd | xsl | plist | strings | example | sample | template)$", Verbose | RegexOptions.IgnoreCase)]
    internal static partial Regex Source();

    [GeneratedRegex(@"
    -----BEGIN[ A-Z]*PRIVATE[ ]KEY(?:[ ]BLOCK)?-----\s*[\r\n\\]+[A-Za-z0-9+/=:\s\\,-]{40} |
    \b(?:AKIA|ASIA)[A-Z0-9]{16}\b | \bgh[pousr]_[A-Za-z0-9]{30,} | \bgithub_pat_[A-Za-z0-9_]{30,} | \bglpat-[A-Za-z0-9_-]{20,} |
    \bxox[abprs]-[A-Za-z0-9-]{20,} | \bsk-(?:ant-|proj-)?[A-Za-z0-9_-]{32,} | \b[sr]k_live_[A-Za-z0-9]{20,} | \bAIza[A-Za-z0-9_-]{35} |
    \bnpm_[A-Za-z0-9]{36} | _(?:authToken|auth|password)\s*=\s*[""']?[^\s$""']{8} | \beyJ[A-Za-z0-9_-]{15,}\.eyJ[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{20,} |
    \b[a-z][a-z0-9+.-]{1,15}://[^\s/:@""'<>{}$%]+:(?!password@|pass@|secret@|postgres@|root@|test@)[^\s/@""'<>{}$%*]{8,}@(?!localhost|127\.0\.0\.1)[a-z0-9-]+(?:\.[a-z]|\.[a-z0-9.-]+|:\d|/)", Verbose)]
    private static partial Regex Secret();

    [GeneratedRegex(@"(?:password|passwd|secret(?:[_-]?(?:access[_-]?)?key)?|api[_-]?key|access[_-]?key|private[_-]?key|token|mnemonic|seed[_-]?phrase)"
        + @"(?:[""']\s*,|[""']?\s*(?::\s*[\w.\[\]| ]{1,40}=|=>|=|:))\s*[""']([^""'\s$<>{}]{20,})[""']", AnyCase)]
    private static partial Regex Assigned();

    // "Server=db;User Id=sa;Password=…;"
    [GeneratedRegex(@"\b(?:server|data[ ]source|host|user[ ]?id|uid|username|database)\s*=[^""'\r\n]{0,200}?\b(?:password|pwd)\s*=\s*([^;""'\s$<>{}()]{8,})", AnyCase)]
    private static partial Regex Connects();

    // In settings, where a value needs no quotes and may be short.
    [GeneratedRegex(@"^[ \t]*(?:export[ \t]+|-[ \t]+)?[""']?[\w.-]*(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?key|private[_-]?key|token|passphrase)[""']?[ \t]*[:=][ \t]*"
        + @"[""']?([^\s""'$<>{}()\[\],;]{10,})[""']?[ \t]*(?:\#.*)?\r?$", AnyCase | RegexOptions.Multiline)]
    private static partial Regex Setting();

    // {"token": "…"} in a data file, all on one line perhaps.
    [GeneratedRegex(@"[""'][\w.-]*(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?key|private[_-]?key|token|passphrase|secret[_-]?key)[""']\s*:\s*[""']([^""'\s$<>{}]{8,})[""']", AnyCase)]
    private static partial Regex Field();

    [GeneratedRegex(@"\.(?:json[c5l]?|ndjson|webmanifest)$", AnyCase)]
    internal static partial Regex Fields();

    // What must never be written by a check that ran elsewhere: files an agent, an editor, Git or the system acts on by itself.
    [GeneratedRegex(@"(?:^|/)(?:\.(?:claude|codex|gemini|grok|agents?|cursor|windsurf|vscode|idea|husky|githooks|github|gitlab|circleci|devcontainer|direnv|aws|ssh)(?:/|$) |
    (?:\.mcp\.json|\.envrc|\.npmrc|\.yarnrc(?:\.yml)?|\.pnp\.c?js|\.gitattributes|\.gitmodules|\.gitconfig|\.gitlab-ci\.yml|\.pre-commit-config\.yaml|\.?lefthook\.ya?ml|\.?mise\.toml|
       \.shiftbar-local|CLAUDE(?:\.local)?\.md|AGENTS(?:\.override)?\.md|GEMINI\.md|\.cursorrules|\.windsurfrules|autorun\.inf|desktop\.ini|sitecustomize\.py|usercustomize\.py)$) |
    \.(?:exe|com|scr|pif|dll|sys|cpl|msi|msix|bat|cmd|ps1|psm1|psd1|vbs|vbe|wsf|wsh|hta|lnk|url|reg|jar|app|command|workspace|code-workspace|pth|so|dylib|node)$ ", Verbose | RegexOptions.IgnoreCase)]
    internal static partial Regex Acts();

    [GeneratedRegex(@"(?:^|/)(?:[^/.]+|\.[^/.]+|[^/]*\.(?:env[^/]*|ini|cfg|cnf|conf|config|properties|ya?ml|toml|txt|sh|bash|zsh|fish|tfvars|service|sample|local))$", AnyCase)]
    internal static partial Regex Settings();

    [GeneratedRegex(@"example|sample|placeholder|change.?me|dummy|fake|mock|test|your[-_]|xxxx|0123456|abcdef|redacted|\*\*\*", AnyCase)]
    private static partial Regex Pretend();

    [GeneratedRegex(@"cookies?\.json$", AnyCase)]
    internal static partial Regex Cookies();

    [GeneratedRegex(@"^(?:[0-9a-f]{64}|[0-9a-f]{40})", RegexOptions.CultureInvariant)]
    internal static partial Regex ObjectId();

    [GeneratedRegex("[\u200b-\u200f\u202a-\u202e\u2060-\u206f\ufeff]", RegexOptions.CultureInvariant)]
    private static partial Regex Invisible();

    [GeneratedRegex(@"^\.?git~\d+\z", RegexOptions.CultureInvariant)]
    private static partial Regex GitShort();

    [GeneratedRegex(@"~\d", RegexOptions.CultureInvariant)]
    internal static partial Regex ShortName();

    /// <summary>
    /// Whether a file system may take this for `.git`: Windows for its short name, macOS for one with invisible
    /// characters in it.
    /// </summary>
    internal static bool GitsOwn(string part)
    {
        var plain = Invisible().Replace(part, "").ToLowerInvariant().TrimEnd('.', ' ');
        return plain == ".git" || GitShort().IsMatch(plain);
    }

    /// <summary>One character for each byte, those above ASCII ones that are no letter, digit or space.</summary>
    private static string Chars(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++) chars[i] = bytes[i] < 0x80 ? (char)bytes[i] : (char)(0xe000 + bytes[i]);
        return new string(chars);
    }

    public static bool LooksSecret(byte[] data, string name = "")
    {
        var utf16 = data.Length >= 2 && ((data[0] == 0xff && data[1] == 0xfe) || (data[0] == 0xfe && data[1] == 0xff));
        if (utf16 || Array.IndexOf(data, (byte)0, 0, Math.Min(200, data.Length)) >= 0) // UTF-16, as PowerShell's `>` writes it
        {
            var start = 0;
            while (start < data.Length && data[start] is 0xff or 0xfe) start++;
            data = [.. data, (byte)'\n', .. data.Skip(start).Where(b => b != 0)];
        }
        var text = Chars(data);
        if (Secret().IsMatch(text)) return true;
        var rules = new List<(Regex Rule, int Varied)> { (Assigned(), 12), (Connects(), 7) };
        if (Settings().IsMatch(name)) rules.Add((Setting(), 8));
        if (Fields().IsMatch(name)) rules.Add((Field(), 7));
        return rules.Any(r => r.Rule.Matches(text).Select(m => m.Groups[1].Value).Any(value =>
            value.Any(char.IsAsciiDigit) && value.Any(char.IsAsciiLetter) && !Pretend().IsMatch(value) && value.Distinct().Count() >= r.Varied));
    }
}
