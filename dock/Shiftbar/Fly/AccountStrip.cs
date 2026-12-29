using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Shiftbar.Fly;

/// Every account, a row for each app: the one in use with both its limits, each resting one a tile whose two columns show the
/// same. A tile that is clicked stretches open in its place while the others draw in; a second click unfolds its details below.
internal sealed class AccountStrip : StackPanel
{
    readonly Dictionary<string, (AppRow Row, AccountTools Under)> _apps = [];
    Func<Account, IReadOnlyList<ProjectMapping>?> _projects = _ => null;
    readonly DispatcherTimer _back;

    public event Action<Account>? SwitchClicked;
    public event Action<Account, string>? Act;
    public Func<Account, IReadOnlyList<BrowserChoice>?>? Browsers;
    /// How long after the pointer has gone an account that was looked at makes way for the one in use again.
    internal static readonly TimeSpan Stay = TimeSpan.FromSeconds(6);

    public AccountStrip()
    {
        _back = new DispatcherTimer(DispatcherPriority.Background) { Interval = Stay };
        _back.Tick += (_, _) => { _back.Stop(); foreach (var (row, _) in _apps.Values) if (row.Unfolded == null) row.Open(null); };
        MouseEnter += (_, _) => _back.Stop();
        MouseLeave += (_, _) => { if (_apps.Values.Any(a => a.Row.Away)) { _back.Stop(); _back.Start(); } };
    }

    internal IEnumerable<AppRow> Apps => Children.OfType<AppRow>();
    /// The rows alone, whatever is unfolded under them.
    public double Tall => Math.Max(0, Apps.Count() * (AppRow.Tall + AppRow.Gap) - AppRow.Gap);

    /// The order the person dragged the rows and tiles into.
    public Arrangement Order { get; set; } = new();
    /// The apps as they stand, top to bottom.
    internal IReadOnlyList<string> Providers => [.. Apps.Select(r => _apps.First(a => a.Value.Row == r).Key)];

    /// Puts the rows where they belong; those that move glide there.
    internal void Sort(IReadOnlyList<string> providers, bool animate)
    {
        if (providers.SequenceEqual(Providers)) return;
        double Seen(AppRow r) => r.TranslatePoint(default, this).Y - r.Tuck.Y;
        var was = animate ? Apps.ToDictionary(r => r, Seen) : [];
        Children.Clear();
        foreach (var p in providers) { Children.Add(_apps[p].Row); Children.Add(_apps[p].Under.Sheet); }
        if (!animate) return;
        UpdateLayout();
        foreach (var r in Apps) if (was.TryGetValue(r, out var y)) Slide.Glide(r.Shift, y - Seen(r) + r.Shift.Y);
    }

    /// `accounts`: each app's, the app's own order. `animate`: what changed moves to its new place.
    public void Update(IReadOnlyList<Account> accounts, Func<Account, IReadOnlyList<ProjectMapping>?> projects, bool animate)
    {
        _projects = projects;
        var groups = Arrangement.Show(accounts.GroupBy(a => a.Provider), g => g.Key, Order.Apps);
        foreach (var gone in _apps.Keys.Except(groups.Select(g => g.Key)).ToList())
        {
            Children.Remove(_apps[gone].Row); Children.Remove(_apps[gone].Under.Sheet);
            _apps.Remove(gone);
        }
        foreach (var g in groups)
        {
            if (!_apps.TryGetValue(g.Key, out var app))
            {
                _apps[g.Key] = app = (new AppRow { Width = Width }, new AccountTools { Browsers = a => Browsers?.Invoke(a) });
                var (row, under) = app;
                under.Alone = _ => row.Accounts.Count == 1;
                row.SwitchClicked += a => SwitchClicked?.Invoke(a);
                under.Act += (a, act) => Act?.Invoke(a, act);
                row.MenuAsked += a => { row.Open(a.Number); row.Fold(true); };
                row.UnfoldChanged += () =>
                {
                    if (row.Unfolded != null) foreach (var (other, _) in _apps.Values) if (other != row) other.Fold(false); // one at a time
                    Unfold(row, under, true);
                };
                under.Sheet.RenderTransform = row.Shift; // what is unfolded goes with it
                under.Sheet.Margin = new Thickness(0, -1, 0, 0);
                under.Sheet.Stepped += Frame;
                Children.Add(row); Children.Add(under.Sheet);
            }
            app.Row.Update([.. Arrangement.Show(g.OrderBy(a => a.Number), Arrangement.Key, Order.Accounts).OrderByDescending(a => a.Active)], animate);
            if (app.Under.Of != null || app.Row.Unfolded != null) Unfold(app.Row, app.Under, animate);
        }
        Sort([.. groups.Select(g => g.Key)], animate);
    }

