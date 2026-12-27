using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// What a line of a `Sheet` is: a bar with a switch or an icon; one that belongs to the bar over it; a row; joined choices;
/// tiles; a question; a box to type in; or a few quiet words.
internal enum LineKind { Bar, Sub, Row, Choices, Tiles, Ask, Field, Note }

/// One of a line's choices or tiles. `Do`: what a click on it does.
internal sealed record Choice(string Do, string Text, bool On = false, string Icon = "")
{
    /// Seldom wanted: it does not call.
    public bool Quiet { get; init; }
    /// How wide its button is; 0: as wide as its word.
    public double Wide { get; init; }
}

/// One line: what stands on it, and what a click does ("": nothing).
internal sealed record Line(string Key, LineKind Kind, string Text = "", string Note = "", string Do = "")
{
    /// Its switch; null: it has an icon instead.
    public bool? On { get; init; }
    public string Icon { get; init; } = "";
    /// The spot at its right end, and what a click there does.
    public string SideIcon { get; init; } = "";
    public string Side { get; init; } = "";
    /// Of a question, its buttons, the first the one that matters; of a field, the one that takes what was typed.
    public IReadOnlyList<Choice> Choices { get; init; } = [];
    /// The choices that are on have a place, which a drag changes: "`Order`claude, codex".
    public string Order { get; init; } = "";
    /// It takes something away.
    public bool Loud { get; init; }
    public double Tall { get; init; }
    /// It stands a step above what it unfolded from.
    public bool Lifted { get; init; }
    /// It counts only once the bar over it is on; it can be set before.
    public bool Dim { get; init; }
    public double Before { get; init; } = 3;
}

/// Lines that unfold where they stand, one from under the other, while what is below makes room. It is told what to show, whatever
/// showed before: a line that stays changes in place, and nothing else has to be kept in step.
internal sealed class Sheet : Canvas
{
    /// In step with every other thing that unfolds on the panel.
    internal const double Ms = 220;

    sealed class Place(LineRow row)
    {
        public readonly LineRow Row = row;
        public Tween Y, Seen = new(1);
        public bool Gone;
    }

    readonly List<Place> _places = [];
    Tween _tall;
    double _full;

    /// What a click, a drop or a typed text does.
    public event Action<string>? Pressed;
    /// It has become taller or less tall.
    public event Action? Stepped;
    /// Everything lies in its place.
    public event Action? Settled;

    public Sheet()
    {
        Width = AgentsPane.BaseWidth;
        HorizontalAlignment = HorizontalAlignment.Left;
        ClipToBounds = true;
        Height = 0;
        Visibility = Visibility.Collapsed;
    }

    public bool Open => _full > 0;
    /// How tall it is, or will be in a moment.
    public double Full => _full;
    internal IReadOnlyList<LineRow> Rows => [.. _places.Where(p => !p.Gone).Select(p => p.Row)];
    internal LineRow? this[string key] => _places.FirstOrDefault(p => !p.Gone && p.Row.Is.Key == key)?.Row;
    internal double TopOf(string key) => _places.FirstOrDefault(p => !p.Gone && p.Row.Is.Key == key)?.Y.Target ?? 0;

