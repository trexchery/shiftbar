using System.Runtime.InteropServices;

namespace Shiftbar;

/// Tray flyout. Pinned, it becomes a movable window that stays on the desktop.
public sealed partial class DashboardForm : Form
{
    readonly SmoothFlowPanel _list;
    readonly Label _title, _status;
    readonly BufferedPanel _header, _footer;
    readonly Pill _pin, _close, _refresh, _best, _settingsIcon, _add;
    readonly ToolTip _tips = new();
    readonly System.Windows.Forms.Timer _rowAnim = new() { Interval = 8 };
    readonly System.Diagnostics.Stopwatch _animSw = new();
    double _lastAnimMs;
    int _animScreenHeight;
    bool _rowClockHeld, _lastBestEnabled;
    bool? _appliedDark;
    string _lastRefreshTip = "", _lastBestTip = "";
    bool _stepping; // rows are mid-frame: resize once after all of them, not once per row
    int? _expanded, _ring; // RowKey: one email can be two accounts (two orgs)


    Dictionary<int, double?[]>? _carry;
    HashSet<int>? _wasActive;
    /// Claude accounts by number, the other engines' offset by 1000 per engine: each numbers from 1.
    static int RowKey(Account a) => a.Number + 1000 * (Array.IndexOf(ProviderCli.All, a.Provider) + 1);

    /// The other engines' accounts (or why they could not be read), listed under Claude's in ProviderCli.All order; only those in use.
    public IReadOnlyList<(string Provider, Snapshot? Snap, string? Error)> Others { get; set; } = [];
    Icon? _appIcon;
    string _refreshed = "", _updated = "", _summary = "";
    bool _allSessions;
    (Snapshot? Snap, string? Error, IReadOnlyList<ProjectMapping>? Projects, IReadOnlyList<LiveSession>? Sessions, double Line) _last = (null, null, null, null, Summary.DefaultLine);

    /// The refresh states: `Offline` is the one the header shows; the rest live in the refresh button's tip.
    public const string Updating = "updating…", Offline = "offline";

    public bool Pinned { get; private set; }
    /// Above 0 while a dialog of the flyout's own is up (a folder picker): losing focus to it must not hide the flyout.
    public int HoldOpen { get; set; }

    SettingsPanel? _settings;
    public bool SettingsOpen => _settings != null;

    public event Action<Account>? SwitchRequested;
    public event Action<Account>? TerminalRequested;
    public event Action<Account, string>? AccountAction;
    public Func<Account, IReadOnlyList<(string Label, string Action, bool Checked)>?>? BrowserChoices; // handed to each row
    public event Action<LiveSession>? SessionTerminalRequested, ContinueRequested;
    public event Action? RefreshRequested, SettingsRequested, AddRequested, UseBestRequested, Moved, DismissStarted;
    public event Action<bool>? PinToggled;