    /// The account in use shows again in every row, and nothing is unfolded.
    public void Reset()
    {
        _back.Stop();
        foreach (var (row, under) in _apps.Values) { row.Open(null, false); row.Fold(false); under.Show(null, animate: false); }
    }

    /// Esc: what is typed or asked under an account is given up, else what is unfolded folds; false: nothing is.
    public bool Leave()
    {
        foreach (var (row, under) in _apps.Values) if (under.Leave()) return true;
        foreach (var (row, _) in _apps.Values) if (row.Unfolded != null) { row.Fold(false); return true; }
        return false;
    }

    /// Whether an account is unfolded, and whether a name is being typed there.
    public bool Unfolded => _apps.Values.Any(a => a.Row.Unfolded != null);
    public bool Busy => _apps.Values.Any(a => a.Under.Busy);

    /// Looked at, and left: what is unfolded folds, and the account in use shows again.
    public void FoldAway()
    {
        foreach (var (row, _) in _apps.Values) if (row.Unfolded != null) { row.Fold(false); row.Open(null); }
    }

    public void Refused() { foreach (var (_, under) in _apps.Values) under.Refused(); }

    internal AccountTools ToolsOf(string provider) => _apps[provider].Under;

    void Unfold(AppRow row, AccountTools under, bool animate) => under.Show(row.Unfolded, row.Unfolded is { } a ? _projects(a) : null, animate);

    // ---- The card around the account that is open ----

    /// How far the card reaches past what is on it, and how far others stay from the card.
    const double Rim = 6, Off = 8;
    /// The air under the last line: the card's rim, and the way to the next row.
    internal const double Under = Rim + Off;
    /// How far each card is unfolded, 0 to 1, and how tall it was when it last was open.
    readonly Dictionary<AppRow, (double Part, double Full)> _cards = [];
    internal double CardOf(string provider) => _cards.GetValueOrDefault(_apps[provider].Row).Part;

    /// The account and what can be done with it stand on one card; the other accounts step back while it is open.
    void Frame()
    {
        foreach (var (row, under) in _apps.Values)
        {
            var full = under.Sheet.Full > 0 ? under.Sheet.Full : _cards.GetValueOrDefault(row).Full;
            var part = full > 0 && under.Sheet.Visibility == Visibility.Visible ? Math.Clamp(under.Sheet.Height / full, 0, 1) : 0;
            _cards[row] = (part, full);
            row.Margin = new Thickness(0, Math.Round((Rim + Off - AppRow.Gap) * part), 0, AppRow.Gap);
            row.Spread = part;
        }
        var most = _cards.Where(c => _apps.Values.Any(a => a.Row == c.Key)).Select(c => c.Value.Part).DefaultIfEmpty().Max();
        foreach (var (row, _) in _apps.Values) row.Opacity = 1 - 0.32 * Math.Max(0, most - _cards[row].Part);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var look = Look.Current;
        foreach (var (row, under) in _apps.Values)
        {
            if (_cards.GetValueOrDefault(row).Part is not (> 0 and var part)) continue;
            var top = row.TranslatePoint(default, this).Y;
            var tall = AppRow.Tall + AppRow.Gap - 1 + under.Sheet.Height - Off * part;
            dc.PushOpacity(part);
            dc.DrawRoundedRectangle(look.Trough, new Pen(look.BoxEdge, 1), new Rect(-Rim + 0.5, top - Rim + 0.5, Width + 2 * Rim - 1, Math.Max(0, tall + Rim - 1)), Bar.Corner + Rim - 1, Bar.Corner + Rim - 1);
            dc.Pop();
        }
    }

    public void Restyle() { InvalidateVisual(); foreach (var (row, under) in _apps.Values) { row.InvalidateVisual(); under.Sheet.Restyle(); } }
}

/// One app's accounts on one line.
internal sealed class AppRow : Drawn, IEdged
{
    /// The foot of the one limit's bar and the top of the other's.
    public double EdgeY => Tall / 2 - Deck.Edge / 2;
    public TranslateTransform Tuck { get; } = new();
    /// On its way to another place among the rows.
    public TranslateTransform Shift { get; } = new();
    public double Moving => Shift.Y;
    /// How far it is unfolded, 0 to 1: the accounts beside the open one step back.
    public double Spread { get => _spread; set { if (_spread == value) return; _spread = value; InvalidateVisual(); } }
    double _spread;
    double _seen = 1;
    public double Seen { get => _seen; set { if (_seen == value) return; _seen = value; InvalidateVisual(); } }

    public const double Tall = Measures.TileTall, Gap = Measures.Gap;
    const double Tile = Measures.Tile, TextX = 92, Pad = 12, Moves = 340;
    /// Quick away, a breath past its place, then at rest.
    static readonly Func<double, double> Spring = Motion.Bezier(0.3, 1.22, 0.4, 1);

