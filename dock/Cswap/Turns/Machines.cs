// machines.py: your other computers, for checks to run on.
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>What happened over there; Code null: it never ran there.</summary>
internal sealed record Outcome(int? Code, string Why = "", bool Started = false);

internal sealed class Machines
{
    public const int Lost = 75;

    public Machines(string baseDir) => throw new NotImplementedException();
    /// <summary>This computer's folder name on the others (random).</summary>
    public string Client() => throw new NotImplementedException();
    public List<JsonObject> All() => throw new NotImplementedException();
    public string? Trust(string key, string host) => throw new NotImplementedException();
    public void Learn(string key, string host, string state) => throw new NotImplementedException();
    /// <summary>Whether it could not be reached within the last minute (now sets it).</summary>
    public bool Down(string host, bool? now = null) => throw new NotImplementedException();

    /// <summary>Whether a command is a test, lint or type check that names nothing only this computer has.</summary>
    public static bool Portable(string command) => throw new NotImplementedException();
    public static Outcome RunThere(JsonObject machine, Project project, string command, IReadOnlyDictionary<string, string> jobs,
        string runId, string client, double timeout, Action<string> phase) => throw new NotImplementedException();
    public static int Main(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
