using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Shiftbar;

public sealed record EngineResult(int ExitCode, string Stdout, string Stderr);

public sealed class EngineException(string message) : Exception(message);

/// Another of the person's computers, by its name in their SSH settings.
public sealed record Computer(string Host, string Name, int Cores);

/// Thin process wrapper over the bundled cswap engine. All OAuth, quota,
/// locking and switching logic stays in the engine; this class only
/// starts it, enforces one call at a time, and parses its --json output.
public sealed partial class Engine(string exe)
{
    public string Exe { get; } = exe;
    readonly SemaphoreSlim _gate = new(1, 1);

    public static Engine Locate()
    {
        var env = DockSettings.Env("ENGINE");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return new Engine(env);
        var bundled = Path.Combine(AppContext.BaseDirectory, "engine", OperatingSystem.IsWindows() ? "cswap.exe" : "cswap");
        if (File.Exists(bundled)) return new Engine(bundled);
        if (!OperatingSystem.IsWindows())
        {
            var appEngine = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "cswap"), // beside the Mac app itself
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "MacOS", "cswap")),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "engine", "cswap")),
            }.FirstOrDefault(File.Exists);
            if (appEngine != null) return new Engine(appEngine);
        }
        // No PATH fallback: another cswap there may not seal with DPAPI.
        throw new EngineException(
            "Engine not found. Expected engine\\cswap.exe next to shiftbar.exe; " +
            "reinstall Shiftbar (developers: set SHIFTBAR_ENGINE).");
    }

    /// Up to v0.9 the engine was a Python program with 200 MB beside it, which an update by unzipping leaves behind. A session that
    /// still runs on it holds files there open: then the folder cannot be renamed, and stays until a later start.
    internal static void RemoveOldRuntime(string engineDir)
    {
        var old = Path.Combine(engineDir, "_internal");
        var gone = old + ".gone";
        try
        {
            if (Directory.Exists(old) && !Directory.Exists(gone)) Directory.Move(old, gone);
            if (Directory.Exists(gone)) Directory.Delete(gone, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static string? FindOnPath(string file) =>
        On(Environment.GetEnvironmentVariable("PATH"), file) ?? On(LaterPath(), file);

    static string? On(string? path, string file) =>
        (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d.Trim('"'), file))
            .FirstOrDefault(File.Exists);

    static (long At, string? Path) _later;

    /// The PATH a program started now would get: an installer may have added its folder since Shiftbar started.
    static string? LaterPath()
    {
        if (!OperatingSystem.IsWindows() || DockSettings.Env("DATA") is { Length: > 0 }) return null; // an isolated instance sees only what it was given
        var (at, path) = _later;
        if (at != 0 && Environment.TickCount64 - at < 15_000) return path;
        path = FreshEnvironment()?.GetValueOrDefault("PATH");
        _later = (Environment.TickCount64, path);
        return path;
    }

    /// On PATH, else where Windows puts it (a tray started with a cut-down PATH still finds it).
    internal static string? FindProgram(string file, params string[] knownDirs) =>
        FindOnPath(file) ?? knownDirs.Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists);

    /// Where Windows keeps app-execution aliases such as wt.exe.
    static string WindowsApps => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");

    /// Absolute, so cmd is never resolved through the current directory or PATH.
    internal static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    /// `unset`: variables the child must not inherit; `workDir`: instead of the user's profile folder.
    public async Task<EngineResult> RunAsync(IEnumerable<string> args, TimeSpan? timeout = null, string? input = null, CancellationToken ct = default,
        IEnumerable<string>? unset = null, string? workDir = null, bool gated = true)
    {
        // The count of old usage takes minutes and is only begun again: nothing waits for it.
        using var underway = args.FirstOrDefault() == "stats-sync" ? null : Underway.Begin();
        if (gated) await _gate.WaitAsync(ct);
        try
        {
            var psi = new ProcessStartInfo(Exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in PrefixArgs) psi.ArgumentList.Add(a);
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["NO_COLOR"] = "1";
            // Engine resolves `claude` via PATH; never from the working directory.
            psi.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
            foreach (var k in unset ?? []) psi.Environment.Remove(k);
            psi.WorkingDirectory = workDir ?? StoreSecurity.UserProfile;

            using var p = await Task.Run(() => Process.Start(psi), ct) ?? throw new EngineException("failed to start engine");
            if (input != null) await p.StandardInput.WriteAsync(input);
            p.StandardInput.Close(); // never block on an interactive prompt
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            using var cts = OperatingSystem.IsWindows() ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
            cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(120));
            // Ctrl-C, not a kill: the engine first stores a login it is renewing, or finishes a switch it has begun, even
            // when this program ends right after.
            using var stop = OperatingSystem.IsWindows() ? default : ct.Register(() =>
            {
                try { if (!p.HasExited) Interrupt(p.Id, 2); } catch (InvalidOperationException) { }
                cts.CancelAfter(TimeSpan.FromSeconds(30));
            });
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                // Only our own engine child is killed, never a Claude Code process.
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new EngineException("engine timed out");
            }
            return new EngineResult(p.ExitCode, await stdout, Redact(await stderr));
        }
        finally { if (gated) _gate.Release(); }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill")] static extern int Interrupt(int pid, int signal);

    async Task<T> RunJsonAsync<T>(string[] args, bool gated = true)
    {
        var r = await RunAsync(args, gated: gated);
        var err = Json.TryError(r.Stdout);
        if (err != null) throw new EngineException(Redact(err.Message ?? err.Type ?? "engine error"));
        if (r.ExitCode != 0 || string.IsNullOrWhiteSpace(r.Stdout))
            throw new EngineException(LastLine(r.Stderr) ?? $"engine exited {r.ExitCode}");
        return Json.Parse<T>(r.Stdout);
    }

    /// `refresh`: someone is looking, so re-read readings older than the
    /// engine's 3-minute floor instead of waiting out the idle back-off.
    public async Task<Snapshot> ListAsync(bool refresh = false, string provider = "claude")
    {
        var s = await RunJsonAsync<Snapshot>(Args(provider, refresh ? ["list", "--json", "--refresh"] : ["list", "--json"]));
        return provider == "claude" ? s : s with { Accounts = s.Accounts.Select(a => a with { Provider = provider }).ToList() };
    }

    public Task<SwitchResult> SwitchAsync(int number, string provider = "claude") =>
        RunJsonAsync<SwitchResult>(Args(provider, ["switch", number.ToString(), "--json"]));

    /// `cswap codex …` routes to the Codex engine; Claude is the bare CLI.
    internal static string[] Args(string provider, params string[] args) =>
        provider == "claude" ? args : [provider, .. args];

    /// `switch --strategy best`: the engine moves only to an account with provably more headroom, else stays (a no-op result).
    public Task<SwitchResult> SwitchBestAsync() => RunJsonAsync<SwitchResult>(["switch", "--strategy", "best", "--json"]);

    /// The two calls a usage-limit error makes, not queued behind the gate (an `auto --once` can hold it for ~30 s). Safe:
    /// the engine serializes what it mutates itself, as it must for several terminals (the store's FileLock, Claude Code's
    /// credential lock; `import-usage` under the usage store's), so only the call order is ours.
    /// Not `--exclusive` where the engine follows logins (Windows, Linux): an account a `cswap run` window holds is still switched to
    /// (the engine warns; it refuses only when that profile's login is ahead). On macOS nothing keeps the two logins in step (the
    /// profile's lives in a keychain entry only claude writes), so `--exclusive` stays: the engine refuses a held account.
    /// `--auto`: not the owner's choice, so it drops (never sets) the engine's hold on a hand-picked account.
    public Task<SwitchResult> SwitchNowAsync(int number) => RunJsonAsync<SwitchResult>(SwitchNowArgs(number, OperatingSystem.IsMacOS()), gated: false);

    internal static string[] SwitchNowArgs(int number, bool macOS) => macOS ? ["switch", number.ToString(), "--json", "--auto", "--exclusive"] : ["switch", number.ToString(), "--json", "--auto"];

    public async Task ImportUsageAsync(string document)
    {
        var r = await RunAsync(["import-usage", "-"], TimeSpan.FromSeconds(30), document, gated: false);
        if (r.ExitCode != 0) throw new EngineException(LastLine(r.Stderr) ?? $"engine exited {r.ExitCode}");
    }

    DateTime _statsSyncAt = DateTime.MinValue;
    internal Task? StatsSync { get; private set; }

    /// Counts the `cswap run` profiles' Claude Code usage in the default login's /stats (`stats-sync`): on the first call, then
    /// every 30 minutes, one at a time, never awaited. Ungated: a first backfill reads every profile's transcripts, minutes the
    /// list and switch calls must not wait behind; the engine takes its own lock and writes only the stats cache and its ledger.
    public void StatsSyncTick(Action<Exception> log)
    {
        if (StatsSync is { IsCompleted: false } || DateTime.UtcNow - _statsSyncAt < TimeSpan.FromMinutes(30)) return;
        _statsSyncAt = DateTime.UtcNow;
        StatsSync = StatsSyncAsync(log);
    }

    async Task StatsSyncAsync(Action<Exception> log)
    {
        try
        {
            var r = await RunAsync(["stats-sync", "--json"], TimeSpan.FromMinutes(30), gated: false);
            if (r.ExitCode != 0) throw new EngineException(LastLine(Redact(r.Stdout)) ?? LastLine(r.Stderr) ?? $"stats-sync exited {r.ExitCode}");
        }
        catch (Exception e) { log(e); }
    }

    /// One auto-switch tick. The engine owns cooldown, hysteresis, the hand-picked account's hold,
    /// quarantine and the disabled/API-key exclusions; exit 0=switched 2=no-op 3=blocked.
    public async Task<(int Code, List<AutoEvent> Events)> AutoOnceAsync(double threshold, CancellationToken ct = default)
    {
        // Pocket the random switch buffer (up to its 300 s ceiling) on top of the usual fetch time.
        var r = await RunAsync(AutoOnceArgs(threshold), TimeSpan.FromSeconds(360), ct: ct);
        return (r.ExitCode, ParseEvents(r.Stdout));
    }

    /// `threshold`: the tray's automatic line. `best` whatever the saved strategy: consume-first moves while the login still
    /// has room, onto accounts whose sooner weekly reset says nothing of their room, and the line moves it straight back.
    internal static string[] AutoOnceArgs(double threshold) =>
        ["auto", "--once", "--json", "--strategy", "best", "--threshold", threshold.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)];

    /// One auto-switch check of a Codex / Grok / Antigravity login (`cswap <provider> auto`): the same rule and event lines as
    /// Claude's, from that engine's own reading. `hysteresis` null: the engine's setting.
    public async Task<List<AutoEvent>> ProviderAutoAsync(string provider, double threshold, double? hysteresis = null) =>
        ParseEvents((await RunAsync(ProviderAutoArgs(provider, threshold, hysteresis))).Stdout);

    internal static string[] ProviderAutoArgs(string provider, double threshold, double? hysteresis)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string[] args = [provider, "auto", "--json", "--threshold", threshold.ToString("0.#", inv)];
        return hysteresis is { } h ? [.. args, "--hysteresis", h.ToString("0.#", inv)] : args;
    }

    /// `cswap <provider> stops`: that CLI's sessions stopped at a usage limit, read from its own records.
    /// `since`: older stops come without the liveness check (they are only offered, never acted on by themselves).
    public Task<ProviderStops> ProviderStopsAsync(string provider, DateTimeOffset since) =>
        RunJsonAsync<ProviderStops>([provider, "stops", "--json", "--since", since.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)]);

    /// `cswap handoff`: notes from the interrupted `source` session in `folder` (`transcript`: that very session, else the
    /// folder's newest), written locally for another CLI to start from.
    public Task<Handoff> HandoffAsync(string source, string folder, string? transcript = null) =>
        RunJsonAsync<Handoff>(transcript == null ? ["handoff", "--from", source, "--dir", folder, "--json"]
            : ["handoff", "--from", source, "--dir", folder, "--transcript", transcript, "--json"]);

    /// `cswap transplant`: the interrupted `source` session rewritten as a session of `target` that it resumes with its own
    /// resume command (`Args`), else (Antigravity, or any failure) the hand-off notes at `Path`. `account`: the Claude account
    /// `cswap run` will start on, whose config dir the session must be in. An engine that cannot transplant: the notes.
    public async Task<Transplant> CarryAsync(string source, string target, string folder, string? transcript, int? account)
    {
        string[] args = ["transplant", "--from", source, "--to", target, "--dir", folder, "--json",
            .. transcript == null ? Array.Empty<string>() : ["--transcript", transcript],
            .. account is { } n ? ["--account", n.ToString(System.Globalization.CultureInfo.InvariantCulture)] : Array.Empty<string>()];
        try { return await RunJsonAsync<Transplant>(args); }
        catch (EngineException)
        {
            var notes = await HandoffAsync(source, folder, transcript);
            return new Transplant("notes", notes.Path, source, target);
        }
    }

    internal static List<AutoEvent> ParseEvents(string stdout)
    {
        var events = new List<AutoEvent>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try { events.Add(Json.Parse<AutoEvent>(line)); }
            catch (System.Text.Json.JsonException) { }
        }
        return events;
    }

    public Task<string> CommandAsync(params string[] args) => CommandWithInputAsync(null, args);

    /// `cswap codex seamless on|off|status`: whether open Codex sessions take a switch at their next turn (Codex asks the
    /// engine for the active login), and why turning it on was refused (`own-provider:<id>`: the user's own model provider).
    public async Task<(bool On, string? Reason)> CodexLiveSwapAsync(string action)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(await CommandAsync("codex", "seamless", action, "--json"));
        var r = doc.RootElement;
        return (r.TryGetProperty("seamless", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.True,
            r.TryGetProperty("reason", out var why) && why.ValueKind == System.Text.Json.JsonValueKind.String ? why.GetString() : null);
    }

    /// `cswap check --setup on|off`: tells every installed CLI, in its own instructions file, to run heavy commands in turn, or
    /// takes that part out again. The files changed.
    public async Task<(IReadOnlyList<string> Changed, IReadOnlyList<string> Left)> TakeTurnsAsync(bool on)
    {
        var r = await RunAsync(["check", "--setup", on ? "on" : "off"]);
        if (r.ExitCode != 0) throw new EngineException(LastLine(r.Stderr) ?? $"engine exited {r.ExitCode}");
        static string[] Lines(string s) => s.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        const string kept = "shiftbar: left alone: ";
        return (Lines(r.Stdout), [.. Lines(Redact(r.Stderr)).Where(l => l.StartsWith(kept, StringComparison.Ordinal)).Select(l => l[kept.Length..])]);
    }

    /// The person's other computers (`cswap machines`): those checks may go to, and those only named in the SSH settings.
    public async Task<(IReadOnlyList<Computer> Mine, IReadOnlyList<string> Found)> ComputersAsync()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(Said(await RunAsync(["machines", "list", "--json"], gated: false)));
        var r = doc.RootElement;
        return ([.. r.GetProperty("machines").EnumerateArray().Select(m => new Computer(m.GetProperty("host").GetString()!, m.GetProperty("name").GetString()!, m.GetProperty("cores").GetInt32()))],
            [.. r.GetProperty("found").EnumerateArray().Select(h => h.GetString()!)]);
    }

    /// `cswap machines connect`: finds the person's other computer, which does the same. `heard` gets each thing it says, on any
    /// thread; a last `failed` when it ends without a word. Tell it with `Tell`; `Dispose` gives up.
    public ConnectingComputer ConnectComputer(Action<System.Text.Json.JsonElement> heard) => new(Exe, [.. PrefixArgs, "machines", "connect", "--json"], heard);

    /// Connects to it once, which is when it is first contacted; its refusal is the exception's message.
    public async Task AddComputerAsync(string host) => Said(await RunAsync(["machines", "add", "--", host], TimeSpan.FromSeconds(60), gated: false));

    /// Shiftbar's folder there is deleted too; what to tell when that was not possible.
    public async Task<string?> RemoveComputerAsync(string host) => Said(await RunAsync(["machines", "remove", "--", host], TimeSpan.FromSeconds(90), gated: false)).Split('\n', StringSplitOptions.TrimEntries).ElementAtOrDefault(1) is { Length: > 0 } left ? left : null;

    static string Said(EngineResult r) => r.ExitCode == 0 ? Redact(r.Stdout) : throw new EngineException(LastLine(r.Stderr) ?? $"engine exited {r.ExitCode}");

    public async Task<string> CommandWithInputAsync(string? input, params string[] args)
    {
        var r = await RunAsync(args, input: input);
        if (r.ExitCode != 0) throw new EngineException(LastLine(r.Stderr) ?? LastLine(Redact(r.Stdout)) ?? $"engine exited {r.ExitCode}");
        return Redact(r.Stdout);
    }

    public async Task<Dictionary<string, string?>> ConfigAsync()
    {
        var r = await RunAsync(["config", "--json"]);
        using var doc = System.Text.Json.JsonDocument.Parse(r.Stdout);
        return doc.RootElement.GetProperty("settings").EnumerateArray().ToDictionary(
            s => s.GetProperty("key").GetString()!,
            s => s.GetProperty("value") is var v && v.ValueKind == System.Text.Json.JsonValueKind.Null ? null : v.ToString());
    }

    /// Opens a visible console running the engine with `args` (e.g. `run 2`).
    /// Windows Terminal when installed, plain conhost otherwise; inside it PowerShell 7, else Windows PowerShell, else cmd.
    public void LaunchConsole(string title, string? workDir, params string[] args) => LaunchConsoleWith(Exe, title, workDir, args);

    /// Same console, running `exe` instead of the engine.
    public static void LaunchConsoleWith(string Exe, string title, string? workDir, params string[] args) => LaunchConsoleWith(Exe, title, workDir, args, null);

    public static void LaunchConsoleWith(string Exe, string title, string? workDir, string[] args, IReadOnlyDictionary<string, string>? env)
    {
        if (!OperatingSystem.IsWindows())
        {
            LaunchPosixConsole(Exe, title, workDir, args, env);
            return;
        }
        var wt = FindProgram("wt.exe", WindowsApps);
        var shell = Shell;
        var psi = wt != null
            ? new ProcessStartInfo(wt) { UseShellExecute = false }
            : new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = false };
        var shellArgs = ShellArgs(shell, wt == null ? title : null, Exe, args);
        if (wt != null)
        {
            // One argv item per token: wt re-joins them for the shell, quoting only what needs it (which is why
            // no token ever holds a `"`). wt may hand the tab to an already-running Terminal process, which
            // ignores our WorkingDirectory: pass it explicitly.
            foreach (var a in new[] { "-w", "new", "-d", workDir ?? StoreSecurity.UserProfile, "--title", title, "--suppressApplicationTitle", shell }.Concat(shellArgs))
                psi.ArgumentList.Add(a.Replace(";", "\\;")); // wt splits subcommands on a bare ';'
        }
        else if (shell == Cmd) psi.Arguments = $"{shellArgs[0]} \"{shellArgs[1]}\""; // cmd's own quoting: `/k "title … && …"`
        else foreach (var a in shellArgs) psi.ArgumentList.Add(a);
        psi.WorkingDirectory = workDir ?? StoreSecurity.UserProfile;
        // A new terminal is a top-level session, even when Shiftbar itself was started from inside one.
        TopLevel(psi.Environment, FreshEnvironment);
        psi.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
        Process.Start(psi)?.Dispose();
    }

    /// What a running Claude Code session hands its own children: its id, messaging socket and token,
    /// "child session" and the like. A session that inherits them runs as that session's child (and,
    /// among other things, saves no transcript). Configuration the owner set (CLAUDE_CODE_GIT_BASH_PATH,
    /// CLAUDE_CODE_USE_BEDROCK, …) is not a marker and stays.
    internal static IEnumerable<string> SessionMarkers(IEnumerable<string> names) =>
        names.Where(n => SessionMarker().IsMatch(n));

    /// A terminal's environment. Started from inside a Claude Code session, Shiftbar carries what that
    /// session set up for its own tools (NO_COLOR and AI_AGENT, so no colors; no git prompts or editor;
    /// its own prompt and encodings, …): then a terminal gets the environment Windows gives any new
    /// program of the signed-in user instead, as if opened from the Start menu. Either way, no session
    /// markers.
    internal static void TopLevel(IDictionary<string, string?> env, Func<IReadOnlyDictionary<string, string>?> fresh)
    {
        // AI_AGENT too: a process started by one that already dropped the markers (a restarted tray) still carries the
        // session's NO_COLOR, and every terminal it opened drew without colors.
        if ((env.Keys.Any(k => k.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase))
                || env.Any(v => v.Key.Equals("AI_AGENT", StringComparison.OrdinalIgnoreCase) && v.Value?.StartsWith("claude-code", StringComparison.OrdinalIgnoreCase) == true))
            && fresh() is { } clean)
        {
            // Shiftbar's own (an isolated instance's SHIFTBAR_DATA) carry over: its terminals talk to it.
            var own = env.Where(v => DockSettings.EnvPrefixes.Any(p => v.Key.StartsWith(p, StringComparison.OrdinalIgnoreCase))).ToList();
            env.Clear();
            foreach (var (k, v) in clean.Concat(own.Select(o => KeyValuePair.Create(o.Key, o.Value ?? "")))) env[k] = v;
        }
        foreach (var k in SessionMarkers(env.Keys.ToList())) env.Remove(k);
    }

    /// Machine, user and volatile variables, as Windows builds them for a new process of this user.
    internal static IReadOnlyDictionary<string, string>? FreshEnvironment()
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0008 /* TOKEN_QUERY */, out var token)) return null;
        try
        {
            if (!CreateEnvironmentBlock(out var block, token, false)) return null;
            try
            {
                var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var p = block; Marshal.PtrToStringUni(p) is { Length: > 0 } entry; p += (entry.Length + 1) * 2)
                    if (entry.IndexOf('=', 1) is var eq and > 0) env[entry[..eq]] = entry[(eq + 1)..]; // skips "=C:=C:\" entries
                return env;
            }
            finally { DestroyEnvironmentBlock(block); }
        }
        finally { CloseHandle(token); }
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [System.Runtime.InteropServices.DllImport("userenv.dll", SetLastError = true)]
    static extern bool CreateEnvironmentBlock(out IntPtr block, IntPtr token, bool inherit);

    [System.Runtime.InteropServices.DllImport("userenv.dll", SetLastError = true)]
    static extern bool DestroyEnvironmentBlock(IntPtr block);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [GeneratedRegex(@"^(CLAUDECODE|CLAUDE_PID|CLAUDE_CODE_(CHILD_SESSION|SESSION_(ID|ATTENDED|KIND|ACCESS_TOKEN|ORIGIN|NAME)|BRIDGE_SESSION_ID|MESSAGING_(SOCKET|TOKEN)|ENTRYPOINT|EXECPATH|SSE_PORT))$", RegexOptions.IgnoreCase)]
    private static partial Regex SessionMarker();

    internal static string QuoteArg(string a) =>
        a.Length > 0 && a.IndexOfAny([' ', '\t', '"', '&', '|', '<', '>', '^']) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\"";

    /// The shell a console runs: PowerShell 7 where installed, else Windows PowerShell (always there), else cmd.
    internal static string Shell =>
        FindProgram("pwsh.exe", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7"), WindowsApps) ?? (File.Exists(WindowsPowerShell) ? WindowsPowerShell : Cmd);

    static string WindowsPowerShell => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// The shell's arguments that run `exe args` and keep the window open afterwards (`-NoExit`, `/k`); `title`
    /// is set by the shell only where given (conhost: Windows Terminal titles the tab itself). PowerShell gets one
    /// `-Command` script, every argument single-quoted (`%`, `^` and `&` mean nothing there); cmd gets CRT quoting.
    internal static string[] ShellArgs(string shell, string? title, string exe, IEnumerable<string> args)
    {
        if (shell == Cmd)
        {
            if (title == null) return ["/k", exe, .. args];
            var safeTitle = new string(title.Where(c => "\"&|<>^%".IndexOf(c) < 0).ToArray());
            return ["/k", $"title {safeTitle} && {string.Join(' ', new[] { exe }.Concat(args).Select(QuoteArg))}"];
        }
        var script = "& " + string.Join(' ', new[] { exe }.Concat(args).Select(PsQuote));
        if (title != null) script = $"$Host.UI.RawUI.WindowTitle = {PsQuote(title)}; " + script;
        return ["-NoLogo", "-NoExit", "-Command", script];
    }

    /// A PowerShell literal: single-quoted, so only `'` is special. A `"` is spliced in as `[char]34` instead, so the
    /// script never holds one (Windows Terminal re-quotes argv with `"` and cannot carry it).
    /// PowerShell ends such a literal at a curly single quote too.
    internal static string PsQuote(string a) =>
        a.Contains('"') ? "(" + string.Join("+[char]34+", a.Split('"').Select(PsQuote)) + ")" : "'" + QuotesRx().Replace(a, "$0$0") + "'";

    [GeneratedRegex("['\u2018\u2019\u201A\u201B]")]
    private static partial Regex QuotesRx();

    static string? LastLine(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    // Defense in depth: the engine never prints tokens, but anything we surface
    // (balloons, dialogs, the dock log) goes through this first.
    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_\-]{6,}"
        + @"|(?i:bearer)\s+[A-Za-z0-9._\-]{12,}"
        + @"|(?i:""(access|refresh|id)_?token""\s*:\s*""[^""]*"")"
        + @"|(?i:(access|refresh|id)_?token[""']?\s*[=:]\s*(?:""[^""]*""|'[^']*'|[^\s""',;]+))"
        + @"|(?i:(api_?key|secret|password)\w*[""']?\s*[=:]\s*(?:""[^""]*""|'[^']*'|[^\s""',;]+))"
        + @"|\b(sk|xai)-[A-Za-z0-9_\-]{16,}"
        + @"|eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]*"
        + @"|gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{20,}"
        + @"|\b(?:AKIA|ASIA)[0-9A-Z]{16}\b"
        + @"|xox[abprs]-[A-Za-z0-9-]{10,}"
        + @"|AIza[0-9A-Za-z_\-]{30,}"
        + @"|\b[rs]k_(?:live|test)_[A-Za-z0-9]{16,}"
        + @"|-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)")]
    private static partial Regex SecretPattern();

    public static string Redact(string s) => SecretPattern().Replace(s, "[redacted]");

    /// Frozen Python applications dispatch the existing CLI through an argv prefix, never a shell string.
    internal static string[] PrefixArgs => Json.Read<string[]>(DockSettings.Env("ENGINE_ARGS") ?? "[]") ?? [];

    internal static string PosixQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    static void LaunchPosixConsole(string exe, string title, string? cwd, string[] args, IReadOnlyDictionary<string, string>? env)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Visible terminals require macOS or Windows");
        var dir = Path.Combine(DockSettings.Dir, "terminal-launches");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".command");
        var scriptText = new StringBuilder("#!/bin/zsh\n");
        scriptText.Append("cd -- ").Append(PosixQuote(cwd ?? StoreSecurity.UserProfile)).Append(" || exit\n");
        if (Environment.GetEnvironmentVariable("PATH") is { } path) scriptText.Append("export PATH=").Append(PosixQuote(path)).Append('\n');
        foreach (var key in new[] { "DATA", "ENGINE", "ENGINE_ARGS", "PYTHON", "PYTHON_ARGS", "APP_EXECUTABLE" })
            if (DockSettings.Env(key) is { } value) // a pre-rename PATCH_GOBLINS_/HANDOFF_ value carries over under the new name
                scriptText.Append("export SHIFTBAR_").Append(key).Append('=').Append(PosixQuote(value)).Append('\n');
        foreach (var name in SessionMarkers(Environment.GetEnvironmentVariables().Keys.OfType<string>()))
            scriptText.Append("unset ").Append(name).Append('\n');
        foreach (var (key, value) in env ?? new Dictionary<string, string>())
        {
            if (!Regex.IsMatch(key, "^[A-Za-z_][A-Za-z0-9_]*$")) throw new ArgumentException("Invalid terminal environment name");
            scriptText.Append("export ").Append(key).Append('=').Append(PosixQuote(value)).Append('\n');
        }
        var prefix = exe == DockSettings.Env("ENGINE") ? PrefixArgs : [];
        scriptText.Append("rm -- ").Append(PosixQuote(script)).Append('\n');
        scriptText.Append(string.Join(' ', new[] { exe }.Concat(prefix).Concat(args).Select(PosixQuote))).Append('\n');
        File.WriteAllText(script, scriptText.ToString());
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
        foreach (var arg in new[] { "-a", "Terminal", script }) psi.ArgumentList.Add(arg);
        Process.Start(psi)?.Dispose();
    }
}

/// What an update must not cut short: a call of the engine, a sign-in, a line on its way into a window.
internal static class Underway
{
    static int _count;
    public static bool Any => Volatile.Read(ref _count) > 0;
    public static IDisposable Begin() { Interlocked.Increment(ref _count); return new End(); }
    sealed class End : IDisposable
    {
        int _over;
        public void Dispose() { if (Interlocked.Exchange(ref _over, 1) == 0) Interlocked.Decrement(ref _count); }
    }
}
