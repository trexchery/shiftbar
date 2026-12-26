using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace Shiftbar.Fly;

/// One account by its full address. The one in use has both its limits in large figures over their bars; one at rest is a line
/// with the limit that is closest to running out.
/// Clicking expands it (the row grows; its details come in line by line) to show every window, reset times and actions.
internal sealed class AccountRow : Drawn
{
    public event Action<Account>? SwitchClicked;
    public event Action<Account>? TerminalClicked;
    public event Action<Account, string>? MenuAction;
    public event Action<AccountRow>? ExpandRequested;
    /// The "Browser profile" submenu's (label, MenuAction, checked) entries, read when the menu opens; null or none: no submenu.
    public Func<Account, IReadOnlyList<(string Label, string Action, bool Checked)>?>? BrowserChoices;

    public const double BaseWidth = 320;
    /// Opening or closing a row, on the settling curve.
    public const double ExpandMs = 240;
    const double NamePt = 10, MetaPt = 9, BigPt = 15.5, RestPt = 13, TitlePt = 9.25;
    const double Pad = 14, Right = BaseWidth - Pad, TextX = Pad, Gap = 18, BarH = 6;

    readonly Account _a;
    readonly DateTimeOffset _now;
    readonly List<(string Label, Window W, string? Extra)> _windows = [];
    readonly List<(string Kind, double? Pct, string Left)> _meters;
    readonly string _displayName, _from, _meta;
    /// The address has a line of its own: beside the CLI's name, or the figure, it would be cut.
    readonly bool _wide;
    /// Whether nothing is out of the ordinary with it.
    readonly bool _plain;
    /// The CLI this is the first account of: said on its first line.
    public string? Title { get; init; }
    bool _joinsAbove, _joinsBelow;
    readonly string? _note;
    readonly double _collapsed, _expandedHeight;
    readonly IReadOnlyList<ProjectMapping> _projects;
    readonly string? _projectsLine;
    readonly List<(Rect Rect, string Action, string Label)> _buttons = [];
    List<(string Label, string Reset, string Pct, double RawPct)>? _expRows;
    double _expCol;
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

