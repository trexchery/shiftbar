using System.Text.Json;
using System.Text.Json.Serialization;
using Shiftbar.Runs;

namespace Shiftbar;

// What the panel is told, as objects within one program and as JSON lines between two. The names are the JSON's.

/// One limit: how much is used, how long until it starts anew ("4h"), and the time of that ("Mon 14:50").
public sealed record PanelMeter(string Kind, double? Pct, string Left, string? Until = null);

/// One CLI's accounts, the one in use first.
public sealed record PanelGroup(string Cli, IReadOnlyList<PanelAccount> Accounts);

/// An account with every word the panel shows of it. `Under`: the whole of it, then ever shorter.
public sealed record PanelAccount
{
    public int Number { get; init; }
    public bool Active { get; init; }
    public bool Disabled { get; init; }
    public bool Stale { get; init; }
    public bool Odd { get; init; }
    public string? Meta { get; init; }
    public bool Wrong { get; init; }
    public string? Hot { get; init; }
    public string Name { get; init; } = "";
    public string From { get; init; } = "";
    public IReadOnlyList<PanelMeter> Meters { get; init; } = [];
    public IReadOnlyList<string> Under { get; init; } = [];
    public string? Email { get; init; }
    public string? Alias { get; init; }
    public string? HotUntil { get; init; }
    public IReadOnlyList<string> More { get; init; } = [];
    /// What it is paid with: "Max 20x".
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Plan { get; init; }
    public IReadOnlyList<string> Folders { get; init; } = [];
    /// Whether auto-switch may use it, as the panel was just told; null: as the engine has it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Included { get; init; }
}

public sealed record PanelMachine
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Up { get; init; }
    public string? Note { get; init; }
    public int Cores { get; init; }
    public double? Cpu { get; init; }
    public double RamUsed { get; init; }
    public double RamTotal { get; init; }
    public double DiskFree { get; init; }
    public double DiskTotal { get; init; }
}

/// `Started`, `Estimate`: seconds, the first since 1970.
public sealed record PanelRun
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string Machine { get; init; } = "";
    public double Started { get; init; }
    public double? Estimate { get; init; }
    public int Workers { get; init; }
    public double Cores { get; init; }
    public bool Measured { get; init; }
    public string? Phase { get; init; }
    public bool Waiting { get; init; }
    public string? Task { get; init; }
}

public sealed record PanelStop(double? Resets);

/// A window of an agent. `Status`: "busy", "waiting", "idle" or "" (open).
public sealed record PanelWindow
{
    public string? Cli { get; init; }
    public int Pid { get; init; }
    public string? Session { get; init; }
    public string? Tag { get; init; }
    public string? Name { get; init; }
    public string? Folder { get; init; }
    public string? Status { get; init; }
    public double? Started { get; init; }
    public double? Since { get; init; }
    public string? Tty { get; init; }
    public int? Account { get; init; }
    public PanelStop? Stopped { get; init; }
    public IReadOnlyList<PanelRun> Runs { get; init; } = [];
}

/// The last command that ended.
public sealed record PanelLast(string Text, bool? Ok, bool Sure, double? At, string? Window = null, string? Cli = null);

