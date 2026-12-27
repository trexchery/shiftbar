using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace Shiftbar.Fly;

/// One account, as a bar that fills with what is used of the limit closest to running out, its whole address on it. The one in use
/// is tall and in full colour, those at rest a line each.
/// Clicking expands it (the row grows; its details come in line by line) to show every window, reset times and actions.
internal sealed class AccountRow : Drawn
{
    public event Action<Account>? SwitchClicked;
    public event Action<Account>? TerminalClicked;
    public event Action<Account, string>? MenuAction;
    public event Action<AccountRow>? ExpandRequested;
    /// The "Browser profile" submenu's (label, MenuAction, checked) entries, read when the menu opens; null or none: no submenu.
    public Func<Account, IReadOnlyList<(string Label, string Action, bool Checked)>?>? BrowserChoices;

    public const double BaseWidth = AgentsPane.BaseWidth;
    /// Opening or closing a row, on the settling curve.
    public const double ExpandMs = 240;
    const double NamePt = 10.5, MetaPt = 9, BigPt = 20.25;
    const double Pad = 12, Right = BaseWidth - Pad, TextX = Pad;

    readonly Account _a;
    readonly DateTimeOffset _now;
    readonly List<(string Label, Window W, string? Extra)> _windows = [];
    readonly List<Meter> _meters;
    readonly string _displayName, _from, _meta;
    readonly double _nameX;
    /// The address is broken before its "@", over two lines: on one it would be cut.
    readonly bool _wide;
    readonly string? _note;
    readonly double _collapsed, _expandedHeight;
    readonly IReadOnlyList<ProjectMapping> _projects;
    readonly string? _projectsLine;
    readonly List<(Rect Rect, string Action, string Label)> _buttons = [];
    List<(string Label, string Reset, string Pct, double RawPct)>? _expRows;
    double _expCol;
    const double ExpPct = 45;
    double _noteTall = 22;
    Rect _projectsRect;
    bool _open, _hover, _ring;
    Tween _x, _hv, _ripple = new(1);
    readonly Tween[] _bars;
    string? _hot;
    Point _downAt;
    bool _downLeft, _downRight; // a release counts only after its own press on this row (a rebuilt row never saw one)

    public Account Account => _a;
    public bool Expanded => _open;
    internal double CollapsedHeight => _collapsed;
    internal double ExpandedHeight => _expandedHeight;
    internal Point PressedAt => _downAt;
    /// 0 collapsed, 1 open, between while it moves.
    internal double Openness => _x.Value(Motion.Now);

    /// The keyboard focus ring (Up/Down in the flyout).
    public bool Ring
    {
        get => _ring;
        set { if (_ring == value) return; _ring = value; InvalidateVisual(); }
    }

    /// Only the details, under a row that already says the rest (`AppRow`).
    readonly bool _bare;

