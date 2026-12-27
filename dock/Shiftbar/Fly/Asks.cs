using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// A question of the setup in the list, and its bars (`SetupView`). It unfolds where it stands; a bar that stays glides to its new place.
internal sealed class Asks : Canvas, IEdged
{
    const double Title = 46, Between = 4, After = 10;

    public double EdgeY => _view?.Title.Length > 0 ? Title + 6 : 3;
    public TranslateTransform Tuck { get; } = new();
    public double Moving => 0;

    /// What a button does.
    public event Action<string>? Pressed;

    readonly Words _words;
    readonly List<Row> _rows = [];
    SetupView? _view;
    double _full;
    Tween _tall;

    public Asks(double width)
    {
        Width = width;
        Height = 0;
        ClipToBounds = true;
        RenderTransform = Tuck;
        Visibility = Visibility.Collapsed;
        Children.Add(_words = new Words { Width = width, Height = Title });
    }

    internal bool Open => _full > 0;
    internal string Says => _words.Title;
    internal string Note => _words.Note;
    internal IReadOnlyList<SetupRow> Rows => [.. _rows.Select(r => r.Is)];
    internal IReadOnlyList<Pill> Buttons => [.. _rows.SelectMany(b => b.Children.OfType<Pill>())];

    /// `view`: null, it folds away.
    public void Show(SetupView? view)
    {
        if (view is { Rows.Count: 0, Title: "" }) view = null;
        var seen = Open && IsVisible && Motion.Enabled;
        _view = view;
        if (view == null) { if (Open) Fold(0); return; }
        var asked = view.Rows.Any(r => r.Buttons.Length > 0) && (!Open || view.Title != _words.Title);
        _words.Show(view.Title, view.Note);
        var y = view.Title.Length > 0 ? Title : 0;
        var were = _rows.ToDictionary(r => r.Is.Key);
        _rows.Clear();
        foreach (var x in view.Rows)
        {
            if (!were.Remove(x.Key, out var row) || !row.Same(x))
            {
                var stood = row == null ? double.NaN : GetTop(row);
                if (row != null) Children.Remove(row);
                Children.Add(row = new Row(x, Width));
                row.Pressed += what => Pressed?.Invoke(what);
                SetTop(row, double.IsNaN(stood) ? y : stood);
                if (seen && double.IsNaN(stood)) row.Appear();
            }
            if (seen && Math.Abs(GetTop(row) - y) > 0.5) row.Glide(GetTop(row) + row.Shift.Y - y);
            SetTop(row, y);
            _rows.Add(row);
            y += row.Height + Between;
        }
        foreach (var gone in were.Values) { Frames.Stop(gone.Shift); Children.Remove(gone); }
        Fold(y - (view.Rows.Count > 0 ? Between : 0) + After);
        if (asked) Told.Asked(view.Title.Length > 0 ? _words : _rows[0]);
    }

    public void Restyle() { _words.InvalidateVisual(); foreach (var r in _rows) r.InvalidateVisual(); }

