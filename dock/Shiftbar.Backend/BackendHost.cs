using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shiftbar;

/// The backend as a program of its own: JSON lines are private stdio between it and the native menu.
/// Requests run concurrently, so a long one (a prime) never blocks the input reader.
internal sealed class BackendHost
{
    readonly BackendCore backend = new(e => { if (e is not AccountsEvent) Write(Said(e)); }); // the Python app asks for the accounts by itself
    readonly CancellationTokenSource stopping = new();
    readonly List<Task> requests = [];

    public async Task RunAsync()
    {
        var running = backend.RunAsync();
        // Console.In is a synchronized TextReader whose async methods may block
        // synchronously. Read the actual pipe so request continuations keep
        // running while stdin is idle.
        using var input = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var line = await input.ReadLineAsync(stopping.Token);
                if (line == null) break;
                requests.RemoveAll(t => t.IsCompleted);
                requests.Add(DispatchAsync(line));
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            backend.Quit();
            await running;
        }
    }

    async Task DispatchAsync(string line)
    {
        JsonNode? id = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var value)) id = JsonNode.Parse(value.GetRawText());
            var method = root.GetProperty("method").GetString();
            var args = root.TryGetProperty("params", out var p) ? p : default;
            var result = method switch
            {
                "status" => Node(backend.Status()),
                "refresh" => await backend.RefreshAsync(),
                "windows" => Node(await backend.WindowsAsync()),
                "continue" => Node(await backend.ContinueAsync(args.GetProperty("session").GetString()!, args.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Number ? account.GetInt32() : null)),
                "keep" => Node(await backend.KeepAsync(args.GetProperty("session").GetString()!)),
                "reconnect" => new JsonObject { ["result"] = await backend.ReconnectAsync(args.GetProperty("session").GetString()!) },
                "providerSwitch" => Node(await backend.SwitchOtherAsync(args.GetProperty("provider").GetString()!, args.GetProperty("number").GetInt32())),
                "settings" => Node(backend.SaveSettings(Values(args.TryGetProperty("values", out var v) ? v : args))),
                "codexLiveSwap" => Node(await backend.CodexLiveSwapAsync(args.GetProperty("on").GetBoolean())),
                "switchDelay" => Node(await backend.SwitchDelayAsync(args.GetProperty("seconds").GetInt32())),
                "look" => Done(() => backend.Look(args.GetProperty("on").GetBoolean())),
                "takeTurns" => Node(await backend.TakeTurnsAsync(args.GetProperty("on").GetBoolean())),
                "watchAgain" => Done(backend.WatchAgain),
                "setup" => Done(() => backend.Press(args.GetProperty("press").GetString()!)),
                "prime" => new JsonArray([.. (await backend.PrimeNowAsync()).Select(s => JsonValue.Create(s))]),
                "browserProfiles" => Node(backend.BrowserInfo()),
                "quit" => Done(stopping.Cancel),
                _ => throw new EngineException("Unknown backend method: " + method),
            };
            Write(new() { ["id"] = id, ["result"] = result });
        }
        catch (Exception e)
        {
            Program.Log(e);
            Write(new() { ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["message"] = Engine.Redact(e.Message) } });
        }
    }

    static JsonObject Done(Action act) { act(); return []; }
    static JsonNode? Node<T>(T value) => JsonNode.Parse(PanelTold.Write(value));

    /// Settings as they come in JSON.
    internal static IEnumerable<(string Name, object? Value)> Values(JsonElement values)
    {
        foreach (var p in values.EnumerateObject())
            yield return (p.Name, p.Name switch
            {
                "arrangement" => Json.Read<Arrangement>(p.Value, Json.Options), // {apps, accounts, machines}
                "browserProfile" => new ProfilePick(p.Value.GetProperty("email").GetString(), p.Value.TryGetProperty("dir", out var dir) ? dir.GetString() : null),
                _ => p.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number => p.Value.GetInt32(),
                    JsonValueKind.String => p.Value.GetString(),
                    _ => null,
                },
            });
    }

    internal static void Apply(DockSettings settings, JsonElement values)
    {
        foreach (var (name, value) in Values(values)) BackendCore.Apply(settings, name, value);
    }

    internal static JsonObject Said(BackendEvent e)
    {
        var said = new JsonObject { ["event"] = e.Event };
        switch (e)
        {
            case ReadyEvent r: said["schemaVersion"] = r.SchemaVersion; break;
            case NotifyEvent n: said["title"] = n.Title; said["body"] = n.Body; break;
            case AgentsEvent a: said["view"] = a.View is { } v ? Node(v) : null; break;
            case SetupEvent s: said["view"] = Node(s.View); break;
            case SignInEvent s: said["cli"] = s.Cli; break;
            case StartupEvent s: said["on"] = s.On; break;
        }
        return said;
    }

    static void Write(JsonObject value) => Console.WriteLine(Engine.Redact(value.ToJsonString()));
}
