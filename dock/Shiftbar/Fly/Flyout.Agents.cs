using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// The flyout's one page: every account, and what every agent is doing.
/// Off (`ShowAgents` never called), the flyout is the accounts alone, with the Claude windows listed under them.
internal sealed partial class Flyout
{
    /// The card's height while the agents show, whatever they run: only a smaller screen changes it.
    const double AgentsHeight = Measures.Tall;

    public event Action<AgentWindow>? WindowRequested;
    /// Accounts or computers were dragged elsewhere: `Order`, which says how they stand now, is to be saved.
    public event Action? Arranged;
    public Arrangement Order { get => _agents.Order; set => _agents.Order = value; }

    Setup? _setup;
    /// The person is at the other computer, or about to be: the panel stays open, also when it loses the focus.
    bool _held;

    /// The setup's questions, right in the list.
    public Setup? Setup
    {
        get => _setup;
        set
        {
            _setup = value;
            if (value != null) value.Changed += () => BeginInvoke(() => { if (!_disposed) ShowSetup(); });
            ShowSetup();
        }
    }

    /// What is asked now; the list is there as soon as anything is.
    internal void ShowSetup()
    {
        var (clis, now) = (_setup?.Clis, _setup?.Now);
        var holds = now?.Holds == true;
        if (holds != _held) { HoldOpen += holds ? 1 : -1; if (holds) _agentScroll.ResetScroll(); }
        _held = holds;
        _agents.ShowSetup(clis, now, _setup?.Welcome == true);
        (_says, var foot) = (now?.Says, now?.Foot);
        if (now == null && _hint == Hint.Asks) foot = KeepButton;
        if (_foot.Tag as SetupButton != foot)
        {
            if (_footPill != null) _foot.Children.Remove(_footPill);
            _footPill = null;
            _foot.Tag = foot;
            if (foot != null)
            {
                _footPill = new Pill(foot.Text, foot.Primary ? PillStyle.Primary : PillStyle.Subtle, height: 26);
                _footPill.Width = Math.Max(54, _footPill.Width);
                _footPill.Click += () => { if (foot == KeepButton) KeepPlace(); else _setup?.Press(foot.Do); };
                _foot.Children.Add(_footPill);
            }
        }
        if (_view == null && _seen != null && (now != null || clis != null)) ShowAgents(_seen);
        ShowFoot();
    }

