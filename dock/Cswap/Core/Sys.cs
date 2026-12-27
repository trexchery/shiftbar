// Every outside effect of the engine goes through the World returned by Sys.World: environment and home
// folder, clock, HTTP, processes, Keychain, console. Production uses the real one; a test installs its own
// with Sys.Use (it flows into threads and tasks started inside). Nothing outside this file may read the
// real environment, user folders, console or network.
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace Cswap;

internal interface IClock
{
    /// <summary>Python's time.time().</summary>
    double Time();
    /// <summary>Python's time.monotonic().</summary>
    double Monotonic();
    /// <summary>Waits, or returns early when <paramref name="cancel"/> fires.</summary>
    void Sleep(double seconds, CancellationToken cancel);
}

internal sealed class RealClock : IClock
{
    private static readonly System.Diagnostics.Stopwatch Watch = System.Diagnostics.Stopwatch.StartNew();
    public double Time() => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerSecond;
    public double Monotonic() => Watch.Elapsed.TotalSeconds;
    public void Sleep(double seconds, CancellationToken cancel)
    {
        if (seconds > 0) cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds));
    }
}

internal sealed class World
{
    public required Platform Platform { get; set; }
    /// <summary>The environment as the engine sees it, and as its child processes get it.</summary>
    public required Dictionary<string, string> Env { get; init; }
    public required Func<string> Cwd { get; set; }
    public IClock Clock { get; set; } = new RealClock();
    /// <summary>What local times are written in.</summary>
    public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;
    public required HttpMessageHandler Http { get; set; }
    public required IProcesses Processes { get; set; }
    public required IKeychain Keychain { get; set; }
    public IPidProbe Pids { get; set; } = new NativePidProbe();
    public required IWinCredentials WinCredentials { get; set; }
    /// <summary>What seals and opens the credential files on Windows; true seals.</summary>
    public Func<byte[], bool, byte[]> Crypt { get; set; } = Dpapi.Crypt;

    public required TextWriter Out { get; set; }
    public required TextWriter Err { get; set; }
    public required TextReader In { get; set; }
    /// <summary>sys.stdout.buffer / sys.stdin.buffer: bytes, untranslated. Flush Out before writing.</summary>
    public required Func<Stream> OutBytes { get; set; }
    public required Func<Stream> InBytes { get; set; }
    public bool StdinTty { get; set; }
    public bool StdoutTty { get; set; }
    public bool StderrTty { get; set; }

    /// <summary>argv[0] as Python's sys.argv[0] (the program name shown in help comes from it).</summary>
    public string Argv0 { get; set; } = "cswap";
    /// <summary>os.geteuid(); null where there is none.</summary>
    public Func<uint?> EUid { get; set; } = () => null;
    public Random Random { get; set; } = Random.Shared;
    /// <summary>Also sets a variable of this process (the real World only).</summary>
    public Action<string, string> SetProcessEnv { get; set; } = (_, _) => { };
    /// <summary>The width of the terminal standard output is on; 0 when unknown.</summary>
    public Func<int> TerminalColumns { get; set; } = () => 0;
    /// <summary>Cancelled by Ctrl-C.</summary>
    public CancellationTokenSource Interrupt { get; set; } = new();
    /// <summary>Called with every path the engine is about to use; a test throws for the real stores.</summary>
    public Action<string>? PathGuard { get; set; }

    // Tunables that tests shorten (module constants in Python).
    public double[] UsageGapS { get; set; } = [2.0, 7.0];
    public double ClaudeLockTimeoutS { get; set; } = 9.0;
    public double ClaudeLockTouchS { get; set; } = 3.0;

    private readonly ConcurrentDictionary<Type, object> _locals = new();
    /// <summary>What a Python module keeps in a global: one instance per World.</summary>
    public T Local<T>() where T : class, new() => (T)_locals.GetOrAdd(typeof(T), static _ => new T());

