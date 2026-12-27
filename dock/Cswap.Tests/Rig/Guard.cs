// The tripwire: nothing in this test run may reach the person's real stores.
//  - Before any test, the process's own HOME, USERPROFILE, APPDATA and LOCALAPPDATA point at a throwaway
//    folder, and the engine's fallback World (used by a test that installs none) can do nothing at all.
//  - Every TestHome's World has a PathGuard that records and refuses any path under the real profile.
using System.Runtime.CompilerServices;

namespace Cswap.Tests;

internal static class Guard
{
    public static string TempRoot { get; private set; } = "";

    /// <summary>macOS names its temp folder through a link; a program started in it is told the real name.</summary>
    private static string Whole(string path) => OperatingSystem.IsMacOS() && (path.StartsWith("/var/") || path.StartsWith("/tmp/")) ? "/private" + path : path;
    public static string[] RealHomes { get; private set; } = [];
    public static string[] Forbidden { get; private set; } = [];
    /// <summary>The environment as it was, for starting the toolchain (uv), never the engine.</summary>
    public static Dictionary<string, string> OriginalEnv { get; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] Stores = [".claude", ".claude-swap-backup", ".codex", ".grok", ".gemini"];

    [ModuleInitializer]
    internal static void Initialize()
    {
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            OriginalEnv[(string)e.Key] = (string?)e.Value ?? "";
        RealHomes = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetEnvironmentVariable("USERPROFILE"), Environment.GetEnvironmentVariable("HOME"),
            }.Where(h => !string.IsNullOrEmpty(h)).Select(h => Full(h!)).Distinct().ToArray();
        var forbidden = RealHomes.SelectMany(h => Stores.Select(s => Full(Path.Combine(h, s)))
            .Concat([Full(Path.Combine(h, ".claude.json")), Full(Path.Combine(h, ".claude.lock"))])).ToList();
        if (Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } local)
            forbidden.Add(Full(Path.Combine(local, "Shiftbar")));
        foreach (var name in new[] { "CLAUDE_CONFIG_DIR", "CODEX_HOME", "GROK_HOME", "GROK_AUTH_PATH" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } custom) forbidden.Add(Full(custom));
        Forbidden = [.. forbidden.Distinct()];

        TempRoot = Path.Combine(Whole(Path.GetTempPath()), "cswap-tests-" + Guid.NewGuid().ToString("N")[..12]);
        var decoy = Path.Combine(TempRoot, "nobody");
        Directory.CreateDirectory(decoy);
        foreach (var name in new[] { "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA" })
            Environment.SetEnvironmentVariable(name, decoy);
        foreach (var name in new[] { "CLAUDE_CONFIG_DIR", "CLAUDE_SECURESTORAGE_CONFIG_DIR", "CODEX_HOME", "GROK_HOME", "GROK_AUTH_PATH" })
            Environment.SetEnvironmentVariable(name, null);
        Sys.Fallback = Nothing();
        Turns.Cores = OperatingSystem.IsWindows() ? 24 : 12; // of the computers the kept answers come from
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(TempRoot, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        };
    }

    private static string Full(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');

    public static bool IsReal(string path)
    {
        var full = Full(path);
        return Forbidden.Any(f => full.Equals(f, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            || RealHomes.Contains(full, StringComparer.OrdinalIgnoreCase);
    }

    private static World Nothing()
    {
        InvalidOperationException Refuse() => new("This test installed no World: use `using var home = new TestHome();`");
        return new World
        {
            Platform = OperatingSystem.IsWindows() ? Platform.Windows : OperatingSystem.IsMacOS() ? Platform.MacOS : Platform.Other,
            Env = new Dictionary<string, string>(),
            Cwd = () => throw Refuse(),
            Http = new FakeHttp(new FakeServer()),
            Processes = new FakeProcesses(),
            Keychain = new FakeKeychain(),
            WinCredentials = new FakeWinCredentials(),
            Out = TextWriter.Null, Err = TextWriter.Null, In = TextReader.Null,
            OutBytes = () => Stream.Null, InBytes = () => Stream.Null,
            PathGuard = path => throw Refuse(),
        };
    }
}