    /// Unfolds to `full`, or away; what is under it makes room.
    void Fold(double full)
    {
        if (full == _full) return;
        if (full > 0) Visibility = Visibility.Visible;
        _full = full;
        void Done()
        {
            Height = _full;
            if (_full > 0) return;
            Visibility = Visibility.Collapsed;
            foreach (var r in _rows) Children.Remove(r);
            _rows.Clear();
        }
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

    /// The question, and at the right what is going on.
    sealed class Words : FrameworkElement
    {
        public string Title { get; private set; } = "";
        public string Note { get; private set; } = "";
        public Words() => IsHitTestVisible = false;

        public void Show(string title, string note)
        {
            if ((title, note) == (Title, Note)) return;
            (Title, Note) = (title, note);
            InvalidateVisual();
        }

        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Told(this)
        {
            Type = System.Windows.Automation.Peers.AutomationControlType.Text,
            Says = () => Spoken.Join(Title, Note),
            Heading = System.Windows.Automation.AutomationHeadingLevel.Level2,
            Live = System.Windows.Automation.AutomationLiveSetting.Polite,
        };

        protected override void OnRender(DrawingContext dc)
        {
            if (Title.Length == 0) return;
            var (look, ppd) = (Look.Current, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            var title = Ink.Figure(Title, 13.5, look.Text, ppd);
            dc.DrawText(title, new Point(1, 34 - title.Baseline));
            var note = Ink.Line(Note, 9, false, look.Muted, ppd, Math.Max(1, Width - title.Width - 16));
            dc.DrawText(note, new Point(Width - note.Width, 34 - note.Baseline));
        }
    }

    /// One bar, as every window has one.
    sealed class Row : PaneItem
    {
        const double Pad = 14;
        public readonly SetupRow Is;
        public event Action<string>? Pressed;
        readonly double _slab, _right;
        readonly bool _wrong, _strong;

        public Row(SetupRow row, double width)
        {
            Is = row;
            Width = width;
            _wrong = row.Lead == "!";
            _strong = row.Lead is { } l && !_wrong && l != "✓";
            _slab = _strong ? 132 : AgentCard.Slab;
            // What it says about itself stands under its name, whole: an address is never cut off.
            _under = row.Big == null && row.Note != null && (_wrong || row.Icon is "app" or "ok") ? row.Note.Split(", ") : [];
            Height = row.Big != null ? 104 : _strong || row.Lead == "✓" ? 48 : _under.Length > 0 ? Math.Max(AgentCard.BarHeight, 24 + 16 * _under.Length) : AgentCard.BarHeight;
            _right = width - Pad;
            foreach (var b in row.Buttons.Reverse())
            {
                var p = new Pill(b.Text, b.Primary ? PillStyle.Primary : PillStyle.Subtle, height: 26);
                p.Width = Math.Max(48, p.Width);
                p.Click += () => Pressed?.Invoke(b.Do);
                System.Windows.Automation.AutomationProperties.SetName(p, $"{b.Text}: {row.Text}");
                _right = (_right == width - Pad ? width - 5 : _right) - p.Width;
                SetLeft(p, _right);
                SetTop(p, row.Big != null ? 5 : (Height - p.Height) / 2);
                _right -= 5;
                Children.Add(p);
            }
            // Where it does not fit beside the button, it goes under it, over the whole width.
            _below = Children.Count > 0 && _under.Any(u => Ink.Width(u, 9) > Room);
            if (_below) { Height += 16; foreach (Pill p in Children) SetTop(p, 6); }
            _two = _wrong && _under.Length == 0 && Ink.Width(row.Text, 10.5, true) > Room;
            if (_two) { Height = 48; foreach (Pill p in Children) SetTop(p, 11); }
            _text = row.Short is { } s && Ink.Width(row.Text, 10.5, true) > Room ? s : row.Text;
        }

        /// A tick or a red mark on its slab, in words; a step's number as it is.
        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Told(this)
        {
            Type = System.Windows.Automation.Peers.AutomationControlType.Group,
            Says = () => Spoken.Join(Is.Lead switch { "✓" => "done", "!" => "problem", var l => l }, Is.Text, Is.Big, Is.Under, Is.Note),
            Live = System.Windows.Automation.AutomationLiveSetting.Polite,
        };

        readonly bool _two, _below;
        readonly string[] _under;
        readonly string _text;

        /// The very same: it need not be made anew.
        public bool Same(SetupRow x) => Is with { Buttons = x.Buttons } == x && Is.Buttons.SequenceEqual(x.Buttons);

        double TextX => _slab + Pad;
        double Room => _right - 6 - TextX;

        protected override void OnRender(DrawingContext dc)
        {
            var (look, ppd) = (Look.Current, Ppd);
            var (slab, ink) = Is.Lead switch
            {
                "✓" => (look.Ok, look.OnSlab),
                "!" => (look.Alarm, look.OnAlarm),
                null => (look.Trough2, look.Soft),
                _ => (look.Act, look.OnAct),
            };
            Bar.Draw(dc, new Rect(0, 0, Width, Height), look.Card, look.IsDark ? null : look.TilePen, () => dc.DrawRectangle(slab, null, new Rect(0, 0, _slab, Height)));
            var lead = Is.Lead is { } l ? Ink.Figure(l, _strong ? 19 : l == "✓" ? 17 : 13, ink, ppd)
                : Is.Icon == "app" ? Ink.Figure("–", 13, ink, ppd)
                : Ink.Line(Is.Icon switch { "ok" => "\uE73E", "mac" or "pc" => "\uE7F4", "more" => "\uE70D", "turns" => "\uE8AB", "net" => "\uE774", _ => "\uE710" }, 12.5, false, ink, ppd, icon: true);
            dc.DrawText(lead, new Point((_slab - lead.Width) / 2, Math.Round((Height - lead.Height) / 2)));
            if (Is.Big is { } big)
            {
                dc.DrawText(Ink.Line(_text, 10, true, look.Text, ppd, Room), new Point(TextX, 10));
                dc.DrawText(Ink.Figure(big, 13, look.Text, ppd), new Point(TextX, 34));
                var under = Ink.Line(Is.Under ?? "", 9, false, look.Muted, ppd, Width - Pad - TextX);
                dc.DrawText(under, new Point(TextX, 70));
                return;
            }
            if (_under.Length > 0)
            {
                var top = _below ? 10 : Math.Round((Height - 18 - 16 * _under.Length) / 2);
                var room = Math.Max(1, _below || Children.Count == 0 ? Width - Pad - TextX : Room);
                dc.DrawText(Ink.Line(_text, 10.2, true, look.Text, ppd, Math.Max(1, Room)), new Point(TextX, top));
                for (var i = 0; i < _under.Length; i++)
                {
                    dc.DrawText(Ink.Line(_under[i], 9, false, look.Muted, ppd, room), new Point(TextX, top + (_below ? 28 : 18) + 16 * i));
                }
                return;
            }
            var text = Ink.Line(_text, _two ? 9 : 10.5, !_two, look.Text, ppd, _two ? 0 : Math.Max(1, Room));
            if (_two) (text.MaxTextWidth, text.MaxLineCount) = (Room, 2);
            dc.DrawText(text, new Point(TextX, Math.Round((Height - text.Height) / 2)));
            if (Is.Note is not { Length: > 0 } says || Room - text.Width - 14 < 30) return;
            var note = Ink.Line(says, 9, false, look.Muted, ppd, Room - text.Width - 14);
            dc.DrawText(note, new Point(Is.Icon == "app" ? TextX + text.Width + 10 : _right - note.Width, Math.Round((Height - note.Height) / 2)));
        }
    }
}
