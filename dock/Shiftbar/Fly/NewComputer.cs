using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// Another computer being connected, in the list where it will stand afterwards: its name over its cores, still dark, and under
/// them one bar with the next thing to do. A light runs over the cores while it is looked for; connected, they light up.
internal sealed class NewComputer : Canvas, IEdged
{
    public double EdgeY => Head + 7;
    public TranslateTransform Tuck { get; } = new();
    public double Moving => 0;

    /// Starts connecting: `heard` gets each thing said, on this thread. What to tell it, and how to give up.
    public Func<Action<JsonElement>, (Action<object> Tell, Action GiveUp)>? Connecting;
    /// The two are connected: the list is read anew.
    public event Action? Connected;
    /// It begins or is over: as long as it goes on, the panel stays open.
    public event Action<bool>? Going;

    /// What one bar says: on its slab (null: for how long it has been looked for), beside it, and its buttons. `Number`: the slab is
    /// wide, for the number both computers show; `Short`: what it says where the text has no room; `Click`: all of it is a button.
    internal sealed record Line(string? Slab, string Text, string Short = "", string Note = "", bool Number = false, bool Strong = false, Action? Click = null, params (string Text, bool Primary, Action Click)[] Buttons);

    const double Head = 31, Cores = 20, Top = Head + Cores + 7, Between = 4, After = 10;
    const int Marks = 12;

    readonly Sky _sky;
    readonly List<Bar1> _bars = [];
    readonly Pill _stop = new("", PillStyle.Icon, glyph: Ui.Close) { Width = 24, Height = 24 };
    (Action<object> Tell, Action GiveUp)? _link;
    System.Windows.Threading.DispatcherTimer? _leave, _clock;
    DateTime _began;
    /// Nobody came for so long: the other computer may not have Shiftbar at all.
    internal TimeSpan Long = TimeSpan.FromSeconds(25);
    string _number = "", _name = "";
    double _full;
    Tween _tall;

    public NewComputer(double width)
    {
        Width = width;
        Height = 0;
        ClipToBounds = true;
        RenderTransform = Tuck;
        Visibility = Visibility.Collapsed;
        Children.Add(_sky = new Sky { Width = width, Height = Top });
        Children.Add(_stop);
        SetLeft(_stop, width - 24);
        SetTop(_stop, 4);
        System.Windows.Automation.AutomationProperties.SetName(_stop, "Stop connecting");
        _stop.Click += Stop;
        Unloaded += (_, _) => Stop();
    }

    internal bool Busy => _link != null;
    internal bool Open => Visibility == Visibility.Visible;
    internal string Name_ => _sky.Name_;
    internal IReadOnlyList<Line> Lines => [.. _bars.Select(b => b.Says)];
    internal IReadOnlyList<Pill> Buttons => [.. _bars.SelectMany(b => b.Children.OfType<Pill>())];

    public void Begin()
    {
        if (Connecting == null || _link != null) return;
        _leave?.Stop();
        (_number, _name, _began) = ("", "", DateTime.UtcNow);
        Looking();
        _clock = new() { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => Tick();
        _clock.Start();
        try { _link = Connecting(Hear); }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception) { Failed(e.Message); return; }
        Going?.Invoke(true);
    }

    /// Given up, or read and done with: it folds away.
    public void Stop()
    {
        _leave?.Stop();
        End();
        if (Open) Fold(0);
    }

    void End()
    {
        _clock?.Stop();
        if (_link is not { } l) return;
        _link = null;
        l.GiveUp();
        Going?.Invoke(false);
    }

    void Looking() => Show("New computer", Sky.Is.Looking, new Line(null, DateTime.UtcNow - _began < Long ? "There: press +, Another computer" : "Is Shiftbar installed there?"));

    /// One more second.
    internal void Tick()
    {
        foreach (var b in _bars.Where(b => b.Says.Slab == null)) b.Tell($"{(int)(DateTime.UtcNow - _began).TotalMinutes}:{(DateTime.UtcNow - _began).Seconds:00}");
        if (_bars is [{ Says: { Slab: null, Text: var now } }] && now.StartsWith("There") && DateTime.UtcNow - _began >= Long) Looking();
    }

    void Failed(string why)
    {
        End();
        Show(_name is { Length: > 0 } ? _name : "New computer", Sky.Is.Dark, new Line("!", why.TrimEnd('.'), Buttons: ("Try again", true, Begin)));
    }

