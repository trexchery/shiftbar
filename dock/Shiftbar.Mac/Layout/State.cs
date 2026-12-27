namespace Shiftbar.Mac;

/// All that the panel shows, as it stands now. The backend's types are in dock/Shiftbar.Backend/PanelTypes.cs.
public sealed record PanelState
{
    public IReadOnlyList<PanelGroup> Accounts { get; init; } = [];
    public string? Headline { get; init; }
    /// What the agents run; null: not shown.
    public PanelView? View { get; init; }
    /// The Claude Code windows among them, and what can be done with each.
    public IReadOnlyList<ClaudeWindow> Windows { get; init; } = [];
    /// When the accounts were last read, seconds since 1970; 0: not yet.
    public double Listed { get; init; }
    public PanelSetup? Setup { get; init; }
    /// How things were dragged.
    public Arrangement? Order { get; init; }
    public PanelConfig Config { get; init; } = new();
    /// The longest an automatic switch waits, in seconds.
    public int? SwitchDelay { get; init; }
    public PanelBrowser? Browser { get; init; }
    public Computers? Computers { get; init; }
    /// Accounts that are being removed.
    public IReadOnlySet<Whose> Leaving { get; init; } = new HashSet<Whose>();
    /// The accounts are being read: the refresh button turns.
    public bool Refreshing { get; init; }
    /// The computer that is being connected over SSH.
    public string? Adding { get; init; }
    /// Whether each app's accounts are one row; null: where the agents show.
    public bool? Strip { get; init; }
    public bool Strips => Strip ?? View != null;
    /// Another Claude account has more room than the one in use.
    public bool Better { get; init; }
    /// A newer version, at the top of the settings; null: none, or the person does not want to be told.
    internal Fly.Newer? Newer { get; init; }
    /// "Report a problem": its text, over the whole panel.
    public Problem? Problem { get; init; }
    /// The first start stands in place of the accounts and the agents.
    public bool Welcome => Setup?.Welcome == true;
}

/// The settings the panel has, by the names in the desktop's file; null: the file does not say.
public sealed record PanelConfig
{
    public bool? AutoSwitch { get; init; }
    public bool? AutoSwitchPolicyAccepted { get; init; }
    public bool? AutoSwitchAnyCliAccepted { get; init; }
    public bool? AutoPrime { get; init; }
    public bool? AutoProjectAccount { get; init; }
    public bool? BrowserFollowsAccount { get; init; }
    public bool? CloseOldBrowserWindows { get; init; }
    public bool? OpenBrowserMinimized { get; init; }
    public bool? ShowAgents { get; init; }
    public bool? TakeTurns { get; init; }
    public bool? CodexLiveSwap { get; init; }
    public bool? ReconnectRemoteControl { get; init; }
    public bool? QuotaNotifications { get; init; }
    public bool? CheckForUpdates { get; init; }
    /// Not in the file: whether the login item is there.
    public bool? LaunchAtLogin { get; init; }
    public string? ProviderOrder { get; init; }
    public Dictionary<string, string>? BrowserProfiles { get; init; }

    /// A switch by its name in the file.
    public bool? this[string name] => name switch
    {
        "autoSwitch" => AutoSwitch, "autoPrime" => AutoPrime, "autoProjectAccount" => AutoProjectAccount, "browserFollowsAccount" => BrowserFollowsAccount,
        "closeOldBrowserWindows" => CloseOldBrowserWindows, "openBrowserMinimized" => OpenBrowserMinimized, "showAgents" => ShowAgents, "takeTurns" => TakeTurns, "codexLiveSwap" => CodexLiveSwap,
        "reconnectRemoteControl" => ReconnectRemoteControl, "quotaNotifications" => QuotaNotifications, "launchAtLogin" => LaunchAtLogin,
        "checkForUpdates" => CheckForUpdates,
        "computers" => null,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such setting"),
    };

    /// The same with one switch as it was just set.
    public PanelConfig With(string name, bool on) => name switch
    {
        "autoSwitch" => this with { AutoSwitch = on }, "autoPrime" => this with { AutoPrime = on }, "autoProjectAccount" => this with { AutoProjectAccount = on },
        "browserFollowsAccount" => this with { BrowserFollowsAccount = on }, "closeOldBrowserWindows" => this with { CloseOldBrowserWindows = on },
        "openBrowserMinimized" => this with { OpenBrowserMinimized = on },
        "showAgents" => this with { ShowAgents = on }, "takeTurns" => this with { TakeTurns = on }, "codexLiveSwap" => this with { CodexLiveSwap = on },
        "reconnectRemoteControl" => this with { ReconnectRemoteControl = on }, "quotaNotifications" => this with { QuotaNotifications = on },
        "launchAtLogin" => this with { LaunchAtLogin = on }, "checkForUpdates" => this with { CheckForUpdates = on },
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "no such setting"),
    };

    public static PanelConfig Of(DockSettings s, bool launchAtLogin) => new()
    {
        AutoSwitch = s.AutoSwitch, AutoSwitchPolicyAccepted = s.AutoSwitchPolicyAccepted, AutoSwitchAnyCliAccepted = s.AutoSwitchAnyCliAccepted, AutoPrime = s.AutoPrime,
        AutoProjectAccount = s.AutoProjectAccount, BrowserFollowsAccount = s.BrowserFollowsAccount, CloseOldBrowserWindows = s.CloseOldBrowserWindows, OpenBrowserMinimized = s.OpenBrowserMinimized, ShowAgents = s.ShowAgents,
        TakeTurns = s.TakeTurns, CodexLiveSwap = s.CodexLiveSwap, ReconnectRemoteControl = s.ReconnectRemoteControl, QuotaNotifications = s.QuotaNotifications,
        CheckForUpdates = s.CheckForUpdates, LaunchAtLogin = launchAtLogin, ProviderOrder = s.ProviderOrder, BrowserProfiles = s.BrowserProfiles,
    };
}

/// The text of a problem's report, and whether it is on the clipboard.
public sealed record Problem(string Text, bool Copied);

/// `cswap machines list --json`: the computers that are connected, and those in the SSH settings.
public sealed record Computers
{
    public IReadOnlyList<Computer>? Machines { get; init; }
    public IReadOnlyList<string>? Found { get; init; }
}

public sealed record Computer(string Host, string Name, int? Cores = null);