    public AccountRow(Account a, DateTimeOffset now, IReadOnlyList<ProjectMapping>? projects = null)
    {
        _a = a;
        _now = now;
        Width = BaseWidth;
        Margin = new Thickness(0, 0, 0, 8);
        Cursor = Cursors.Hand;
        ClipToBounds = true;

        (_displayName, _from) = Address(a);
        (_meta, _plain) = BuildMeta(a);
        var limits = LimitsOf(a);
        var spent = limits.Any(l => l is { Kind: "wk" or "mo", Pct: >= 99.5 }); // no 5 hours are ready while the week is gone
        _meters = [.. limits.Select(m => (m.Kind, m.Pct, m.Kind == "5h" && spent ? "" : (m.Pct >= 99.5 && m.ResetsAt - now is { TotalHours: > 0 and < 10 } back ? $"{(int)back.TotalHours}h {back.Minutes:00}m" : Format.Left(m.ResetsAt, now)) is { Length: > 0 } left ? left : m is { Kind: "5h", Pct: < 0.5 } ? "ready" : ""))];
        _bars = new Tween[_meters.Count];
        for (var i = 0; i < _meters.Count; i++) _bars[i] = new(_meters[i].Pct ?? 0);

        var u = a.ShownUsage;
        if (u?.FiveHour is { } fh) _windows.Add(("5-hour", fh, null));
        if (u?.SevenDay is { } sd) _windows.Add(("Weekly", sd, null));
        // Claude names a model family (its weekly window); another CLI's name already says which window it is.
        if (a.Provider == ProviderSwitch.Agy && u is { FiveHour: null, SevenDay: null, Scoped: { Count: > 0 } groups })
        {
            // Antigravity: one 5-hour and one weekly line, each the busiest model group's, like the collapsed meters.
            if (Busiest(groups, "5h") is { } g5) _windows.Add(("5-hour", g5, null));
            if (Busiest(groups, "wk") is { } gw) _windows.Add(("Weekly", gw, null));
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
        _wide = !Fits(a, NamePt, a.Active, Right - TextX - (a.Active ? Ink.Width(ProviderCli.Title(a.Provider), TitlePt, true) + 10 : 58));
        _collapsed = a.Active ? 86 + (_plain ? 0 : 18) + (_wide ? 19 : 0) : 48;
        Height = _collapsed;
        _projects = projects ?? [];
        if (_projects.Count > 0)
        {
            var line = "Projects · " + string.Join(", ", _projects.Select(p => p.Leaf));
            if (Ink.Width(line, MetaPt) <= BaseWidth - 38) _projectsLine = line;
        }
        _expandedHeight = _collapsed + _windows.Count * 22 + (_note != null ? 22 : 0) + (_projectsLine != null ? 22 : 0) + 44;
        Prepare();
    }

    /// What an account goes by, and the rest of its address a shade back. The whole address, always: two accounts may well share
    /// the part before the @. A nickname stands before it, unless it is that very part.
    internal static (string Name, string From) Address(Account a)
    {
        var at = a.Email.IndexOf('@');
        var local = at > 0 ? a.Email[..at] : a.Email;
        return !string.IsNullOrEmpty(a.Alias) && !a.Alias.Equals(local, StringComparison.OrdinalIgnoreCase) ? (a.Alias, "  " + a.Email) : (local, at > 0 ? a.Email[at..] : "");
    }

    /// Whether the address has room at `pt`, or a little under it.
    internal static bool Fits(Account a, double pt, bool strong, double room) =>
        Address(a) is var (name, from) && (Ink.Width(name, pt, strong) + Ink.Width(from, pt)) * 0.92 <= room;

    /// The address with its baseline at `y`, in letters small enough to show all of it in `room`; cut, only past what can be read.
    internal static void DrawAddress(DrawingContext dc, Account a, double pt, bool strong, SolidColorBrush front, SolidColorBrush back, Point at, double room, double ppd)
    {
        var (name, from) = Address(a);
        double first = Ink.Width(name, pt, strong), all = first + Ink.Width(from, pt);
        if (all > room) { var to = Math.Max(7.5, Math.Floor(pt * room / all * 20) / 20); first *= to / pt; all *= to / pt; pt = to; }
        var one = Ink.Line(name, pt, strong, front, ppd, all > room + 1 ? Math.Min(first + 1, room * 0.65) : 0);
        dc.DrawText(one, new Point(at.X, at.Y - one.Baseline));
        if (from.Length == 0) return;
        var x = one.WidthIncludingTrailingWhitespace;
        var two = Ink.Line(from, pt, false, back, ppd, all > room + 1 ? Math.Max(1, room - x) : 0);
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
            _expRows.Add((sh, reset, $"{w.Pct:0}%", w.Pct));
        }
        _expCol = Math.Min((Right - TextX) / 2, Math.Max(80, Math.Ceiling(maxLabel) + 8));

        var y = _collapsed + 2 + _windows.Count * 22;
        if (_note != null) y += 22;
        if (_projectsLine != null)
        {
            _projectsRect = new Rect(TextX, y, Right - TextX, 15);
            y += 22;
        }
        else _projectsRect = Rect.Empty;

        y += 6;
        double bx = TextX;
        if (!_a.Active) bx = AddButton("Switch", "switch", bx, y);
        bx = AddButton("Terminal", "terminal", bx, y);
        _buttons.Add((new Rect(Right - 26, y, 26, 26), "more", "\uE712")); // an icon at the edge, not a twin of the button beside it
    }

    double AddButton(string text, string action, double x, double y)
    {
        var r = new Rect(x, y, Math.Ceiling(Ink.Width(text, MetaPt)) + 22, 26);
        _buttons.Add((r, action, text));
        return r.Right + 6;
    }

    /// The next account of the same CLI follows right under this one, or this one follows another: together they are one card.
    public void JoinBelow() { _joinsBelow = true; Margin = new Thickness(0); InvalidateVisual(); }
    public void JoinAbove() { _joinsAbove = true; InvalidateVisual(); }