    public AccountRow(Account a, DateTimeOffset now, IReadOnlyList<ProjectMapping>? projects = null, bool bare = false)
    {
        _bare = bare;
        _a = a;
        _now = now;
        Width = BaseWidth;
        Margin = new Thickness(0, 0, 0, bare ? 0 : 5);
        Cursor = Cursors.Hand;
        ClipToBounds = true;

        (_displayName, _from) = AccountFacts.Address(a);
        _meta = AccountFacts.Meta(a).Text;
        _meters = AccountFacts.Meters(a, now);
        _bars = new Tween[_meters.Count];
        for (var i = 0; i < _meters.Count; i++) _bars[i] = new(_meters[i].Pct ?? 0);

        var u = a.ShownUsage;
        if (u?.FiveHour is { } fh) _windows.Add(("5-hour", fh, null));
        if (u?.SevenDay is { } sd) _windows.Add(("Weekly", sd, null));
        // Claude names a model family (its weekly window); another CLI's name already says which window it is.
        if (a.Provider == ProviderSwitch.Agy && u is { FiveHour: null, SevenDay: null, Scoped: { Count: > 0 } groups })
        {
            // Antigravity: one 5-hour and one weekly line, each the busiest model group's, like the collapsed meters.
            if (AccountFacts.Busiest(groups, "5h") is { } g5) _windows.Add(("5-hour", g5, null));
            if (AccountFacts.Busiest(groups, "wk") is { } gw) _windows.Add(("Weekly", gw, null));
        }
        else
            foreach (var m in u?.Scoped ?? []) _windows.Add((a.Provider == ProviderSwitch.Claude ? $"{m.Name} weekly" : m.Name ?? "Limit", m, null));
        if (u?.Spend is { } sp) _windows.Add(("Extra usage", new Window(sp.Pct, sp.ResetsAt), $"{sp.Used:0.00}/{sp.Limit:0.00} {sp.Currency}"));
        var notes = new List<string>();
        if (a.StatusNote is { } sn) notes.Add(char.ToUpper(sn[0]) + sn[1..]);
        if (a.Usage == null && a.LastGoodUsage != null) notes.Add("showing last known usage");
        if (a.LoginExpiresAt is { } exp && exp - now < TimeSpan.FromDays(5)) notes.Add($"login expires {Format.When(exp, now)}");
        // Only of the account in use: how fast the others went says nothing of one that rests.
        if (a.Active && Summary.Pace(a, now) is { Warn: true } pace) notes.Add("at this pace " + pace.Text);
        if (a.PlanLabel is { } plan) notes.Add(plan);
        _note = notes.Count > 0 ? string.Join(" · ", notes) is var n ? char.ToUpper(n[0]) + n[1..] : null : null;
        _nameX = a.Active ? Math.Max(78, 12 + Math.Ceiling(Ink.Figure(Figure, BigPt, Brushes.Black, 1).Width) + 12) : 58;
        var address = AddressWidth(a, a.Active ? NamePt : 9.75, a.Active);
        _wide = address * 0.92 > Right - _nameX
            || !a.Active && !AccountFacts.Meta(a).Plain && address * 0.94 + 10 + Ink.Width(AccountFacts.Under(a, _meters)[^1], MetaPt) > Right - _nameX;
        _collapsed = bare ? 0 : a.Active ? _wide ? 78 : 62 : _wide ? 48 : 32;
        Height = _collapsed;
        _projects = projects ?? [];
        if (_projects.Count > 0)
        {
            var line = "Projects · " + string.Join(", ", _projects.Select(p => p.Leaf));
            if (Ink.Width(line, MetaPt) <= BaseWidth - 38) _projectsLine = line;
        }
        if (bare && _note != null && Ink.Width(_note, MetaPt) > Right - TextX) _noteTall = 38; // two lines
        _expandedHeight = _collapsed + _windows.Count * 22 + (_note != null ? _noteTall : 0) + (_projectsLine != null ? 22 : 0) + (bare ? 54 : 50);
        Prepare();
    }

    /// What the whole address takes at `pt`.
    internal static double AddressWidth(Account a, double pt, bool strong) =>
        AccountFacts.Address(a) is var (name, from) ? Ink.Width(name, pt, strong) + Ink.Width(from, pt, strong) : 0;

    /// The address with its baseline at `at.Y` (its domain `below` that, where it takes two lines), in letters small enough to show all of it in `room`; cut, only past what can be read.
    internal static void DrawAddress(DrawingContext dc, Account a, double pt, bool strong, SolidColorBrush front, SolidColorBrush back, Point at, double room, double ppd, double below = 0)
    {
        var (name, from) = AccountFacts.Address(a);
        if (below > 0)
        {
            foreach (var (part, bold, brush, y) in new[] { (name, strong, front, at.Y), (from.Trim(), strong, back, at.Y + below) })
            {
                var wide = Ink.Width(part, pt, bold);
                var line = Ink.Line(part, wide > room ? Math.Max(7.5, Math.Floor(pt * room / wide * 20) / 20) : pt, bold, brush, ppd, room);
                dc.DrawText(line, new Point(at.X, y - line.Baseline));
            }
            return;
        }
        double first = Ink.Width(name, pt, strong), all = first + Ink.Width(from, pt, strong);
        if (all > room) { var to = Math.Max(7.5, Math.Floor(pt * room / all * 20) / 20); first *= to / pt; all *= to / pt; pt = to; }
        var one = Ink.Line(name, pt, strong, front, ppd, all > room + 1 ? Math.Min(first + 1, room * 0.65) : 0);
        dc.DrawText(one, new Point(at.X, at.Y - one.Baseline));
        if (from.Length == 0) return;
        var x = one.WidthIncludingTrailingWhitespace;
        var two = Ink.Line(from, pt, strong, back, ppd, all > room + 1 ? Math.Max(1, room - x) : 0);
        dc.DrawText(two, new Point(at.X + x, at.Y - two.Baseline));
    }

