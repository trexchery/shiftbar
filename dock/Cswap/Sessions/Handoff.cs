// handoff.py: carry a session's notes from one CLI to another. Also the transcript readers transplant uses.
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class HandoffError(string message) : Exception(message);

internal static class Handoff
{
    public const int TranscriptCap = 6000;
    public const int KeepDays = 7;
    public static readonly string[] Sources = ["claude", "codex", "grok", "agy"];
    public static string Title(string source) => source switch
    {
        "claude" => "Claude Code", "codex" => "Codex", "grok" => "Grok Build", "agy" => "Antigravity",
        _ => throw new KeyNotFoundException(source),
    };

    public static string Redact(string text) => throw new NotImplementedException();
    public static string? Newest(IEnumerable<string> paths) => throw new NotImplementedException();
    /// <summary>The objects of a .jsonl file, unreadable lines left out.</summary>
    public static IEnumerable<JsonObject> ReadJsonl(string path) => throw new NotImplementedException();
    public static string ProjectDirName(string project) => throw new NotImplementedException();
    public static string? FindClaude(string project) => throw new NotImplementedException();
    public static string? FindCodex(string project) => throw new NotImplementedException();
    public static string? FindGrok(string project) => throw new NotImplementedException();
    public static string? UserText(JsonNode? text) => throw new NotImplementedException();
    public static string GrokQuery(string text) => throw new NotImplementedException();
    public static (List<string> Users, List<string> Tools) ParseClaude(string path) => throw new NotImplementedException();
    public static (List<string> Users, List<string> Tools) ParseCodex(string path) => throw new NotImplementedException();
    public static (List<string> Users, List<string> Tools) ParseGrok(string path) => throw new NotImplementedException();
    /// <summary>_READERS[source]: (find, parse) for claude, codex and grok.</summary>
    public static (Func<string, string?> Find, Func<string, (List<string> Users, List<string> Tools)> Parse) Reader(string source) =>
        source switch
        {
            "claude" => (FindClaude, ParseClaude),
            "codex" => (FindCodex, ParseCodex),
            "grok" => (FindGrok, ParseGrok),
            _ => throw new KeyNotFoundException(source),
        };
    public static (string? Source, List<string> Users, string Title) ReadAgy(string project, string? transcript) =>
        throw new NotImplementedException();
    public static string HandoffDir() => Paths.Join(Paths.GetBackupRoot(), "handoff"); // the engine's store: this user only
    public static JsonObject Run(string source, string project, string? transcript = null) => throw new NotImplementedException();
    public static int Main(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
