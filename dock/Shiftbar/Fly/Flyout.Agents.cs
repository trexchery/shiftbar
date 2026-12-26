using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// The flyout's right-hand side: what every agent is doing, beside the accounts they do it on. Off (`ShowAgents` never
/// called), the flyout is the accounts alone, with the Claude windows listed under them.
internal sealed partial class Flyout
{
    public const double WideWidth = ListWidth + AgentsPane.BaseWidth + 24 + 2, CompactWidth = AgentsPane.CompactWidth + 24 + 2;
    /// The card's height while the agents show, whatever they run: only more accounts, or a smaller screen, change it.
    const double StandardHeight = 720, CompactHeight = 560;

    public event Action<AgentWindow>? WindowRequested;

    readonly AgentsPane _agents = new();
    Scroller _agentScroll = null!;
    ColumnDefinition _agentColumn = null!, _accountColumn = null!;
    Grid _columns = null!;
    readonly ViewSwitch _viewSwitch = new() { Margin = new Thickness(0, 0, 4, 0), Visibility = Visibility.Collapsed };
    bool _compact;
    TextBlock _lastRun = null!, _lastMark = null!;
    DispatcherTimer? _clock;
    RunsView? _view;

    /// The card's width with the accounts showing.
    double HomeWidth => _view == null ? ListWidth : _compact ? CompactWidth : WideWidth;
    bool Split_ => _view != null && !_compact;
    internal bool Wide => _view != null;
    internal AgentsPane Agents => _agents;
    internal string LastRunText => _lastRun.Inlines.Count == 0 ? "" : "✕ " + _lastRun.Text;