    private HttpClient? _client;
    public HttpClient Client => _client ??= new HttpClient(Http, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    public static World Real()
    {
        var windows = OperatingSystem.IsWindows();
        var env = new Dictionary<string, string>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            env[(string)e.Key] = (string?)e.Value ?? "";
        var world = new World
        {
            Platform = windows ? Platform.Windows : OperatingSystem.IsMacOS() ? Platform.MacOS : Platform.Other,
            Env = env,
            Cwd = Directory.GetCurrentDirectory,
            // No redirects: a login is never sent on to an address that a server names.
            Http = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None },
            Processes = new RealProcesses(),
            Keychain = new SecurityToolKeychain(),
            WinCredentials = new NativeWinCredentials(),
            Out = StdIo.Writer(error: false),
            Err = StdIo.Writer(error: true),
            // a console is read through .NET's reader (UTF-16), a pipe as UTF-8
            In = new NewlineReader(Console.IsInputRedirected
                ? new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false) : Console.In),
            OutBytes = Console.OpenStandardOutput,
            InBytes = Console.OpenStandardInput,
            StdinTty = !Console.IsInputRedirected,
            StdoutTty = !Console.IsOutputRedirected,
            StderrTty = !Console.IsErrorRedirected,
            Argv0 = Environment.GetCommandLineArgs() is [var first, ..] ? first : "cswap",
        };
        if (!windows) world.EUid = () => Native.geteuid();
        world.SetProcessEnv = Environment.SetEnvironmentVariable;
        world.TerminalColumns = () =>
        {
            try { return Console.WindowWidth; }
            catch (IOException) { return 0; }
        };
        return world;
    }
}

internal static class Sys
{
    private static readonly AsyncLocal<World?> Current = new();
    private static World? _real;

    /// <summary>Set by the tests' module initializer to a World that can reach nothing.</summary>
    internal static World? Fallback { get; set; }

    public static World World => Current.Value ?? Fallback ?? (_real ??= World.Real());

    public static IDisposable Use(World world)
    {
        var before = Current.Value;
        Current.Value = world;
        return new Undo(() => Current.Value = before);
    }

    public static Platform Platform => World.Platform;
    public static bool IsMac => World.Platform == Platform.MacOS;
    /// <summary>sys.platform == "win32" (what the code does); for native calls ask OperatingSystem.</summary>
    public static bool IsWindows => World.Platform == Platform.Windows;

    /// <summary>os.environ.get: null when unset, "" when set empty.</summary>
    public static string? Env(string name) => World.Env.TryGetValue(name, out var v) ? v : null;
    public static bool HasEnv(string name) => World.Env.ContainsKey(name);
    public static void SetEnv(string name, string value) => World.Env[name] = value;

    /// <summary>Python's Path.home(): the variables, never the operating system's user folder API.</summary>
    public static string Home
    {
        get
        {
            var home = OperatingSystem.IsWindows() ? Env("USERPROFILE") : Env("HOME");
            if (string.IsNullOrEmpty(home) && OperatingSystem.IsWindows() && Env("HOMEPATH") is { Length: > 0 } tail)
                home = (Env("HOMEDRIVE") ?? "") + tail;
            if (string.IsNullOrEmpty(home)) throw new InvalidOperationException("Could not determine the home directory");
            home = Paths.Normalize(home);
            CheckPath(home);
            return home;
        }
    }

    public static string Cwd => World.Cwd();
    public static void CheckPath(string path) => World.PathGuard?.Invoke(path);

    public static double Time() => World.Clock.Time();
    public static double Monotonic() => World.Clock.Monotonic();
    /// <summary>time.sleep; Ctrl-C ends it with KeyboardInterrupt.</summary>
    public static void Sleep(double seconds)
    {
        World.Clock.Sleep(seconds, InterruptToken);
        CheckInterrupt();
    }

    [ThreadStatic] private static int _shield;
    private static int _shields;

    /// <summary>
    /// Until disposed, Ctrl-C does not reach this thread: it holds a renewed login that is stored nowhere yet, or is
    /// halfway through a switch. Waits still end by their own time limits; the interrupt shows at the next check after.
    /// </summary>
    public static IDisposable Shield()
    {
        _shield++;
        Interlocked.Increment(ref _shields);
        return new Undo(() =>
        {
            _shield--;
            Interlocked.Decrement(ref _shields);
        });
    }

    /// <summary>Some thread is shielded: the program must not end now.</summary>
    public static bool Shielded => Volatile.Read(ref _shields) > 0;

    /// <summary>What ends a wait of this thread on Ctrl-C.</summary>
    public static CancellationToken InterruptToken => _shield > 0 ? CancellationToken.None : World.Interrupt.Token;

    public static void CheckInterrupt()
    {
        if (InterruptToken.IsCancellationRequested) throw new KeyboardInterrupt();
    }

    public static TextWriter Out => World.Out;