    static (string Text, bool Plain) BuildMeta(Account a)
    {
        var parts = new List<string>();
        if (a.Disabled) parts.Add("excluded");
        var status = a.UsageStatus switch
        {
            "token_expired" => "token expired",
            "relogin_required" => "login expired",
            "unavailable" => a.LastGoodUsage != null ? "last known" : "no data",
            "api_key" => "API key",
            "no_credentials" => "no login",
            "foreign_credential" => "needs switch",
            _ => null,
        };
        if (status != null) parts.Add(status);
        // Readings older than 5 minutes say so, instead of looking current.
        if ((a.Usage != null ? a.UsageAgeSeconds : a.LastGoodAgeSeconds) is { } age && age >= 300)
            parts.Add(Format.Age(age));
        return (string.Join(" · ", parts), parts.Count == 0);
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
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // the whole row takes the pointer
        // One piece of its CLI's card: where it joins a neighbour, its rounded end lies past the row's edge, clipped away.
        double from = _joinsAbove ? -20 : 0.5, to = _joinsBelow ? h + 20 : h - 0.5;
        var tile = Round(new Rect(0.5, from, w - 1, to - from), Look.Corner);
        look.Raise(dc, tile);
        if (_joinsBelow) dc.DrawRectangle(look.TileEdge, null, new Rect(Pad, h - 1, w - 2 * Pad, 1));
        if (_hv.Value(now) is var bg and > 0) dc.DrawRoundedRectangle(Look.Fade(look.Hover, bg), null, new Rect(5, 2, w - 10, h - 5), 6, 6);

        // Who it is; the one in use in full, marked at the edge in its CLI's colour, the others a shade back.
        if (_a.Active)
        {
            var mine = look.Cli(_a.Provider);
            var rp = _ripple.Value(now); // just switched to: its colour washes over the row once, and its mark grows
            if (rp < 1) dc.DrawRoundedRectangle(Look.Fade(mine, 0.3 * (1 - rp)), null, new Rect(1, 1, w - 2, h - 3), 6, 6);
            var tall = 22 * (0.3 + 0.7 * Math.Min(1, rp));
            dc.DrawRoundedRectangle(mine, null, new Rect(0, 20 - tall / 2, 3, tall), 1.5, 1.5);
        }
        if (_a.Active) InUse(dc, look, now, ppd); else AtRest(dc, look, ppd);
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
        var y = _collapsed + 2;
        foreach (var r in _expRows!)
        {
            var c = LineC(y + 15);
            dc.DrawText(Ink.Line(r.Label, MetaPt, false, Look.Fade(look.Text, c), ppd, _expCol - 4), new Point(TextX, y));
            var pct = Ink.Line(r.Pct, MetaPt, false, Look.Fade(r.RawPct >= Palette.WarnPct ? look.Meter(r.RawPct) : look.Text, c), ppd);
            if (!(_a.Active && r.Label is ("5-hour" or "Weekly"))) dc.DrawText(pct, new Point(Right - pct.WidthIncludingTrailingWhitespace, y)); // those stand large above
            dc.DrawText(Ink.Line(r.Reset, MetaPt, false, Look.Fade(look.Muted, c), ppd,
                Math.Max(1, Right - pct.WidthIncludingTrailingWhitespace - 8 - TextX - _expCol)), new Point(TextX + _expCol, y));
            y += 22;
        }
        if (_note != null)
        {
            dc.DrawText(Ink.Line(_note, MetaPt, false, Look.Fade(look.Muted, LineC(y + 15)), ppd, Right - TextX), new Point(TextX, y));
            y += 22;
        }
        if (_projectsLine != null)
            dc.DrawText(Ink.Line(_projectsLine, MetaPt, false, Look.Fade(look.Muted, LineC(_projectsRect.Bottom)), ppd, _projectsRect.Width), _projectsRect.TopLeft);

        foreach (var b in _buttons) DrawButton(dc, look, b.Rect, b.Action, b.Label, b.Action == "switch", LineC(b.Rect.Bottom), ppd);
    }

    void DrawAddress(DrawingContext dc, Look look, double y, double room, double ppd) =>
        DrawAddress(dc, _a, NamePt, _a.Active, _a.Disabled ? look.Muted : _a.Active ? look.Text : look.Soft, look.Muted, new Point(TextX, y + Ink.Line("X", NamePt, false, look.Text, ppd).Baseline), room, ppd);

