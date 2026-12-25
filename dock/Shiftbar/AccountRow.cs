using System.Drawing.Drawing2D;

namespace Shiftbar;

/// One account as a slim row: name, one meta line, a weekly pace line when the engine gives one, and two hairline meters.
/// Clicking expands it (animated) to show every window, reset times and actions.
public sealed class AccountRow : Control
{
    public event Action<Account>? SwitchClicked;
    public event Action<Account>? TerminalClicked;
    public event Action<Account, string>? MenuAction;
    public event Action<AccountRow>? ExpandRequested;
    /// The "Browser profile" submenu's (label, MenuAction, checked) entries, read when the menu opens; null or none: no submenu.
    public Func<Account, IReadOnlyList<(string Label, string Action, bool Checked)>?>? BrowserChoices;

    public const int BaseWidth = 320;
    static readonly Font NameFont = Ui.CachedFont(9f, semibold: true), MetaFont = Ui.CachedFont(8f), SmallFont = Ui.CachedFont(7.5f);

    readonly Account _a;
    readonly DateTimeOffset _now;
    readonly List<(string Label, Window W, string? Extra)> _windows = [];
    readonly List<(string Kind, double? Pct, string Text, int TextW)> _meters;
    readonly string _displayName, _meta;
    readonly string? _note;
    readonly (string Text, bool Warn)? _pace;
    readonly int _collapsed, _expandedHeight;
    readonly int _pad, _right, _textX, _nameWidth;
    readonly int _barW, _barX, _labelW, _pctW;
    readonly float _barH;
    bool _ring;
    readonly IReadOnlyList<ProjectMapping> _projects;
    readonly string? _projectsLine; // only when every leaf name fits on one line; the context menu always lists them
    readonly string? _projectsTip;
    readonly ToolTip _tip;
    readonly bool _ownsTip;
    readonly List<(Rectangle Rect, string Action, string Label)> _buttons = [];
    List<(string Label, string Reset, string Pct, int PctW, double RawPct)>? _expRows;
    int _expCol;
    bool _expPrepared;
    Rectangle _projectsRect;
    float _t, _target; // 0 = collapsed, 1 = expanded
    bool _hover, _tipOn;
    Tween _hv, _ripple = new(1);
    Tween[] _bars = [];
    string? _hot;

    public Account Account => _a;
    public bool Expanded => _target > 0.5f;

    int Collapsed => _collapsed;

    /// The keyboard focus ring (Up/Down in the flyout).
    public bool Ring
    {
        get => _ring;
        set { if (_ring == value) return; _ring = value; Invalidate(); }
    }

