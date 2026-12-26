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
    public const double WideWidth = ListWidth + AgentsPane.BaseWidth + 10;

    public event Action<AgentWindow>? WindowRequested;

    readonly AgentsPane _agents = new();
    Scroller _agentScroll = null!;
    ColumnDefinition _agentColumn = null!;
    TextBlock _lastRun = null!;
    DispatcherTimer? _clock;
    RunsView? _view;

    /// The card's width with the accounts showing.
    double HomeWidth => _view != null ? WideWidth : ListWidth;
    internal bool Wide => _view != null;
    internal AgentsPane Agents => _agents;
    internal string LastRunText => _lastRun.Text;

    /// The accounts and the agents side by side; each scrolls on its own.
    UIElement TwoColumns()
    {
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new() { Width = new GridLength(ListWidth - 2) });
        columns.ColumnDefinitions.Add(_agentColumn = new() { Width = new GridLength(0) });
        _agentScroll = new Scroller(_agents) { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        _scroll.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(_agentScroll, 1);
        columns.Children.Add(_scroll);
        columns.Children.Add(_agentScroll);
        _lastRun = new TextBlock { FontFamily = Ink.TextFamily, FontSize = Ink.Pt(8), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 1, 60, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        _footer.Children.Add(_lastRun);
        _agents.TerminalClicked += s => SessionTerminalRequested?.Invoke(s);
        _agents.ContinueClicked += s => ContinueRequested?.Invoke(s);
        _agents.WindowClicked += w => WindowRequested?.Invoke(w);
        VisibleChanged += (_, _) => RunClock();
        return columns;
    }

    /// What the agents are doing now; null takes the column away. So does nothing to show: no window open, and no computer
    /// but this one.
    public void ShowAgents(RunsView? view)
    {
        if (_disposed) return;
        if (view is { Windows.Count: 0, Machines.Count: <= 1 }) view = null;
        var widen = (view != null) != (_view != null);
        _view = view;
        if (widen)
        {
            _agentColumn.Width = view != null ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            _agentScroll.Visibility = view != null ? Visibility.Visible : Visibility.Collapsed;
            if (_settings == null && _morph == null) _card.Width = HomeWidth;
            _shown = null; // the Claude windows move between the list and the column
            if (HasContent) Render(_last.Snap, _last.Error, _last.Projects, _last.Sessions, _last.Line);
        }
        if (view == null) { _lastRun.Text = ""; RunClock(); return; }
        _agents.Update(view, TextOf, animate: Visible && Motion.Enabled && !_opening && _settings == null && !widen);
        var look = Look.Current;
        _lastRun.Inlines.Clear();
        // Only what went wrong, and only for a while: a list of finished things is noise.
        if (view.Last is { Ok: false } last && DateTime.UtcNow - last.AtUtc < TimeSpan.FromMinutes(10))
        {
            _lastRun.Inlines.Add(new System.Windows.Documents.Run("✕ ") { Foreground = look.Critical });
            if (last.Window != null) _lastRun.Inlines.Add(new System.Windows.Documents.Run(last.Window + "  ") { Foreground = last.Cli != null ? look.Cli(last.Cli) : look.Soft });
            _lastRun.Inlines.Add(new System.Windows.Documents.Run(last.Text + (DateTime.UtcNow - last.AtUtc is { TotalMinutes: >= 1 } ago ? $" · {Sessions.Age(ago)} ago" : "")) { Foreground = look.Soft });
        }
        ShowStatus();
        RunClock();
    }

    /// The running times move once a second, only while someone can see them.
    void RunClock()
    {
        var on = Visible && _view is { Windows.Count: > 0 };
        if (!on) { _clock?.Stop(); return; }
        if (_clock == null)
        {
            _clock = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromSeconds(1) };
            _clock.Tick += (_, _) => _agents.Tick();
        }
        if (!_clock.IsEnabled) { _agents.Tick(); _clock.Start(); }
    }

    /// "1 stopped at a limit · 1 waiting for you · Mac mini not reachable", then "3 running", ahead of the accounts' own summary.
    (string Needs, string Doing) AgentSummary()
    {
        if (_view is not { } v) return ("", "");
        var stopped = v.Windows.Count(w => w.Claude?.AtLimit == true);
        var waiting = v.Windows.Count(w => w.Window.Status == AgentWindow.Waiting && w.Claude?.AtLimit != true);
        var late = v.Windows.Sum(w => w.Runs.Count(r => v.Known(r) && r.Overdue(DateTime.UtcNow)));
        var away = v.Machines.Where(m => !m.Up).Select(m => $"{m.Name} not reachable");
        return (string.Join(" · ", new[] { stopped > 0 ? $"{stopped} stopped at a limit" : null, waiting > 0 ? $"{waiting} waiting for you" : null, late > 0 ? $"{late} late" : null }.Concat(away).OfType<string>()),
            string.Join(" · ", new[] { v.Active > 0 ? $"{v.Active} running" : null, v.Queued > 0 ? $"{v.Queued} queued" : null }.OfType<string>()));
    }

    /// A Claude window's line: its stop and where it can go on, or the account it runs as when that is not the one in use.
    WindowText TextOf(LiveSession s)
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
        if (s.Account is { } n && Of(n) is { Active: false } other) return new(null, false, null, null, $"account {Summary.Name(other, 16)}");
        return new(null, false, null, null);
    }
}