    static string Word(string kind) => kind switch { "wk" => "week", "mo" => "month", var k => k };
    static string Resets(string left) => left is "" or "ready" ? left : "resets " + left;

    /// The colour of a reading; one that is not to be used promises nothing: no colour says "room".
    SolidColorBrush Tone(Look look, double? pct, SolidColorBrush calm) => pct == null ? look.Faint : _a.Disabled ? look.Muted : pct >= Palette.WarnPct ? look.Meter(pct.Value) : calm;

    void InUse(DrawingContext dc, Look look, double now, double ppd)
    {
        var cli = Title != null ? Ink.Line(Title, TitlePt, true, look.Cli(_a.Provider), ppd) : null;
        if (cli != null) dc.DrawText(cli, new Point(_wide ? TextX : Right - cli.Width, 11));
        double y = 32 + (_wide ? 19 : 0);
        DrawAddress(dc, look, y - 22, Right - TextX - (cli != null && !_wide ? cli.Width + 10 : 0), ppd);
        if (!_plain) { dc.DrawText(Ink.Line(_meta, MetaPt, false, look.Muted, ppd, Right - TextX), new Point(TextX, y - 3)); y += 18; }
        dc.PushOpacity(_a.Usage != null || _a.Disabled ? 1 : 0.6);
        var part = (Right - TextX - Gap * (_meters.Count - 1)) / _meters.Count; // a lone limit has the whole width
        for (var i = 0; i < _meters.Count; i++)
        {
            var m = _meters[i];
            var x = TextX + i * (part + Gap);
            // The figure is the new reading at once; the bar eases to it.
            var out_ = m.Pct >= 99.5; // gone: when it is back is what counts, and gets the room
            var figure = Ink.Line(m.Pct == null ? "–" : $"{m.Pct:0}%", out_ ? RestPt : BigPt, true, Tone(look, m.Pct, look.Text), ppd);
            var baseline = y + Ink.Line("0", BigPt, true, look.Text, ppd).Baseline;
            dc.DrawText(figure, new Point(x, baseline - figure.Baseline));
            var kind = Ink.Line(Word(m.Kind), MetaPt, false, look.Soft, ppd);
            dc.DrawText(kind, new Point(x + figure.Width + 7, baseline - kind.Baseline));
            var room = part - figure.Width - 7 - kind.Width - 8;
            foreach (var said in new[] { out_ && m.Left.Length > 0 ? "back in " + m.Left : "", Resets(m.Left), m.Left }.Where(t => t.Length > 0))
            {
                var left = Ink.Line(said, MetaPt, out_, out_ ? look.Text : look.Muted, ppd);
                if (left.Width > room) continue;
                dc.DrawText(left, new Point(x + part - left.Width, baseline - left.Baseline));
                break;
            }
            var by = y + 31;
            dc.DrawGeometry(look.Track, null, Round(new Rect(x, by, part, BarH), BarH / 2));
            var shown = m.Pct is null ? 0 : _bars[i].Value(now);
            if (m.Pct is { } v && v > 0 && shown > 0.05)
                dc.DrawGeometry(_a.Disabled ? look.Faint : v >= 95 ? look.Critical : v >= Palette.WarnPct ? look.Lamp : look.Ok, null, Round(new Rect(x, by, Math.Max(BarH, part * Math.Clamp(shown, 0, 100) / 100), BarH), BarH / 2));
        }
        dc.Pop();
    }

    /// The limit closest to running out: all that counts of an account that rests.
    internal (string Kind, double? Pct, string Left) Tightest => _meters.MaxBy(m => m.Pct ?? -1);

    /// What an account at rest says under its address.
    internal string RestText
    {
        get
        {
            var m = Tightest;
            if (m.Pct == null || _a.Disabled || _a.StatusNote != null) return _plain ? "no usage yet" : _meta;
            var said = m.Pct >= 99.5 && m.Left.Length > 0 ? $"back in {m.Left}" : m.Left is "" or "ready" ? "" : $"resets {m.Left}";
            return string.Join(" · ", new[] { Word(m.Kind), said, _meta }.Where(t => t.Length > 0));
        }
    }