/// What every agent runs. `Order`: how the computers were dragged; the panel's own, never told.
public sealed record PanelView
{
    public IReadOnlyList<PanelMachine> Machines { get; init; } = [];
    public IReadOnlyList<PanelWindow> Windows { get; init; } = [];
    public PanelLast? Last { get; init; }
    public IReadOnlyDictionary<string, bool>? Ended { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Order { get; init; }
}

/// What the setup asks: the CLIs it has found, and its present question (Runs/Setup.cs).
public sealed record PanelSetup(SetupView? Clis = null, SetupView? Now = null)
{
    /// The first start: it stands in place of the whole panel.
    public bool Welcome { get; init; }
}

public sealed record PanelBrowserName(string Id, string Name);
public sealed record PanelProfile(string Dir, string? Name, string? UserName);

/// The browser's choices: which are installed, the chosen one's profiles, and which profile each address goes to.
public sealed record PanelBrowser
{
    public string? Browser { get; init; }
    public IReadOnlyList<PanelBrowserName>? Installed { get; init; }
    public IReadOnlyList<PanelProfile>? Profiles { get; init; }
    public Dictionary<string, string?>? Resolved { get; init; }
    public string? Says { get; init; }
}

/// All that the accounts and the settings show. `Config` is the backend's own object: read it on the backend's thread, or take `Copy`.
/// One open Claude Code window as the list of sessions says it, in the words of the Windows panel. `Cwd`: its folder, whole;
/// `Peak`: how full its account is; `Continue`: its button's words.
public sealed record PanelSession(string Cwd, string Folder, string Meta, bool Stopped, double? Peak, string Terminal, string? Continue);

public sealed record BackendStatus(int SchemaVersion, double Listed, DockSettings Config, int SwitchDelay, Snapshot? Accounts, Dictionary<string, List<Account>> Providers,
    IReadOnlyList<string> PrimeStatus, IReadOnlyList<PanelGroup> Panel, string Headline)
{
    /// The fresh 5-hour windows that could be started now, "#2 home".
    public IReadOnlyList<string> PrimeReady { get; init; } = [];

    /// The same, with settings of its own: they may be read on any thread.
    public BackendStatus Copy() => this with { Config = Json.Read<DockSettings>(Json.Write(Config))! };
}

public sealed record TurnedOn(bool On, string? Reason = null);
public sealed record TurnsTaken(bool On, IReadOnlyList<string> Files, IReadOnlyList<string> Left);
public sealed record DelaySet(int SwitchDelay);

/// What the backend says by itself, on any thread.
public abstract record BackendEvent(string Event);
public sealed record ReadyEvent(int SchemaVersion) : BackendEvent("ready");
/// `Offer`: a button on the notification and what it does.
public sealed record NotifyEvent(string Title, string Body, (string Label, Action Run)? Offer = null) : BackendEvent("notify");
/// `View` null: what the agents run is not shown.
public sealed record AgentsEvent(PanelView? View) : BackendEvent("agents");
public sealed record SetupEvent(PanelSetup? View) : BackendEvent("setup");
/// What only the menu can do: a sign-in in Terminal, starting with the Mac, asking for the computers again.
public sealed record SignInEvent(string Cli) : BackendEvent("signin");
public sealed record StartupEvent(bool On) : BackendEvent("startup");
/// The accounts were read anew.
public sealed record AccountsEvent() : BackendEvent("accounts");
public sealed record ComputersEvent() : BackendEvent("computers");
/// The accounts are being listed, or that is over: the refresh button turns meanwhile.
public sealed record ListingEvent(bool On) : BackendEvent("listing");
/// A notification's button needs a folder: the app asks for one; `Picked` hears it, on any thread.
public sealed record FolderEvent(string Message, Action<string> Picked) : BackendEvent("folder");
/// The backend itself has ended; only within one program.
public sealed record StoppedEvent(Exception? Why) : BackendEvent("stopped");

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PanelView))]
[JsonSerializable(typeof(PanelSetup))]
[JsonSerializable(typeof(PanelBrowser))]
[JsonSerializable(typeof(List<PanelGroup>))]
[JsonSerializable(typeof(BackendStatus))]
[JsonSerializable(typeof(TurnedOn))]
[JsonSerializable(typeof(TurnsTaken))]
[JsonSerializable(typeof(DelaySet))]
[JsonSerializable(typeof(IReadOnlyList<ClaudeWindow>))]
[JsonSerializable(typeof(ContinueAnswer))]
[JsonSerializable(typeof(KeepAnswer))]
internal sealed partial class PanelJson : JsonSerializerContext;

internal static class PanelTold
{
    public static readonly JsonSerializerOptions Options = new(Json.Options) { TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(PanelJson.Default, Json.Options.TypeInfoResolver) };
    public static string Write<T>(T value) => Json.Write(value, Options);
    public static T? Read<T>(string json) => Json.Read<T>(json, Options);
}