    void Prepare()
    {
        var maxLabel = 0.0;
        _expRows = new(_windows.Count);
        foreach (var (label, w, extra) in _windows)
        {
            var sh = Short(label);
            maxLabel = Math.Max(maxLabel, Ink.Width(sh, MetaPt));
            var reset = w.ResetsAt is { } r ? "resets " + Format.When(r, _now) : "";
            if (extra != null) reset = extra + (reset.Length > 0 ? " · " + reset : "");
            // Under its row the limits go by the names they have there, in the same columns.
            if (_bare) (sh, reset) = (sh switch { "5-hour" => "5h", "Weekly" => "week", _ => sh.Replace(" weekly", "") }, reset.Length > 0 && extra == null ? "used, " + reset : reset);
            if (_bare) maxLabel = Math.Max(23, _windows.Max(x => Ink.Width(Short(x.Label).Replace("Weekly", "week").Replace(" weekly", ""), MetaPt)));
            _expRows.Add((sh, reset, $"{w.Pct:0}%", w.Pct));
        }
        _expCol = Math.Min((Right - TextX - ExpPct) * 0.56, Math.Ceiling(maxLabel) + 12);

        var y = _collapsed + 8 + _windows.Count * 22;
        if (_note != null) y += _noteTall;
        if (_projectsLine != null)
        {
            _projectsRect = new Rect(TextX, y, Right - TextX, 15);
            y += 22;
        }
        else _projectsRect = Rect.Empty;

        y += 6;
        double bx = TextX;
        if (!_a.Active && !_bare) bx = AddButton("Switch", "switch", bx, y);
        bx = AddButton("Terminal", "terminal", bx, y);
        _buttons.Add((new Rect(Right - 26, y, 26, 26), "more", "\uE712")); // an icon at the edge, not a twin of the button beside it
    }

    double AddButton(string text, string action, double x, double y)
    {
        var r = new Rect(x, y, Math.Ceiling(Ink.Width(text, MetaPt)) + 22, 26);
        _buttons.Add((r, action, text));
        return r.Right + 6;
    }

    // ---- Motion ----

    /// Opens or closes; animated, the row grows (or shrinks) on the settling curve and the flyout follows it.
    public void SetExpanded(bool open, bool animate = true)
    {
        _open = open;
        var now = Motion.Now;
        if (animate && IsVisible && _x.Set(open ? 1 : 0, ExpandMs, Motion.Settle, now)) Run();
        else { _x.Snap(open ? 1 : 0); Fit(now); InvalidateVisual(); }
    }

    void Fit(double now)
    {
        var h = _collapsed + (_expandedHeight - _collapsed) * _x.Value(now);
        if (Math.Abs(Height - h) > 0.01) Height = h;
    }

    bool Busy(double now)
    {
        if (!_x.Done(now) || !_hv.Done(now) || !_ripple.Done(now)) return true;
        foreach (var b in _bars) if (!b.Done(now)) return true;
        return false;
    }

    void Run() => Animate(now => { Fit(now); return Busy(now); });

    /// The meters' current readings, for the next row of this account to ease on from.
    internal double?[] MeterValues
    {
        get { var now = Motion.Now; var v = new double?[_meters.Count]; for (var i = 0; i < v.Length; i++) v[i] = _meters[i].Pct is null ? null : _bars[i].Value(now); return v; }
    }

