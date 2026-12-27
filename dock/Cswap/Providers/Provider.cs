// What providers/_auto.py needs of a provider module (the Python code passes the module itself).
using System.Text.Json.Nodes;

namespace Cswap;

/// <param name="Name">"codex", "grok" or "antigravity" (the Python module name).</param>
internal sealed record ProviderModule(string Name, Func<string> StoreDir, Func<bool, JsonObject> CmdList,
    Func<long, JsonObject> CmdSwitch, Func<IReadOnlyList<string>, int> Main);
