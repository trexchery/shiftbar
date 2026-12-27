// link.py: connecting two computers that have Shiftbar, and running a command over that connection.
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class Refused(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "Refused";
}

/// <summary>links.json: this computer's own name on the line, and each other one's key.</summary>
internal sealed class Links
{
    public Links(string baseDir) => throw new NotImplementedException();
    public JsonObject Read() => throw new NotImplementedException();
    /// <summary>Locked read-modify-write; returns what how returns.</summary>
    public JsonObject Change(Action<JsonObject> how) => throw new NotImplementedException();
    public JsonObject? Get(string peer) => throw new NotImplementedException();
    public void Forget(string peer) => throw new NotImplementedException();
    public bool End(string peer) => throw new NotImplementedException();
    public void Ended(string? peer = null) => throw new NotImplementedException();
}

/// <summary>Listens for and dials the connected computers, in a thread of its own.</summary>
internal sealed class Service
{
    public Service(Links links, Action<string>? forgotten = null) => throw new NotImplementedException();
    public Thread Start() => throw new NotImplementedException();
    public void Stop() => throw new NotImplementedException();
}

internal static class Link
{
    public static readonly int[] Ports = [48731, 48733, 48735];
    public const int Find = 48732;

    public static string HostOf(string peer) => throw new NotImplementedException();
    public static string? PeerOf(string host) => throw new NotImplementedException();
    /// <summary>The connected computers, without any that is being removed.</summary>
    public static Dictionary<string, JsonObject> Living(JsonObject data) => throw new NotImplementedException();
    /// <summary>As `ssh host cmd`, for a connected computer.</summary>
    public static int Reach(string baseDir, string host, string cmd, bool awake = false) => throw new NotImplementedException();
    /// <summary>Ends the connection on both computers, here first.</summary>
    public static bool Forget(string baseDir, string host, string? last = null) => throw new NotImplementedException();
    /// <summary>commands: lines of JSON as they come, null at the end. True once connected.</summary>
    public static bool Pair(string baseDir, Action<JsonObject> tell, Func<string?> commands) => throw new NotImplementedException();
}