    /// <summary>contextlib.redirect_stdout(io.StringIO()): until disposed, output collects in the result.</summary>
    public static Captured CaptureOut() => new(World);
    public static TextWriter Err => World.Err;
    public static TextReader In => World.In;
    public static bool StdinTty => World.StdinTty;
    public static bool StdoutTty => World.StdoutTty;
    public static bool StderrTty => World.StderrTty;

    /// <summary>Python's print(): text and a newline (written as \r\n on Windows, as Python does).</summary>
    public static void Print(string text = "") => Out.Write(text + "\n");
    public static void PrintErr(string text = "") => Err.Write(text + "\n");

    /// <summary>Python's input(prompt): null at end of file.</summary>
    public static string? Input(string prompt)
    {
        Out.Write(prompt);
        Out.Flush();
        var line = In.ReadLine();
        CheckInterrupt();
        return line;
    }

    public static double Uniform(double a, double b) => a + (b - a) * World.Random.NextDouble();

    private sealed class Undo(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

internal sealed class Captured : IDisposable
{
    private readonly World _world;
    private readonly TextWriter _before;
    private readonly StringBuilder _text = new();

    public Captured(World world)
    {
        _world = world;
        _before = world.Out;
        world.Out = new TranslatingWriter(s => _text.Append(s), () => { }, crlf: false);
    }

    public string Text => _text.ToString();
    public void Dispose() => _world.Out = _before;
}

internal static class Native
{
    [DllImport("libc", SetLastError = true)] internal static extern uint geteuid();
    [DllImport("libc", SetLastError = true)] internal static extern int kill(int pid, int signal);
    [DllImport("libc", SetLastError = true)] internal static extern IntPtr getpwuid(uint uid);
}

/// <summary>Text output as Python writes it: UTF-8 without BOM, \n translated to \r\n on Windows.</summary>
internal sealed class TranslatingWriter(Action<string> sink, Action flush, bool crlf) : TextWriter
{
    private readonly object _gate = new();
    public override Encoding Encoding => Encoding.UTF8;
    public override void Write(char value) => Write(value.ToString());
    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        lock (_gate) sink(crlf ? value.Replace("\n", "\r\n") : value);
    }
    public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));
    public override void WriteLine() => Write("\n");
    public override void WriteLine(string? value) => Write(value + "\n");
    public override void Flush()
    {
        lock (_gate) flush();
    }
}

/// <summary>Universal newlines on input: \r\n and \r read as \n.</summary>
internal sealed class NewlineReader(TextReader inner) : TextReader
{
    private bool _skipLf;
    public override int Read()
    {
        var c = inner.Read();
        if (_skipLf && c == '\n') c = inner.Read();
        _skipLf = c == '\r';
        return c == '\r' ? '\n' : c;
    }
    public override string? ReadLine()
    {
        var sb = new StringBuilder();
        while (true)
        {
            var c = Read();
            if (c < 0) return sb.Length == 0 ? null : sb.ToString();
            if (c == '\n') return sb.ToString();
            sb.Append((char)c);
        }
    }
    public override string ReadToEnd()
    {
        var sb = new StringBuilder();
        for (var c = Read(); c >= 0; c = Read()) sb.Append((char)c);
        return sb.ToString();
    }
}

internal static class StdIo
{
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WriteConsoleW(IntPtr handle, string text, int length, out int written, IntPtr reserved);

    public static TextWriter Writer(bool error)
    {
        var windows = OperatingSystem.IsWindows();
        if (windows)
        {
            var handle = GetStdHandle(error ? -12 : -11);
            // A console takes UTF-16 directly (as Python does), whatever its code page is.
            if (GetConsoleMode(handle, out _))
                return new TranslatingWriter(s => WriteConsole(handle, s), () => { }, crlf: true);
        }
        var stream = error ? Console.OpenStandardError() : Console.OpenStandardOutput();
        var encoding = Encoding.GetEncoding("utf-8", new EncoderReplacementFallback("?"), DecoderFallback.ReplacementFallback);
        return new TranslatingWriter(s =>
        {
            var bytes = encoding.GetBytes(s);
            try { stream.Write(bytes); stream.Flush(); }
            catch (IOException) { } // a closed pipe
        }, () => { }, windows);
    }

    private static void WriteConsole(IntPtr handle, string text)
    {
        for (var i = 0; i < text.Length; i += 16000)
        {
            var part = text.Substring(i, Math.Min(16000, text.Length - i));
            WriteConsoleW(handle, part, part.Length, out _, IntPtr.Zero);
        }
    }
}
