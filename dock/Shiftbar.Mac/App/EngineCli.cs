using System.Text.Json;

namespace Shiftbar.Mac;

/// The app's own calls to the engine (`engine.py` before): what it printed, or its own last words when it could not.
/// `run`: the arguments, what goes to its input (a token is never an argument) and how long it may take.
internal sealed class EngineCli(Func<string[], string?, TimeSpan, Task<EngineResult>> run)
{
    public static EngineCli Of(Engine engine) => new((args, input, timeout) => engine.RunAsync(args, timeout, input, gated: false));

    public async Task<string> Call(string[] args, string? input = null, int seconds = 120)
    {
        var done = await run(args, input, TimeSpan.FromSeconds(seconds));
        // With --json a failure is told in the same JSON.
        if (args.Contains("--json") && Json.TryError(done.Stdout) is { } error) throw new EngineException(Engine.Redact(error.Message ?? error.Type ?? "That did not work."));
        if (done.ExitCode == 0) return done.Stdout;
        var said = done.Stderr.Trim() is { Length: > 0 } err ? err : done.Stdout.Trim();
        var last = said.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "That did not work.";
        throw new EngineException(Engine.Redact(last.StartsWith("Error: ") ? last[7..] : last));
    }

    /// The same, for a command that answers in JSON.
    public async Task<JsonElement> Ask(string[] args, int seconds = 120)
    {
        var said = await Call([.. args, "--json"], null, seconds);
        try
        {
            using var doc = JsonDocument.Parse(said);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { throw new EngineException("The engine gave no answer."); }
    }
}