    /// `after`: the air under the last line.
    public void Show(IReadOnlyList<Line> lines, bool animate = true, double after = 0)
    {
        var now = Motion.Now;
        animate &= Motion.Enabled && (IsVisible || Parent is FrameworkElement { IsVisible: true });
        if (lines.Count > 0) Visibility = Visibility.Visible;
        var were = _places.Where(p => !p.Gone).ToDictionary(p => (p.Row.Is.Key, p.Row.Is.Kind));
        List<Place> next = [];
        double y = 0;
        foreach (var line in lines)
        {
            if (next.Count > 0) y += line.Before;
            var stays = were.Remove((line.Key, line.Kind), out var p);
            if (!stays)
            {
                p = new(new LineRow(line));
                p.Row.Pressed += what => Pressed?.Invoke(what);
                Children.Add(p.Row);
                if (line is { Kind: LineKind.Ask, Choices.Count: > 0 }) Told.Asked(p.Row);
                // It comes out from under the one above it.
                p.Y.Snap(next.Count > 0 ? next[^1].Y.Value(now) : -p.Row.Height);
                p.Seen.Snap(0);
            }
            else p!.Row.Show(line, animate);
            if (animate) { p.Y.Set(y, Ms, Motion.Settle, now); p.Seen.Set(1, Ms * 0.7, Motion.Fade, now); }
            else { p.Y.Snap(y); p.Seen.Snap(1); }
            SetZIndex(p.Row, 1000 - next.Count);
            next.Add(p);
            y += p.Row.Height;
        }
        foreach (var gone in were.Values)
        {
            gone.Gone = true;
            gone.Row.IsHitTestVisible = false;
            SetZIndex(gone.Row, 0);
            // Back under what stays above it.
            var over = next.LastOrDefault(p => p.Y.Target < gone.Y.Target);
            if (animate) { gone.Y.Set(over?.Y.Target ?? -gone.Row.Height, Ms, Motion.Settle, now); gone.Seen.Set(0, 90, Motion.Fade, now); }
        }
        var leaving = _places.Where(p => p.Gone).ToList();
        _places.Clear();
        _places.AddRange(next);
        if (animate) _places.AddRange(leaving);
        else foreach (var p in leaving) Children.Remove(p.Row);
        _full = lines.Count > 0 ? y + after : 0;
        if (animate) { _tall.Set(_full, Ms, Motion.Settle, now); Frames.Run(this, Step); } else { Frames.Stop(this); _tall.Snap(_full); }
        Step(now);
    }

    bool Step(double now)
    {
        var more = !_tall.Done(now);
        foreach (var p in _places)
        {
            (p.Row.Shift.Y, p.Row.Opacity) = (p.Y.Value(now), p.Seen.Value(now));
            more |= !p.Y.Done(now) || !p.Seen.Done(now);
        }
        Height = Math.Max(0, _tall.Value(now));
        Stepped?.Invoke();
        if (more) return true;
        foreach (var p in _places.Where(p => p.Gone)) Children.Remove(p.Row);
        _places.RemoveAll(p => p.Gone);
        if (_full == 0) Visibility = Visibility.Collapsed;
        Settled?.Invoke();
        return false;
    }

    /// The box is ready to be typed in.
    public void Type(string key) => Dispatcher.BeginInvoke(() =>
    {
        if (this[key]?.Box is not { IsVisible: true } box) return;
        box.Focus();
        Keyboard.Focus(box);
        box.SelectAll();
    }, System.Windows.Threading.DispatcherPriority.Input);

    public void Restyle() { foreach (var r in Rows) r.Restyle(); }
}

/// A line, drawn; its buttons and its box alone are controls of their own.
internal sealed class LineRow : PaneItem
{
    const double Wide = AgentsPane.BaseWidth, Slab = AgentCard.Slab, TextX = Slab + 14, SideWide = 40, Pad = 12;
    internal const double TileTall = 30, Between = 4, AskTall = 48;
    internal const int Across = 3; // tiles beside each other
    internal const double TileWide = (Wide - (Across - 1) * Between) / Across;

    public Line Is { get; private set; }
    public event Action<string>? Pressed;
    internal TextBox? Box { get; private set; }
    internal IReadOnlyList<Pill> Buttons => [.. Children.OfType<Pill>()];
    /// Where a click does something, and what.
    internal IReadOnlyList<(Rect At, string Do, string Name)> Spots => _spots;
    readonly List<(Rect At, string Do, string Name)> _spots = [];
    int _hot = -1, _down = -1, _at;
    Tween _knob;
    bool _keys;

    public LineRow(Line line)
    {
        Is = line;
        Width = Wide;
        Focusable = true;
        FocusVisualStyle = Drawn.FocusRing;
        _knob.Snap(line.On == true ? 1 : 0);
        Build();
    }

    public void Show(Line line, bool animate)
    {
        var was = Is;
        Is = line;
        if (line.On != was.On)
        {
            UIElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(TogglePatternIdentifiers.ToggleStateProperty,
                was.On == true ? ToggleState.On : ToggleState.Off, line.On == true ? ToggleState.On : ToggleState.Off);
            if (animate) { _knob.Set(line.On == true ? 1 : 0, 160, Motion.Settle); Run(); } else _knob.Snap(line.On == true ? 1 : 0);
        }
        // What was typed so far stays, and so does a button that is being pressed.
        if (line.Kind is LineKind.Field or LineKind.Ask && line with { Choices = was.Choices } == was && line.Choices.SequenceEqual(was.Choices)) return;
        Build();
    }

