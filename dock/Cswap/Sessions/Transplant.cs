// transplant.py: move a whole session from one CLI to another.
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class TransplantError(string message) : Exception(message);

internal static class Transplant
{
    public static readonly string[] Targets = ["claude", "codex", "grok", "agy"];
    public const int Budget = 360000;

    public static JsonObject Run(string source, string target, string project, string? transcript = null, string? account = null,
        double? now = null, int budget = Budget) => throw new NotImplementedException();
    /// <summary>The transplant, else hand-off notes ("mode": "notes", with why in "fallback").</summary>
    public static JsonObject RunOrNotes(string source, string target, string project, string? transcript = null, string? account = null) =>
        throw new NotImplementedException();
    public static int Main(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
