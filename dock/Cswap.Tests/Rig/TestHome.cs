// A made-up home of one person, with a World that reaches only it:
//
//   using var home = new TestHome();                     // Windows layout; new TestHome(Platform.MacOS)
//   home.Claude.Managed(1, "a@example.com").Live("a@example.com");
//   var run = home.Run("status", "--json");              // run.Code, run.Out, run.Err
//
// The constructor installs the World (Sys.Use); Dispose takes it away, deletes the folder and fails the
// test if the engine ever asked for a path of the real profile.
using System.Text;

namespace Cswap.Tests;

internal sealed record RunResult(int Code, string Out, string Err)
{
    public System.Text.Json.Nodes.JsonObject Json => PyJson.ParseObject(Out) ?? throw new InvalidOperationException("Not a JSON object: " + Out);
}

internal sealed class TestHome : IDisposable
{
    private readonly IDisposable _use;
    private readonly StringBuilder _out = new(), _err = new();
    private readonly MemoryStream _outBytes = new();

    public string Root { get; }
    public string Home { get; }
    public Platform Platform { get; }
    public World World { get; }
    public FakeServer Server { get; } = new();
    public FakeHttp Http { get; }
    public FakeClock Clock { get; } = new();
    public FakeKeychain Keychain { get; } = new();
    public FakeWinCredentials WinCredentials { get; } = new();
    public FakeProcesses Processes { get; } = new();
    public List<string> Violations { get; } = [];
    public string Cwd { get; set; }

    public string Stdout { get { lock (_out) return _out.ToString(); } }
    public string Stderr { get { lock (_err) return _err.ToString(); } }
    public byte[] StdoutBytes => _outBytes.ToArray();
    public void ClearOutput()
    {
        _out.Clear();
        _err.Clear();
        _outBytes.SetLength(0);
    }

    public static Platform HostPlatform => OperatingSystem.IsWindows() ? Platform.Windows : OperatingSystem.IsMacOS() ? Platform.MacOS : Platform.Other;

    /// <param name="platform">The layout and behaviour the engine believes in; paths stay this system's.</param>
    public TestHome(Platform? platform = null, bool fixedClock = true)
    {
        Platform = platform ?? HostPlatform;
        Root = Path.Combine(Guard.TempRoot, Guid.NewGuid().ToString("N")[..10]);
        Home = Path.Combine(Root, "home");
        Cwd = Path.Combine(Root, "work");
        foreach (var directory in new[] { Path.Combine(Home, ".claude"), Cwd, Path.Combine(Root, "bin"), Path.Combine(Root, "tmp") })
            Directory.CreateDirectory(directory);
        Http = new FakeHttp(Server);
        World = new World
        {
            Platform = Platform,
            Zone = Zone,
            Env = new Dictionary<string, string>(Environment(Root, Home),
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal),
            Cwd = () => Cwd,
            Http = Http,
            Processes = Processes,
            Keychain = Keychain,
            WinCredentials = WinCredentials,
            Out = new TranslatingWriter(s => { lock (_out) _out.Append(s); }, () => { }, crlf: false),
            Err = new TranslatingWriter(s => { lock (_err) _err.Append(s); }, () => { }, crlf: false),
            In = new StringReader(""),
            OutBytes = () => _outBytes,
            InBytes = () => Stream.Null,
            UsageGapS = [],
            PathGuard = path =>
            {
                if (!Guard.IsReal(path)) return;
                lock (Violations) Violations.Add(path);
                throw new InvalidOperationException("The engine asked for a path of the real profile");
            },
        };
        if (!OperatingSystem.IsWindows()) // a Windows home made up elsewhere: not sealed, but not readable as it is either
            World.Crypt = (bytes, _) => [.. bytes.Select(b => (byte)(b ^ 0x5a))];
        if (fixedClock) World.Clock = Clock;
        _use = Sys.Use(World);
    }

    /// <summary>The variables of a made-up home; also what the Python engine is started with.</summary>
    /// <summary>One time zone for every test, with a summer time, wherever it runs; Environment's TZ is the same one.</summary>
    public static readonly TimeZoneInfo Zone =
        TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York");

    public static Dictionary<string, string> Environment(string root, string home) => new()
    {
        ["TZ"] = OperatingSystem.IsWindows() ? "EST5EDT" : "America/New_York",
        ["HOME"] = home, ["USERPROFILE"] = home, ["USER"] = "tester", ["USERNAME"] = "tester",
        ["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local"), ["APPDATA"] = Path.Combine(home, "AppData", "Roaming"),
        ["XDG_CONFIG_HOME"] = Path.Combine(home, ".config"), ["XDG_DATA_HOME"] = Path.Combine(home, ".local", "share"),
        ["XDG_STATE_HOME"] = Path.Combine(home, ".local", "state"), ["XDG_CACHE_HOME"] = Path.Combine(home, ".cache"),
        ["TEMP"] = Path.Combine(root, "tmp"), ["TMP"] = Path.Combine(root, "tmp"), ["TMPDIR"] = Path.Combine(root, "tmp"),
        ["PATH"] = Path.Combine(root, "bin"), ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD", ["COLUMNS"] = "80",
    };

    /// <summary>A path inside the home: File("a/b") gives home/a/b.</summary>
    public string In(params string[] parts) => Paths.Join(Home, parts);
    public string Store(params string[] parts) => Paths.Join(Paths.Join(Home, ".claude-swap-backup"), parts);

    public void Write(string path, string text)
    {
        var full = Path.IsPathRooted(path) ? path : In(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
    }

    /// <summary>The account is known, but its stored login is gone.</summary>
    public void Unstored(int number, string email)
    {
        if (Directory.Exists(Store("credentials"))) File.Delete(Store("credentials", $".creds-{number}-{email}.enc"));
        Keychain.Data.Remove(("claude-swap", $"account-{number}-{email}"));
    }

    public string Read(string path) => File.ReadAllText(Path.IsPathRooted(path) ? path : In(path));

    /// <summary>One `cswap` command in this home.</summary>
    public RunResult Run(params string[] argv)
    {
        ClearOutput();
        var code = Cli.Run(argv);
        return new RunResult(code, Stdout, Stderr);
    }

    public ClaudeRig Claude => new(this);
    public CodexRig Codex => new(this);
    public GrokRig Grok => new(this);
    public AgyRig Agy => new(this);

    public void Dispose()
    {
        _use.Dispose();
        try { Directory.Delete(Root, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (Violations.Count > 0)
            throw new InvalidOperationException("The engine asked for paths of the real profile: " + string.Join(", ", Violations));
    }
}