    /// An account's tile: where it is and how wide, and what it filled before its last reading.
    sealed class Slot
    {
        public required Account A;
        public List<Meter> Meters = [];
        /// How wide it is, or last was, told in full: its words keep their places while it stretches and draws in.
        public double Full;
        public Tween X, W, Wash = new(1), Roll = new(1);
        public Tween[] Fill = [];
        public string[] Was = [];
        public bool Placed;
    }

    IReadOnlyList<Account> _accounts = [];
    readonly Dictionary<int, Slot> _slots = [];
    int? _open; // null: the one in use
    bool _unfolded, _downLeft, _downRight;
    int? _hot, _down;
    bool _onSwitch;
    int? _switching;
    DateTime _switchingAt;
    string _shown = "";

    public event Action<Account>? SwitchClicked;
    public event Action<Account>? MenuAsked;
    public event Action? UnfoldChanged;

    public AppRow()
    {
        Height = Tall;
        RenderTransform = new TransformGroup { Children = { Shift, Tuck } };
        Margin = new Thickness(0, 0, 0, Gap);
        HorizontalAlignment = HorizontalAlignment.Left;
        Cursor = Cursors.Hand;
        Keyboardable();
    }

    internal IReadOnlyList<Account> Accounts => _accounts;
    /// The account that is told in full.
    internal Account Opened => _accounts.FirstOrDefault(a => a.Number == _open) ?? _accounts[0];
    internal bool Away => Opened != _accounts[0] && !_unfolded;
    internal Account? Unfolded => _unfolded ? Opened : null;
    /// Where an account is to be, and how wide.
    internal (double X, double W) PlaceOf(int number) => (_slots[number].X.Target, _slots[number].W.Target);
    internal (string First, string Second, string Extra) Says { get; private set; }

    /// True when anything it shows has changed.
    public bool Update(IReadOnlyList<Account> accounts, bool animate)
    {
        var now = DateTimeOffset.Now;
        var meters = accounts.Select(a => AccountFacts.Meters(a, now)).ToList();
        var shown = string.Join('\n', accounts.Select((a, i) => $"{a.Number}|{a.Active}|{a.Email}|{a.Alias}|{a.Disabled}|{string.Join('~', meters[i])}|{AccountFacts.Meta(a).Text}|{AccountFacts.Hidden(a)}|{Look.Current.IsDark}"));
        if (shown == _shown) return false;
        // While a tile is in the hand, it and the others stay as the hand has put them.
        if (_held != null) accounts = Arrangement.Show(accounts, a => $"{a.Number}", [.. _accounts.Select(a => $"{a.Number}")]).OrderByDescending(a => a.Active).ToList();
        var inUse = _accounts.FirstOrDefault(a => a.Active)?.Number;
        var unfolded = Unfolded?.Number;
        (_accounts, _shown) = (accounts, shown);
        foreach (var gone in _slots.Keys.Except(accounts.Select(a => a.Number)).ToList()) _slots.Remove(gone);
        for (var i = 0; i < accounts.Count; i++)
        {
            var a = accounts[i];
            if (!_slots.TryGetValue(a.Number, out var s)) _slots[a.Number] = s = new() { A = a };
            var (before, m) = (s.Meters, meters[i]);
            (s.A, s.Meters) = (a, m);
            if (before.Count != m.Count) { s.Fill = [.. m.Select(x => new Tween(x.Pct ?? 0))]; s.Was = new string[m.Count]; }
            else if (before.Zip(m).Any(p => Figure(p.First) != Figure(p.Second)))
            {
                for (var k = 0; k < m.Count; k++)
                {
                    s.Was[k] = Figure(before[k]);
                    if (animate) s.Fill[k].Set(m[k].Pct ?? 0, 420, Motion.Settle); else s.Fill[k].Snap(m[k].Pct ?? 0);
                }
                if (animate) s.Roll.From(0, 1, 320, Motion.Settle);
            }
        }
        // Switched: the new one glides to the first place, and its app's colour washes over it once.
        if (accounts.FirstOrDefault(a => a.Active) is { } on && on.Number != inUse)
        {
            if (_open == on.Number || inUse != null) { _open = unfolded == on.Number ? null : unfolded; _switching = null; } // whose tools are open stays open
            if (inUse != null && animate) _slots[on.Number].Wash.From(0, 1, 520, Motion.Enter);
        }
        if (_open is { } o && !_slots.ContainsKey(o)) { _open = null; _unfolded = false; }
        Lay(animate);
        return true;
    }