    public DashboardForm()
    {
        Text = "Shiftbar";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        KeyPreview = true;
        DoubleBuffered = true;
        Width = Ui.S(AccountRow.BaseWidth + 16);
        Icon = TrayIcons.App;
        Padding = new Padding(1);
        _rowAnim.Tick += (_, _) => StepRows();

        // The header: the icon and the name with the actions beside them, and under them, full width, the cross-account summary.
        _header = new BufferedPanel { Dock = DockStyle.Top, Height = Ui.S(52) };
        _header.Paint += (_, e) => e.Graphics.DrawIcon(_appIcon ??= new Icon(TrayIcons.App, Ui.S(24), Ui.S(24)), new Rectangle(Ui.S(14), Ui.S(14), Ui.S(24), Ui.S(24)));
        _title = new Label { Text = "Shiftbar", Font = Ui.CachedFont(9.5f, semibold: true), AutoSize = true, Location = new Point(Ui.S(46), Ui.S(9)) };
        _status = new Label
        {
            Font = Ui.CachedFont(8f),
            AutoSize = false,
            AutoEllipsis = true,
            Location = new Point(Ui.S(46), Ui.S(31)),
            Size = new Size(Width - Ui.S(46) - Ui.S(14), Ui.S(16)),
        };
        _best = HeaderIcon(Ui.Switch, "Use the Claude account with the most room");
        _settingsIcon = HeaderIcon(Ui.Settings, "Settings");
        _add = HeaderIcon(Ui.Add, "Add account");
        _pin = HeaderIcon(Ui.Pin, "Pin to desktop");
        _close = HeaderIcon(Ui.Close, "Hide");
        _close.Visible = false;
        _best.Enabled = false;
        _best.Click += (_, _) => UseBestRequested?.Invoke();
        _settingsIcon.Click += (_, _) => SettingsRequested?.Invoke();
        _add.Click += (_, _) => AddRequested?.Invoke();
        _pin.Click += (_, _) => { SetPinned(!Pinned); PinToggled?.Invoke(Pinned); };
        _close.Click += (_, _) => Hide();
        _header.Controls.AddRange([_title, _status, _best, _settingsIcon, _add, _pin, _close]);
        LayoutIcons();
        foreach (var c in new Control[] { _header, _title, _status }) c.MouseDown += DragWindow;

        _list = new SmoothFlowPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(Ui.S(8), 0, 0, Ui.S(4)),
        };

        // The footer: refresh.
        _footer = new BufferedPanel { Dock = DockStyle.Bottom, Height = Ui.S(42) };
        _footer.Paint += (_, e) => e.Graphics.DrawLine(Palette.Current.BorderPen, Ui.S(20), 0, _footer.Width - Ui.S(20), 0);
        _refresh = new Pill("", PillStyle.Icon, Ui.Refresh) { TabStop = false };
        _refresh.Location = new Point(Width - Ui.S(14) - _refresh.Width, Ui.S(7));
        _refresh.Click += (_, _) => RefreshRequested?.Invoke();
        _tips.SetToolTip(_refresh, "Refresh now");
        _lastRefreshTip = "Refresh now";
        _footer.Controls.Add(_refresh);