    /// At the right of the foot.
    readonly Grid _foot = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, Edge, 0) };
    Pill? _footPill;
    internal Pill? FootButton => _footPill;
    string? _says;
    /// The last that was heard of the agents, shown or not.
    RunsView? _seen;

    readonly AgentsPane _agents = new();
    Scroller _agentScroll = null!;
    internal Scroller AgentScroller => _agentScroll;
    ColumnDefinition _agentColumn = null!, _accountColumn = null!;
    Grid _columns = null!;
    TextBlock _lastRun = null!;
    DispatcherTimer? _clock;
    RunsView? _view;

    /// The agents show, or the settings, not the accounts alone.
    bool Agents_ => _view != null || SettingsOpen;
    internal bool HasAgents => _view != null;
    internal AgentsPane Agents => _agents;
    internal string LastRunText => !_footShown.Item2 && _hint == Hint.None ? "" : string.Concat(_lastRun.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text));

    /// The accounts and the agents, one of them at a time; each scrolls on its own.
    UIElement TwoColumns()
    {
        var columns = _columns = new Grid();
        columns.ColumnDefinitions.Add(_agentColumn = new() { Width = new GridLength(0) });
        columns.ColumnDefinitions.Add(_accountColumn = new() { Width = new GridLength(ListWidth - 2) });
        _agentScroll = new Scroller(_agents) { Steady = true, Edges = new Deck(_agents, () => _agents.Edged), Visibility = Visibility.Collapsed };
        _scroll.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(_scroll, 1);
        columns.Children.Add(_scroll);
        columns.Children.Add(_agentScroll);
        _lastRun = new TextBlock { FontFamily = Ink.TextFamily, FontSize = Ink.Pt(9), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 1, 60, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        _footer.Children.Add(_lastRun);
        _footer.Children.Add(_foot);
        _agents.TerminalClicked += s => SessionTerminalRequested?.Invoke(s);
        _agents.ContinueClicked += s => ContinueRequested?.Invoke(s);
        _agents.KeepClicked += s => KeepRequested?.Invoke(s);
        _agents.WindowClicked += w => WindowRequested?.Invoke(w);
        _agents.Strip.SwitchClicked += a => SwitchRequested?.Invoke(a);
        _agents.Strip.Act += (a, act) => AccountAction?.Invoke(a, act);
        VisibleChanged += (_, _) => { RunClock(); if (!Visible) _setup?.Leave(); }; // nobody is left to compare numbers
        _agents.Arranged += () => Arranged?.Invoke();
        _agents.Settled += piece => _agentScroll.Rest(piece);
        _agents.Sight = () => (_agentScroll.Offset, _agentScroll.ActualHeight);
        _agents.Scroll = _agentScroll.Creep;
        _agents.SetupPressed += what => _setup?.Press(what);
        return columns;
    }

    void KeepHeight()
    {
        var header = Agents_ ? Edge : 54;
        if (_growing) return;
        _columns.MinHeight = !Agents_ ? 0 : Math.Max(0, Math.Min(AgentsHeight, CardCap) - header - _footer.Height - 2);
        _columns.MaxHeight = !Agents_ ? double.PositiveInfinity : _columns.MinHeight;
    }

    /// Lays the card out for what it shows: the agents, or the accounts.
    void Split()
    {
        var agents = Agents_;
        static Visibility If(bool x) => x ? Visibility.Visible : Visibility.Collapsed;
        _agentColumn.Width = agents ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        _accountColumn.Width = new GridLength(agents ? 0 : ListWidth - 2);
        _scroll.Visibility = If(!agents);
        _agentScroll.Visibility = If(agents);
        _status.Visibility = If(!agents);
        foreach (var d in _footer.Children.OfType<Border>().Where(b => b.Tag is "divider")) d.Visibility = Visibility.Collapsed;
        ShowFoot();
        KeepHeight();
        LayoutHeader();
    }

    /// What the agents are doing now; null leaves the accounts alone. It first comes with something to show: a window open, another
    /// computer, or a question of the setup.
    public void ShowAgents(RunsView? view)
    {
        if (_disposed) return;
        _seen = view;
        StayOnTop();
        if (view is { Windows.Count: 0, Machines.Count: <= 1 } && _view == null && _setup?.Now == null && _setup?.Clis == null) view = null; // once open, it stays: a card that comes and goes is no steadier
        var first = (view != null) != (_view != null);
        _view = view;
        if (first)
        {
            Split();
            _shown = null; // the Claude windows move between the list and the agents
            if (HasContent) Render(_last.Snap, _last.Error, _last.Projects, _last.Sessions, _last.Line);
        }
        if (view == null) { ShowStatus(); RunClock(); return; }
        _agents.Update(view, TextOf, animate: Visible && Motion.Enabled && !_opening && !SettingsOpen && !first);
        Split();
        ShowStatus();
        RunClock();
    }

    (string, bool, bool) _footShown;
    Pill? _footBeside;

    /// "Lint the workspace · failed in 48s", in its two halves.
    static (string What, string How) Outcome(string text) => text.LastIndexOf(" · ") is > 0 and var at ? (text[..at], text[(at + 3)..]) : (text, "failed");

    /// Beside the actions: how the accounts are; for a while instead, what an agent's command failed at. (A list of finished things
    /// would be noise.) The accounts alone have their summary at the top.
    void ShowFoot()
    {
        var look = Look.Current;
        var hint = _hint == Hint.None || _setup?.Now != null ? null : _hint == Hint.Asks ? SettingsList.Names.WentUp : SettingsList.Names.Stays;
        var failed = hint == null && Agents_ && _view?.Last is { Ok: false } l && DateTime.UtcNow - l.AtUtc < TimeSpan.FromMinutes(10) ? l : null;
        var ago = failed != null && DateTime.UtcNow - failed.AtUtc is { TotalMinutes: >= 1 } since ? $" · {Sessions.Age(since)} ago" : "";
        var says = failed != null ? Outcome(failed.Text).What + ago : hint ?? _says ?? (Agents_ ? StatusText : ""); // the accounts have it at the top
        // What has no room goes whole, the least telling first.
        var before = failed == null ? 0 : Ink.Width($"{Outcome(failed.Text).How}  {failed.Window}  ", 9.3);
        var room = ListWidth - _icons.DesiredSize.Width - 20 - Edge - before - (_footPill != null ? _footPill.Width + 10 : 0);
        while (Ink.Width(says, 9) > room && says.LastIndexOf(" · ") is > 0 and var last) says = says[..last];
        if (failed != null && room < 100 && Ink.Width(says, 9) > room) says = "";
        if (_footShown == ($"{failed?.Window}|{failed?.Cli}|{says}", failed != null, look.IsDark) && _footPill == _footBeside) return;
        _footBeside = _footPill;
        _footShown = ($"{failed?.Window}|{failed?.Cli}|{says}", failed != null, look.IsDark);
        _lastRun.Inlines.Clear();
        // How it failed first, in red; then which window's, and what.
        if (failed != null) _lastRun.Inlines.Add(new System.Windows.Documents.Run(Outcome(failed.Text).How + "  ") { Foreground = look.Critical, FontWeight = Ink.Strong });
        if (failed?.Window != null) _lastRun.Inlines.Add(new System.Windows.Documents.Run(failed.Window + "  ") { Foreground = failed.Cli != null ? look.Cli(failed.Cli) : look.Soft });
        if (says.Length > 0) _lastRun.Inlines.Add(new System.Windows.Documents.Run(says) { Foreground = hint != null ? look.Ok : failed != null ? look.Soft : look.Muted, FontWeight = hint != null ? Ink.Strong : System.Windows.FontWeights.Normal });
        _lastRun.Foreground = look.Muted;
        LayoutHeader();
    }

    /// The running times move once a second, only while someone can see them.
    void RunClock()
    {
        var on = Visible && _view is { Windows.Count: > 0 };
        _agents.Live = on && Motion.Enabled;
        if (!on) { _clock?.Stop(); return; }
        if (_clock == null)
        {
            _clock = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromSeconds(1) };
            _clock.Tick += (_, _) => _agents.Tick();
        }
        if (!_clock.IsEnabled) { _agents.Tick(); _clock.Start(); }
    }

    /// A Claude window's line: its stop and where it can go on, or the account it runs as when that is not the one in use.
    /// The pin on a Claude window was clicked; and, for a window, the account it stays on and the one it is about to be reopened on.
    public event Action<LiveSession>? KeepRequested;
    public Func<LiveSession, (Account? On, Account? Moving)>? KeptOf { get; set; }

    /// The cards again, with what changed about them here.
    public void RefreshAgents() { if (_view != null) ShowAgents(_view); }

    WindowText TextOf(LiveSession s)
    {
        var said = Said(s);
        if (!OperatingSystem.IsWindows() || KeptOf == null) return said;
        var (on, moving) = KeptOf(s);
        if (moving != null) said = said with { Account = (on != null ? "moves back to " : "moves to ") + moving.Email + (s.Status == "idle" ? "" : " when done") };
        return on != null ? said with { Kept = on.Email, KeepTip = "Let it switch again" }
            : said with { KeepTip = "Keep on this account" };
    }

    WindowText Said(LiveSession s)
    {
        var accounts = _last.Snap?.Accounts ?? [];
        Account? Of(int? n) => n is { } k ? accounts.FirstOrDefault(a => a.Number == k) : null;
        var now = DateTimeOffset.Now;
        if (s.AtLimit)
        {
            var on = Of(s.ContinueOn);
            var who = Of(s.Stop!.Account);
            var state = (who != null ? $"stopped: {who.Email} hit its limit" : "stopped at a limit") + (s.Stop.Limit?.ResetsAt is { } r && r > now ? $" · resets {Format.When(r, now)}" : "");
            var brief = s.Stop.Limit?.ResetsAt is { } back && back > now ? "back in " + Format.Left(back, now) : "at its limit";
            return (on != null ? new WindowText(state, true, "Continue")
                : s.ContinueIn is { } cli ? new(state, true, $"Continue in {ProviderCli.Title(cli)}")
                : new(state, true, null)) with { Brief = brief };
        }
        if (s.Account is { } n && Of(n) is { Active: false } other) return new(null, false, null, $"on {other.Email}");
        return new(null, false, null);
    }
}
