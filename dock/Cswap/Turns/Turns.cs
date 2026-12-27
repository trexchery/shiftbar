// turns.py: `cswap check`, heavy commands in turn.
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class Queue
{
    public Queue(string? baseDir = null, int? cores = null) => throw new NotImplementedException();
}

internal static class Turns
{
    public const string Nested = "SHIFTBAR_CHECK";

    /// <summary>The folder the checks keep their state in.</summary>
    public static string Root() => throw new NotImplementedException();
    public static bool Alive(long pid) => throw new NotImplementedException();
    /// <summary>Windows: the process and all it starts end when the handle given back is disposed.</summary>
    public static IDisposable? JobOf(Process process) => throw new NotImplementedException();
    /// <summary>The command as it may be written down: what looks like a password or token is blotted out.</summary>
    public static string Masked(string command) => throw new NotImplementedException();
    public static int Run(string command, string? why = null, int? workers = null, double timeout = 3600, string? cwd = null,
        Queue? queue = null, double maxWait = 600, bool here = false) => throw new NotImplementedException();
    /// <summary>How an agent's instructions name this program.</summary>
    public static string ProgramPath() => throw new NotImplementedException();
    public static int Main(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