    void Run() { InvalidateVisual(); Frames.Run(this, now => { InvalidateVisual(); return !_knob.Done(now) || _cells.Any(c => !c.X.Done(now)); }); }

    void Build()
    {
        _spots.Clear();
        Children.Clear();
        (Box, _at) = (null, Math.Max(0, _at));
        Height = Is.Tall > 0 ? Is.Tall : Is.Kind switch
        {
            LineKind.Bar => Is.Note.Length > 0 ? 38 : 32,
            LineKind.Sub or LineKind.Row => 30,
            LineKind.Choices => 28,
            LineKind.Note => Math.Max(6 + 17 * Lines(Is.Text, Wide - 2 * Pad), Math.Ceiling(Words(Brushes.Black, 1).Height) + 6), // as tall as its words need
            LineKind.Tiles => (Is.Choices.Count + Across - 1) / Across * (TileTall + Between) - Between,
            _ => AskTall,
        };
        _lines = 2;
        switch (Is.Kind)
        {
            case LineKind.Tiles:
                for (var i = 0; i < Is.Choices.Count; i++) _spots.Add((new Rect(i % Across * (TileWide + Between), i / Across * (TileTall + Between), TileWide, TileTall), Is.Choices[i].Do, Is.Choices[i].Text));
                break;
            case LineKind.Choices: Cells(); break;
            case LineKind.Ask or LineKind.Field: Controls(); break;
            case not LineKind.Note:
                var side = Is.Side.Length > 0 ? SideWide : 0;
                if (Is.Do.Length > 0) _spots.Add((new Rect(0, 0, Wide - side, Height), Is.Do, Is.Text));
                if (side > 0) _spots.Add((new Rect(Wide - side, 0, side, Height), Is.Side, Is.SideIcon == Ui.Close ? $"Remove {Is.Text}" : $"More: {Is.Text}"));
                break;
        }
        _at = Math.Min(_at, Math.Max(0, _spots.Count - 1));
        Focusable = _spots.Count > 0;
        Cursor = null;
        Told.Changed(this);
        InvalidateVisual();
    }

    // ---- To a screen reader ----

    Dictionary<string, Told>? _parts;

    /// Its title and the line under it; the whole of it is pressed, switched or unfolded, or each tile and choice in it.
    protected override AutomationPeer OnCreateAutomationPeer()
    {
        bool Whole() => Is.Kind is not (LineKind.Tiles or LineKind.Choices or LineKind.Ask or LineKind.Field or LineKind.Note);
        Action? PressOf(string what) => () => Press(_spots.FindIndex(s => s.Do == what));
        return new Told(this)
        {
            Type = Is.Kind == LineKind.Note ? AutomationControlType.Text : Whole() && Is.Do.Length > 0 ? AutomationControlType.Button : AutomationControlType.Group,
            // A box is named by the line's note, and holds its text itself.
            Says = () => Is.Kind == LineKind.Field ? Is.Note : Spoken.Join(Is.Text, Is.Note, Is.Icon == Ui.Check ? "chosen" : ""),
            Click = () => Whole() && Is.Do.Length > 0 ? PressOf(Is.Do) : null,
            Switched = () => Is.On,
            Fold = () => Is.Side.StartsWith("fold:") ? (Is.SideIcon == Ui.Up, PressOf(Is.Side)!) : null,
            Parts = () => _spots.Select((s, i) => (s, i)).Where(x => !Whole() || x.s.Do != Is.Do && !x.s.Do.StartsWith("fold:")).Select(x => PartOf(x.s.Do)),
        };

        Told PartOf(string what)
        {
            (Rect At, string Do, string Name) Spot() => _spots.FirstOrDefault(s => s.Do == what);
            Choice? Of() => Is.Choices.FirstOrDefault(c => c.Do == what);
            // One of several that shows which is chosen; in an order, each is on or off.
            var one = Is.Kind == LineKind.Choices && Is.Order.Length == 0;
            return Told.Part(_parts ??= [], what, () => new Told(this, part: true)
            {
                Type = one ? AutomationControlType.RadioButton : AutomationControlType.Button,
                Says = () => Is.Kind == LineKind.Choices && Of() is { } c ? Spoken.Join(c.On || Is.Order.Length == 0 ? Said(c) : c.Text, Is.Text) : Spot().Name ?? "",
                At = () => Spot().At,
                Click = () => PressOf(what),
                Chosen = () => one ? Of()?.On : null,
                Switched = () => Is.Order.Length > 0 ? Of()?.On : null,
                Fold = () => Is.Kind == LineKind.Tiles && what.StartsWith("open:") && Of() is { } c ? (c.On, PressOf(what)!) : null,
            });
        }
    }

