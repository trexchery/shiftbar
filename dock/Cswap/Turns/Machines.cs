// machines.py: the person's other computers, as places for checks to run (`cswap machines`, and `cswap check`
// when this one is busy).
//
// A computer is used only after the person added it: one with Shiftbar by connecting the two (link.py), any
// other by its name in the SSH settings. That one needs SSH access without a password prompt, a POSIX shell
// and Git; nothing is installed there. The project travels as a commit without history (snapshot.py), into one
// folder of ours in the home folder there, and only what the check changed comes back.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>What happened over there; Code null: it never ran there.</summary>
internal sealed record Outcome(int? Code, string Why = "", bool Started = false);

/// <summary>A computer that did not answer, or is none this works with.</summary>
internal sealed class Unreachable(string message) : Exception(message);

/// <summary>The seams of the other computers: what a test sets instead of ssh.</summary>
internal sealed class MachinesHooks
{
    public delegate Outcome There(JsonObject machine, Project project, string command, IReadOnlyDictionary<string, string> jobs,
        string runId, string client, double timeout, Action<string?> phase, bool proved);

    public There RunThere = Machines.RunThere;
    /// <summary>What to start to reach a computer by name, in place of ssh.</summary>
    public Func<string, bool, List<string>>? SshCommand;
    /// <summary>The ssh program.</summary>
    public Func<string>? Ssh;
    /// <summary>Runs a script there: (computer, script, seconds).</summary>
    public Func<string, string, double, string>? Script;
    public Func<string, bool, JsonObject>? Probe;
    /// <summary>How this program is named to reach a connected computer.</summary>
    public Func<List<string>>? Reach;
    /// <summary>Seconds between the reports of `machines watch`, and between its first looks.</summary>
    public double ReportEvery = 5, FirstWait = 0.5;

    public static MachinesHooks Now => Sys.World.Local<MachinesHooks>();
}

internal sealed partial class Machines
{
    public const int Lost = 75;
    private const string Mark = "\x1e";
    private const double Distrust = 7 * 86400; // a command that failed there and passed here is not sent there again for this long

    private static readonly (string Lock, string Made, string Command)[] Setups =
    [
        ("package-lock.json", "node_modules", "npm ci --no-audit --no-fund"), ("pnpm-lock.yaml", "node_modules", "pnpm install --frozen-lockfile"),
        ("yarn.lock", "node_modules", "yarn install --frozen-lockfile"), ("bun.lock", "node_modules", "bun install --frozen-lockfile"),
        ("uv.lock", ".venv", "uv sync --locked"),
    ];

    public static readonly string[] SshOptions =
    [
        "-o", "BatchMode=yes", "-o", "ConnectTimeout=6", "-o", "ServerAliveInterval=10", "-o", "ServerAliveCountMax=3",
        "-o", "ForwardAgent=no", "-o", "ForwardX11=no", "-o", "ClearAllForwardings=yes", "-o", "LogLevel=ERROR",
    ];

    private readonly string _base;
    public string FilePath { get; }

    public Machines(string baseDir)
    {
        _base = baseDir;
        FilePath = Paths.Join(baseDir, "machines.json");
    }

    [GeneratedRegex(@"^[A-Za-z0-9_][\w.@-]*\z", RegexOptions.CultureInvariant)]
    internal static partial Regex HostName();

    // ---- reaching them ---------------------------------------------------------------------

    private static string? Ssh()
    {
        if (MachinesHooks.Now.Ssh is { } given) return given();
        if (Sys.IsWindows) // the one the person's key agent talks to
        {
            var own = Paths.Join(Sys.Env("SystemRoot") ?? @"C:\Windows", "System32", "OpenSSH", "ssh.exe");
            if (File.Exists(own)) return own.Replace('\\', '/');
        }
        return Sys.World.Processes.Which("ssh");
    }

    /// <summary>This program, as a child or Git is to start it.</summary>
    internal static List<string> SelfCommand()
    {
        var own = Environment.ProcessPath;
        var argv0 = Sys.World.Argv0;
        return own is not null && Path.GetFileNameWithoutExtension(own) == "dotnet" && argv0.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? [own.Replace('\\', '/'), argv0.Replace('\\', '/')]
            : [Turns.ProgramPath()];
    }

    /// <summary>As ssh is, for a computer connected without it: takes the computer and the command.</summary>
    private static List<string> ReachCommand() =>
        MachinesHooks.Now.Reach is { } given ? given() : [.. SelfCommand(), "machines", "reach"];

    public static List<string> SshCommand(string host, bool awake = false)
    {
        if (!HostName().IsMatch(host)) throw new ValueError("not a computer's name");
        if (MachinesHooks.Now.SshCommand is { } given) return given(host, awake);
        if (Link.PeerOf(host) is not null)
            return [.. ReachCommand(), .. awake ? new[] { "--awake" } : [], host, "sh -s"];
        return [Ssh() ?? "ssh", .. SshOptions, "-T", host, "sh -s"];
    }

    public static string Quoted(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static Process Start(List<string> command)
    {
        var info = new ProcessStartInfo(command[0])
        {
            UseShellExecute = false, WorkingDirectory = Sys.Cwd, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in command.Skip(1)) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var (k, v) in Sys.World.Env) info.Environment[k] = v;
        return Sys.World.Processes.Start(info);
    }

