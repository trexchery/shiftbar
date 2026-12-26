using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// The flyout's main side: what every agent is doing, with the accounts they do it on to the right of it. Off (`ShowAgents` never
/// called), the flyout is the accounts alone, with the Claude windows listed under them.
internal sealed partial class Flyout
{
    public const double Gap = 16, WideWidth = 2 + Edge + AgentsPane.BaseWidth + Gap + AccountRow.BaseWidth + Edge, CompactWidth = AgentsPane.CompactWidth + 2 * Edge + 2;
    /// The card's height while the agents show, whatever they run: only more accounts, or a smaller screen, change it.
    const double StandardHeight = 690, CompactHeight = 640;

    public event Action<AgentWindow>? WindowRequested;

    readonly AgentsPane _agents = new();
    Scroller _agentScroll = null!;
    ColumnDefinition _agentColumn = null!, _accountColumn = null!;
    Grid _columns = null!, _head = null!;
    readonly ViewSwitch _viewSwitch = new() { Margin = new Thickness(0, 0, 6, 0), Visibility = Visibility.Collapsed };
    bool _compact;
    TextBlock _lastRun = null!;
    DispatcherTimer? _clock;
    RunsView? _view;

    /// The card's width with the accounts showing.
    double HomeWidth => _view == null ? ListWidth : _compact ? CompactWidth : WideWidth;
    bool Split_ => _view != null && !_compact;
    internal bool Wide => _view != null;
    internal AgentsPane Agents => _agents;
    internal string LastRunText => !_footShown.Item2 ? "" : string.Concat(_lastRun.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text));

    /// The accounts and the agents side by side; each scrolls on its own.
    UIElement TwoColumns()
    {
        var columns = _columns = new Grid();
        columns.ColumnDefinitions.Add(_agentColumn = new() { Width = new GridLength(0) });
        columns.ColumnDefinitions.Add(_accountColumn = new() { Width = new GridLength(ListWidth - 2) });
        _agentScroll = new Scroller(_agents) { Steady = true, Visibility = Visibility.Collapsed };
        _scroll.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(_scroll, 1);
        columns.Children.Add(_scroll);
        _head = new Grid { Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 9), Visibility = Visibility.Collapsed };
        _state.HorizontalAlignment = HorizontalAlignment.Left;
        _state.Margin = new Thickness(Edge, 0, 0, 0);
        _head.Children.Add(_state);
        _head.MouseLeftButtonDown += DragWindow;
        DockPanel.SetDock(_head, Dock.Top);
        var agents = new DockPanel { LastChildFill = true };
        agents.Children.Add(_head);
        agents.Children.Add(_agentScroll);
        columns.Children.Add(agents);
        _lastRun = new TextBlock { FontFamily = Ink.TextFamily, FontSize = Ink.Pt(8), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 1, 60, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        _footer.Children.Add(_lastRun);
        _agents.TerminalClicked += s => SessionTerminalRequested?.Invoke(s);
        _agents.ContinueClicked += s => ContinueRequested?.Invoke(s);
        _agents.KeepClicked += s => KeepRequested?.Invoke(s);
        _agents.WindowClicked += w => WindowRequested?.Invoke(w);
        VisibleChanged += (_, _) => RunClock();
        return columns;
    }

    internal IReadOnlyList<(string Text, bool? Warn)> Pills => _state.Words;
    internal StateHead State => _state;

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

    void KeepHeight()
    {
        _columns.MinHeight = _view == null ? 0 : Math.Max(0, Math.Min(_compact ? CompactHeight : StandardHeight, CardCap) - Edge - _footer.Height - 2);
        _agents.Room = _columns.MinHeight - StateHead.Tall - 9;
    }

    /// Lays the card out for what it shows: the accounts alone; beside the agents, on a side of their own with the refresh that
    /// is theirs; or, compact, as a strip over them.
    void Split()
    {
        bool agents = _view != null, two = Split_, home = _settings == null;
        static Visibility If(bool x) => x ? Visibility.Visible : Visibility.Collapsed;
        _accountColumn.Width = new GridLength(agents && _compact ? 0 : two ? AccountRow.BaseWidth + Edge : ListWidth - 2);
        _list.Margin = new Thickness(two ? 0 : Edge, 0, 0, Edge - 5);
        _scroll.Visibility = If(!agents || two);
        _head.Visibility = _state.Visibility = _viewSwitch.Visibility = If(agents);
        _status.Visibility = home ? If(!agents) : Visibility.Hidden;
        _best.Visibility = _add.Visibility = If(!agents || two);
        foreach (var d in _footer.Children.OfType<Border>().Where(b => b.Tag is "divider")) d.Visibility = Visibility.Collapsed;
        ShowFoot();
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
        if (view == null) { ShowStatus(); RunClock(); return; }
        _agents.Update(view, TextOf, animate: Visible && Motion.Enabled && !_opening && _settings == null && !widen);
        if (_morph == null) Split();
        ShowStatus();
        RunClock();
    }

    (string, bool, bool) _footShown;

    /// "Lint the workspace · failed in 48s", in its two halves.
    static (string What, string How) Outcome(string text) => text.LastIndexOf(" · ") is > 0 and var at ? (text[..at], text[(at + 3)..]) : (text, "failed");

    /// Beside the actions: how the accounts are; for a while instead, what an agent's command failed at. (A list of finished things
    /// would be noise.) The accounts alone have their summary at the top.
    void ShowFoot()
    {
        var look = Look.Current;
        var failed = _view?.Last is { Ok: false } l && DateTime.UtcNow - l.AtUtc < TimeSpan.FromMinutes(10) ? l : null;
        var ago = failed != null && DateTime.UtcNow - failed.AtUtc is { TotalMinutes: >= 1 } since ? $" · {Sessions.Age(since)} ago" : "";
        var says = failed != null ? Outcome(failed.Text).What + ago : _view != null ? StatusText : "";
        // What has no room goes whole, the least telling first.
        var before = failed == null ? 0 : Ink.Width($"{Outcome(failed.Text).How}  {failed.Window}  ", 8.25);
        var room = HomeWidth - _icons.DesiredSize.Width - 20 - Edge - before;
        while (Ink.Width(says, 8) > room && says.LastIndexOf(" · ") is > 0 and var last) says = says[..last];
        if (failed != null && room < 100 && Ink.Width(says, 8) > room) says = "";
        if (_footShown == ($"{failed?.Window}|{failed?.Cli}|{says}", failed != null, look.IsDark)) return;
        _footShown = ($"{failed?.Window}|{failed?.Cli}|{says}", failed != null, look.IsDark);
        _lastRun.Inlines.Clear();
        // How it failed first, in red; then which window's, and what.
        if (failed != null) _lastRun.Inlines.Add(new System.Windows.Documents.Run(Outcome(failed.Text).How + "  ") { Foreground = look.Critical, FontWeight = Ink.Strong });
        if (failed?.Window != null) _lastRun.Inlines.Add(new System.Windows.Documents.Run(failed.Window + "  ") { Foreground = failed.Cli != null ? look.Cli(failed.Cli) : look.Soft });
        if (says.Length > 0) _lastRun.Inlines.Add(new System.Windows.Documents.Run(says) { Foreground = failed != null ? look.Soft : look.Muted });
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

    /// "5 working", "2 need you", "1 late": windows, as the lines under it are.
    IReadOnlyList<(string Text, bool? Warn)> AgentWords()
    {
        if (_view is not { } v) return [];
        var now = DateTime.UtcNow;
        var need = v.Windows.Count(w => w.Claude?.AtLimit == true || w.Window.Status == AgentWindow.Waiting);
        int working = v.Windows.Count(w => w.Runs.Any(r => !r.Waiting && v.Known(r)) || w.Runs.Count == 0 && w.Window.Status == AgentWindow.Busy && w.Claude?.AtLimit != true), late = v.Windows.Count(w => w.Runs.Any(r => v.Known(r) && r.Overdue(now)));
        return [(working > 0 ? $"{working} working" : "Nothing working", working > 0 ? false : (bool?)null),
            .. new[] { need > 0 ? need == 1 ? "1 needs you" : $"{need} need you" : null, late > 0 ? $"{late} late" : null }.OfType<string>().Select(t => (t, (bool?)true))];
    }

    /// The one window that waits for its person: the head is that window then. Of several, the head has the number and the list
    /// has them first; so too in the compact view, where the head has no room for it.
    StateHead.Need? OneNeed()
    {
        if (_view is not { } v || _compact || AgentsPane.Needing(v).Take(2).ToList() is not [var w]) return null;
        var name = AgentCard.NameOf(w.Window);
        if (w.Claude is { AtLimit: true } s)
        {
            var said = Said(s);
            return new(w.Window, s, "stopped", name, said.State!.StartsWith("stopped: ") ? said.State[9..] : said.State["stopped ".Length..], said.ContinueLabel ?? "Open", said.ContinueLabel != null);
        }
        return new(w.Window, w.Claude, AgentCard.Since(w.Window) is { Length: > 0 } since ? since : "now", name, "waiting for your answer" + (w.Claude is { } l && TextOf(l).Account is { } on ? " · " + on : ""), "Open", false);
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
        return on != null ? said with { Kept = Summary.Name(on, 16), KeepTip = "Let it switch again" }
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
        if (s.Account is { } n && Of(n) is { Active: false } other) return new(null, false, null, $"on {Summary.Name(other, 16)}");
        return new(null, false, null);
    }
}