    /// Opening: the meters fill, `delay` ms from now (rows cascade), from `from` of their reading (never an empty track).
    /// The figure beside a meter shows the reading at once; only the bar fills.
    internal void BeginIntro(double delay, double now, double ms = 240, double from = 0.15)
    {
        var any = false;
        for (var i = 0; i < _meters.Count; i++)
            if (_meters[i].Pct is { } p && p > 0) any |= _bars[i].From(p * from, p, ms, Motion.Settle, now, delay);
        if (any) Run();
    }

    /// A refresh changed a reading: the meter eases from the old one (the figure is the new one at once).
    internal void CarryFrom(double?[]? before)
    {
        if (before == null || before.Length != _meters.Count) return;
        var now = Motion.Now;
        var any = false;
        for (var i = 0; i < _meters.Count; i++)
        {
            if (_meters[i].Pct is not { } to || before[i] is not { } from || Math.Abs(from - to) < 0.5) continue;
            any |= _bars[i].From(from, to, 300, Motion.Settle, now);
        }
        if (any) Run();
    }

    /// This account just became the active one: one ring goes out from its dot.
    internal void Ripple(double delay = 0)
    {
        if (_ripple.From(0, 1, 420, Motion.Enter, delay: delay)) Run();
    }

    // ---- Pointer ----

    string? HitButton(Point p)
    {
        if (_x.Value(Motion.Now) <= 0.01) return null;
        foreach (var b in _buttons) if (b.Rect.Contains(p)) return b.Action;
        return null;
    }

    void Hover(bool on)
    {
        _hover = on;
        if (_hv.Set(on ? 1 : 0, on ? Motion.Faster : Motion.Fast + 50, Motion.Fade)) Run();
        InvalidateVisual();
    }

    protected override void OnMouseEnter(MouseEventArgs e) { Hover(true); base.OnMouseEnter(e); }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        Hover(false);
        _downLeft = _downRight = false;
        if (_hot != null) { _hot = null; InvalidateVisual(); }
        base.OnMouseLeave(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        var hot = HitButton(p);
        if (hot != _hot) { _hot = hot; InvalidateVisual(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _downAt = e.GetPosition(this);
        _downLeft = true;
        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        _downAt = e.GetPosition(this);
        _downRight = true;
        e.Handled = true;
        base.OnMouseRightButtonDown(e);
    }

    /// What was pressed is what is clicked: the press decides, not where the button comes up (the row may have moved).
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        base.OnMouseLeftButtonUp(e);
        if (!_downLeft) return;
        _downLeft = false;
        Press(_downAt);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        base.OnMouseRightButtonUp(e);
        if (!_downRight) return;
        _downRight = false;
        ShowMenu(_downAt);
    }

    /// A left click at `at` (row coordinates).
    internal void Press(Point at)
    {
        _downAt = at;
        switch (HitButton(at))
        {
            case "switch": SwitchClicked?.Invoke(_a); return;
            case "terminal": TerminalClicked?.Invoke(_a); return;
            case "more":
                foreach (var b in _buttons)
                    if (b.Action == "more") { ShowMenu(new Point(b.Rect.Left, b.Rect.Bottom + 2)); return; }
                return;
        }
        if (at.Y < _collapsed) ExpandRequested?.Invoke(this);
    }

    internal Forms.ContextMenuStrip ShowMenu(Point at)
    {
        var menu = new Forms.ContextMenuStrip();
        if (!_a.Active) menu.Items.Add("Switch to this account", null, (_, _) => SwitchClicked?.Invoke(_a));
        menu.Items.Add("Open terminal", null, (_, _) => TerminalClicked?.Invoke(_a));
        if (_a.Provider != "claude") // Codex, Grok, Antigravity: usage, switching and its exclusion; folders, aliases and browsers are Claude-engine features
        {
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(_a.Disabled ? "Include in auto-switch" : "Exclude from auto-switch", null,
                (_, _) => MenuAction?.Invoke(_a, _a.Disabled ? "enable" : "disable"));
            menu.Items.Add("Log in again…", null, (_, _) => MenuAction?.Invoke(_a, "reenroll"));
            menu.Items.Add("Remove…", null, (_, _) => MenuAction?.Invoke(_a, "remove"));
            return Show(menu, at);
        }
        menu.Items.Add("Assign project folder…", null, (_, _) => MenuAction?.Invoke(_a, "map"));
        if (_projects.Count > 0)
        {
            var proj = new Forms.ToolStripMenuItem("Projects");
            foreach (var p in _projects)
            {
                var folder = new Forms.ToolStripMenuItem(p.Leaf) { ToolTipText = p.Folder };
                folder.DropDownItems.Add("Open terminal", null, (_, _) => MenuAction?.Invoke(_a, "project-open:" + p.Folder));
                folder.DropDownItems.Add("Remove", null, (_, _) => MenuAction?.Invoke(_a, "project-remove:" + p.Folder));
                proj.DropDownItems.Add(folder);
            }
            menu.Items.Add(proj);
        }
        if (BrowserChoices?.Invoke(_a) is { Count: > 0 } choices)
        {
            var browser = new Forms.ToolStripMenuItem("Browser profile");
            foreach (var (label, action, on) in choices)
                browser.DropDownItems.Add(new Forms.ToolStripMenuItem(label, null, (_, _) => MenuAction?.Invoke(_a, action)) { Checked = on });
            menu.Items.Add(browser);
        }
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_a.Disabled ? "Include in auto-switch" : "Exclude from auto-switch", null,
            (_, _) => MenuAction?.Invoke(_a, _a.Disabled ? "enable" : "disable"));
        menu.Items.Add("Rename…", null, (_, _) => MenuAction?.Invoke(_a, "alias"));
        menu.Items.Add("Log in again…", null, (_, _) => MenuAction?.Invoke(_a, "reenroll"));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Remove…", null, (_, _) => MenuAction?.Invoke(_a, "remove"));
        return Show(menu, at);
    }