    static int Lines(string text, double room) => Ink.Width(text, 9) > room ? 2 : 1;

    /// A note's words: an address in them is never cut off.
    FormattedText Words(Brush ink, double ppd)
    {
        var words = Ink.Line(Is.Text, 9, false, ink, ppd, Wide - 2 * Pad);
        words.MaxLineCount = 4;
        return words;
    }

    // ---- A question, and a box ----

    /// When it came. The second click of a double click is no answer to what the first one asked.
    internal long Since = Environment.TickCount64;
    static readonly int Again = Math.Max(600, System.Windows.Forms.SystemInformation.DoubleClickTime + 100);
    double _room;
    int _lines;

    void Controls()
    {
        double right = Wide - 9;
        // From the right: the last button lies at the edge.
        foreach (var b in Is.Choices.Reverse())
        {
            var first = b == Is.Choices[0];
            var pill = new Pill(b.Text, first ? PillStyle.Primary : PillStyle.Subtle, height: 26);
            if (first && Is.Loud) (pill.Ground, pill.Words) = (Look.Current.Critical, Look.Current.OnLoud);
            pill.Width = b.Wide > 0 ? b.Wide : Math.Max(54, pill.Width);
            right -= pill.Width;
            SetLeft(pill, right);
            SetTop(pill, (Height - 26) / 2);
            right -= 6;
            AutomationProperties.SetName(pill, $"{b.Text}: {Is.Text}");
            pill.Click += () => { if (Is.Kind != LineKind.Ask || Environment.TickCount64 - Since > Again) Pressed?.Invoke(Box != null ? b.Do + Box.Text.Trim() : b.Do); };
            Children.Add(pill);
        }
        _room = right - 4;
        // What it says under its title has two lines where one is too short for it.
        if (Is.Kind == LineKind.Ask && Is.Text.Length > 0)
        {
            _lines = Lines(Is.Note, _room - 14);
            Height = Math.Max(Is.Tall, AskTall + 16 * (_lines - 1));
            foreach (var p in Buttons) SetTop(p, (Height - 26) / 2);
        }
        if (Is.Kind == LineKind.Ask && Is.Text.Length == 0)
        {
            // As tall as its words need: never one cut.
            var words = Ink.Line(Is.Note, 9, false, Brushes.Black, 1, _room - TextX);
            words.MaxLineCount = _lines = 4;
            if (Is.Tall == 0 || words.Height + 14 > Height) Height = Math.Max(Is.Tall, Math.Ceiling(words.Height) + 14);
            foreach (var p in Buttons) SetTop(p, (Height - 26) / 2);
        }
        if (Is.Kind != LineKind.Field) return;
        var look = Look.Current;
        Box = new TextBox
        {
            Text = Is.Text, Background = Brushes.Transparent, BorderThickness = default, Foreground = look.Text, CaretBrush = look.Text, SelectionBrush = look.Ok,
            FontFamily = Ink.TextFamily, FontSize = Ink.Pt(10.5), Width = _room - TextX + 2, Height = 24, Padding = default, VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(Box, Is.Note);
        Box.TextChanged += (_, _) => InvalidateVisual();
        Box.KeyDown += (_, e) => { if (e.Key == Key.Enter && Is.Choices is [var take, ..]) { e.Handled = true; Pressed?.Invoke(take.Do + Box.Text.Trim()); } };
        SetLeft(Box, TextX - 2);
        SetTop(Box, (Height - 24) / 2);
        Children.Add(Box);
    }

    // ---- Joined choices ----

    sealed class Cell(Choice c) { public Choice Is = c; public Tween X; public double W; }
    List<Cell> _cells = [];
    /// The one in the hand: how far it was taken, and where it was.
    (Cell Cell, double From, double By)? _held;

    static double CellPt => 9.4;
    string Said(Choice c) => Is.Order.Length == 0 ? c.Text : c.On ? $"{_cells.FindIndex(x => x.Is.Do == c.Do) + 1} {c.Text}" : $"{c.Text} off";

    void Cells()
    {
        var old = _cells;
        _cells = [.. Is.Choices.Select(c => old.FirstOrDefault(x => x.Is.Do == c.Do) is { } was ? Same(was, c) : new Cell(c))];
        static Cell Same(Cell was, Choice c) { was.Is = c; return was; }
        Lay(old.Count > 0 && IsVisible && Motion.Enabled);
    }

    /// Each as wide as its words need, and a like share of what is left.
    void Lay(bool glide)
    {
        var wide = _cells.Select(c => Math.Ceiling(Ink.Width(Said(c.Is), CellPt, true))).ToList();
        var air = (Wide - TextX - wide.Sum()) / Math.Max(1, wide.Count);
        double x = TextX;
        _spots.Clear();
        for (var i = 0; i < _cells.Count; i++)
        {
            var c = _cells[i];
            c.W = wide[i] + air;
            if (glide) c.X.Set(x, 180, Motion.Settle); else c.X.Snap(x);
            _spots.Add((new Rect(x, 0, c.W, Height), c.Is.Do, c.Is.Text));
            x += c.W;
        }
        if (glide) Run();
        InvalidateVisual();
    }

    void Carry(double by)
    {
        if (_held is not { } h) return;
        _held = h with { By = by };
        var at = _cells.IndexOf(h.Cell);
        var middle = h.From + by + h.Cell.W / 2;
        // Only among those that are on: the others have no place.
        var to = _cells.FindIndex(c => c.Is.On && c != h.Cell && middle > c.X.Target && middle < c.X.Target + c.W);
        if (to >= 0 && to != at) { _cells.RemoveAt(at); _cells.Insert(to, h.Cell); Lay(Motion.Enabled); }
        InvalidateVisual();
    }

    void Drop()
    {
        if (_held is not { } h) return;
        _held = null;
        h.Cell.X.Snap(h.From + h.By);
        h.Cell.X.Set(_spots[_cells.IndexOf(h.Cell)].At.X, 180, Motion.Settle);
        Run();
        Pressed?.Invoke(Is.Order + string.Join(", ", _cells.Where(c => c.Is.On).Select(c => c.Is.Do[(c.Is.Do.IndexOf(':') + 1)..])));
    }

    // ---- Pointer and keys ----

    double _downX;
    int At(Point p) => _spots.FindIndex(s => s.At.Contains(p) && s.Do.Length > 0);

    void Hot(int i) { if (_hot == i) return; _hot = i; Cursor = i >= 0 ? Cursors.Hand : null; InvalidateVisual(); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        _keys = false;
        if (_down >= 0 && e.LeftButton != MouseButtonState.Pressed) Release();
        if (_held != null) { Carry(p.X - _downX); return; }
        if (_down >= 0 && Is.Order.Length > 0 && Math.Abs(p.X - _downX) > AgentsPane.Slack && _down < _cells.Count && _cells[_down].Is.On && _cells.Count(c => c.Is.On) > 1)
        {
            _held = (_cells[_down], _cells[_down].X.Value(Motion.Now), 0);
            Carry(p.X - _downX);
            return;
        }
        Hot(At(p));
    }

    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (_down < 0) Hot(-1); }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        e.Handled = true;
        (_down, _downX) = (At(e.GetPosition(this)), e.GetPosition(this).X);
        if (_down >= 0) CaptureMouse();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        e.Handled = true;
        var (down, held) = (_down, _held != null);
        if (held) Drop();
        Release();
        if (!held && down >= 0 && At(e.GetPosition(this)) == down) Press(down);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); if (_held != null) Drop(); _down = -1; }
    void Release() { _down = -1; if (IsMouseCaptured) ReleaseMouseCapture(); }

    internal void Press(int spot) { if (spot >= 0 && spot < _spots.Count) Pressed?.Invoke(_spots[spot].Do); }

    /// Left and right go from one to the next, Space and Enter press it.
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.OriginalSource != this) return;
        if (e.Key is Key.Left or Key.Right && _spots.Count > 1) { (_at, _keys) = (Math.Clamp(_at + (e.Key == Key.Left ? -1 : 1), 0, _spots.Count - 1), true); InvalidateVisual(); }
        else if (e.Key is Key.Space or Key.Enter) Press(_at);
        else return;
        e.Handled = true;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); _keys = false; InvalidateVisual(); }

    // ---- Picture ----

    public void Restyle()
    {
        if (Is.Kind is LineKind.Ask or LineKind.Field) { var typed = Box?.Text; Build(); if (typed != null) Box!.Text = typed; }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var (look, ppd, now) = (Look.Current, Ppd, Motion.Now);
        var all = new Rect(0, 0, Wide, Height);
        dc.DrawRectangle(Brushes.Transparent, null, all);
        var lit = _keys && IsKeyboardFocused ? _at : _hot;
        var card = Is.Lifted ? look.Lifted : look.Card;
        if (Is.Dim) dc.PushOpacity(0.45);
        void Ground(Rect r, Brush b, bool hover) => Bar.Draw(dc, r, b, look.IsDark ? null : look.TilePen, () => { if (hover) dc.DrawRectangle(look.Hover, null, r); });
        void Middle(FormattedText t, double x, Rect r) => dc.DrawText(t, new Point(x, r.Y + Math.Round((r.Height - t.Height) / 2)));
        switch (Is.Kind)
        {
            case LineKind.Tiles:
                for (var i = 0; i < Is.Choices.Count; i++)
                {
                    var (c, r) = (Is.Choices[i], _spots[i].At);
                    Ground(r, c.On ? Is.Lifted ? look.LiftedOn : look.Trough2 : card, i == lit);
                    var ink = c.Quiet && i != lit ? look.Soft : look.Text;
                    Middle(Ink.Line(c.Icon, 10.5, false, ink, ppd, icon: true), r.X + Pad, r);
                    Middle(Ink.Line(c.Text, 9.4, false, ink, ppd), r.X + 36, r);
                }
                return;
            case LineKind.Choices:
                var label = Ink.Line(Is.Text, 9, false, look.Muted, ppd);
                Middle(label, (Slab - label.Width) / 2, all);
                var strip = new Rect(TextX, 0, Wide - TextX, Height);
                Bar.Draw(dc, strip, look.Card, look.IsDark ? null : look.TilePen, () =>
                {
                    foreach (var c in _cells.OrderBy(c => c == _held?.Cell))
                    {
                        var x = c == _held?.Cell ? Math.Clamp(_held.Value.From + _held.Value.By, TextX, Wide - c.W) : c.X.Value(now);
                        var r = new Rect(x, 0, c.W, Height);
                        if (c.Is.On) dc.DrawRectangle(look.Trough2, null, r);
                        if (_cells.IndexOf(c) == lit && _held == null) dc.DrawRectangle(look.Hover, null, r);
                        if (r.X > TextX + 0.5) dc.DrawRectangle(look.Back, null, new Rect(r.X, 0, 1, Height));
                        var says = Ink.Line(Said(c.Is), CellPt, c.Is.On, c.Is.On ? look.Text : look.Muted, ppd);
                        Middle(says, r.X + (r.Width - says.Width) / 2, r);
                    }
                });
                return;
            case LineKind.Note:
                dc.DrawText(Words(look.Muted, ppd), new Point(Pad, 2));
                return;
            case LineKind.Ask:
                // Without a title it belongs to the bar over it, and has no ground of its own.
                var bare = Is.Text.Length == 0;
                if (!bare) Ground(all, Is.Loud ? look.LoudGround : card, false);
                var left = bare ? TextX : 14;
                var note = Ink.Line(Is.Note, 9, false, bare ? look.Soft : Is.Loud ? look.LoudSoft : look.Muted, ppd, Math.Max(1, _room - left));
                if (bare) { note.MaxLineCount = _lines; Middle(note, left, all); return; }
                var down = Math.Max(0, (Height - AskTall - 16 * (Math.Max(1, _lines) - 1)) / 2); // in the middle, beside its buttons
                // A long address in smaller letters rather than cut.
                var pt = 10.2;
                while (pt > 7.5 && Ink.Width(Is.Text, pt, true) > _room - left) pt -= 0.3;
                dc.DrawText(Ink.Line(Is.Text, pt, true, look.Text, ppd, Math.Max(1, _room - left)), new Point(left, down + 6 + (10.2 - pt)));
                note.MaxLineCount = Math.Max(1, _lines);
                dc.DrawText(note, new Point(left, down + 25));
                return;
            case LineKind.Field:
                Ground(all, card, false);
                dc.DrawRoundedRectangle(look.Box, new Pen(look.BoxEdge, 1), new Rect(TextX - 7.5, Math.Round((Height - 30) / 2) + 0.5, _room - TextX + 5, 29), 7, 7);
                Icon(Is.Icon, 11.25, look.Text);
                if (Box is { Text: "" }) Middle(Ink.Line(Is.Note, 10.5, false, look.Muted, ppd, _room - TextX), TextX, all);
                return;
        }
        var sub = Is.Kind == LineKind.Sub;
        // On an account's card a switch has no ground of its own: the name over it stays the loudest thing there.
        var bareBar = Is.Lifted && Is.Kind == LineKind.Bar;
        if (bareBar) { if (lit == 0) Bar.Draw(dc, all, look.Hover, null, () => { }); }
        else if (!sub) Ground(all, card, lit == 0 && Is.Do.Length > 0);
        if (Is.On != null) Switch(sub);
        else Icon(Is.Icon, Is.Kind == LineKind.Bar ? 12 : 10.5, look.Text);
        var end = Is.Side.Length > 0 ? Wide - SideWide : Wide - Pad;
        var name = Ink.Line(Is.Text, Is.Kind == LineKind.Bar && !bareBar ? 10.2 : 9.75, Is.Kind == LineKind.Bar && !bareBar, sub && lit != 0 ? look.Soft : look.Text, ppd, end - TextX);
        if (Is.Kind == LineKind.Bar && Is.Note.Length > 0)
        {
            dc.DrawText(name, new Point(TextX, 2));
            dc.DrawText(Ink.Line(Is.Note, 9, false, look.Muted, ppd, end - TextX), new Point(TextX, 19));
        }
        else
        {
            Middle(name, TextX, all);
            if (Is.Note.Length > 0 && end - TextX - name.Width - 9 is > 24 and var rest) Middle(Ink.Line(Is.Note, 9, false, look.Muted, ppd, rest), TextX + name.Width + 9, all);
        }
        if (Is.Side.Length > 0)
        {
            var side = Ink.Line(Is.SideIcon, 8.25, false, lit == _spots.Count - 1 ? look.Text : look.Muted, ppd, icon: true);
            Middle(side, Wide - 14 - side.Width, all);
        }

        void Icon(string glyph, double pt, Brush ink)
        {
            if (glyph.Length == 0) return;
            var g = Ink.Line(glyph, pt, false, ink, ppd, icon: true);
            Middle(g, (Slab - g.Width) / 2, all);
        }

        void Switch(bool small)
        {
            var on = _knob.Value(now);
            var (w, h, r, kw, kh, kr) = small ? (36.0, 18.0, 6.0, 15.0, 12.0, 3.5) : (46.0, 22.0, 7.0, 20.0, 16.0, 4.5);
            double x = bareBar ? Pad : (Slab - w) / 2, y = (Height - h) / 2;
            dc.DrawRoundedRectangle(Look.B(Look.Lerp(look.Trough2.Color, look.SwitchOn.Color, on)), null, new Rect(x, y, w, h), r, r);
            dc.DrawRoundedRectangle(Look.B(Look.Lerp(look.KnobOff.Color, Colors.White, on)), null, new Rect(x + 3 + (w - kw - 6) * on, y + (h - kh) / 2, kw, kh), kr, kr);
        }
    }
}