    /// Tells `number` in full, in its place; null: the one in use.
    public void Open(int? number, bool animate = true)
    {
        if (_accounts.Count == 0) return;
        if (number == _accounts[0].Number) number = null;
        var was = Unfolded;
        if (!animate) _unfolded = false;
        if (_open == number && was == Unfolded) return;
        _open = number;
        Lay(animate);
        if (Unfolded != was) UnfoldChanged?.Invoke();
    }

    /// The details of the one that is told in full.
    public void Fold(bool open)
    {
        if (_unfolded == open) return;
        _unfolded = open;
        UnfoldChanged?.Invoke();
        InvalidateVisual();
    }

    void Lay(bool animate)
    {
        var (n, opened) = (_accounts.Count - 1, Opened);
        // The one that is told takes what its address needs, the tiles the rest.
        var needs = TextX + AccountRow.AddressWidth(opened, 9.75, false) + 10 + Rest(_slots[opened.Number]).Max(t => Ink.Width(t, 9)) + Pad + (opened.Active ? 0 : SwitchRect(0).Width + 6);
        // Many tiles draw together; a few stay wide enough to be read.
        var least = n == 0 ? 0 : Math.Clamp(Math.Floor(150.0 / n) - Gap, 10, 24);
        var tile = n == 0 ? 0 : Math.Clamp(Math.Floor((Width - needs) / n) - Gap, least, Tile);
        double x = 0, now = Motion.Now;
        foreach (var a in _accounts)
        {
            var s = _slots[a.Number];
            var w = a == opened ? Width - n * (tile + Gap) : tile;
            if (animate && s.Placed) { s.X.Set(x, Moves, Spring, now); s.W.Set(w, Moves, Spring, now); }
            else { s.X.Snap(x); s.W.Snap(w); }
            s.Placed = true;
            if (a == opened) s.Full = w;
            x += w + Gap;
        }
        Told.Changed(this);
        Run();
    }

    // ---- A tile in the hand ----

    int? _held; // it follows the pointer, over the others
    double _heldFrom, _heldBy;
    IReadOnlyList<Account> _before = [];

    /// The tile at `p`, if there is another place for it: the account in use always stands first.
    internal int? TileAt(Point p) => At(p).Number is { } n && _accounts.First(a => a.Number == n) is { Active: false } && _accounts.Count(a => !a.Active) > 1 ? n : null;

    internal void Take(int number)
    {
        (_held, _heldBy, _before) = (number, 0, _accounts);
        _heldFrom = _slots[number].X.Value(Motion.Now);
        InvalidateVisual();
    }

    /// It is this far from where it was taken; the others make room.
    internal void Carry(double by)
    {
        if (_held is not { } n) return;
        if (!_slots.ContainsKey(n)) { _held = null; return; } // removed meanwhile
        _heldBy = by;
        var resting = _before.Where(a => !a.Active && _slots.ContainsKey(a.Number)).Select(a => a.Number).ToList();
        var at = resting.IndexOf(n);
        if (at >= 0)
        {
            double Wide(int k) => _slots[k].W.Target + Gap;
            var to = at + Arrangement.Steps(by, [.. resting.Take(at).Reverse().Select(Wide)], [.. resting.Skip(at + 1).Select(Wide)]);
            resting.RemoveAt(at);
            resting.Insert(to, n);
            var now = _accounts.OrderBy(a => a.Active ? -1 : resting.IndexOf(a.Number) is >= 0 and var i ? i : int.MaxValue).ToList();
            if (!now.SequenceEqual(_accounts)) { _accounts = now; Lay(Motion.Enabled); }
        }
        InvalidateVisual();
    }

    /// Let go: it glides into its place. True when that is a new one.
    internal bool Drop()
    {
        if (_held is not { } n) return false;
        _held = null;
        if (_slots.TryGetValue(n, out var s))
        {
            var to = s.X.Target;
            s.X.Snap(HeldX(s));
            if (Motion.Enabled) s.X.Set(to, 220, Motion.Settle, Motion.Now); else s.X.Snap(to);
        }
        Run();
        return !_before.Select(a => a.Number).SequenceEqual(_accounts.Select(a => a.Number));
    }

    /// It stays within the row, right of the account in use.
    double HeldX(Slot s) => Math.Clamp(_heldFrom + _heldBy, _accounts[0].Active ? Math.Min(_slots[_accounts[0].Number].W.Target + Gap, Width - s.W.Target) : 0, Math.Max(0, Width - s.W.Target));

    bool Busy(double now) => _slots.Values.Any(s => !s.X.Done(now) || !s.W.Done(now) || !s.Wash.Done(now) || !s.Roll.Done(now) || s.Fill.Any(f => !f.Done(now)));

    void Run()
    {
        InvalidateVisual();
        if (Busy(Motion.Now)) Animate(Busy);
    }