    Forms.ContextMenuStrip Show(Forms.ContextMenuStrip menu, Point at)
    {
        MenuRenderer.Apply(menu);
        MenuRenderer.DisposeOnClose(menu);
        var s = PresentationSource.FromVisual(this) != null ? PointToScreen(at) : at;
        Flyout.TrackMenu(menu);
        menu.Show(new System.Drawing.Point((int)Math.Round(s.X), (int)Math.Round(s.Y)));
        return menu;
    }

    // ---- Picture ----

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        double w = ActualWidth, h = ActualHeight;
        var now = Motion.Now;
        var x = _x.Value(now);
        var ppd = Ppd;
        if (w < 2 || h < 2) return; // folded up, or not yet unfolded
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // the whole row takes the pointer
        var tile = Round(new Rect(0.5, 0.5, w - 1, h - 1), Bar.Corner);
        var m = AccountFacts.Tightest(_meters);
        var shown = m.Pct is null ? 0 : _bars[_meters.IndexOf(m)].Value(now);
        dc.PushOpacity(_bare || _a.Usage != null || _a.Disabled ? 1 : 0.65);
        if (_bare) dc.DrawRoundedRectangle(look.Trough, look.IsDark ? null : look.TilePen, new Rect(0, 0, w, Math.Max(0, h - 4)), Bar.Corner, Bar.Corner);
        else if (!_a.Active && !_wide && x <= 0.01) Bar.OfAccount(dc, look, _a, _meters, new Rect(0, 0, w, h), shown, false, ppd);
        else Reading(dc, look, m, shown, x, now, ppd);
        dc.Pop();
        if (!_bare && _hv.Value(now) is var bg and > 0) dc.DrawRoundedRectangle(Look.Fade(look.Hover, bg), null, new Rect(0, 0, w, h), Bar.Corner, Bar.Corner);
        if (_ring) dc.DrawGeometry(null, look.RingPen, tile);

        if (x <= 0.01) return;

