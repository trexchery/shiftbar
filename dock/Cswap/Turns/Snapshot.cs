// snapshot.py: the Git snapshot of a project that another computer checks.
namespace Cswap;

/// <summary>This project's check stays on this computer; the text says why.</summary>
internal sealed class Stays(string message) : Exception(message);

/// <summary>The Git project around folder.</summary>
internal sealed class Project
{
    public Project(string folder, string baseDir) => throw new NotImplementedException();
    public byte[] Git(IReadOnlyList<string> args, byte[]? data = null, IDictionary<string, string>? env = null,
        double timeout = 120, IReadOnlyList<int>? fine = null) => throw new NotImplementedException();
    /// <summary>(commit, tree) of the files as they are now; throws Stays for any doubt.</summary>
    public (string Commit, string Tree) Take() => throw new NotImplementedException();
    /// <summary>Writes what the check changed there into the project: (written, kept beside, refused).</summary>
    public (List<string> Written, List<(string Name, string Copy)> Kept, List<string> Refused) BringBack(string sent, string result) =>
        throw new NotImplementedException();
}

internal static class Snapshot
{
    public const int Rules = 5;
    public const long MostBytes = 200L << 20;
    public static readonly string[] Markers = [".shiftbar-local", ".any-check-local"];

    public static bool LooksSecret(byte[] data, string name = "") => throw new NotImplementedException();
}