    private static void Kill(Process process)
    {
        try { process.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>str.splitlines()</summary>
    private static List<string> Lines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n', '\r', '\v', '\f', '\x1c', '\x1d', '\x1e', '\x85', '\u2028', '\u2029').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static string Script(string host, string script, double timeout = 20)
    {
        if (MachinesHooks.Now.Script is { } given) return given(host, script, timeout);
        var command = SshCommand(host);
        int code;
        string output, errors;
        try
        {
            using var process = Start(command);
            var said = new MemoryStream();
            var wrong = new MemoryStream();
            var reading = process.StandardOutput.BaseStream.CopyToAsync(said);
            var complaining = process.StandardError.BaseStream.CopyToAsync(wrong);
            var writing = Task.Run(() =>
            {
                try
                {
                    process.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes("main() {\n" + script + "\n}\nmain\n"));
                    process.StandardInput.BaseStream.Close();
                }
                catch (IOException) { }
            });
            var taken = Stopwatch.StartNew();
            while (!process.WaitForExit(50))
            {
                Sys.CheckInterrupt();
                if (taken.Elapsed.TotalSeconds > timeout)
                {
                    Kill(process);
                    throw new Unreachable("it did not answer");
                }
            }
            Task.WaitAll([reading, complaining, writing], TimeSpan.FromSeconds(10));
            code = process.ExitCode;
            lock (said) output = Encoding.UTF8.GetString(said.ToArray());
            errors = Encoding.UTF8.GetString(wrong.ToArray());
        }
        catch (Exception e) when (Errors.IsOs(e) || e is AggregateException) { throw new Unreachable("it did not answer"); }
        if (code != 0)
        {
            var lines = Lines(errors.Trim());
            throw new Unreachable(lines.Count > 0 ? Turns.Cut(lines[^1], 200) : "it did not answer");
        }
        return output;
    }

    // The scripts of machines.py, as they are.
    private static string Unix(string text) => text.Replace("\r\n", "\n");

    private static readonly string Load = Unix("""

echo "system $(uname -s) $(uname -m)"
if [ "$(uname -s)" = Darwin ]; then
  c=$(sysctl -n hw.ncpu); t=$(sysctl -n hw.memsize); l=$(sysctl -n kern.memorystatus_level 2>/dev/null || echo 50)
  echo "name $(scutil --get ComputerName 2>/dev/null)"
  echo "ram $((t / 100 * (100 - l))) $t"
  ioreg -c IOHIDSystem 2>/dev/null | awk '/"HIDIdleTime"/{printf "idle %.0f\n", $NF / 1e9; exit}' # seconds since someone touched it
else
  c=$(getconf _NPROCESSORS_ONLN 2>/dev/null || nproc); echo "name $(uname -n)"
  awk '/^MemTotal/{t=$2} /^MemFree/{f=$2} /^MemAvailable/{a=$2} END{if (a == "") a=f; printf "ram %.0f %.0f\n", (t-a)*1024, t*1024}' /proc/meminfo
fi
echo "cores $c"
case $(uname -s) in
Darwin) # how busy the last second was, times the cores: a load average still counts what ended a minute ago
  iostat -n 0 -w 1 -c 2 | awk -v c="$c" 'END{if (NF > 2) printf "load %.2f\n", c*($1+$2)/100}';;
Linux|MINGW*|MSYS*)
  { head -1 /proc/stat; sleep 1; head -1 /proc/stat; } | awk -v c="$c" 'NR==1{u=$2+$3+$4; i=$5} NR==2{u=$2+$3+$4-u; i=$5-i; if (u+i > 0) printf "load %.2f\n", c*u/(u+i)}';;
*) echo "load $(uptime | sed 's/.*averages*: *//; s/,/ /g')";;
esac
df -Pk "$HOME" | awk 'NR==2{printf "disk %.0f %.0f\n", $4*1024, $2*1024}'

""");
    // The PATH a terminal there has: an SSH command gets a bare one, without Homebrew, nvm and the like.
    private static readonly string LearnPath = Unix("""

learn_path() {
  d="$HOME/.shiftbar/remote"; mkdir -p "$d"
  ("${SHELL:-/bin/sh}" -lic 'printf "\nPATHIS%s\n" "$PATH"' </dev/null 2>/dev/null & p=$!; (sleep 8; kill $p) >/dev/null 2>&1 & wait $p) | sed -n 's/^PATHIS//p' | tail -1 > "$d/path.$$" && mv -f "$d/path.$$" "$d/path"
}

""");
    private static readonly string First = LearnPath + Unix("""

git --version >/dev/null 2>&1 && echo "git yes"
learn_path

""");
    private static readonly string Remote = Unix("""

exec 3<&0 </dev/null
# Only a fresh shell closes 3: the bash of macOS (3.2) now and then aborts when it closes a copy of what it reads its own script from.
apart='exec 3<&-; exec "$@"'
say() { printf '\036%s %s\n' "$N" "$*" >&2; }
base="$HOME/.shiftbar/remote/$CLIENT/$REPO"; git="$base/git"
if [ ! -s "$HOME/.shiftbar/remote/path" ]; then learn_path; fi
if [ -s "$HOME/.shiftbar/remote/path" ]; then PATH=$(cat "$HOME/.shiftbar/remote/path"); export PATH; fi
case $(uname -s) in MINGW*|MSYS*) win=1;; *) win=;; esac
as_git() { if [ -n "$win" ]; then cygpath -m "$1"; else printf '%s\n' "$1"; fi; }
if [ -z "$win" ] && ! command -v python >/dev/null 2>&1 && p3=$(command -v python3); then  # Macs and many Linuxes have it under this name only
  mkdir -p "$HOME/.shiftbar/remote/bin" && ln -sf "$p3" "$HOME/.shiftbar/remote/bin/python" && PATH="$PATH:$HOME/.shiftbar/remote/bin"; export PATH
fi
free=$(df -Pk "$HOME" | awk 'NR==2{print $4}')
[ "$free" -gt 5000000 ] || { say never "its disk is nearly full"; exit 0; }
find "$base" -maxdepth 1 -name 'w*' -mtime +14 2>/dev/null | while read -r old; do [ -d "$old/lock" ] || rm -rf "$old"; done
i=1
while :; do
  w="$base/w$i"; mkdir -p "$w"
  if mkdir "$w/lock" 2>/dev/null; then echo $$ > "$w/lock/pid"; break; fi
  p=$(cat "$w/lock/pid" 2>/dev/null)
  if [ -n "$p" ] && ! kill -0 "$p" 2>/dev/null; then rm -rf "$w/lock"; continue; fi
  i=$((i + 1)); [ $i -le 12 ] || { say never "all its places are taken"; exit 0; }
done
pid=
stop() { [ -n "$pid" ] && { kill -TERM -$pid 2>/dev/null; sleep 2; kill -KILL -$pid 2>/dev/null; }; }
trap 'rm -rf "$w/lock"' EXIT
trap 'stop; exit 1' HUP INT TERM
touch "$w"; t="$w/tree"
own() { git -c core.autocrlf=false -c core.longpaths=true -c core.hooksPath=/dev/null -c user.name=shiftbar -c user.email=shiftbar@localhost -c gc.auto=0 -C "$t" "$@"; }
if [ ! -d "$t/.git" ]; then git init -q "$t" && as_git "$git/objects" > "$t/.git/objects/info/alternates" || { say never "Git did not work there"; exit 0; }; fi
rm -f "$t/.git/index.lock"
own checkout -q -f --detach "$COMMIT" 2>/dev/null && own clean -ffdq || { say never "the files did not arrive"; exit 0; }
cd "$t" || exit 0
if [ -n "$SETUP" ] && [ "$(cat "$w/setup" 2>/dev/null)" != "$SETUPKEY" ]; then
  say setup; rm -f "$w/setup"
  if sh -c "$apart" sh sh -c "$SETUP" > "$w/setup.log" 2>&1; then echo "$SETUPKEY" > "$w/setup"; else say never "its packages did not install"; exit 0; fi
  own checkout -q -f --detach "$COMMIT"
fi
cd "$t/$REL" 2>/dev/null || { say never "the folder did not arrive"; exit 0; }
shell=$(command -v bash || echo sh)
awake=; command -v caffeinate >/dev/null 2>&1 && awake="caffeinate -i"
say started
if command -v setsid >/dev/null 2>&1; then setsid sh -c "$apart" sh $awake nice -n 5 env $GIVEN "$shell" -c "$CMD" &
else set -m; sh -c "$apart" sh $awake nice -n 5 env $GIVEN "$shell" -c "$CMD" & set +m 2>/dev/null; fi
pid=$!
sh -c 'cat <&3; kill -TERM -$1; sleep 3; kill -KILL -$1' sh $pid >/dev/null 2>&1 &
watch=$!
wait $pid; code=$?
kill $watch 2>/dev/null
kill -TERM -$pid 2>/dev/null
pid=
out=-
if own add -A 2>/dev/null && tree=$(own write-tree) && [ "$tree" != "$TREE" ]; then
  c=$(own commit-tree "$tree" -m result) && own push -q "$git" "$c:refs/shiftbar/out/$RUN" 2>/dev/null && out=$c
fi
git -C "$git" for-each-ref --sort=-refname --format='%(refname)' refs/shiftbar/in | sed 1,20d | while read -r r; do git -C "$git" update-ref -d "$r"; done
git -C "$git" for-each-ref --sort=-refname --format='%(refname)' refs/shiftbar/out | sed 1,20d | while read -r r; do git -C "$git" update-ref -d "$r"; done
say exit $code $out
[ -e "$base/tidied" ] || touch "$base/tidied"
if [ -n "$(find "$base/tidied" -mtime +7 2>/dev/null)" ]; then  # once a week: what no check needs any more
  touch "$base/tidied"; nohup sh -c "$apart" sh nice git -C "$git" gc -q --prune=3.weeks.ago </dev/null >/dev/null 2>&1 &
fi
exit 0

""");
    internal static string LoadScript => Load;
    internal static string LearnScript => LearnPath;
    internal static string FirstScript => First;
    internal static string RunScript => Remote;
    internal static JsonObject FactsOf(string text) => Facts(text);

    private static JsonObject Facts(string text)
    {
        var found = new JsonObject();
        foreach (var line in Lines(text))
        {
            var space = line.IndexOf(' ');
            var word = space < 0 ? line : line[..space];
            var rest = space < 0 ? "" : line[(space + 1)..].Trim();
            var parts = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (word is "system" or "name" or "git") found[word] = rest;
            else if (word == "cores")
            {
                if (PyCompat.TryInt(rest, out var cores)) found["cores"] = Math.Max(1, cores);
            }
            else if (word == "idle")
            {
                if (PyCompat.TryInt(rest, out var idle)) found["idle"] = idle;
            }
            else if (word == "load")
            {
                if (parts.Length > 0 && PyCompat.TryFloat(parts[0].Replace(',', '.'), out var load)) found["load"] = load;
            }
            else if (word is "ram" or "disk" && parts.Length == 2 && PyCompat.TryInt(parts[0], out var first) && PyCompat.TryInt(parts[1], out var second))
            {
                found[word == "ram" ? "ramUsed" : "diskFree"] = first;
                found[word == "ram" ? "ramTotal" : "diskTotal"] = second;
            }
        }
        return found;
    }

    public static JsonObject Probe(string host, bool first = false)
    {
        if (MachinesHooks.Now.Probe is { } given) return given(host, first);
        var found = Facts(Script(host, Load + (first ? First : ""), first ? 30 : 15));
        if (!found.ContainsKey("cores") || !found.ContainsKey("system")) throw new Unreachable("it is not a computer this works with");
        if (first && !found.ContainsKey("git")) throw new Unreachable("it has no Git; install it there first");
        return found;
    }

    [GeneratedRegex(@"^(github|gitlab|bitbucket|codeberg|ssh\.dev\.azure)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeHost();

    /// <summary>fnmatch, as the file system compares names.</summary>
    private static Regex Wildcard(string pattern)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*') sb.Append(".*");
            else if (c == '?') sb.Append('.');
            else if (c == '[')
            {
                var j = i + 1;
                if (j < pattern.Length && pattern[j] == '!') j++;
                if (j < pattern.Length && pattern[j] == ']') j++;
                while (j < pattern.Length && pattern[j] != ']') j++;
                if (j >= pattern.Length) sb.Append("\\[");
                else
                {
                    var inside = pattern[(i + 1)..j].Replace("\\", "\\\\");
                    if (inside.StartsWith('!')) inside = "^" + inside[1..];
                    else if (inside.StartsWith('^')) inside = "\\" + inside;
                    sb.Append('[').Append(inside.Replace("[", "\\[")).Append(']');
                    i = j;
                }
            }
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return new Regex(sb.Append("\\z").ToString(), OperatingSystem.IsWindows()
            ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline : RegexOptions.Singleline);
    }

    /// <summary>Computers the person can already reach, by the names in their SSH settings. Only read: none is contacted.</summary>
    public static List<string> FromSshConfig(string? home = null)
    {
        home ??= Sys.Home;
        var found = new List<string>();

        void Read(string file, int depth)
        {
            string text;
            try { text = Encoding.UTF8.GetString(FsUtil.ReadBytes(file)); }
            catch (Exception e) when (Errors.IsOs(e)) { return; }
            foreach (var line in Lines(text))
            {
                var equals = line.IndexOf('=');
                var words = (equals < 0 ? line : line[..equals] + " " + line[(equals + 1)..])
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length < 2) continue;
                if (words[0].ToLowerInvariant() == "host")
                {
                    foreach (var word in words[1..])
                        if (HostName().IsMatch(word) && !found.Contains(word)) found.Add(word);
                }
                else if (words[0].ToLowerInvariant() == "include" && depth < 3)
                {
                    foreach (var pattern in words[1..])
                    {
                        var path = Paths.Normalize(Paths.ExpandUser(pattern));
                        if (!Path.IsPathFullyQualified(path)) path = Paths.Join(home, ".ssh", path);
                        var folder = Paths.Parent(path);
                        if (!Directory.Exists(folder)) continue;
                        var name = Wildcard(Paths.Name(path));
                        foreach (var each in Directory.EnumerateFileSystemEntries(folder).Where(p => name.IsMatch(Path.GetFileName(p)))
                                     .OrderBy(Paths.NormCase, StringComparer.Ordinal))
                            Read(each, depth + 1);
                    }
                }
            }
        }

        Read(Paths.Join(home, ".ssh", "config"), 0);
        return [.. found.Where(h => !CodeHost().IsMatch(h))];
    }

    // ---- which computers -------------------------------------------------------------------

    private static JsonObject ReadObject(string file)
    {
        try { return PyJson.Parse(FsUtil.ReadText(file)) as JsonObject ?? new JsonObject(); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return new JsonObject(); }
    }

    /// <summary>As ReadObject, for changing it: a file that is there but cannot be read just now is an error, not an empty list.</summary>
    private JsonObject Mine()
    {
        foreach (var wait in new double?[] { 0.05, 0.2, 0.5, null })
        {
            try { return PyJson.Parse(FsUtil.ReadText(FilePath)) as JsonObject ?? new JsonObject(); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or ValueError) { return new JsonObject(); }
            catch (Exception e) when (Errors.IsOs(e))
            {
                if (wait is null) throw;
                Sys.Sleep(wait.Value);
            }
        }
        return new JsonObject();
    }

    /// <summary>This computer's folder name on the others: random, so it says nothing about the person.</summary>
    public string Client()
    {
        var data = Mine();
        if (!data["client"].Truthy())
        {
            data["client"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            Write(data);
        }
        return data["client"].Str() ?? PyCompat.Repr(data["client"]);
    }

    internal void Write(JsonObject data)
    {
        FsUtil.MakeDirs(_base);
        FsUtil.AtomicWriteText(FilePath, PyJson.Dumps(data, indent: 1, ensureAscii: false));
    }

    private static IEnumerable<JsonObject> Listed(JsonObject data) => (data["machines"] as JsonArray)?.OfType<JsonObject>() ?? [];

    public List<JsonObject> All()
    {
        var listed = Listed(ReadObject(FilePath)).Where(m => m["host"].Str() is { } h && HostName().IsMatch(h))
            .Select(m => (JsonObject)m.DeepClone()).ToList();
        Dictionary<string, JsonObject> links;
        try { links = Link.Living(new Links(_base).Read()); }
        catch (ClaudeSwitchError) { links = new(); }
        // Whatever has a key is on the list, even if that was written and the list was not.
        var there = listed.Select(m => m["host"].Str()!).ToHashSet(StringComparer.Ordinal);
        foreach (var (peer, link) in links)
        {
            var host = Link.HostOf(peer);
            if (there.Contains(host)) continue;
            var machine = new JsonObject { ["host"] = host, ["name"] = "A computer", ["cores"] = 1, ["system"] = "" };
            foreach (var (k, v) in link["about"] as JsonObject ?? new JsonObject()) machine[k] = v?.DeepClone();
            listed.Add(machine);
        }
        return listed;
    }

    private void Put(JsonObject machine)
    {
        var data = Mine();
        var host = machine["host"].Str();
        data["machines"] = PyJson.Arr([.. Listed(data).Where(m => m["host"].Str() != host).Select(m => (JsonNode?)m.DeepClone()), machine.DeepClone()]);
        Write(data);
    }

    public JsonObject Add(string host, string? name)
    {
        var found = Probe(host, first: true);
        Client();
        var machine = new JsonObject
        {
            ["host"] = host,
            ["name"] = !string.IsNullOrEmpty(name) ? name : found["name"].Truthy() ? found["name"]!.DeepClone() : host,
            ["cores"] = found["cores"]?.DeepClone(),
            ["system"] = found["system"]?.DeepClone(),
        };
        Put(machine);
        return machine;
    }

    /// <summary>What to tell the person, or null when it was not added.</summary>
    public string? Remove(string host)
    {
        var machine = All().FirstOrDefault(m => m["host"].Str() == host);
        if (machine is null) return null;
        var client = Client();
        var name = machine["name"].Truthy() ? machine["name"].Str() ?? PyCompat.Repr(machine["name"]) : host;
        var said = $"Removed {name}.";
        // Our folder there goes too; a computer that cannot be reached is just forgotten.
        var clean = $"rm -rf \"$HOME/.shiftbar/remote/{client}\"; "
            + "ls \"$HOME/.shiftbar/remote\" | grep -Eqv \"^(path|bin)$\" || rm -rf \"$HOME/.shiftbar/remote/path\" \"$HOME/.shiftbar/remote/bin\"; rmdir \"$HOME/.shiftbar/remote\" \"$HOME/.shiftbar\" 2>/dev/null; true";
        bool cleaned;
        if (Link.PeerOf(host) is { } peer)
        {
            new Links(_base).End(peer);
            Drop(host);
            cleaned = Link.Forget(_base, host, clean);
        }
        else
        {
            try
            {
                Script(host, clean, timeout: 60);
                cleaned = true;
            }
            catch (Unreachable) { cleaned = false; }
            Drop(host);
        }
        if (!cleaned) said += $"\n{name} did not answer, so Shiftbar's folder is still there: ~/.shiftbar/remote/{client}";
        return said;
    }

    public void Drop(string host)
    {
        var data = Mine();
        data["machines"] = PyJson.Arr(Listed(data).Where(m => m["host"].Str() != host).Select(m => (JsonNode?)m.DeepClone()).ToList());
        Write(data);
        Unsee(host);
    }

    private void Unsee(string host)
    {
        try { FsUtil.Unlink(Paths.Join(_base, $"seen-{host}.json")); }
        catch (Exception e) when (Errors.IsOs(e)) { } // being read
    }

    /// <summary>Puts a computer that was just connected (link.py) on the list.</summary>
    public JsonObject Connected(JsonObject about)
    {
        Client();
        var machine = new JsonObject
        {
            ["host"] = Link.HostOf(about["id"].Str()!),
            ["name"] = about["name"]?.DeepClone(),
            ["cores"] = about["cores"]?.DeepClone(),
            ["system"] = about["system"]?.DeepClone(),
        };
        Put(machine);
        return machine;
    }

    // What was learned about running each command elsewhere: kept by hash, like the times.

    public string? Trust(string key, string host)
    {
        var entry = ReadObject(Paths.Join(_base, "places.json"))[key].Get(host);
        if (!entry.Truthy() || (entry.Get("state").Str() == "bad" && Sys.Time() - (entry.Get("at").Num() ?? 0) > Distrust)) return null;
        return entry.Get("state").Str();
    }

    public void Learn(string key, string host, string state)
    {
        var file = Paths.Join(_base, "places.json");
        var data = ReadObject(file);
        if (data[key] is not JsonObject places) data[key] = places = new JsonObject();
        places[host] = new JsonObject { ["state"] = state, ["at"] = (long)Sys.Time() };
        foreach (var old in data.Select(p => p.Key).Take(Math.Max(0, data.Count - 600)).ToList()) data.Remove(old);
        FsUtil.AtomicWriteText(file, PyJson.Dumps(data));
    }

    /// <summary>What the computer last said of itself, on the line that Shiftbar keeps open to it; null when that is too long ago.</summary>
    public JsonObject? Seen(string host)
    {
        var facts = ReadObject(Paths.Join(_base, $"seen-{host}.json"));
        return Sys.Time() - (facts["at"].Num() ?? 0) is >= -5 and < Watcher.Stale ? facts : null;
    }

    public void Saw(string host, JsonObject facts)
    {
        var said = (JsonObject)facts.DeepClone();
        said["at"] = Sys.Time();
        try { FsUtil.AtomicWriteText(Paths.Join(_base, $"seen-{host}.json"), PyJson.Dumps(said)); }
        catch (Exception e) when (Errors.IsOs(e)) { } // the checks then go by what they sent there
        if (All().All(m => m["host"].Str() != host)) Unsee(host); // removed while it spoke: nothing of it stays
    }

    /// <summary>Whether it could not be reached within the last minute (now sets it).</summary>
    public bool Down(string host, bool? now = null)
    {
        var file = Paths.Join(_base, $"down-{host}");
        Sys.CheckPath(file);
        if (now is null)
            return File.Exists(file) && Sys.Time() - (File.GetLastWriteTimeUtc(file) - DateTime.UnixEpoch).TotalSeconds < 60;
        if (now.Value)
        {
            if (!File.Exists(file)) File.WriteAllBytes(file, []);
            File.SetLastWriteTimeUtc(file, PyCompat.UtcFromUnix(Sys.Time()));
        }
        else FsUtil.Unlink(file);
        return now.Value;
    }

    // ---- which commands --------------------------------------------------------------------

    private const string Runner = "(?:npm|pnpm|yarn|bun)";
    private const string Part = "units?|integration|ci|all|fast|quick|smoke|types?|lint|format|js|ts|css|py|node|browser|web|api|server|client|app|core|lib|coverage|run|once|strict";

    private const string Checks = @"^(?:(?:"
        + Runner + @" (?:(?:-C|--prefix|--filter|-w|--workspace)[ =]\S+ )*(?:run )?(?:test|tests|lint|typecheck|type-check|check|vitest|jest|eslint)(?::(?:" + Part + @"))*(?: .*)?"
        + @")|(?:(?:npx |pnpm exec |pnpm |yarn |bunx )?(?:vitest|jest|mocha|ava|eslint|biome|stylelint|prettier --check)(?: .*)?"
        + @")|(?:(?:npx |pnpm exec |pnpm |yarn |bunx )?(?:vue-)?tsc(?=.* --noEmit\b(?! false))(?: .*)?" // without it, tsc is a build
        + @")|(?:node (?:--[\w=.-]+ )*--test(?: .*)?"
        + @")|(?:(?:uv run (?:--[\w=.-]+ )*)?(?:python3? -m )?(?:pytest|unittest|mypy|pyright|ruff check|ruff format --check)(?: .*)?"
        + @")|(?:(?:tox|nox)(?: -[es] (?:py|lint|types?|tests?)[\w.,-]*)?"
        + @")|(?:cargo (?:\+\S+ )?(?:test|check|clippy|nextest run|fmt --check)(?: .*)?"
        + @")|(?:go (?:test|vet)(?: .*)?"
        + @")|(?:(?:bundle exec|mix|swift|dotnet)(?: -\S+)* (?:test|rspec)(?: .*)?"
        + @")|(?:ctest(?: .*)?"
        // What follows the name may be one more thing to do (`make test deploy`): only options, and which tests.
        + @")|(?:(?:make|just|rake|\./gradlew|gradle|mvn)(?: -\S+)* (?:test|check|lint)(?: (?:--tests [\w.*]+|-\S+|[A-Z_]+=[\w.,-]+))*"
        + @"))\z";

    [GeneratedRegex(Checks, RegexOptions.CultureInvariant)] private static partial Regex Check();
    [GeneratedRegex(@"[a-z]:[\\/] | \\\\ | (?:^|[\s""'=])(?:/|~) | (?:^|[\s""'=/])\.\.(?:/|\s|$) | \.(?:exe|ps1|cmd|bat)\b | powershell|pwsh|docker|podman|localhost|127\.0\.0\.1 |
    --(?:watch|ui|open|headed|update(?:-snapshots?)?|fix|write)\b | \s-u\b",
        RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HereOnly();
    [GeneratedRegex(@"\$\{?(?:ANY_)?CHECK_JOBS\}?", RegexOptions.CultureInvariant)] private static partial Regex JobsVariable();
    [GeneratedRegex(@"[`$<>|;\n\r\\]|(?<!&)&(?!&)", RegexOptions.CultureInvariant)] private static partial Regex ShellWords();
    [GeneratedRegex(@"^cd [\w./-]+\z", RegexOptions.CultureInvariant)] private static partial Regex ChangeFolder();
    [GeneratedRegex(@"^(?:[A-Za-z_]\w*=[\w.,:-]* +)+", RegexOptions.CultureInvariant)] private static partial Regex Assignments();

    /// <summary>
    /// Whether a command is a test, lint or type check, whose exit code and output are all that matter, naming
    /// nothing that only this computer has. A build stays: what it makes is usually ignored by Git, so it would
    /// not come back.
    /// </summary>
    public static bool Portable(string command)
    {
        if (Turns.Masked(command) != command || Snapshot.LooksSecret(Encoding.UTF8.GetBytes(command))) return false;
        var text = JobsVariable().Replace(command, "4").Replace("2>&1", " ").Trim();
        if (text.Length == 0 || HereOnly().IsMatch(text) || ShellWords().IsMatch(text)) return false;
        var checks = 0;
        foreach (var each in text.Split("&&"))
        {
            var step = each.Trim();
            if (ChangeFolder().IsMatch(step)) continue;
            if (!Check().IsMatch(Assignments().Replace(step, ""))) return false;
            checks++;
        }
        return checks > 0;
    }

    // ---- a check there ---------------------------------------------------------------------

    /// <summary>(install command, what it depends on) when the project's packages are installed here: ignored files do not travel.</summary>
    internal static (string Command, string Key) Setup(Project project)
    {
        string[] folders = project.Rel == "." ? [project.Rel] : [".", project.Rel];
        var steps = new List<string>();
        var print = new MemoryStream();
        foreach (var folder in folders)
            foreach (var (lockFile, made, command) in Setups)
            {
                var file = Paths.Join(project.Root, folder, lockFile);
                if (!File.Exists(file) || !Paths.Exists(Paths.Join(project.Root, folder, made))) continue;
                steps.Add($"(cd {Quoted(folder)} && {command})");
                print.Write(Encoding.UTF8.GetBytes(folder + "\0" + lockFile + "\0"));
                print.Write(FsUtil.ReadBytes(file));
                break;
            }
        return (string.Join(" && ", steps), steps.Count > 0 ? Convert.ToHexString(SHA256.HashData(print.ToArray())).ToLowerInvariant()[..24] : "");
    }

    /// <summary>Passes the check's stderr on as it comes, taking our own marked lines out.</summary>
    internal static void Filter(Stream stream, Action<byte[]>? sink, string nonce, Action<string> heard)
    {
        var mark = Encoding.UTF8.GetBytes(Mark + nonce + " ");
        var held = Array.Empty<byte>();

        void Write(ReadOnlySpan<byte> data)
        {
            if (sink is null || data.Length == 0) return;
            try { sink(data.ToArray()); }
            // nobody reads it any more (`| head`): what follows still says how the check ended
            catch (Exception e) when (Errors.IsOs(e) || e is ObjectDisposedException or ValueError) { sink = null; }
        }

        var chunk = new byte[65536];
        while (true)
        {
            int n;
            try { n = stream.Read(chunk, 0, chunk.Length); }
            catch (Exception e) when (Errors.IsOs(e) || e is ObjectDisposedException) { break; }
            if (n <= 0) break;
            held = [.. held, .. chunk.AsSpan(0, n)];
            while (true)
            {
                var at = held.AsSpan().IndexOf(mark);
                if (at < 0)
                {
                    var keep = 0;
                    for (var k = Math.Min(mark.Length - 1, held.Length); k > 0; k--)
                        if (mark.AsSpan().StartsWith(held.AsSpan(held.Length - k)))
                        {
                            keep = k;
                            break;
                        }
                    Write(held.AsSpan(0, held.Length - keep));
                    held = held[(held.Length - keep)..];
                    break;
                }
                Write(held.AsSpan(0, at));
                var end = Array.IndexOf(held, (byte)'\n', at);
                if (end < 0)
                {
                    held = held[at..];
                    break;
                }
                heard(Encoding.UTF8.GetString(held, at + mark.Length, end - at - mark.Length));
                held = held[(end + 1)..];
            }
        }
        Write(held);
    }

    [GeneratedRegex(@"[^0-9a-f-]", RegexOptions.CultureInvariant)] private static partial Regex NotAnId();
    [GeneratedRegex(@"^[0-9a-f]{40,64}\z", RegexOptions.CultureInvariant)] private static partial Regex CommitName();

    private sealed class Heard
    {
        public bool Started;
        public string? Never, Out;
        public int? Code;
    }

    public static Outcome RunThere(JsonObject machine, Project project, string command, IReadOnlyDictionary<string, string> jobs,
        string runId, string client, double timeout, Action<string?> phase, bool proved = true)
    {
        var host = machine["host"].Str()!;
        var name = machine["name"].Str() ?? host;
        phase("Sending");
        string commit, tree, setup, setupKey;
        try
        {
            (commit, tree) = project.Take();
            (setup, setupKey) = Setup(project);
        }
        catch (LockError) { return new Outcome(null, "another check is still preparing this project"); }
        catch (Exception why) when (why is Stays || Errors.IsOs(why)) { return new Outcome(null, why.Message); }
        runId = NotAnId().Replace(runId, "");
        var where = $".shiftbar/remote/{client}/{project.Key}/git";
        var remote = new Dictionary<string, string>
        {
            ["GIT_SSH_COMMAND"] = string.Join(' ', new[] { PyCompat.ShlexQuote(Ssh() ?? "ssh") }.Concat(SshOptions)),
            ["GIT_SSH_VARIANT"] = "ssh", ["GIT_TERMINAL_PROMPT"] = "0",
        };
        if (Link.PeerOf(host) is not null)
        {
            remote["GIT_SSH_COMMAND"] = string.Join(' ', ReachCommand().Select(PyCompat.ShlexQuote));
            remote["GIT_SSH_VARIANT"] = "simple";
        }
        string[] push = ["push", "-q", "--no-verify", "--no-signed", $"{host}:{where}", $"{commit}:refs/shiftbar/in/{runId}"];
        try
        {
            try { project.Git(push, env: remote, timeout: 300); }
            catch (Stays)
            {
                Script(host, $"mkdir -p \"$HOME/{where}\" && git init -q --bare \"$HOME/{where}\"", timeout: 30);
                project.Git(push, env: remote, timeout: 300);
            }
        }
        catch (Unreachable why) { return new Outcome(null, $"unreachable: {why.Message}"); }
        catch (Stays) { return new Outcome(null, "the project could not be sent"); }
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        (string Key, string Value)[] values =
        [
            ("N", nonce), ("CLIENT", client), ("REPO", project.Key), ("COMMIT", commit), ("TREE", tree), ("RUN", runId), ("REL", project.Rel),
            ("CMD", command), ("SETUP", setup), ("SETUPKEY", setupKey),
            // To the command itself, not exported: macOS's own sh (bash 3.2) aborts once it has exported a dozen.
            ("GIVEN", string.Join(' ', jobs.Select(p => $"{p.Key}={p.Value}"))),
        ];
        var script = "main() {\n" + string.Concat(values.Select(v => $"{v.Key}={Quoted(v.Value)}\n")) + LearnPath + Remote + "\n}\nmain\n";
        var state = new Heard();

        void Said(string line)
        {
            var space = line.IndexOf(' ');
            var word = space < 0 ? line : line[..space];
            var rest = space < 0 ? "" : line[(space + 1)..];
            if (word == "setup") phase("Setting up");
            else if (word == "started")
            {
                lock (state) state.Started = true;
                phase(null);
            }
            else if (word == "never")
                lock (state) state.Never = rest;
            else if (word == "exit")
            {
                var gap = rest.IndexOf(' ');
                if (PyCompat.TryInt(gap < 0 ? rest : rest[..gap], out var code))
                    lock (state) (state.Code, state.Out) = ((int)code, gap < 0 ? "" : rest[(gap + 1)..]);
            }
        }

        var world = Sys.World;
        var output = world.OutBytes();
        var errors = Link.ErrorBytes();
        void Sink(Stream to, byte[] data)
        {
            to.Write(data);
            to.Flush();
        }

        Sys.Out.Flush();
        using var ssh = Start(SshCommand(host, awake: true));
        var readers = new[]
        {
            new Thread(() => Filter(ssh.StandardOutput.BaseStream, d => Sink(output, d), nonce, _ => { })) { IsBackground = true },
            new Thread(() => Filter(ssh.StandardError.BaseStream, d => Sink(errors, d), nonce, Said)) { IsBackground = true },
        };
        foreach (var reader in readers) reader.Start();
        int? stopped = null;
        try
        {
            ssh.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes(script));
            ssh.StandardInput.BaseStream.Flush(); // and left open: when this end goes away, what runs there is stopped
            var begun = Stopwatch.StartNew();
            double? at = null, over = null;
            while (!ssh.HasExited) // in short waits, so Ctrl+C is heard on Windows too
            {
                bool ended, started;
                lock (state) (ended, started) = (state.Code is not null, state.Started);
                var now = begun.Elapsed.TotalSeconds;
                if (ended) // it is over; something it started may still hold the line
                {
                    over ??= now;
                    if (now - over > 4) break;
                }
                else if (started && at is null) at = now;
                if (!ended && ((at is not null && timeout > 0 && now - at > timeout) || (at is null && now > 1200)))
                {
                    stopped = 124;
                    break;
                }
                if (world.Interrupt.IsCancellationRequested)
                {
                    stopped = 130;
                    break;
                }
                ssh.WaitForExit(500);
            }
        }
        catch (Exception e) when (Errors.IsOs(e)) { }
        finally
        {
            if (!ssh.HasExited)
            {
                try
                {
                    ssh.StandardInput.BaseStream.Close();
                    bool ended;
                    lock (state) ended = state.Code is not null;
                    if (!ssh.WaitForExit(ended ? 1000 : 8000)) Kill(ssh);
                }
                catch (Exception e) when (Errors.IsOs(e)) { Kill(ssh); }
            }
            foreach (var reader in readers) reader.Join(TimeSpan.FromSeconds(5));
        }
        bool was;
        int? exit;
        string? never, back;
        lock (state) (was, exit, never, back) = (state.Started, state.Code, state.Never, state.Out);
        if (stopped == 124)
            Sys.PrintErr(was ? $"shiftbar: stopped after {PyCompat.Round(timeout / 60).ToString("F0", CultureInfo.InvariantCulture)} minutes (--timeout)"
                : "shiftbar: it could not be made ready there in 20 minutes");
        if (stopped is not null)
            return was || stopped == 130 ? new Outcome(stopped, Started: true) : new Outcome(null, "it took too long to get ready");
        if (exit is null)
        {
            if (was) return new Outcome(Lost, $"the connection to {name} was lost while the check ran; its result is not known", true);
            return new Outcome(null, string.IsNullOrEmpty(never) ? "unreachable: the connection ended" : never);
        }
        // A failure where this command never passed before settles nothing: it runs here next, on files as they are here.
        if ((exit == 0 || proved) && back != "-" && back is not null && CommitName().IsMatch(back))
        {
            phase("Bringing results back");
            try
            {
                project.Git(["fetch", "-q", "--no-tags", "--no-write-fetch-head", $"{host}:{where}", $"refs/shiftbar/out/{runId}"], env: remote, timeout: 300);
                var (written, kept, refused) = project.BringBack(commit, back);
                if (written.Count > 0)
                {
                    var more = written.Count > 8 ? $" and {written.Count - 8} more" : "";
                    Sys.PrintErr($"shiftbar: the check on {name} changed {string.Join(", ", written.Take(8))}{more}");
                }
                if (refused.Count > 0) Sys.PrintErr($"shiftbar: not taken over from {name}: {string.Join(", ", refused.Take(8))}");
                foreach (var (file, copy) in kept.Take(5))
                    Sys.PrintErr($"shiftbar: {file} changed here meanwhile; the check's copy is beside it as {copy}");
            }
            catch (Exception e) when (e is Stays or ValueError || Errors.IsOs(e))
            {
                Sys.PrintErr("shiftbar: files the check changed there could not be brought back");
            }
        }
        return new Outcome(exit, Started: true);
    }

    // ---- command line ----------------------------------------------------------------------

    /// <summary>Both computers show the same number, and the person says so on both. Shiftbar's settings speak JSON with it.</summary>
    private static int Connect(Machines machines, bool asJson)
    {
        var found = new List<JsonObject>();
        var done = false;

        string? Words(JsonObject said)
        {
            if (said.ContainsKey("looking"))
            {
                var at = said["looking"].Get("at") as JsonArray;
                return "Now do the same on the other computer: in Shiftbar click + and Another computer, or `cswap machines connect`.\n"
                    + $"This one is {said["looking"].Get("name").Str()}" + (at is { Count: > 0 } ? $" ({at[0].Str()})" : "") + ".";
            }
            if (said.ContainsKey("found"))
            {
                found = [.. (said["found"] as JsonArray)!.OfType<JsonObject>().Select(c => (JsonObject)c.DeepClone())];
                return found.Count > 0
                    ? string.Join("\n", found.Select((c, i) => $"  {i + 1}  {c["name"].Str()}  {c["system"].Str()}")) + "\nWhich one? Type its number."
                    : null;
            }
            if (said.ContainsKey("number"))
                return $"\n    {said["number"].Str()}\n\nIf {said["name"].Str()} shows the same number, type it here. If not, type no.";
            if (said.ContainsKey("waiting")) return $"Now say yes on {said["waiting"].Str()}.";
            if (said.ContainsKey("done"))
                return $"Connected with {said["done"].Get("name").Str()}."
                    + (said["done"].Get("git").Truthy() ? "" : " It has no Git: install it there, and checks can run on it.");
            return said["failed"].Str();
        }

        void Tell(JsonObject said)
        {
            if (said["done"] is JsonObject about)
            {
                machines.Connected(about);
                done = true;
            }
            var line = asJson ? PyJson.Dumps(said, ensureAscii: false) : Words(said);
            if (string.IsNullOrEmpty(line)) return;
            Sys.Print(line);
            Sys.Out.Flush();
        }

        string? Command()
        {
            while (Sys.In.ReadLine() is { } read)
            {
                var line = read.Trim();
                var digits = line.Replace(" ", "");
                JsonObject? said = null;
                if (asJson) said = PyJson.ParseObject(line);
                else if (line.ToLowerInvariant() is "no" or "n") said = new JsonObject { ["yes"] = false };
                else if (digits.Length == 6 && PyCompat.IsDigit(digits))
                    said = new JsonObject { ["yes"] = true, ["number"] = $"{digits[..3]} {digits[3..]}" };
                else if (PyCompat.IsDigit(line) && PyCompat.TryInt(line, out var n) && n > 0 && n <= found.Count)
                    said = new JsonObject { ["pick"] = found[(int)n - 1]["id"].Str() };
                else if (line.Length > 0) said = new JsonObject { ["at"] = line };
                if (said is not null) return PyJson.Dumps(said);
            }
            return null;
        }

        try { Link.Pair(machines._base, Tell, Command); }
        catch (ClaudeSwitchError why) { Tell(new JsonObject { ["failed"] = why.Message }); }
        Sys.Out.Flush();
        return done ? 0 : 1; // a thread may still wait for the person's words
    }

    public static int Main(IReadOnlyList<string> argv)
    {
        var parser = new ArgParser("cswap machines", description: "Your other computers, for checks to run on when this one is busy.");
        var subs = parser.AddSubparsers("verb", metavar: "command", required: true);
        subs.Add("list", help: "the computers added, and those in your SSH settings").AddFlag("--json");
        var sub = subs.Add("add", help: "connect to a computer once and use it from now on");
        sub.AddPositional("host", help: "its name in your SSH settings, or user@address");
        sub.AddOption("--name", help: "what to call it");
        subs.Add("remove", help: "stop using a computer and delete Shiftbar's folder there").AddPositional("host");
        subs.Add("why", help: "whether this folder's project can be sent, and what keeps it here").AddPositional("folder", nargs: "?", fallback: ".");
        subs.Add("allow", help: "let one exact file be sent although it looks private (asks first)").AddPositional("file");
        subs.Add("connect", help: "connect a computer that has Shiftbar too: start this on both").AddFlag("--json", help: ArgParser.Suppress);
        subs.Add("watch");
        sub = subs.Add("reach");
        sub.AddFlag("--awake");
        sub.AddPositional("host");
        sub.AddPositional("cmd");
        var args = parser.Parse(argv);
        var machines = new Machines(Turns.Root());
        var host = args.Str("host") ?? "";
        LinkIdentity.SweepLeft(machines._base); // Shiftbar ends `watch` by killing it
        switch (args.Str("verb"))
        {
            case "list":
            {
                var mine = machines.All();
                var known = mine.Select(m => m["host"].Str()).ToHashSet();
                var others = FromSshConfig().Where(h => !known.Contains(h)).ToList();
                if (args.Bool("json"))
                {
                    Sys.Print(PyJson.Dumps(new JsonObject { ["machines"] = PyJson.Arr(mine), ["found"] = PyJson.Strings(others) }, ensureAscii: false));
                    return 0;
                }
                foreach (var m in mine) Sys.Print($"{Text(m["name"])}  ({Text(m["host"])}, {Text(m["cores"])} cores)");
                if (others.Count > 0) Sys.Print("In your SSH settings, not used: " + string.Join(", ", others));
                else if (mine.Count == 0) Sys.Print("None. Add one with: cswap machines add NAME");
                return 0;
            }
            case "add":
            {
                if (!HostName().IsMatch(host)) parser.Error("not a computer's name");
                JsonObject machine;
                try { machine = machines.Add(host, args.Str("name")); }
                catch (Unreachable why)
                {
                    Sys.PrintErr($"Could not add {host}: {why.Message}. It must answer to `ssh {host}` without asking for anything.");
                    return 1;
                }
                Sys.Print($"Added {Text(machine["name"])} ({Text(machine["cores"])} cores).");
                return 0;
            }
            case "remove":
            {
                var said = machines.Remove(host);
                if (string.IsNullOrEmpty(said))
                {
                    Sys.PrintErr($"{host} was not added.");
                    return 1;
                }
                Sys.Print(said);
                return 0;
            }
            case "reach":
            {
                var code = Link.Reach(machines._base, host, args.Str("cmd")!, args.Bool("awake"));
                Sys.Out.Flush();
                Sys.Err.Flush();
                return code; // a thread may still wait for input that never comes; it does not keep the process
            }
            case "connect":
                return Connect(machines, args.Bool("json"));
            case "why":
                try { new Project(args.Str("folder")!, machines._base).Take(); }
                catch (Stays why)
                {
                    Sys.Print($"Stays on this computer: {why.Message}.");
                    return 1;
                }
                Sys.Print("Can be sent.");
                return 0;
            case "allow":
                return Allow(machines, args.Str("file")!);
            default:
                return Watch(machines);
        }
    }

    private static string Text(JsonNode? node) => node.Str() ?? (node is null ? "None" : PyCompat.Repr(node));

    private static int Allow(Machines machines, string given)
    {
        if (!(Sys.StdinTty && Sys.StdoutTty))
        {
            Sys.PrintErr("Only a person at a terminal can allow a file.");
            return 1;
        }
        var file = Paths.RealPath(given);
        var done = Sys.World.Processes.Run(new ProcessSpec("git", "hash-object", "--", file) { Cwd = Paths.Parent(file) });
        var oid = done.Stdout.Trim();
        if (oid.Length > 0)
        {
            var answer = Sys.Input($"Send {Paths.Name(file)}, exactly as it is now, to your other computers? Type yes: ");
            if (answer is null)
            {
                Sys.PrintErr("EOFError: EOF when reading a line");
                return 1;
            }
            if (answer.Trim().ToLowerInvariant() == "yes")
            {
                FsUtil.MakeDirs(machines._base);
                var allowed = Paths.Join(machines._base, "allowed.txt");
                Sys.CheckPath(allowed);
                File.AppendAllText(allowed, oid + (Sys.IsWindows ? "\r\n" : "\n"), new UTF8Encoding(false));
                Sys.Print("Allowed until the file changes.");
                return 0;
            }
        }
        Sys.Print("Nothing changed.");
        return 1;
    }

    /// <summary>`machines watch`: Shiftbar reads one report per line.</summary>
    private static int Watch(Machines machines)
    {
        var hooks = MachinesHooks.Now;
        var watcher = new Watcher(machines);
        Service? service = null;
        Thread? serving = null;
        try
        {
            if (machines.All().Any(m => Link.PeerOf(m["host"].Str()!) is not null))
            {
                service = new Service(new Links(machines._base), peer => machines.Drop(Link.HostOf(peer)));
                serving = service.Start();
            }
            try
            {
                var gone = Link.ReaderGone();
                watcher.Report();
                for (var i = 0; i < 16; i++) // the first answers, before anything is said of them
                {
                    if (watcher.Answered == watcher.Count) break;
                    Sys.Sleep(hooks.FirstWait);
                }
                while (true)
                {
                    var line = PyJson.Dumps(watcher.Report(), ensureAscii: false);
                    if (gone(line + "\n")) return 0;
                    Sys.Sleep(hooks.ReportEvery);
                }
            }
            catch (Exception e) when (e is KeyboardInterrupt || Errors.IsOs(e)) { return 0; } // nobody reads it any more
        }
        finally
        {
            watcher.Close();
            service?.Stop();
            serving?.Join(TimeSpan.FromSeconds(5)); // it deletes this computer's key from the key store on the way out
        }
    }
}

/// <summary>How busy the added computers are: one connection to each, kept open, on which it tells every ten seconds.</summary>
internal sealed class Watcher(Machines machines)
{
    private const int Every = 10;
    public const int Stale = 35;
    private readonly object _gate = new();
    private readonly Dictionary<string, Process?> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (double At, JsonObject Facts)> _told = new(StringComparer.Ordinal);

    public int Count { get { lock (_gate) return _open.Count; } }
    public int Answered { get { lock (_gate) return _told.Count; } }
    public Process? Connection(string host) { lock (_gate) return _open.GetValueOrDefault(host); }

    private bool Listening(string host) { lock (_gate) return _open.ContainsKey(host); }

    private void Listen(string host)
    {
        var script = $"main() {{\nwhile :; do\n{Machines.LoadScript}\necho told || exit\nsleep {Every}\ndone\n}}\nmain\n";
        var pause = 5;
        while (Listening(host))
        {
            try
            {
                var command = Machines.SshCommand(host);
                var info = new ProcessStartInfo(command[0])
                {
                    UseShellExecute = false, WorkingDirectory = Sys.Cwd, RedirectStandardInput = true, RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var argument in command.Skip(1)) info.ArgumentList.Add(argument);
                info.Environment.Clear();
                foreach (var (k, v) in Sys.World.Env) info.Environment[k] = v;
                var ssh = Sys.World.Processes.Start(info);
                lock (_gate)
                {
                    if (!_open.ContainsKey(host))
                    {
                        Kill(ssh);
                        return;
                    }
                    _open[host] = ssh;
                }
                _ = ssh.StandardError.BaseStream.CopyToAsync(Stream.Null);
                ssh.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes(script));
                ssh.StandardInput.BaseStream.Close();
                var lines = new List<string>();
                var reader = new StreamReader(ssh.StandardOutput.BaseStream, new UTF8Encoding(false));
                while (reader.ReadLine() is { } raw)
                {
                    var line = raw.Trim();
                    if (line != "told")
                    {
                        lines.Add(line);
                        continue;
                    }
                    var facts = Machines.FactsOf(string.Join("\n", lines));
                    (lines, pause) = ([], 5);
                    if (!facts.ContainsKey("cores")) continue;
                    lock (_gate) _told[host] = (Sys.Time(), facts);
                    machines.Saw(host, facts);
                }
                ssh.WaitForExit(10000);
            }
            catch (Exception e) when (Errors.IsOs(e) || e is ValueError or ObjectDisposedException or InvalidOperationException) { }
            for (var i = 0; i < pause; i++)
                if (Listening(host)) Thread.Sleep(1000);
            pause = Math.Min(60, pause * 2);
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Close(params string[] hosts)
    {
        lock (_gate)
            foreach (var host in hosts.Length > 0 ? hosts : [.. _open.Keys])
            {
                if (_open.Remove(host, out var ssh) && ssh is not null) Kill(ssh);
                _told.Remove(host);
            }
    }

    /// <summary>As the agents column reads it (docs/runs.md). A computer added or removed meanwhile is noticed here.</summary>
    public JsonObject Report()
    {
        var mine = machines.All();
        var hosts = mine.Select(m => m["host"].Str()!).ToHashSet(StringComparer.Ordinal);
        string[] gone;
        lock (_gate) gone = [.. _open.Keys.Where(h => !hosts.Contains(h))];
        if (gone.Length > 0) Close(gone);
        var rows = new List<JsonNode?>();
        foreach (var m in mine)
        {
            var host = m["host"].Str()!;
            (double At, JsonObject Facts) told;
            lock (_gate)
            {
                if (!_open.ContainsKey(host))
                {
                    _open[host] = null;
                    new Thread(() => Listen(host)) { IsBackground = true }.Start();
                }
                told = _told.TryGetValue(host, out var t) ? t : (0, new JsonObject());
            }
            var up = Sys.Time() - told.At < Stale;
            var row = new JsonObject { ["id"] = host, ["name"] = m["name"]?.DeepClone(), ["up"] = up, ["cores"] = m["cores"]?.DeepClone() ?? 0 };
            if (up)
            {
                foreach (var key in new[] { "cores", "ramUsed", "ramTotal", "diskFree", "diskTotal" })
                    if (told.Facts.ContainsKey(key)) row[key] = told.Facts[key]?.DeepClone();
                if (told.Facts["load"].Num() is { } load && told.Facts["cores"].Num() is { } cores)
                    row["cpu"] = (long)Math.Min(100, PyCompat.Round(100 * load / cores));
            }
            rows.Add(row);
        }
        return new JsonObject { ["machines"] = PyJson.Arr(rows), ["runs"] = new JsonArray() };
    }
}