    /// What the engine says of it, turned into the next thing to do.
    internal void Hear(JsonElement e)
    {
        if (_link is not { } link) return;
        static string Of(JsonElement x, string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        if (e.TryGetProperty("looking", out _) || e.TryGetProperty("found", out var none) && none.GetArrayLength() == 0) Looking();
        else if (e.TryGetProperty("found", out var found))
            Show("Which one?", Sky.Is.Looking, [.. found.EnumerateArray().Take(6).Select(c =>
            {
                var id = Of(c, "id");
                return new Line(Of(c, "system") switch { "macOS" => "Mac", "Windows" => "PC", { Length: > 0 } s => s, _ => "–" }, Of(c, "name"), Click: () => link.Tell(new { pick = id }));
            })]);
        else if (e.TryGetProperty("number", out _))
        {
            (_number, _name) = (Of(e, "number"), Of(e, "name"));
            var number = _number;
            void Answer(bool yes) => link.Tell(new { yes, number }); // to this number, not to one that came since
            Show(_name, Sky.Is.Kept, new Line(number, $"Same on {_name}?", "Same number there?", Number: true, Strong: true, Buttons: [("No", false, () => Answer(false)), ("Yes", true, () => Answer(true))]));
        }
        else if (e.TryGetProperty("waiting", out _)) Show(_name = Of(e, "waiting"), Sky.Is.Waiting, new Line(_number, $"Now press Yes on {_name}", "Now press Yes there", Number: true, Strong: true));
        else if (e.TryGetProperty("done", out var done))
        {
            var git = !done.TryGetProperty("git", out var g) || g.ValueKind != JsonValueKind.False;
            _sky.Of = done.TryGetProperty("cores", out var n) && n.TryGetInt32(out var cores) ? cores : Marks;
            End();
            Show(Of(done, "name"), Sky.Is.Lit, new Line("✓", "Connected", Note: git ? "" : "install Git there to run tests", Strong: true));
            Connected?.Invoke();
            _leave = new() { Interval = TimeSpan.FromSeconds(git ? 2.5 : 12) };
            _leave.Tick += (_, _) => Stop();
            _leave.Start();
        }
        else if (Of(e, "failed") is { Length: > 0 } why) Failed(why);
    }

    void Show(string name, Sky.Is state, params Line[] lines)
    {
        _sky.Show(name, state);
        foreach (var b in _bars) Children.Remove(b);
        _bars.Clear();
        var y = Top;
        foreach (var l in lines)
        {
            var b = new Bar1(l, Width);
            SetTop(b, y);
            Children.Add(b);
            _bars.Add(b);
            b.Appear();
            y += b.Height + Between;
        }
        Fold(y - Between + After);
    }

    /// Unfolds to `full`, or away; what is under it makes room.
    void Fold(double full)
    {
        if (full > 0) Visibility = Visibility.Visible;
        _full = full;
        void Done() { Height = _full; if (_full == 0) { Visibility = Visibility.Collapsed; _sky.Show("", Sky.Is.Dark); } }
        if (!Motion.Enabled || !IsVisible) { Frames.Stop(this); _tall.Snap(full); Done(); return; }
        _tall.Set(full, Motion.Normal, Motion.Settle, Motion.Now);
        Frames.Run(this, now =>
        {
            Height = Math.Max(0, _tall.Value(now));
            if (!_tall.Done(now)) return true;
            Done();
            return false;
        });
    }

    /// Its name, and its cores.
    sealed class Sky : FrameworkElement
    {
        /// `Looking`, `Waiting`: a light runs over the cores. `Kept`: it is found. `Lit`: it is connected.
        public enum Is { Dark, Looking, Kept, Waiting, Lit }
        public int Of = Marks;
        public string Name_ { get; private set; } = "";
        Is _is;
        double _since;
        Tween _part;

        public Sky() => IsHitTestVisible = false;

        public void Show(string name, Is state)
        {
            var now = Motion.Now;
            if (state != Is.Lit) Of = Marks;
            if (state != _is) { _since = now; _part.Snap(0); _part.Set(1, state == Is.Lit ? 900 : 300, Motion.Settle, now); }
            (Name_, _is) = (name, state);
            InvalidateVisual();
            if (Motion.Enabled && state != Is.Dark) Frames.Run(this, t => { InvalidateVisual(); return IsVisible && (_is is Is.Looking or Is.Waiting || _is != Is.Dark && !_part.Done(t)); });
            else { Frames.Stop(this); _part.Snap(1); }
        }

        protected override void OnRender(DrawingContext dc)
        {
            var look = Look.Current;
            var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var name = Ink.Line(Name_, 11.25, true, look.Text, ppd, Width - 40);
            dc.DrawText(name, new Point(1, 21 - name.Baseline));
            if (_is == Is.Looking && Name_ != "Which one?")
            {
                var where = Ink.Line("both on the same network", 9, false, look.Muted, ppd);
                dc.DrawText(where, new Point(name.Width + 14, 21 - where.Baseline));
            }
            double now = Motion.Now, part = _part.Value(now);
            const double gap = 3;
            var n = (int)Math.Ceiling(Of / Math.Max(1, Math.Ceiling(Of / 32.0)));
            var wide = (Width + gap) / n;
            // The light goes from end to end and a little beyond, in 1.5 seconds.
            var at = Motion.Enabled ? (now - _since) / 1500 % 1 * (n + 6) - 3 : -9;
            for (var i = 0; i < n; i++)
            {
                var c = _is switch
                {
                    Is.Looking => Look.Lerp(look.Core.Color, look.Text.Color, 0.5 * Math.Max(0, 1 - Math.Abs(i - at) / 2.5)),
                    Is.Waiting => Look.Lerp(look.Core.Color, look.Text.Color, Math.Max(0.18, 0.5 * Math.Max(0, 1 - Math.Abs(i - at) / 2.5))),
                    Is.Kept => Look.Lerp(look.Core.Color, look.Text.Color, 0.18 * part),
                    Is.Lit => Look.Lerp(look.Core.Color, look.Ok.Color, Math.Clamp(part * (n + 4) - i, 0, 1)),
                    _ => look.Core.Color,
                };
                dc.DrawRoundedRectangle(Look.B(c), null, new Rect(i * wide, Head, wide - gap, Cores), 3.5, 3.5);
            }
        }
    }

    /// One bar, as every window has one.
    sealed class Bar1 : PaneItem
    {
        const double Pad = 14;
        public readonly Line Says;
        readonly double _slab, _right;
        readonly string _text;
        string _lead;
        bool _hover;

        public Bar1(Line says, double width)
        {
            Says = says;
            Width = width;
            _lead = says.Slab ?? "0:00";
            _slab = says.Number ? 132 : AgentCard.Slab;
            _right = width - Pad;
            foreach (var (text, primary, click) in says.Buttons.Reverse())
            {
                var p = new Pill(text, primary ? PillStyle.Primary : PillStyle.Subtle, height: 26);
                p.Width = Math.Max(48, p.Width);
                p.Click += click;
                System.Windows.Automation.AutomationProperties.SetName(p, $"{text}: {says.Text}");
                _right = (_right == width - Pad ? width - 8 : _right) - p.Width;
                SetLeft(p, _right);
                _right -= 8;
                Children.Add(p);
            }
            // A long name stands over it anyway.
            _text = says.Short.Length > 0 && Ink.Width(says.Text, 10.5, true) > Room ? says.Short : says.Text;
            _two = !says.Number && says.Short.Length == 0 && says.Buttons.Length > 0 && Ink.Width(_text, 10.5, true) > Room;
            Height = says.Number || _two || says.Slab == "✓" ? 48 : AgentCard.BarHeight; // from the number on, nothing under it moves
            if (says.Click != null) { Cursor = System.Windows.Input.Cursors.Hand; Focusable = true; }
            foreach (Pill p in Children) SetTop(p, (Height - p.Height) / 2);
            System.Windows.Automation.AutomationProperties.SetName(this, says.Slab + " " + says.Text);
        }

        readonly bool _two;
        public void Tell(string lead) { _lead = lead; InvalidateVisual(); }

        protected override void OnMouseEnter(System.Windows.Input.MouseEventArgs e) { _hover = Says.Click != null; InvalidateVisual(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e) { _hover = false; InvalidateVisual(); base.OnMouseLeave(e); }
        protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e) { base.OnMouseLeftButtonUp(e); Says.Click?.Invoke(); }
        protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
        {
            if (Says.Click != null && e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space) { e.Handled = true; Says.Click?.Invoke(); }
            base.OnKeyDown(e);
        }

        double TextX => _slab + Pad;
        double Room => _right - 6 - TextX;

        protected override void OnRender(DrawingContext dc)
        {
            var (look, ppd) = (Look.Current, Ppd);
            var (slab, ink) = Says switch
            {
                { Slab: "✓" } => (look.Ok, look.OnSlab),
                { Slab: "!" } => (look.Alarm, look.OnAlarm),
                { Strong: true } => (look.Act, look.OnAct),
                _ => (look.Trough2, look.Text),
            };
            Bar.Draw(dc, new Rect(0, 0, Width, Height), _hover ? look.Hover : look.Card, look.IsDark ? null : look.TilePen, () => dc.DrawRectangle(slab, null, new Rect(0, 0, _slab, Height)));
            var lead = Ink.Figure(_lead, Says.Number ? 19 : Says.Slab == "✓" ? 17 : 13, ink, ppd);
            dc.DrawText(lead, new Point((_slab - lead.Width) / 2, Math.Round((Height - lead.Height) / 2)));
            var text = Ink.Line(_text, _two ? 9 : 10.5, !_two, look.Text, ppd, _two ? 0 : Room);
            if (_two) (text.MaxTextWidth, text.MaxLineCount, text.Trimming) = (Room, 2, TextTrimming.CharacterEllipsis);
            dc.DrawText(text, new Point(TextX, Math.Round((Height - text.Height) / 2)));
            if (Says.Click != null)
            {
                var go = Ink.Line(Ui.Next, 7.5, false, look.Muted, ppd, icon: true);
                dc.DrawText(go, new Point(TextX + text.Width + 9, Math.Round((Height - go.Height) / 2)));
            }
            if (Says.Note.Length == 0) return;
            var note = Ink.Line(Says.Note, 9, false, look.Muted, ppd, Math.Max(1, Room - text.Width - 14));
            dc.DrawText(note, new Point(_right - note.Width, Math.Round((Height - note.Height) / 2)));
        }
    }
}