    /// The accounts and the agents side by side; each scrolls on its own.
    UIElement TwoColumns()
    {
        var columns = _columns = new Grid();
        columns.ColumnDefinitions.Add(_accountColumn = new() { Width = new GridLength(ListWidth - 2) });
        columns.ColumnDefinitions.Add(_agentColumn = new() { Width = new GridLength(0) });
        _agentScroll = new Scroller(_agents) { Steady = true, Visibility = Visibility.Collapsed };
        _scroll.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(_agentScroll, 1);
        columns.Children.Add(_scroll);
        columns.Children.Add(_agentScroll);
        _lastRun = new TextBlock { FontFamily = Ink.TextFamily, FontSize = Ink.Pt(8), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 1, 60, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        _lastMark = new TextBlock { Text = "✕", FontFamily = Ink.TextFamily, FontSize = Ink.Pt(8), Width = 14, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        _footer.Children.Add(_lastRun);
        _footer.Children.Add(_lastMark);
        _agents.TerminalClicked += s => SessionTerminalRequested?.Invoke(s);
        _agents.ContinueClicked += s => ContinueRequested?.Invoke(s);
        _agents.KeepClicked += s => KeepRequested?.Invoke(s);
        _agents.WindowClicked += w => WindowRequested?.Invoke(w);
        VisibleChanged += (_, _) => RunClock();
        return columns;
    }

    internal IReadOnlyList<(string Text, bool? Warn)> Pills => _pills.Pills;

    /// The person chose the other view (true: compact).
    public event Action<bool>? ViewChanged;
    internal ViewSwitch ViewSwitch => _viewSwitch;
    public bool Compact => _compact;

    /// Goes to the compact view or back: the card takes its new shape on the settling curve while the new content fades in.
    public void SetCompact(bool compact)
    {
        if (_compact == compact) return;
        FinishMorph();
        FinishReshape();
        double w0 = _card.ActualWidth, h0 = _card.ActualHeight;
        _compact = _agents.Compact = _viewSwitch.Compact = compact;
        _agentScroll.ResetScroll();
        if (_view != null) _agents.Update(_view, TextOf, animate: false);
        Split();
        ShowStatus();
        if (_view == null || _settings != null) return;
        _card.Width = HomeWidth;
        if (!Motion.Enabled || !Visible || w0 <= 0) return;
        _card.Height = double.NaN;
        _card.Measure(new Size(HomeWidth, CardCap));
        double w1 = HomeWidth, h1 = Math.Min(_card.DesiredSize.Height, CardCap), t0 = Motion.Now;
        _reshaping = true;
        Frames.Run(_accounts, now =>
        {
            var p = Math.Clamp((now - t0) / Motion.Normal, 0, 1);
            var e = Motion.Settle(p);
            _card.Width = w0 + (w1 - w0) * e;
            _card.Height = h0 + (h1 - h0) * e;
            _accounts.Opacity = Motion.Fade(p);
            if (p < 1) return true;
            FinishReshape();
            return false;
        });
    }

    bool _reshaping;

    void FinishReshape()
    {
        if (!_reshaping) return;
        _reshaping = false;
        Frames.Stop(_accounts);
        _accounts.Opacity = 1;
        _card.Width = HomeWidth;
        _card.Height = double.NaN;
    }

    void KeepHeight() => _columns.MinHeight = _view == null ? 0 : Math.Max(0, Math.Min(_compact ? CompactHeight : StandardHeight, CardCap) - _header.Height - _footer.Height - 2);

    /// Lays the card out for what it shows: the accounts alone; beside the agents, on a side of their own with the refresh that
    /// is theirs; or, compact, as a strip over the runs.
    void Split()
    {
        bool agents = _view != null, two = Split_, home = _settings == null;
        static Visibility If(bool x) => x ? Visibility.Visible : Visibility.Collapsed;
        _accountColumn.Width = new GridLength(agents && _compact ? 0 : ListWidth - 2);
        _scroll.Visibility = If(!agents || two);
        _rail.Visibility = If(two && home);
        _pills.Visibility = _viewSwitch.Visibility = If(agents && home);
        _rail.Opacity = _pills.Opacity = 1;
        Canvas.SetLeft(_pills, two ? ListWidth + 12 : 14);
        _logo.Visibility = _title.Visibility = If(!agents || two || !home);
        _status.Visibility = home ? If(!agents || two) : Visibility.Hidden;
        _best.Visibility = _add.Visibility = If(!agents || two || !home);
        _refresh.HorizontalAlignment = two ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        _refresh.Margin = two ? new Thickness(ListWidth - 2 - 8 - 34, 4, 0, 0) : new Thickness(0, 7, 8, 0);
        // Its cross under the lights of the cards, its words under theirs.
        var column = two ? ListWidth - 2 + 12.0 : 12;
        _lastMark.Margin = new Thickness(column + 17 - 7, 1, 0, 0);
        _lastMark.Visibility = If(_lastRun.Inlines.Count > 0);
        _lastMark.Foreground = Look.Current.Critical;
        _lastRun.Margin = new Thickness(column + (two ? 31 : 29), 1, two ? 14 : 60, 0);
        foreach (var d in _footer.Children.OfType<Border>().Where(b => b.Tag is "divider"))
        {
            d.Visibility = If(!two || _lastRun.Inlines.Count > 0);
            d.Margin = new Thickness(two ? ListWidth - 2 : agents ? 0 : 8, 0, agents ? 0 : 8, 0);
        }
        // With nothing to say at its foot, the agents' side goes all the way down.
        _agentScroll.Margin = new Thickness(0, 0, 0, two && _lastRun.Inlines.Count == 0 ? -_footer.Height : 0);
        _frame.Background = agents && home ? Look.Current.Ground : null;
        KeepHeight();
        LayoutHeader();
    }

    /// What the agents are doing now; null takes the column away. It first comes with something to show: a window open, or
    /// another computer.
    public void ShowAgents(RunsView? view)
    {
        if (_disposed) return;
        if (view is { Windows.Count: 0, Machines.Count: <= 1 } && _view == null) view = null; // once open, it stays: a card that comes and goes is no steadier
        var widen = (view != null) != (_view != null);
        _view = view;
        if (widen)
        {
            _agentColumn.Width = view != null ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            _agentScroll.Visibility = view != null ? Visibility.Visible : Visibility.Collapsed;
            if (_settings == null && _morph == null) _card.Width = HomeWidth;
            Split();
            _shown = null; // the Claude windows move between the list and the column
            if (HasContent) Render(_last.Snap, _last.Error, _last.Projects, _last.Sessions, _last.Line);
        }
        if (view == null) { _lastRun.Text = ""; ShowStatus(); RunClock(); return; }
        _agents.Update(view, TextOf, animate: Visible && Motion.Enabled && !_opening && _settings == null && !widen);
        var look = Look.Current;
        _lastRun.Inlines.Clear();
        // Only what went wrong, and only for a while: a list of finished things is noise.
        if (view.Last is { Ok: false } last && DateTime.UtcNow - last.AtUtc < TimeSpan.FromMinutes(10))
        {
            if (last.Window != null) _lastRun.Inlines.Add(new System.Windows.Documents.Run(last.Window + "  ") { Foreground = last.Cli != null ? look.Cli(last.Cli) : look.Soft });
            _lastRun.Inlines.Add(new System.Windows.Documents.Run(last.Text + (DateTime.UtcNow - last.AtUtc is { TotalMinutes: >= 1 } ago ? $" · {Sessions.Age(ago)} ago" : "")) { Foreground = look.Soft });
        }
        if (_morph == null) Split();
        ShowStatus();
        RunClock();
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

    /// "5 running", "2 need you", "1 late": the whole of it in one look.
    IReadOnlyList<(string Text, bool? Warn)> AgentPills()
    {
        if (_view is not { } v) return [];
        var need = v.Windows.Count(w => w.Claude?.AtLimit == true || w.Window.Status == AgentWindow.Waiting);
        var late = v.Windows.Sum(w => w.Runs.Count(r => v.Known(r) && r.Overdue(DateTime.UtcNow)));
        return [(v.Active > 0 ? $"{v.Active} running" : "Nothing running", v.Active > 0 ? false : (bool?)null),
            .. new[] { need > 0 ? need == 1 ? "1 needs you" : $"{need} need you" : null, late > 0 ? $"{late} late" : null }.OfType<string>().Select(t => (t, (bool?)true))];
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
        if (moving != null) said = said with { Account = (on != null ? "moves back to " : "moves to ") + Summary.Name(moving, 16) + (s.Status == "idle" ? "" : " when done") };
        return on != null ? said with { Kept = Summary.Name(on, 16), KeepTip = $"Stays on {on.ShortName}, whatever Shiftbar switches to.\nClick to let it follow switches again." }
            : said with { KeepTip = "Keep this window on its account:\nit is left out when Shiftbar switches." };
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
            var state = (who != null ? $"stopped: {Summary.Name(who, 16)} hit its limit" : "stopped at a limit") + (s.Stop.Limit?.ResetsAt is { } r && r > now ? $" · resets {Format.When(r, now)}" : "");
            return on != null ? new(state, true, $"Continue on account {Summary.Name(on, 16)}", $"Open a new terminal in this folder on {on.ShortName} with the conversation resumed. This window stays open.")
                : s.ContinueIn is { } cli ? new(state, true, $"Continue in {ProviderCli.Title(cli)}", $"No Claude account has room. Open {ProviderCli.Title(cli)} in this folder with notes from this session (not a resume). This window stays open.")
                : new(state, true, null, null);
        }
        if (s.Account is { } n && Of(n) is { Active: false } other) return new(null, false, null, null, $"on {Summary.Name(other, 16)}");
        return new(null, false, null, null);
    }
}