        // Expanded: every window with its reset, then actions. Opening, each line fades in once the growing edge has passed
        // it, so none is ever seen cut; closing, they all go in the first part of the collapse.
        var span = Math.Max(1, _expandedHeight - _collapsed);
        // A line shows only as the growing edge uncovers its last 10 px: it is never cut off at full strength.
        var edge = _collapsed + span * x;
        double LineC(double bottom) => Motion.Fade(_open
            ? (x >= 0.999 ? 1 : Math.Clamp((edge - bottom + 10) / 10, 0, 1))
            : Math.Clamp((x - 0.7) / 0.3, 0, 1));
        var y = _collapsed + 8;
        foreach (var r in _expRows!)
        {
            var c = LineC(y + 15);
            dc.DrawText(Ink.Line(r.Pct, MetaPt, true, Look.Fade(r.RawPct >= Palette.WarnPct ? look.Meter(r.RawPct) : look.Text, c), ppd), new Point(TextX, y));
            dc.DrawText(Ink.Line(r.Label, MetaPt, false, Look.Fade(look.Text, c), ppd, _expCol - 4), new Point(TextX + ExpPct, y));
            dc.DrawText(Ink.Line(r.Reset, MetaPt, false, Look.Fade(look.Muted, c), ppd, Math.Max(1, Right - TextX - ExpPct - _expCol)), new Point(TextX + ExpPct + _expCol, y));
            y += 22;
        }
        if (_note != null)
        {
            var note = Ink.Line(_note, MetaPt, false, Look.Fade(look.Muted, LineC(y + _noteTall - 7)), ppd, Right - TextX);
            if (_noteTall > 22) note.MaxLineCount = 2;
            dc.DrawText(note, new Point(TextX, y));
            y += _noteTall;
        }
        if (_projectsLine != null)
            dc.DrawText(Ink.Line(_projectsLine, MetaPt, false, Look.Fade(look.Muted, LineC(_projectsRect.Bottom)), ppd, _projectsRect.Width), _projectsRect.TopLeft);