    // ---- Pointer and keys ----

    Rect SwitchRect(double right) => Math.Ceiling(Ink.Width(Said, 9, true)) + 22 is var w ? new(right - w - 8, (Tall - 26) / 2, w, 26) : default;
    string Said => _switching != null && DateTime.UtcNow - _switchingAt < TimeSpan.FromSeconds(12) ? "Switching" : "Switch";

    /// The tile under `p`, and whether that is its Switch button.
    (int? Number, bool Switch) At(Point p)
    {
        foreach (var a in _accounts)
        {
            var (x, w) = PlaceOf(a.Number);
            if (p.X < x || p.X >= x + w + Gap || p.Y < 0 || p.Y >= Tall) continue;
            return (a.Number, a == Opened && !a.Active && SwitchRect(x + w).Contains(p));
        }
        return default;
    }

    void Hot(int? number, bool sw)
    {
        if ((_hot, _onSwitch) == (number, sw)) return;
        (_hot, _onSwitch) = (number, sw);
        InvalidateVisual();
    }

    /// A click at `p`.
    internal void Press(Point p)
    {
        if (At(p) is not ({ } number, var sw)) return;
        if (sw) Switch();
        else Tap(number);
    }

    void Tap(int number)
    {
        if (number != Opened.Number) Open(number);
        else Fold(!_unfolded);
    }

    // ---- To a screen reader ----

    Dictionary<string, Told>? _told;

    /// The app, and whose account is told in full; each account a part of it, and the Switch button of the one that is open.
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Told(this)
    {
        Type = System.Windows.Automation.Peers.AutomationControlType.Group,
        Says = () => _accounts.Count == 0 ? "" : $"{ProviderCli.Title(Opened.Provider)}: {Spoken.Of(Opened)}",
        Parts = () => _accounts.SelectMany(a => a.Number == Opened.Number && !a.Active ? [TileOf(a.Number), SwitchOf()] : new[] { TileOf(a.Number) }),
    };

    Account? Numbered(int number) => _accounts.FirstOrDefault(a => a.Number == number);

    Told TileOf(int number) => Told.Part(_told ??= [], $"{number}", () => new Told(this, part: true)
    {
        Says = () => Numbered(number) is { } a ? Spoken.Of(a) : "",
        At = () => Numbered(number) == null ? default : new Rect(PlaceOf(number).X, 0, PlaceOf(number).W, Tall),
        Click = () => () => { if (Numbered(number) != null) Tap(number); },
    });

    Told SwitchOf() => Told.Part(_told ??= [], "switch", () => new Told(this, part: true)
    {
        Says = () => _accounts.Count == 0 ? "" : $"{Said}: {Opened.Email}",
        At = () => _accounts.Count == 0 ? default : SwitchRect(PlaceOf(Opened.Number).X + PlaceOf(Opened.Number).W),
        Can = () => Said == "Switch",
        Click = () => Switch,
    });

    internal void Switch()
    {
        if (Opened.Active || Said != "Switch") return;
        (_switching, _switchingAt) = (Opened.Number, DateTime.UtcNow);
        InvalidateVisual();
        SwitchClicked?.Invoke(Opened);
    }