    public AccountRow(Account a, DateTimeOffset now, IReadOnlyList<ProjectMapping>? projects = null, ToolTip? sharedTip = null)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.StandardDoubleClick, false); // a quick second click is a click, not a lost double-click
        _a = a;
        _now = now;
        _tip = sharedTip ?? new ToolTip();
        _ownsTip = sharedTip == null;
        Width = Ui.S(BaseWidth);
        _pad = Ui.S(12);
        _right = Width - _pad;
        _textX = _pad + Ui.S(14);
        _nameWidth = Width - _textX - Ui.S(150);
        _pctW = Ui.S(32);
        _barW = Ui.S(72);
        _labelW = Ui.S(18);
        _barX = _right - _pctW - Ui.S(6) - _barW;
        _barH = Math.Max(2, Ui.S(3));
        Margin = new Padding(0, 0, 0, Ui.S(2));
        Cursor = Cursors.Hand;

        _displayName = string.IsNullOrEmpty(a.Alias) ? a.Email : a.Alias;
        _meta = BuildMeta(a);
        var rawMeters = MetersOf(a);
        _meters = new List<(string, double?, string, int)>(rawMeters.Count);
        foreach (var (kind, pct) in rawMeters)
        {
            var txt = pct is { } p ? $"{p:0}%" : "–";
            _meters.Add((kind, pct, txt, TextRenderer.MeasureText(txt, MetaFont, Size.Empty, TextFormatFlags.NoPadding).Width));
        }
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
        _note = notes.Count > 0 ? string.Join(" · ", notes) : null;
        _pace = Summary.Pace(a, now);
        _collapsed = Ui.S(_pace != null ? 64 : 52);
        Height = _collapsed;
        _projects = projects ?? [];
        if (_projects.Count > 0)
        {
            var line = "Projects · " + string.Join(", ", _projects.Select(p => p.Leaf));
            if (TextRenderer.MeasureText(line, MetaFont, Size.Empty, TextFormatFlags.NoPadding).Width <= Ui.S(BaseWidth) - Ui.S(38))
                _projectsLine = line;
            _projectsTip = string.Join("\n", _projects.Select(p => p.Folder));
        }
        _expandedHeight = _collapsed + _windows.Count * Ui.S(22) + (_note != null ? Ui.S(22) : 0) + (_projectsLine != null ? Ui.S(22) : 0) + Ui.S(44);
    }

    int ExpandedHeight => _expandedHeight;

    public bool Animating => _t != _target;

    /// One animation frame at a fixed 15ms step (backwards-compatible entry point).
    public void Step() => Step(0.015f);

    /// Frame-rate-independent exponential ease matching the original 0.35 per 15ms curve (`-ln(0.65)/0.015 = 28.72`).
    public void Step(float dt)
    {
        var alpha = 1f - MathF.Exp(-Math.Clamp(dt, 0.001f, 0.05f) * 28.72f);
        _t += (_target - _t) * alpha;
        if (Math.Abs(_target - _t) < 0.015f) _t = _target;
        // Round, not truncate: the closing and opening rows' heights then still add up to the same total, so no 1px wobble.
        var next = _collapsed + (int)Math.Round((_expandedHeight - _collapsed) * _t);
        if (Height != next) Height = next;
    }

    /// Animated: the caller drives Step() until Animating is false.
    public void SetExpanded(bool expanded, bool animate = true)
    {
        _target = expanded ? 1 : 0;
        if (!animate || !IsHandleCreated) { _t = _target; Height = expanded ? _expandedHeight : _collapsed; }
    }

    void PrepareExpanded(Graphics g)
    {
        if (_expPrepared) return;
        _expPrepared = true;
        var maxLabel = 0;
        _expRows = new List<(string, string, string, int, double)>(_windows.Count);
        foreach (var (label, w, extra) in _windows)
        {
            var sh = Short(label);
            var lw = TextRenderer.MeasureText(g, sh, MetaFont, Size.Empty, TextFormatFlags.NoPadding).Width;
            if (lw > maxLabel) maxLabel = lw;
            var reset = w.ResetsAt is { } r ? "resets " + Format.When(r, _now) : "";
            if (extra != null) reset = extra + (reset.Length > 0 ? " · " + reset : "");
            var pct = $"{w.Pct:0}%";
            var pw = TextRenderer.MeasureText(g, pct, MetaFont, Size.Empty, TextFormatFlags.NoPadding).Width;
            _expRows.Add((sh, reset, pct, pw, w.Pct));
        }
        _expCol = Math.Min((_right - _textX) / 2, Math.Max(Ui.S(96), maxLabel + Ui.S(8)));

        var y = _collapsed + Ui.S(2) + _windows.Count * Ui.S(22);
        if (_note != null) y += Ui.S(22);
        if (_projectsLine != null)
        {
            _projectsRect = new Rectangle(_textX, y, _right - _textX, MetaFont.Height);
            y += Ui.S(22);
        }
        else _projectsRect = Rectangle.Empty;

        y += Ui.S(6);
        _buttons.Clear();
        int bx = _textX, bh = Ui.S(26);
        if (!_a.Active) bx = AddButton("Switch", "switch", bx, y, bh, g);
        bx = AddButton("Terminal", "terminal", bx, y, bh, g);
        AddButton("More", "more", bx, y, bh, g);
    }

    int AddButton(string text, string action, int x, int y, int h, Graphics g)
    {
        var w = TextRenderer.MeasureText(g, text, MetaFont, Size.Empty, TextFormatFlags.NoPadding).Width + Ui.S(22);
        var r = new Rectangle(x, y, w, h);
        _buttons.Add((r, action, text));
        return r.Right + Ui.S(6);
    }

    static string BuildMeta(Account a)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(a.Alias)) parts.Add(a.Email);
        if (a.PlanLabel is { } plan) parts.Add(plan);
        if (a.Active) parts.Add("active");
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
        return parts.Count > 0 ? string.Join(" · ", parts) : $"account {a.Number}";
    }

    string? HitButton(Point p)
    {
        if (_t <= 0.01f) return null;
        for (int i = 0; i < _buttons.Count; i++)
            if (_buttons[i].Rect.Contains(p)) return _buttons[i].Action;
        return null;
    }

    /// The meters' current readings, for the next row of this account to ease on from.
    internal double?[] MeterValues
    {
        get { var now = Motion.Now; var v = new double?[_meters.Count]; for (var i = 0; i < v.Length; i++) v[i] = _meters[i].Pct is null ? null : _bars[i].Value(now); return v; }
    }

    /// Opening: the meters fill from empty, `delay` ms from now (rows cascade).
    /// The figure beside a meter shows the reading at once; only the bar fills, from `from` of it (never an empty track).
    internal void BeginIntro(double delay, double now, double ms = 240, double from = 0.15)
    {
        var any = false;
        for (var i = 0; i < _meters.Count; i++)
            if (_meters[i].Pct is { } p && p > 0) any |= _bars[i].From(p * from, p, ms, Motion.Settle, now, delay);
        if (any) Animate();
    }

    /// A refresh changed a reading: the meter and its figure ease from the old one.
    internal void CarryFrom(double?[]? before)
    {
        if (before == null || before.Length != _meters.Count) return;
        var now = Motion.Now;
        var any = false;
        for (var i = 0; i < _meters.Count; i++)
        {
            if (_meters[i].Pct is not { } to || before[i] is not { } from || Math.Abs(from - to) < 0.5) continue;
            any |= _bars[i].From(from, to, 300, Motion.Settle, now); // the figure is the new one at once; the bar catches up
        }
        if (any) Animate();
    }

    /// This account just became the active one: one ring goes out from its dot.
    internal void Ripple(double delay = 0)
    {
        if (_ripple.From(0, 1, 420, Motion.Enter, delay: delay)) Animate();
    }

    void Animate() => Motion.Run(this, now =>
    {
        Invalidate();
        if (!_hv.Done(now) || !_ripple.Done(now)) return true;
        foreach (var b in _bars) if (!b.Done(now)) return true;
        return false;
    });

    void Hover(bool on)
    {
        _hover = on;
        if (_hv.Set(on ? 1 : 0, on ? Motion.Faster : Motion.Fast + 50, Motion.Fade)) Animate();
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { Hover(true); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e)
    {
        Hover(false);
        _hot = null;
        if (_tipOn) { _tipOn = false; _tip.SetToolTip(this, null); }
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var hot = HitButton(e.Location);
        if (hot != _hot) { _hot = hot; Invalidate(); }
        var overProjects = _projectsLine != null && _t > 0.01f && _projectsRect.Contains(e.Location);
        if (overProjects != _tipOn)
        {
            _tipOn = overProjects;
            _tip.SetToolTip(this, overProjects ? _projectsTip : null);
        }
        base.OnMouseMove(e);
    }

    Point _downAt;
    internal Point PressedAt => _downAt;
    internal int CollapsedHeight => _collapsed;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        _downAt = e.Location;
        base.OnMouseDown(e);
    }

    /// What was pressed is what is clicked: the press decides, not where the button comes up. A press on the gliding
    /// picture lands here after the row has moved under the pointer, and the release then falls somewhere else in it.
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        var at = _downAt;
        if (e.Button == MouseButtons.Right) { ShowMenu(at); return; }
        var hit = HitButton(at);
        switch (hit)
        {
            case "switch": SwitchClicked?.Invoke(_a); return;
            case "terminal": TerminalClicked?.Invoke(_a); return;
            case "more":
                for (int i = 0; i < _buttons.Count; i++)
                    if (_buttons[i].Action == "more") { ShowMenu(new Point(_buttons[i].Rect.Left, _buttons[i].Rect.Bottom + Ui.S(2))); return; }
                return;
        }
        if (at.Y < _collapsed) ExpandRequested?.Invoke(this);
    }

    internal ContextMenuStrip ShowMenu(Point at)
    {
        var menu = new ContextMenuStrip();
        if (!_a.Active) menu.Items.Add("Switch to this account", null, (_, _) => SwitchClicked?.Invoke(_a));
        menu.Items.Add("Open terminal", null, (_, _) => TerminalClicked?.Invoke(_a));
        if (_a.Provider != "claude") // Codex, Grok, Antigravity: usage, switching and its exclusion; folders, aliases and browsers are Claude-engine features
        {
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_a.Disabled ? "Include in auto-switch" : "Exclude from auto-switch", null,
                (_, _) => MenuAction?.Invoke(_a, _a.Disabled ? "enable" : "disable"));
            menu.Items.Add("Log in again…", null, (_, _) => MenuAction?.Invoke(_a, "reenroll"));
            menu.Items.Add("Remove…", null, (_, _) => MenuAction?.Invoke(_a, "remove"));
            MenuRenderer.Apply(menu);
            MenuRenderer.DisposeOnClose(menu);
            menu.Show(this, at);
            return menu;
        }
        menu.Items.Add("Assign project folder…", null, (_, _) => MenuAction?.Invoke(_a, "map"));
        if (_projects.Count > 0)
        {
            var proj = new ToolStripMenuItem("Projects");
            foreach (var p in _projects)
            {
                var folder = new ToolStripMenuItem(p.Leaf) { ToolTipText = p.Folder };
                folder.DropDownItems.Add("Open terminal", null, (_, _) => MenuAction?.Invoke(_a, "project-open:" + p.Folder));
                folder.DropDownItems.Add("Remove", null, (_, _) => MenuAction?.Invoke(_a, "project-remove:" + p.Folder));
                proj.DropDownItems.Add(folder);
            }
            menu.Items.Add(proj);
        }
        if (BrowserChoices?.Invoke(_a) is { Count: > 0 } choices)
        {
            var browser = new ToolStripMenuItem("Browser profile");
            foreach (var (label, action, on) in choices)
                browser.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => MenuAction?.Invoke(_a, action)) { Checked = on });
            menu.Items.Add(browser);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_a.Disabled ? "Include in auto-switch" : "Exclude from auto-switch", null,
            (_, _) => MenuAction?.Invoke(_a, _a.Disabled ? "enable" : "disable"));
        menu.Items.Add("Rename…", null, (_, _) => MenuAction?.Invoke(_a, "alias"));
        menu.Items.Add("Log in again…", null, (_, _) => MenuAction?.Invoke(_a, "reenroll"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Remove…", null, (_, _) => MenuAction?.Invoke(_a, "remove"));
        MenuRenderer.Apply(menu);
        MenuRenderer.DisposeOnClose(menu);
        menu.Show(this, at);
        return menu;
    }

    /// Paints the row onto `g` (its own size, at 0,0) without a window message: the flyout's opening redraws filling rows
    /// into their pictures every frame, and WM_PRINT costs several times the paint itself.
    /// GDI text drawn through a bitmap's Graphics comes out dark-fringed; through a Graphics on that bitmap's device
    /// context (what WM_PRINT does) it is exact, so the paint goes there.
    internal void PaintInto(Graphics g)
    {
        var hdc = g.GetHdc();
        try
        {
            using var dc = Graphics.FromHdc(hdc);
            using var e = new PaintEventArgs(dc, ClientRectangle);
            OnPaint(e);
        }
        finally { g.ReleaseHdc(hdc); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var pal = Palette.Current;
        var g = e.Graphics;
        if (Parent != null && Parent.BackColor != pal.Back) g.Clear(Parent.BackColor);
        else g.FillRectangle(pal.BackBrush, ClientRectangle);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var now = Motion.Now;
        var bg = _t > 0 ? 1 : _hv.Value(now);
        if (bg > 0)
        {
            using var path = Ui.Round(new RectangleF(0, 0, Width - 1, Height - 1), Ui.S(6));
            if (bg >= 1) g.FillPath(pal.HoverBrush, path);
            else { using var hb = new SolidBrush(Motion.WithAlpha(pal.Hover, bg)); g.FillPath(hb, path); }
        }

        // Identity: name and meta line, the active account's dot beside them.
        if (_a.Active)
        {
            float d = Ui.S(6);
            g.FillEllipse(pal.LiveBrush, _pad, Ui.S(15), d, d);
            var rp = _ripple.Value(now);
            if (rp < 1)
            {
                float cx = _pad + d / 2, cy = Ui.S(15) + d / 2, r = d / 2 * (1 + 1.4f * (float)rp);
                using var ring = new Pen(Motion.WithAlpha(pal.Live, 0.6 * (1 - rp)), Math.Max(1f, Ui.S(3) / 2f));
                g.DrawEllipse(ring, cx - r, cy - r, 2 * r, 2 * r);
            }
        }
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(g, _displayName, NameFont, new Rectangle(_textX, Ui.S(9), _nameWidth, NameFont.Height), _a.Disabled ? pal.Muted : pal.Text, flags);
        TextRenderer.DrawText(g, _meta, MetaFont, new Rectangle(_textX, Ui.S(28), _nameWidth, MetaFont.Height), pal.Muted, flags);
        if (_pace is { } pace)
            TextRenderer.DrawText(g, pace.Text, MetaFont, new Rectangle(_textX, Ui.S(44), _right - _textX, MetaFont.Height), pace.Warn ? Palette.Warn : pal.Muted, flags);
        if (_ring)
        {
            using var ring = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 2, Height - 2), Ui.S(6));
            g.DrawPath(pal.RingPen, ring);
        }

        // Hairline meters on the right for the windows this account has. No usage yet: two empty placeholders.
        if (_meters.Count == 1) Meter(g, pal, 0, Ui.S(21), now);
        else { Meter(g, pal, 0, Ui.S(12), now); Meter(g, pal, 1, Ui.S(30), now); }

        if (_t <= 0.01f) return;

        // Expanded: every window with its reset, then actions (measured once, zero HRGN clip allocation).
        PrepareExpanded(g);
        g.SetClip(ClientRectangle);
        // Opening, each line of details fades in once the growing edge has passed it, so none is ever seen cut; closing,
        // they all go in the first part of the collapse.
        var under = Motion.Over(pal.Back, pal.Hover);
        var span = Math.Max(1f, _expandedHeight - _collapsed);
        var opening = _target > 0.5f;
        float LineC(int bottom) => (float)Motion.Fade(opening
            ? Math.Clamp((_t - Math.Clamp((bottom - _collapsed) / span, 0, 1) * 0.82f) / 0.18f, 0, 1)
            : Math.Clamp((_t - 0.7f) / 0.3f, 0, 1));
        float c = 1;
        Color In(Color fg) => c >= 1 ? fg : Motion.Lerp(under, fg, c);
        const int dy = 0;
        int y = _collapsed + Ui.S(2) + dy;
        var expRows = _expRows!;
        for (int i = 0; i < expRows.Count; i++)
        {
            var r = expRows[i];
            c = LineC(y + MetaFont.Height);
            TextRenderer.DrawText(g, r.Label, MetaFont, new Rectangle(_textX, y, _expCol - Ui.S(4), MetaFont.Height), In(pal.Text), TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, r.Pct, MetaFont, new Point(_right - r.PctW, y), In(r.RawPct >= Palette.WarnPct ? pal.Meter(r.RawPct) : pal.Text), TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, r.Reset, MetaFont, new Rectangle(_textX + _expCol, y, _right - r.PctW - Ui.S(8) - _textX - _expCol, MetaFont.Height), In(pal.Muted), flags);
            y += Ui.S(22);
        }
        if (_note != null)
        {
            c = LineC(y + MetaFont.Height);
            TextRenderer.DrawText(g, _note, MetaFont, new Rectangle(_textX, y, _right - _textX, MetaFont.Height), In(pal.Muted), flags);
            y += Ui.S(22);
        }
        c = LineC(_projectsRect.Bottom);
        if (_projectsLine != null)
            TextRenderer.DrawText(g, _projectsLine, MetaFont, new Rectangle(_projectsRect.X, _projectsRect.Y + dy, _projectsRect.Width, _projectsRect.Height), In(pal.Muted), flags);

        for (int i = 0; i < _buttons.Count; i++)
        {
            var b = _buttons[i];
            var br = b.Rect;
            c = LineC(br.Bottom);
            DrawButton(g, pal, br, b.Action, b.Label, primary: b.Action == "switch", c, under);
        }
    }

    /// The collapsed row's meters, as a Claude account's: 5-hour on top, weekly under it. Windows all named per model group
    /// (Antigravity) give the same pair, each the busiest group's figure for that window; a lone kind or unknown names: the
    /// busiest window. No usage yet: two empty placeholders.
    internal static List<(string Kind, double? Pct)> MetersOf(Account a)
    {
        var u = a.ShownUsage;
        var meters = new List<(string, double?)>();
        if (u?.FiveHour is { } f) meters.Add(("5h", f.Pct));
        if (u?.SevenDay is { } s) meters.Add(("wk", s.Pct));
        if (meters.Count == 0 && u?.Scoped is { Count: > 0 } named && a.Provider != ProviderSwitch.Claude)
        {
            foreach (var kind in new[] { "5h", "wk", "mo" })
                if (named.Where(w => KindOf(w.Name) == kind).Select(w => (double?)w.Pct).Max() is { } top) meters.Add((kind, top));
            if (meters.Count > 2) meters = meters.Take(2).ToList();
            if (meters.Count == 0 && named.MaxBy(w => w.Pct) is { } busiest) meters.Add((KindOf(busiest.Name), busiest.Pct));
        }
        if (meters.Count == 0) meters.AddRange([("5h", null), ("wk", null)]);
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

    void Meter(Graphics g, Palette pal, int i, int y, double now)
    {
        var m = _meters[i];
        TextRenderer.DrawText(g, m.Kind, SmallFont, new Point(_barX - _labelW, y + Ui.S(1)), pal.Faint, TextFormatFlags.NoPadding);
        float by = y + Ui.S(6);
        using (var path = Ui.Round(new RectangleF(_barX, by, _barW, _barH), _barH / 2)) g.FillPath(pal.TrackBrush, path);
        // The bar shows where it is in its ease; its colour is the reading's own from the first frame.
        var shown = m.Pct is null ? 0 : _bars[i].Value(now);
        if (m.Pct is { } v && v > 0 && shown > 0.05)
        {
            using var path = Ui.Round(new RectangleF(_barX, by, Math.Max(_barH, (float)(_barW * Math.Clamp(shown, 0, 100) / 100)), _barH), _barH / 2);
            if (_a.Usage != null) g.FillPath(pal.MeterBrush(v), path);
            else
            {
                var c = pal.Meter(v);
                using var fill = new SolidBrush(Color.FromArgb(c.A / 2, c));
                g.FillPath(fill, path);
            }
        }
        var tc = m.Pct is { } q && q >= Palette.WarnPct ? pal.Meter(q) : pal.Text;
TextRenderer.DrawText(g, m.Text, MetaFont, new Point(_right - m.TextW, y), m.Pct == null ? pal.Faint : tc, TextFormatFlags.NoPadding);
    }

    void DrawButton(Graphics g, Palette pal, Rectangle r, string action, string text, bool primary, float c, Color under)
    {
        using var path = Ui.Round(new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1, r.Height - 1), Ui.S(5));
        var hot = _hot == action;
        if (primary)
        {
            if (!hot && c >= 1) g.FillPath(pal.LiveBrush, path);
            else { using var b = new SolidBrush(Motion.WithAlpha(Color.FromArgb(hot ? 220 : 255, pal.Live), c)); g.FillPath(b, path); }
        }
        else
        {
            if (hot) g.FillPath(pal.PressedBrush, path);
            if (c >= 1) g.DrawPath(pal.BorderPen, path);
            else { using var pen = new Pen(Motion.WithAlpha(pal.Border, c)); g.DrawPath(pen, path); }
        }
        var fg = primary ? (c >= 1 ? pal.Back : Motion.Lerp(Motion.Over(under, pal.Live), pal.Back, c)) : (c >= 1 ? pal.Text : Motion.Lerp(under, pal.Text, c));
        TextRenderer.DrawText(g, text, MetaFont, r, fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsTip) _tip.Dispose();
        else if (disposing) _tip.SetToolTip(this, null); // the flyout's shared ToolTip would keep this row alive
        base.Dispose(disposing);
    }
}