        Controls.Add(_list);
        Controls.Add(_header);
        Controls.Add(_footer);
        ApplyTheme();
        Deactivate += (_, _) => { if (!Pinned && HoldOpen == 0) Dismiss(); };
        ResizeEnd += (_, _) => { if (Pinned) Moved?.Invoke(); };
    }

    Pill HeaderIcon(string glyph, string tip)
    {
        var b = new Pill("", PillStyle.Icon, glyph) { TabStop = false };
        _tips.SetToolTip(b, tip);
        return b;
    }

    /// The header's actions right to left, Hide only while pinned: Hide, Pin, Add, Settings, Use best.
    void LayoutIcons()
    {
        var x = Width - Ui.S(14);
        foreach (var b in new[] { _close, _pin, _add, _settingsIcon, _best }.Where(b => b.Visible))
        {
            x -= Ui.S(30);
            b.Location = new Point(x, Ui.S(5));
        }
    }

    /// Esc hides (or leaves settings); Up/Down move a focus ring across the account rows; Enter switches to the ringed row.
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && _settings == null) { Dismiss(); return true; }
        return HandleKey(keyData) || base.ProcessCmdKey(ref msg, keyData);
    }

    /// True when the key was the flyout's own.
    internal bool HandleKey(Keys keyData)
    {
        if (keyData == Keys.Escape) { if (_settings != null) CloseSettings(); else Hide(); return true; }
        if (_settings != null || keyData is not (Keys.Up or Keys.Down or Keys.Enter) || Rows().ToList() is not { Count: > 0 } rows) return false;
        var at = rows.FindIndex(r => r.Ring);
        if (keyData == Keys.Enter)
        {
            // No ring, or focus moved on to a button (Tab, a click): Enter belongs to the focused button.
            if (at < 0 || ActiveControl is { } focused && focused != _list) return false;
            if (!rows[at].Account.Active) SwitchRequested?.Invoke(rows[at].Account);
            return true;
        }
        SetRing(rows, at < 0 ? (keyData == Keys.Down ? 0 : rows.Count - 1) : Math.Clamp(at + (keyData == Keys.Down ? 1 : -1), 0, rows.Count - 1));
        return true;
    }

    internal bool BestEnabled => _best.Enabled;

    IEnumerable<AccountRow> Rows() => _list.Controls.OfType<AccountRow>();

    void SetRing(List<AccountRow> rows, int index)
    {
        for (var i = 0; i < rows.Count; i++) rows[i].Ring = i == index;
        _ring = RowKey(rows[index].Account);
        ActiveControl = _list; // off any button, so Enter is the ring's
        _list.ScrollControlIntoView(rows[index]);
    }

    internal string? RingEmail => Rows().FirstOrDefault(r => r.Ring)?.Account.Email;

    void DragWindow(object? sender, MouseEventArgs e)
    {
        if (!Pinned || e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, 2 /* HTCAPTION */, 0);
        Moved?.Invoke();
    }

    public void SetPinned(bool pinned)
    {
        Pinned = pinned;
        TopMost = !pinned; // a pinned window behaves like a normal desktop window
        _pin.Glyph = pinned ? Ui.Unpin : Ui.Pin;
        _tips.SetToolTip(_pin, pinned ? "Unpin" : "Pin to desktop");
        _close.Visible = pinned;
        LayoutIcons();
        _pin.Invalidate();
        _header.Cursor = pinned ? Cursors.SizeAll : Cursors.Default;
    }

    void ApplyTheme(bool force = false)
    {
        var pal = Palette.Current;
        if (!force && _appliedDark == pal.IsDark) return;
        var changed = _appliedDark != null;
        _appliedDark = pal.IsDark;
        BackColor = _list.BackColor = _header.BackColor = _footer.BackColor = pal.Back;
        _refresh.BackColor = pal.Back; // opaque: a transparent pill is composited twice when the window is captured
        foreach (var b in new[] { _best, _settingsIcon, _add, _pin, _close }) b.BackColor = pal.Back;
        _title.ForeColor = pal.Text;
        _status.ForeColor = pal.Muted;
        if (IsHandleCreated) Ui.ThemeWindow(_list, pal);
        if (changed || force) Invalidate(true);
    }

    /// The refresh state: a time, or `Updating`/`Offline`. The header shows the cross-account summary, after "offline" when
    /// offline; the refresh button's tip carries the rest.
    public void SetStatus(string text)
    {
        _refreshed = text;
        _updated = text is Updating or Offline or "" ? text : "updated " + text;
        _refresh.Spinning = text == Updating; // turns while a refresh runs, then eases upright
        ShowStatus();
    }

    internal string StatusText => _status.Text;

    void ShowStatus()
    {
        var status = _refreshed == Offline ? (_summary.Length > 0 ? $"{Offline} · {_summary}" : Offline) : _summary;
        if (_status.Text != status) _status.Text = status;
        var tip = _updated.Length > 0 ? "Refresh now · " + _updated : "Refresh now";
        if (_lastRefreshTip != tip) { _lastRefreshTip = tip; _tips.SetToolTip(_refresh, tip); }
    }

    void StopRowAnim()
    {
        if (_rowAnim.Enabled) _rowAnim.Stop();
        if (_rowClockHeld) { _rowClockHeld = false; FrameClock.Release(); }
        _animScreenHeight = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { DisposeMotion(); StopRowAnim(); _tips.Dispose(); _rowAnim.Dispose(); _appIcon?.Dispose(); }
        base.Dispose(disposing);
    }

    /// `projects`: folder assignments; each row shows its own. `sessions`: the live Claude Code windows. `line`: the switch
    /// line "room" is measured against.
    public void Render(Snapshot? snap, string? error, IReadOnlyList<ProjectMapping>? projects = null, IReadOnlyList<LiveSession>? sessions = null,
        double line = Summary.DefaultLine)
    {
        _last = (snap, error, projects, sessions, line);
        if (_flyOpening || _morph != null) { _pendingRender = _last; return; } // after the motion, in place
        var now = DateTimeOffset.Now;
        _summary = Summary.HeaderAll([.. snap?.Accounts ?? [], .. Others.SelectMany(o => o.Snap?.Accounts ?? [])], line, now);
        ShowStatus();
        var best = snap == null ? null : Summary.Best(snap.Accounts);
        var bestEnabled = best != null;
        if (_best.Enabled != bestEnabled || _lastBestEnabled != bestEnabled)
        {
            _best.Enabled = _lastBestEnabled = bestEnabled;
            _best.Invalidate();
        }
        var bestTip = best != null ? $"Use the Claude account with the most room ({best.ShortName})"
            : snap?.Accounts.FirstOrDefault(a => a.Active) is { Usage: not null } ? "Already on the Claude account with the most room"
            : "The current account's usage is unknown";
        if (_lastBestTip != bestTip) { _lastBestTip = bestTip; _tips.SetToolTip(_best, bestTip); }
        // A refresh that changes nothing shown is no rebuild: tearing every row down and back up is what flickers.
        var shown = BuildFingerprint(snap, error, projects, sessions, line, _allSessions, Others, now);
        if (shown == _shown && _list.Controls.Count > 0) return;
        _shown = shown;
        StopRowAnim();
        _list.StopScroll();
        ApplyTheme();
        // Painting off while the rows are rebuilt, then one paint: no row-by-row flash. Shown only: WM_SETREDRAW on sets
        // WS_VISIBLE, which put a hidden flyout on screen blank and never activated, so never hidden again.
        var redraw = IsHandleCreated && Visible;
        if (redraw) SendMessage(Handle, 0x000B /* WM_SETREDRAW */, 0, 0);
        _list.SuspendLayout();
        // What the rows showed, so the new ones ease on from it (meters, and a ring for a newly active account).
        Dictionary<int, double?[]> before = [];
        HashSet<int> wasActive = [];
        foreach (var r in Rows())
        {
            before[RowKey(r.Account)] = r.MeterValues;
            if (r.Account.Active) wasActive.Add(RowKey(r.Account));
        }
        _carry = before;
        _wasActive = before.Count > 0 ? wasActive : null;
        // Dispose from the end: Dispose removes the control from Controls.
        for (var i = _list.Controls.Count - 1; i >= 0; i--) _list.Controls[i].Dispose();
        _list.Controls.Clear();
        var any = snap is { Accounts.Count: > 0 } || Others.Any(o => o.Snap is { Accounts.Count: > 0 });
        if (snap is { Accounts.Count: > 0 } || error != null) _list.Controls.Add(SectionLabel(Others.Any(o => o.Snap is { Accounts.Count: > 0 }) ? "Claude" : "Accounts"));
        if (error != null) _list.Controls.Add(Message("Couldn't refresh · " + error));
        foreach (var a in (snap?.Accounts ?? []).OrderByDescending(a => a.Active).ThenBy(a => a.Number))
            AddAccountRow(a, now, projects?.Where(m => m.Matches(a)).ToList());
        foreach (var (provider, otherSnap, otherError) in Others)
        {
            if (otherSnap is not { Accounts.Count: > 0 } && otherError == null) continue;
            _list.Controls.Add(SectionLabel(ProviderCli.Title(provider)));
            if (otherError != null) _list.Controls.Add(Message("Couldn't refresh · " + otherError));
            foreach (var a in (otherSnap?.Accounts ?? []).OrderByDescending(a => a.Active).ThenBy(a => a.Number))
                AddAccountRow(a, now, null);
        }
        AddSessions(snap, sessions, now);
        if (!any && snap == null && error == null)
            _list.Controls.Add(Message("Loading…"));
        else if (!any && error == null)
        {
            _list.Controls.Add(Message("No accounts yet. Add the one you use with Claude Code, Codex, Grok or Antigravity."));
            var add = new Pill("Add account", PillStyle.Primary, Ui.Add) { Margin = new Padding(Ui.S(12), Ui.S(2), 0, Ui.S(12)) };
            add.Click += (_, _) => AddRequested?.Invoke();
            _list.Controls.Add(add);
        }
        _list.ResumeLayout();
        _carry = null;
        _wasActive = null;
        FitHeight();
        if (redraw)
        {
            SendMessage(Handle, 0x000B /* WM_SETREDRAW */, 1, 0);
            RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0080 | 0x0100 /* RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW */);
        }
    }

    void AddAccountRow(Account a, DateTimeOffset now, List<ProjectMapping>? projects)
    {
        var row = new AccountRow(a, now, projects, _tips);
        row.SwitchClicked += x => SwitchRequested?.Invoke(x);
        row.TerminalClicked += x => TerminalRequested?.Invoke(x);
        row.MenuAction += (x, act) => AccountAction?.Invoke(x, act);
        row.BrowserChoices = BrowserChoices;
        row.ExpandRequested += ToggleRow;
        row.SizeChanged += (_, _) => FitHeight();
        if (RowKey(a) == _expanded) row.SetExpanded(true, animate: false);
        if (_carry != null && _carry.TryGetValue(RowKey(a), out var was)) row.CarryFrom(was);
        // Became the active account of its engine since the last picture (a switch): one ring from its dot.
        if (a.Active && Visible && _wasActive != null && _carry!.ContainsKey(RowKey(a)) && !_wasActive.Contains(RowKey(a))) row.Ripple(60);
        row.Ring = RowKey(a) == _ring;
        _list.Controls.Add(row);
    }

    string? _shown;

    /// The Sessions section under the accounts: one row per live window, stopped ones first, the rest past five as "+N more".
    /// Nothing at all when no window is open.
    void AddSessions(Snapshot? snap, IReadOnlyList<LiveSession>? sessions, DateTimeOffset now)
    {
        if (sessions is not { Count: > 0 }) return;
        _list.Controls.Add(SectionLabel("Sessions"));
        var ordered = Sessions.Order(sessions);
        var shown = _allSessions || ordered.Count <= Sessions.Shown ? ordered : ordered.Take(Sessions.Shown).ToList();
        Account? Of(int? n) => n is { } k ? snap?.Accounts.FirstOrDefault(a => a.Number == k) : null;
        foreach (var s in shown)
        {
            var row = new SessionRow(s, Of(s.Account), Of(s.ContinueOn), now, Of(s.Stop?.Account), _tips);
            row.TerminalClicked += x => SessionTerminalRequested?.Invoke(x);
            row.ContinueClicked += x => ContinueRequested?.Invoke(x);
            _list.Controls.Add(row);
        }
        if (shown.Count < ordered.Count)
        {
            var more = new Label
            {
                Text = $"+{ordered.Count - shown.Count} more",
                Tag = "more",
                ForeColor = Palette.Current.Muted,
                Font = Ui.CachedFont(8f),
                AutoSize = true,
                Cursor = Cursors.Hand,
                Margin = new Padding(Ui.S(12), Ui.S(4), 0, Ui.S(8)),
            };
            more.Click += (_, _) => { _allSessions = true; Render(_last.Snap, _last.Error, _last.Projects, _last.Sessions, _last.Line); };
            _list.Controls.Add(more);
        }
    }

    /// Zero-reflection fingerprint of what a render draws: equal text, equal flyout. Minutes, not seconds, for "in 2h 5m".
    static string BuildFingerprint(Snapshot? snap, string? error, IReadOnlyList<ProjectMapping>? projects, IReadOnlyList<LiveSession>? sessions,
        double line, bool allSessions, IReadOnlyList<(string Provider, Snapshot? Snap, string? Error)> others, DateTimeOffset now)
    {
        var sb = new System.Text.StringBuilder(512);
        sb.Append(now.Year).Append(now.Month).Append('-').Append(now.Day).Append('-').Append(now.Hour).Append(':').Append(now.Minute)
          .Append('|').Append(Palette.Current.IsDark ? 'D' : 'L')
          .Append('|').Append(allSessions ? '1' : '0')
          .Append('|').Append(line);
        AppendSlice(sb, "claude", snap, error, projects, sessions);
        for (var i = 0; i < others.Count; i++)
        {
            var o = others[i];
            AppendSlice(sb, o.Provider, o.Snap, o.Error, null, null);
        }
        return sb.ToString();
    }

    static void AppendSlice(System.Text.StringBuilder sb, string provider, Snapshot? snap, string? error,
        IReadOnlyList<ProjectMapping>? projects, IReadOnlyList<LiveSession>? sessions)
    {
        sb.Append("\n[").Append(provider).Append("]e=").Append(error);
        if (snap != null)
        {
            for (var i = 0; i < snap.Accounts.Count; i++)
            {
                var a = snap.Accounts[i];
                sb.Append("\na:").Append(a.Number).Append('|').Append(a.Email).Append('|').Append(a.Active ? '1' : '0')
                  .Append('|').Append(a.UsageStatus).Append('|').Append(a.Alias).Append('|').Append(a.Disabled ? '1' : '0')
                  .Append('|').Append(a.LoginExpiresAt?.UtcTicks).Append('|').Append(a.UsageError)
                  .Append('|').Append(a.OrganizationUuid).Append('|').Append(a.UsageNote).Append('|').Append(a.Plan)
                  .Append('|').Append(a.LastGoodAgeSeconds).Append('|').Append(a.Provider);
                AppendUsage(sb, a.Usage);
                AppendUsage(sb, a.LastGoodUsage);
            }
        }
        if (projects != null)
        {
            for (var i = 0; i < projects.Count; i++)
            {
                var p = projects[i];
                sb.Append("\np:").Append(p.Folder).Append('|').Append(p.Email).Append('|').Append(p.Org);
            }
        }
        if (sessions != null)
        {
            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                sb.Append("\ns:").Append(s.Pid).Append('|').Append(s.SessionId).Append('|').Append(s.Cwd)
                  .Append('|').Append(s.Account).Append('|').Append(s.Status).Append('|').Append(s.StartedUtc.Ticks)
                  .Append('|').Append(s.AtLimit ? '1' : '0').Append('|').Append(s.Stop?.Orphan)
                  .Append('|').Append(s.Stop?.Limit?.ResetsAt?.UtcTicks).Append('|').Append(s.ContinueOn)
                  .Append('|').Append(s.ContinueIn).Append('|').Append(s.Stop?.Account);
            }
        }
    }

    static void AppendUsage(System.Text.StringBuilder sb, Usage? u)
    {
        if (u == null) { sb.Append(";u:-"); return; }
        sb.Append(";u:");
        AppendWindow(sb, u.FiveHour);
        AppendWindow(sb, u.SevenDay);
        if (u.Scoped != null)
            for (var i = 0; i < u.Scoped.Count; i++) AppendWindow(sb, u.Scoped[i]);
        if (u.Spend is { } sp)
            sb.Append('$').Append(sp.Used).Append('/').Append(sp.Limit).Append('/').Append(sp.Pct)
              .Append('/').Append(sp.Currency).Append('/').Append(sp.ResetsAt?.UtcTicks);
    }

    static void AppendWindow(System.Text.StringBuilder sb, Window? w)
    {
        if (w == null) { sb.Append(','); return; }
        sb.Append('[').Append(w.Pct).Append(',').Append(w.ResetsAt?.UtcTicks).Append(',').Append(w.Name)
          .Append(',').Append(w.AheadOfPace).Append(',').Append(w.WillLastToReset).Append(',').Append(w.ProjectedExhaustionAt?.UtcTicks).Append(']');
    }

    /// A row opening (or closing, or swapping with the open one): one resize, off-screen, then the motion is drawn on the
    /// overlay from the two pictures. Resizing the window on every frame stalled frames for 50-170 ms and tore its edges.
    internal void ToggleRow(AccountRow row)
    {
        SnapOpen();
        var open = !row.Expanded;
        _expanded = open ? RowKey(row.Account) : null;
        if (Motion.Enabled && Visible && IsHandleCreated && !_flyOpening && !_flyClosing)
        {
            Morph(() =>
            {
                // One resize for both rows: closing the open one first shrank the window, then it grew again.
                _list.SuspendLayout();
                _stepping = true;
                try
                {
                    for (var i = 0; i < _list.Controls.Count; i++)
                        if (_list.Controls[i] is AccountRow r && r != row && r.Expanded) r.SetExpanded(false, animate: false);
                    row.SetExpanded(open, animate: false);
                }
                finally { _stepping = false; }
                FitHeight();
                _list.ResumeLayout(true);
            }, 0, rows: true);
            return;
        }
        for (var i = 0; i < _list.Controls.Count; i++)
            if (_list.Controls[i] is AccountRow r && r != row && r.Expanded) r.SetExpanded(false);
        row.SetExpanded(open);
        _animScreenHeight = WorkAreaHeight ?? Screen.FromPoint(Visible ? Location : Cursor.Position).WorkingArea.Height;
        _animSw.Restart();
        _lastAnimMs = 0;
        if (!_rowClockHeld) { _rowClockHeld = true; FrameClock.Acquire(); }
        _rowAnim.Start();
    }

    /// One frame for every row at once (the one closing and the one opening), then one resize, then one layout of the list.
    /// The list lays out only after the flyout has its new height: laid out first, a growing row overflowed it for the
    /// frame, its scrollbar flashed on and took 17px, and the rows jittered sideways.
    void StepRows()
    {
        var nowMs = _animSw.Elapsed.TotalMilliseconds;
        var dt = (float)Math.Clamp((nowMs - _lastAnimMs) / 1000.0, 0.001, 0.05);
        _lastAnimMs = nowMs;
        var any = false;
        _list.SuspendLayout();
        _stepping = true;
        for (var i = 0; i < _list.Controls.Count; i++)
        {
            if (_list.Controls[i] is AccountRow { Animating: true } r)
            {
                r.Step(dt);
                if (r.Animating) any = true;
            }
        }
        _stepping = false;
        if (!any) StopRowAnim();
        FitHeight();
        _list.ResumeLayout();
        // The list (no WS_CLIPSIBLINGS) paints across the footer while the window grows: its divider must come back.
        _footer.Invalidate(true);
    }

    /// Small muted caps above a group of rows.
    static Label SectionLabel(string title) => new()
    {
        Text = title.ToUpperInvariant(),
        Tag = "section",
        ForeColor = Palette.Current.Faint,
        Font = Ui.CachedFont(7f, semibold: true),
        AutoSize = true,
        Margin = new Padding(Ui.S(12), Ui.S(8), 0, Ui.S(2)),
    };

    Label Message(string text) => new()
    {
        Text = text,
        ForeColor = Palette.Current.Muted,
        Font = Ui.CachedFont(8.5f),
        AutoSize = true,
        MaximumSize = new Size(Ui.S(AccountRow.BaseWidth - 24), 0),
        Margin = new Padding(Ui.S(12), Ui.S(6), 0, Ui.S(12)),
    };

    /// Settings in place of the accounts, the flyout widened to fit them; Cancel, Save or Escape bring the accounts back.
    public void ShowSettings(SettingsPanel panel)
    {
        SnapOpen();
        Morph(() => ShowSettingsNow(panel), 1);
    }

    SettingsPanel? _warm;

    /// Settings built ahead, while the flyout is idle: parented hidden with every window handle made, so opening them is
    /// a show, not a quarter second of creating and theming fifty controls inside the click.
    public void WarmSettings(SettingsPanel panel)
    {
        if (_warm == panel || IsDisposed) return;
        if (_warm is { } old && old != _settings) { Controls.Remove(old); old.Dispose(); }
        _warm = panel;
        if (panel.Parent == this) return;
        panel.Visible = false;
        panel.Dock = DockStyle.Fill;
        Controls.Add(panel);
        static void Make(Control c) { _ = c.Handle; foreach (Control k in c.Controls) Make(k); }
        Make(panel);
    }

    void ShowSettingsNow(SettingsPanel panel)
    {
        CloseSettingsNow();
        _settings = panel;
        panel.Dock = DockStyle.Fill;
        _list.Visible = _footer.Visible = false;
        _title.Text = "Settings";
        SetWidth(Math.Max(Ui.S(AccountRow.BaseWidth + 16), panel.Width + Padding.Horizontal));
        if (panel.Parent != this) Controls.Add(panel);
        panel.Visible = true;
        panel.BringToFront();
        FitHeight();
        panel.Search.Focus();
    }

    public void CloseSettings()
    {
        if (_settings == null) return;
        Morph(CloseSettingsNow, -1);
    }

    void CloseSettingsNow()
    {
        if (_settings is not { } panel) return;
        _settings = null;
        ActiveControl = _list; // focus off the panel first: disposing the focused box would deactivate, and so hide, the flyout
        if (panel == _warm) panel.Visible = false; // kept, ready for next time
        else
        {
            Controls.Remove(panel);
            panel.Dispose();
        }
        _title.Text = "Shiftbar";
        _list.Visible = _footer.Visible = true;
        SetWidth(Ui.S(AccountRow.BaseWidth + 16));
        FitHeight();
    }

    /// A new width, the right edge kept (the flyout sits at the tray), the header's icons moved along.
    void SetWidth(int w)
    {
        if (w == Width) return;
        var dx = w - Width;
        var right = Right;
        _status.Width += dx;
        _refresh.Left += dx;
        Width = w;
        LayoutIcons();
        if (!Pinned) Left = right - w;
    }

    /// Tests pin the screen height the flyout may fill: a small CI display would otherwise cap it and hide growth.
    internal int? WorkAreaHeight;

    /// Grows/shrinks with content, keeping the edge nearest the taskbar fixed.
    void FitHeight()
    {
        if (_stepping) return;
        int content;
        if (_settings != null) content = _settings.ContentHeight;
        else
        {
            content = _list.Padding.Vertical;
            for (var i = 0; i < _list.Controls.Count; i++)
            {
                var c = _list.Controls[i];
                content += c.Height + c.Margin.Vertical;
            }
        }
        var screenHeight = _screenHeightHold is { } held ? held : _rowAnim.Enabled && _animScreenHeight > 0 ? _animScreenHeight
            : WorkAreaHeight ?? Screen.FromPoint(Visible ? Location : Cursor.Position).WorkingArea.Height;
        var h = Math.Min(_header.Height + (_settings == null ? _footer.Height : 0) + content + Padding.Vertical, (int)(screenHeight * 0.8));
        if (h == Height) return;
        // One move: setting Height then Top drew the flyout at the old top for a frame, so it jittered while animating.
        if (Visible && !Pinned) SetBounds(Left, Bottom - h, Width, h);
        else Height = h;
    }

    /// Shows the pinned window at a saved spot, pulled back on-screen if a monitor went away.
    public void ShowPinnedAt(int? x, int? y)
    {
        CancelGlide();
        FitHeight();
        var wa = Screen.FromPoint(new Point(x ?? 0, y ?? 0)).WorkingArea;
        var px = Math.Clamp(x ?? wa.Right - Width - Ui.S(12), wa.Left, Math.Max(wa.Left, wa.Right - Width));
        var py = Math.Clamp(y ?? wa.Top + Ui.S(12), wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
        Location = new Point(px, py);
        Show();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.DrawRectangle(Palette.Current.FramePen, 0, 0, Width - 1, Height - 1);
    }

    /// Hidden, the flyout forgets its keyboard ring and the expanded "+N more": each opening starts as the defaults.
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible || _hidingForGlide) return;
        CancelGlide();
        ResetHiddenState();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Ui.RoundCorners(Handle);
        Ui.ThemeWindow(_list, Palette.Current);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return cp;
        }
    }

    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);
    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("dwmapi.dll")] static extern int DwmFlush();


}