        foreach (var b in _buttons) DrawButton(dc, look, b.Rect, b.Action, b.Label, b.Action == "switch", LineC(b.Rect.Bottom), ppd);
    }

    string Figure => AccountFacts.Tightest(_meters).Pct is { } p ? $"{p:0}%" : "–";

    /// The figure, then whose it is and when it starts anew, on the bar; opened, the bar stays at the top of its own details.
    void Reading(DrawingContext dc, Look look, Meter m, double shown, double open, double now, double ppd)
    {
        double w = ActualWidth, h = ActualHeight;
        var strong = _a.Active;
        Bar.Draw(dc, new Rect(0, 0, w, h), look.Trough, look.IsDark ? null : look.TilePen, () =>
        {
            if (open > 0.01) dc.DrawRectangle(look.Card, null, new Rect(0, _collapsed, w, Math.Max(0, h - _collapsed)));
            if (m.Pct > 0 && shown > 0.05)
                dc.DrawRectangle(_a.Disabled ? look.Trough2 : look.Fill(m.Pct.Value, strong), null, new Rect(0, 0, Math.Max(3, w * Math.Clamp(shown, 0, 100) / 100), Math.Min(h, _collapsed)));
            // Just switched to: its app's colour washes over it once.
            if (_ripple.Value(now) is var rp and < 1) dc.DrawRectangle(Look.Fade(look.Cli(_a.Provider), 0.55 * (1 - rp)), null, new Rect(0, 0, w * Math.Min(1, 0.3 + rp), _collapsed));
        });
        var ink = _a.Disabled ? look.Muted : strong ? look.Text : look.Soft;
        var figure = Ink.Figure(Figure, strong ? BigPt : 11.25, _a.Disabled || m.Pct == null ? look.Muted : look.Text, ppd);
        dc.DrawText(figure, new Point(TextX, Math.Round((_collapsed - figure.Height) / 2)));
        var pt = strong ? NamePt : 9.75;
        var first = strong ? _wide ? 24.0 : 27 : _wide ? 20 : 20.5;
        DrawAddress(dc, _a, pt, strong, ink, ink, new(_nameX, first), Right - _nameX, ppd, _wide ? 17 : 0);
        if (!strong)
        {
            // Beside the second half of its address, if there is a second half beside it.
            if (!_wide || Under is not { Length: > 0 } at) return;
            var says = Ink.Line(at, MetaPt, false, _a.Disabled ? look.Muted : look.Soft, ppd);
            dc.DrawText(says, new Point(Right - says.Width, first + 17 - says.Baseline));
            return;
        }
        var under = Ink.Line(Under, MetaPt, false, look.IsDark ? look.OnFill : look.Soft, ppd, Right - _nameX);
        // A model's own limit about to stop it is the warning in the line.
        if (AccountFacts.Hidden(_a) is { } hidden && under.Text.IndexOf(hidden, StringComparison.Ordinal) is >= 0 and var start) under.SetForegroundBrush(look.Hot, start, hidden.Length);
        dc.DrawText(under, new Point(_nameX, first + (_wide ? 35 : 18) - under.Baseline));
    }

    internal string Under => _a.Active ? AccountFacts.Under(_a, _meters, t => Ink.Width(t, MetaPt) <= Right - _nameX) : AccountFacts.Under(_a, _meters, t => (_wide ? Ink.Width(_from.Trim(), 9.75) : AddressWidth(_a, 9.75, false) * 0.94) + 10 + Ink.Width(t, MetaPt) <= Right - _nameX);

    void DrawButton(DrawingContext dc, Look look, Rect r, string action, string text, bool primary, double c, double ppd)
    {
        var shape = Round(new Rect(r.X + 0.5, r.Y + 0.5, r.Width - 1, r.Height - 1), 5);
        var hot = _hot == action;
        if (primary) dc.DrawGeometry(Look.Fade(look.Act, c * (hot ? 220 / 255.0 : 1)), null, shape);
        else
        {
            if (hot) dc.DrawGeometry(Look.Fade(look.Pressed, c), null, shape);
            if (action != "more") dc.DrawGeometry(null, c >= 1 ? look.BorderPen : Look.P(Look.Fade(look.Border, c), 1), shape);
        }
        var ft = Ink.Line(text, action == "more" ? 10 : MetaPt, false, Look.Fade(primary ? look.OnAct : look.Text, c), ppd, icon: action == "more");
        dc.DrawText(ft, new Point(r.X + (r.Width - ft.Width) / 2, r.Y + (r.Height - ft.Height) / 2));
    }

    /// A window's name as the expanded list shows it: the group's long name kept short.
    internal static string Short(string label) => label.Replace(" models", "").Replace(" and ", " & ");

    /// What the expanded rows say, for tests.
    internal IReadOnlyList<(string Label, string Reset, string Pct)> Details => [.. _expRows!.Select(r => (r.Label, r.Reset, r.Pct))];
    internal string MetaText => _meta;
    internal bool Wide => _wide;
    internal string NameText => _displayName + _from;
    /// What stands beside each figure: the time until that limit starts anew.
    internal IReadOnlyList<(string Kind, string Left)> Countdowns => [.. _meters.Select(m => (m.Kind, m.Left))];
    internal string? NoteText => _note;
    internal string? ProjectsLine => _projectsLine;
    internal IReadOnlyList<string> ButtonActions => [.. _buttons.Select(b => b.Action)];
    internal Rect ButtonRect(string action) => _buttons.First(b => b.Action == action).Rect;
}

/// The name of a CLI over its accounts, in its colour.
internal sealed class AccountsTop : Drawn
{
    public string Title { get; }
    readonly string _cli;

    public AccountsTop(string title, string cli, bool first)
    {
        (Title, _cli) = (title, cli);
        (Width, Height) = (AccountRow.BaseWidth, first ? 23 : 25);
        Margin = new Thickness(0, first ? 0 : 8, 0, 0);
        HorizontalAlignment = HorizontalAlignment.Left;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var title = Ink.Line(Title, 10.5, true, Look.Current.Cli(_cli), Ppd);
        dc.DrawText(title, new Point(1, Height - 8 - title.Baseline + 3));
    }
}