    void AtRest(DrawingContext dc, Look look, double ppd)
    {
        var m = Tightest;
        dc.PushOpacity(_a.Usage != null || _a.Disabled ? 1 : 0.6);
        var figure = Ink.Line(m.Pct == null ? "–" : $"{m.Pct:0}%", RestPt, true, Tone(look, m.Pct, look.Soft), ppd);
        var meta = Ink.Line(RestText, MetaPt, false, look.Muted, ppd, Right - figure.Width - 14 - TextX);
        // Beside both lines; under an address that needs the whole of the first, on the second.
        dc.DrawText(figure, new Point(Right - figure.Width, _wide ? 25 + meta.Baseline - figure.Baseline : Math.Round((_collapsed - figure.Height) / 2)));
        dc.Pop();
        DrawAddress(dc, look, 6, Right - TextX - (_wide ? 0 : figure.Width + 14), ppd);
        dc.DrawText(meta, new Point(TextX, 25));
    }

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

    // ---- Readings (shared with tests) ----

    /// The collapsed row's meters, as a Claude account's: 5-hour on top, weekly under it. Windows all named per model group
    /// (Antigravity) give the same pair, each the busiest group's figure for that window; a lone kind or unknown names: the
    /// busiest window. No usage yet: two empty placeholders.
    internal static List<(string Kind, double? Pct)> MetersOf(Account a) => [.. LimitsOf(a).Select(l => (l.Kind, l.Pct))];

    internal static List<(string Kind, double? Pct, DateTimeOffset? ResetsAt)> LimitsOf(Account a)
    {
        var u = a.ShownUsage;
        var meters = new List<(string, double?, DateTimeOffset?)>();
        if (u?.FiveHour is { } f) meters.Add(("5h", f.Pct, f.ResetsAt));
        if (u?.SevenDay is { } s) meters.Add(("wk", s.Pct, s.ResetsAt));
        if (meters.Count == 0 && u?.Scoped is { Count: > 0 } named && a.Provider != ProviderSwitch.Claude)
        {
            foreach (var kind in new[] { "5h", "wk", "mo" })
                if (Busiest(named, kind) is { } top) meters.Add((kind, top.Pct, top.ResetsAt));
            if (meters.Count > 2) meters = meters.Take(2).ToList();
            if (meters.Count == 0 && named.MaxBy(w => w.Pct) is { } busiest) meters.Add((KindOf(busiest.Name), busiest.Pct, busiest.ResetsAt));
        }
        if (meters.Count == 0) meters.AddRange([("5h", null, null), ("wk", null, null)]);
        return meters;
    }

    /// The busiest window of one kind ("5h", "wk") among named group windows; null when none is of that kind.
    internal static Window? Busiest(IEnumerable<Window> named, string kind) => named.Where(w => KindOf(w.Name) == kind).MaxBy(w => w.Pct);

    /// The meter's two-letter tag for a window named "Gemini models · 5-hour", "Monthly limit"…
    internal static string KindOf(string? name) => name switch
    {
        null => "",
        _ when name.Contains("5-hour", StringComparison.OrdinalIgnoreCase) => "5h",
        _ when name.Contains("weekly", StringComparison.OrdinalIgnoreCase) => "wk",
        _ when name.Contains("monthly", StringComparison.OrdinalIgnoreCase) => "mo",
        _ => "",
    };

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

/// The top of a CLI's accounts while none of them is in use: its name in its colour.
internal sealed class AccountsTop : Drawn
{
    public string Title { get; }
    readonly string _cli;

    public AccountsTop(string title, string cli)
    {
        (Title, _cli) = (title, cli);
        (Width, Height) = (AccountRow.BaseWidth, 30);
        HorizontalAlignment = HorizontalAlignment.Left;
        ClipToBounds = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        look.Raise(dc, Round(new Rect(0.5, 0.5, ActualWidth - 1, Height + 20), Look.Corner));
        dc.DrawText(Ink.Line(Title, 9.25, true, look.Cli(_cli), Ppd), new Point(14, 10));
    }
}