    protected override void OnMouseMove(MouseEventArgs e) { var (n, sw) = At(e.GetPosition(this)); Hot(n, sw); base.OnMouseMove(e); }
    protected override void OnMouseLeave(MouseEventArgs e) { Hot(null, false); _downLeft = _downRight = false; base.OnMouseLeave(e); }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { _downLeft = e.Handled = true; _down = At(e.GetPosition(this)).Number; base.OnMouseLeftButtonDown(e); }
    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e) { _downRight = e.Handled = true; base.OnMouseRightButtonDown(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        var p = e.GetPosition(this);
        if (_downLeft && At(p).Number == _down) Press(p);
        _downLeft = false;
        base.OnMouseLeftButtonUp(e);
    }
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        var p = e.GetPosition(this);
        if (_downRight && At(p).Number is { } n) MenuAsked?.Invoke(_accounts.First(a => a.Number == n));
        _downRight = false;
        base.OnMouseRightButtonUp(e);
    }

    /// Left and right go from account to account, Enter switches to the one that is open, Space unfolds its details.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        var at = _accounts.ToList().IndexOf(Opened);
        if (e.Key is Key.Left or Key.Right) { e.Handled = true; Open(_accounts[Math.Clamp(at + (e.Key == Key.Left ? -1 : 1), 0, _accounts.Count - 1)].Number); }
        else if (e.Key == Key.Enter && !Opened.Active) { e.Handled = true; Switch(); }
        else base.OnKeyDown(e);
    }
    protected override void KeyPress() => Fold(!_unfolded);

    // ---- Picture ----

    static string Figure(Meter m) => m.Pct == null ? "–" : $"{m.Pct:0}%";

    /// When each limit starts anew: in words, or, where a line has no room for them, all as the time alone.
    static string[] Rest(Slot s) => [.. s.Meters.Select(m => m.Left is "ready" ? "" : m.Left)];

    string[] RestIn(Slot s, double line1, double line2)
    {
        bool Fit(string[] t) => Ink.Width(t[0], 9) <= line1 && (t.Length < 2 || Ink.Width(t[1], 9) <= line2);
        // Unfolded it tells the very time.
        if (_unfolded && s.A == Opened && AccountFacts.LimitsOf(s.A) is var limits && limits.Count == s.Meters.Count
            && limits.Select((l, i) => s.Meters[i].Left.Length == 0 ? "" : AccountTools.Until(l.ResetsAt, DateTimeOffset.Now).TrimStart()).ToArray() is var until)
        {
            if (Fit(until)) return until;
            string[] bare = [.. until.Select(t => t.Replace("resets ", ""))];
            if (Fit(bare)) return bare;
        }
        var brief = Rest(s);
        string[] whole = [.. s.Meters.Select((m, i) => brief[i].Length == 0 ? "" : (m.Pct >= 99.5 ? "back in " : "resets in ") + brief[i])];
        string[] some = [.. brief.Select(b => b.Length == 0 ? "" : "in " + b)];
        return Fit(whole) ? whole : s.A.Active && Fit(some) ? some : brief;
    }

    protected override void OnRender(DrawingContext dc) => Ink.Seen(Seen, () => Paint(dc));

    internal void Paint(DrawingContext dc)
    {
        var (look, now, ppd) = (Look.Current, Motion.Now, Ppd);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, Tall));
        var opened = Opened;
        foreach (var a in _accounts.OrderBy(a => a.Number == _held))
        {
            var s = _slots[a.Number];
            var held = a.Number == _held;
            var r = new Rect(held ? HeldX(s) : s.X.Value(now), 0, Math.Max(1, s.W.Value(now)), Tall);
            if (held) dc.DrawRoundedRectangle(look.Back, null, new Rect(r.X - 3, 0, r.Width + 6, Tall), Bar.Corner + 2, Bar.Corner + 2);
            // 0: a tile, 1: told in full; between them the columns empty as the lanes fill.
            var o = _accounts.Count == 1 ? 1 : Math.Clamp((r.Width - Tile) / 150, 0, 1);
            // One that cannot be used is no more than an outline, struck through: never the emptiest-looking, freest one.
            var idle = Unusable(a) ? 1 - o : 0;
            var back = _spread > 0 && a != opened && !held;
            if (back) dc.PushOpacity(1 - 0.5 * _spread);
            Bar.Draw(dc, r, idle > 0 ? Look.B(Look.Lerp(look.Trough.Color, look.Back.Color, idle)) : look.Trough, look.IsDark || idle > 0 ? null : look.TilePen, () =>
            {
                if (o < 0.45) Columns(dc, look, s, r, 1 - o / 0.45, now, ppd);
                if (o > 0.1) Lanes(dc, look, s, r, (o - 0.1) / 0.9, a == opened, now, ppd);
                if (s.Wash.Value(now) is var w and < 1) dc.DrawRectangle(Look.Fade(look.Cli(a.Provider), 0.5 * (1 - w)), null, new Rect(r.X, 0, r.Width * Math.Min(1, 0.25 + w), Tall));
                if (_hot == a.Number && !_onSwitch) dc.DrawRectangle(look.Hover, null, r);
            });
            if (idle > 0)
            {
                var pen = new Pen(Look.Fade(look.Faint, idle), 1) { DashStyle = new DashStyle([3, 3], 0) };
                pen.Freeze();
                dc.DrawRoundedRectangle(null, pen, new Rect(r.X + 0.5, 0.5, Math.Max(0, r.Width - 1), Tall - 1), Bar.Corner - 0.5, Bar.Corner - 0.5);
            }
            // In use, while another one is told.
            if (a.Active && a != opened) dc.DrawRoundedRectangle(null, Look.P(Look.Fade(look.Text, 1 - o), 1.5), new Rect(r.X + 0.75, 0.75, Math.Max(0, r.Width - 1.5), Tall - 1.5), Bar.Corner - 0.75, Bar.Corner - 0.75);
            if (back) dc.Pop();
        }
    }

    static bool Unusable(Account a) => a.Disabled || AccountFacts.Wrong(a);

    /// Red says it is used up; of one at rest it need not shout.
    static SolidColorBrush Fill(Look look, Account a, double pct) => a.Disabled ? look.Trough2 : a.Active ? look.Fill(pct, true)
        : Look.B(Look.Lerp(look.Fill(pct, false).Color, look.Fill(pct, true).Color, 0.5));

    /// At rest: a column for each limit, as the processor's cores are drawn, filled as far as it is used, with a bright surface.
    static void Columns(DrawingContext dc, Look look, Slot s, Rect r, double c, double now, double ppd)
    {
        var wrong = AccountFacts.Wrong(s.A);
        if (wrong || s.Meters.All(m => m.Pct == null))
        {
            var mark = Ink.Line(wrong ? "!" : "–", 11.25, true, Look.Fade(wrong ? look.Hot : look.Muted, c), ppd);
            dc.DrawText(mark, new Point(r.X + (r.Width - mark.Width) / 2, (Tall - mark.Height) / 2));
            return;
        }
        const double between = 2, edge = 3, high = Tall - 2 * edge;
        var w = Math.Max(1, (r.Width - 2 * edge - between * (s.Meters.Count - 1)) / s.Meters.Count);
        for (var i = 0; i < s.Meters.Count; i++)
        {
            if (s.Meters[i].Pct is not { } pct) continue;
            var x = r.X + edge + i * (w + between);
            var top = edge + Math.Min(high - 3, high * (1 - Math.Clamp(s.Fill[i].Value(now), 0, 100) / 100));
            var column = new Rect(x, top, w, edge + high - top);
            if (s.A.Disabled) { dc.DrawRectangle(Look.Fade(look.Muted, c * 0.5), null, new Rect(x, top, w, 2)); continue; }
            var shape = Round(column, Math.Min(3, w / 2));
            dc.DrawGeometry(Look.Fade(s.A.Active || pct < 95 ? Fill(look, s.A, pct) : look.Fill(pct, false), c), null, shape);
            dc.PushClip(shape);
            dc.DrawRectangle(Look.Fade(look.Meter(pct), c), null, new Rect(x, top, w, 2));
            dc.Pop();
        }
        if (!s.A.Disabled) return;
        var strike = new Pen(Look.Fade(look.Muted, c), 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        strike.Freeze();
        dc.DrawLine(strike, new Point(r.X + 8, Tall - 13), new Point(r.Right - 8, 8));
    }

    /// Told in full: a lane for each limit, its figure first; on them whose it is and when they start anew.
    void Lanes(DrawingContext dc, Look look, Slot s, Rect r, double c, bool opened, double now, double ppd)
    {
        var a = s.A;
        var n = s.Meters.Count;
        double lane = Tall / Math.Max(2, n), end = r.X + Math.Max(s.Full, 200), right = end - Pad;
        // An app with one limit has it where every other one has that limit: the week below, five hours above.
        int Row(int i) => n == 1 && s.Meters[0].Kind != "5h" ? 1 : i;
        for (var i = 0; i < n; i++)
            if (s.Meters[i].Pct is > 0 and var pct)
                dc.DrawRectangle(Look.Fade(Fill(look, a, pct), c), null,
                    new Rect(r.X, Row(i) * lane + (Row(i) > 0 ? 0.5 : 0), Math.Max(3, r.Width * Math.Clamp(s.Fill[i].Value(now), 0, 100) / 100 * c), lane - 0.5));
        // The words come once there is room for them.
        var t = Math.Clamp((c - 0.55) / 0.45, 0, 1);
        if (t <= 0) return;
        Brush Ink_(SolidColorBrush b) => Look.Fade(b, t);
        double At(int row) => row * lane + lane / 2 + 5 + (row == 0 ? 1 : -1);
        double Line(int i) => At(Row(i));
        var roll = s.Roll.Value(now);
        for (var i = 0; i < n; i++)
        {
            void Say(string text, double c2, double dy)
            {
                var f = Ink.Figure(text, text.Length > 3 ? 9.5 : 10.5, Look.Fade(a.Disabled || s.Meters[i].Pct == null ? look.Muted : look.Text, t * c2), ppd);
                dc.DrawText(f, new Point(r.X + Pad, Line(i) - f.Baseline + dy));
            }
            var figure = Figure(s.Meters[i]);
            if (roll < 1 && s.Was[i] is { } was && was != figure)
            {
                // A new reading rolls in, up when it has grown.
                var up = s.Meters[i].Pct >= (double.TryParse(was.TrimEnd('%'), out var b) ? b : 0) ? 1 : -1;
                Say(was, 1 - roll, -9 * roll * up);
                Say(figure, roll, 9 * (1 - roll) * up);
            }
            else Say(figure, 1, 0);
            if (s.Meters[i].Kind.Length == 0) continue;
            var kind = Ink.Line(AccountFacts.Word(s.Meters[i].Kind), 9, false, Ink_(a.Disabled ? look.Muted : look.Soft), ppd);
            dc.DrawText(kind, new Point(r.X + 57, Line(i) - kind.Baseline));
        }
        double x = r.X + TextX, first = At(0), second = At(1);
        var low = n == 1 && Row(0) == 1; // its time stands beside the address
        var app = Ink.Line(ProviderCli.Title(a.Provider), 9.75, true, Ink_(look.Text), ppd);
        dc.DrawText(app, new Point(x, first - app.Baseline));
        var address = AccountRow.AddressWidth(a, 9.75, false);
        var button = opened && !a.Active ? SwitchRect(end) : default;
        var last = button.Width > 0 ? button.X - 9 : right;
        // What is out of the ordinary stands beside the app's name: all of it, or the most telling part.
        var (meta, plain) = AccountFacts.Meta(a);
        var hidden = AccountFacts.Hidden(a) ?? "";
        var ends = hidden.Length > 0 && _unfolded && opened ? AccountTools.Until(a.ShownUsage!.Scoped!.MaxBy(w => w.Pct)!.ResetsAt, DateTimeOffset.Now) : "";
        string[] says = plain ? [hidden + ends, hidden] : [meta, .. meta.Split(" · ").Skip(1), meta.Split(" · ")[0]];
        var least = says.Min(t => Ink.Width(t, 9)) is > 0 and var some ? some + 9 : 0;
        var rest = RestIn(s, last - x - (low ? address : app.Width + least) - 10, n == 1 ? double.MaxValue : last - x - address - 10);
        var edge = last;
        if (opened && !a.Active)
        {
            // To one that cannot be used now it is there, but does not invite.
            var quiet = Unusable(a);
            var line = new Pen(Ink_(look.Faint), 1);
            line.Freeze();
            if (quiet) dc.DrawRoundedRectangle(_onSwitch ? Ink_(look.Trough2) : null, line, new Rect(button.X + 0.5, button.Y + 0.5, button.Width - 1, button.Height - 1), 4.5, 4.5);
            else dc.DrawRoundedRectangle(Ink_(_onSwitch ? look.OnFill : look.Act), null, button, 5, 5);
            var word = Ink.Line(Said, 9, true, Ink_(quiet ? look.Soft : look.OnAct), ppd);
            dc.DrawText(word, new Point(button.X + (button.Width - word.Width) / 2, button.Y + (button.Height - word.Height) / 2 - 0.5));
        }
        if (rest[0].Length > 0)
        {
            var until = Ink.Line(rest[0], 9, false, Ink_(a.Disabled ? look.Muted : look.OnFill), ppd);
            dc.DrawText(until, new Point(last - until.Width, (low ? second : first) - until.Baseline));
            edge = last - until.Width - 10;
        }
        var room = (low ? last : edge) - x - app.Width - 9;
        var extra = says.FirstOrDefault(t => Ink.Width(t, 9) <= room) ?? "";
        if (extra.Length > 0)
        {
            var e = Ink.Line(extra, 9, false, Ink_(a.Disabled ? look.Muted : look.Hot), ppd);
            if (ends.Length > 0 && extra.EndsWith(ends)) e.SetForegroundBrush(Ink_(look.OnFill), extra.Length - ends.Length, ends.Length);
            dc.DrawText(e, new Point(x + app.Width + 9, first - e.Baseline));
        }
        // What it is paid with, once it is open.
        if (opened && _unfolded && a.PlanLabel is { } plan && x + app.Width + 9 + (extra.Length > 0 ? Ink.Width(extra, 9) + 9 : 0) is var next
            && next + Ink.Width(plan, 9) <= (low ? last : edge))
        {
            var p = Ink.Line(plan, 9, false, Ink_(look.Muted), ppd);
            dc.DrawText(p, new Point(next, first - p.Baseline));
        }
        if (!low) edge = last;
        // The address comes before the time: the details below have that as well.
        if (n > 1 && rest[1].Length > 0 && (a.Active || address * 0.94 + 10 + Ink.Width(rest[1], 9) <= last - x))
        {
            var until = Ink.Line(rest[1], 9, false, Ink_(a.Disabled ? look.Muted : look.OnFill), ppd);
            dc.DrawText(until, new Point(last - until.Width, second - until.Baseline));
            edge = last - until.Width - 10;
        }
        var ink = a.Disabled ? look.Muted : look.Text;
        var solid = Look.B(Color.FromArgb((byte)Math.Round(ink.Color.A * t), ink.Color.R, ink.Color.G, ink.Color.B));
        AccountRow.DrawAddress(dc, a, 9.75, false, solid, solid, new Point(x, second), edge - x, ppd);
        if (opened) Says = (rest[0], n > 1 ? rest[1] : "", extra);
    }
}
