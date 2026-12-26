using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// The one shape everything on the panel has: a bar that fills. An agent's fills as its work goes on, an account's as it is used
/// up; what counts most stands first, large.
internal static class Bar
{
    public const double Corner = 9;

    /// Whatever `inside` draws, cut to the bar's round corners.
    public static void Draw(DrawingContext dc, Rect r, Brush ground, Pen? edge, Action inside)
    {
        var shape = new RectangleGeometry(r, Corner, Corner);
        shape.Freeze();
        dc.DrawGeometry(ground, null, shape);
        dc.PushClip(shape);
        inside();
        dc.Pop();
        if (edge != null) dc.DrawRoundedRectangle(null, edge, new Rect(r.X + 0.5, r.Y + 0.5, Math.Max(0, r.Width - 1), Math.Max(0, r.Height - 1)), Corner - 0.5, Corner - 0.5);
    }

    /// What stands beside a resting account's address in `room`. When something is wrong with it that is always told; the address
    /// then gives way a little.
    static string Beside(Account a, IReadOnlyList<Meter> meters, double room, double address) =>
        AccountFacts.Under(a, meters, t => address * 0.94 + 10 + Ink.Width(t, 9) <= room) is { Length: > 0 } fits ? fits
            : AccountFacts.Meta(a).Plain ? "" : AccountFacts.Under(a, meters).LastOrDefault() ?? "";

    /// An account: how much of its tightest limit is used, whose it is, and when that limit starts anew. `Strong`: in use.
    public static void OfAccount(DrawingContext dc, Look look, Account a, IReadOnlyList<Meter> meters, Rect r, double shown, bool strong, double ppd, string? app = null)
    {
        var m = AccountFacts.Tightest(meters);
        var ink = strong ? look.Text : look.Soft;
        Draw(dc, r, look.Trough, look.IsDark ? null : look.TilePen, () =>
        {
            if (m.Pct > 0 && shown > 0.05) dc.DrawRectangle(a.Disabled ? look.Trough2 : look.Fill(m.Pct.Value, strong), null, new Rect(r.X, r.Y, Math.Max(3, r.Width * Math.Clamp(shown, 0, 100) / 100), r.Height));
        });
        var figure = Ink.Figure(m.Pct == null ? "–" : $"{m.Pct:0}%", 11.25, a.Disabled || m.Pct == null ? look.Muted : look.Text, ppd);
        var baseline = r.Y + Math.Round((r.Height - figure.Height) / 2) + figure.Baseline;
        dc.DrawText(figure, new Point(r.X + 12, baseline - figure.Baseline));
        double x = r.X + 58, right = r.Right - 12;
        if (app != null)
        {
            var name = Ink.Line(app, 9.75, true, look.Text, ppd);
            dc.DrawText(name, new Point(x, baseline - name.Baseline));
            x += name.Width + 10;
        }
        // The whole address comes first; beside it what there is room for.
        var full = AccountRow.AddressWidth(a, 9.75, false);
        var said = Ink.Line(Beside(strong ? a with { Active = false } : a, meters, right - x, full), 9, false, a.Disabled ? look.Muted : strong ? look.OnFill : look.Soft, ppd);
        if (AccountFacts.Hidden(a) is { } hidden && said.Text == hidden) said.SetForegroundBrush(look.Hot);
        dc.DrawText(said, new Point(right - said.Width, baseline - said.Baseline));
        AccountRow.DrawAddress(dc, a, 9.75, false, a.Disabled ? look.Muted : ink, a.Disabled ? look.Muted : ink, new Point(x, baseline), right - (said.Width > 0 ? said.Width + 10 : 0) - x, ppd);
    }
}

/// The accounts in use, for the compact view: one bar each.
internal sealed class AccountStrip : Drawn
{
    const double Tall = 30, Gap = 4;
    IReadOnlyList<Account> _accounts = [];
    List<IReadOnlyList<Meter>> _meters = [];
    string _shown = "";

    public AccountStrip() => HorizontalAlignment = HorizontalAlignment.Left;

    internal IReadOnlyList<Account> Accounts => _accounts;

    public void Update(IReadOnlyList<Account> accounts)
    {
        var now = DateTimeOffset.Now;
        List<IReadOnlyList<Meter>> meters = [.. accounts.Select(a => (IReadOnlyList<Meter>)AccountFacts.Meters(a, now))];
        var shown = string.Join('\n', accounts.Select((a, i) => $"{a.Provider}|{a.Email}|{a.Alias}|{a.Disabled}|{AccountFacts.Tightest(meters[i])}|{string.Join('~', AccountFacts.Under(a, meters[i]))}|{Look.Current.IsDark}"));
        if (_shown == shown) return;
        (_accounts, _meters, _shown) = (accounts, meters, shown);
        Height = Math.Max(0, accounts.Count * (Tall + Gap) - Gap);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        for (var i = 0; i < _accounts.Count; i++)
            Bar.OfAccount(dc, Look.Current, _accounts[i], _meters[i], new Rect(0, i * (Tall + Gap), ActualWidth, Tall), AccountFacts.Tightest(_meters[i]).Pct ?? 0, true, Ppd, ProviderCli.Title(_accounts[i].Provider));
    }
}

/// The first thing on the panel: how many are working; or, when one window needs its person, that window, over the whole width,
/// and a click goes there.
internal sealed class StateHead : Drawn
{
    public const double Tall = 46;
    /// The one window that needs its person, as the head tells it.
    internal sealed record Need(AgentWindow Window, LiveSession? Session, string Lead, string Name, string Says, string Act, bool Continue);

    public event Action<AgentWindow>? WindowClicked;
    public event Action<LiveSession>? ContinueClicked;
    IReadOnlyList<(string Text, bool? Warn)> _words = [];
    Need? _need;
    Need? _down; // the window the press was on: a release on another does nothing
    double _act;
    Tween _hover;
    const double SlabWidth = AgentCard.WideSlab;
    internal IReadOnlyList<(string Text, bool? Warn)> Words => _words;
    internal Need? Needs => _need;

    public StateHead() { Height = Tall; Keyboardable(); Focusable = false; }

    public void Update(IReadOnlyList<(string Text, bool? Warn)> words, Need? need)
    {
        if (_words.SequenceEqual(words) && _need == need) return;
        (_words, _need) = (words, need);
        Cursor = (Focusable = need != null) ? Cursors.Hand : null;
        if (need == null) _hover.Snap(0);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        double w = ActualWidth, ppd = Ppd;
        if (_need is not { } n)
        {
            double x = 2, baseline = 0;
            for (var i = 0; i < _words.Count; i++)
            {
                var (text, warn) = _words[i];
                var t = i == 0 ? Ink.Figure(text, 20, warn == true ? look.Warn : look.Text, ppd) : Ink.Line(text, 11.25, true, warn == true ? look.Warn : look.Soft, ppd);
                if (i == 0) baseline = Math.Round((Tall - t.Height) / 2) + t.Baseline;
                dc.DrawText(t, new Point(x, baseline - t.Baseline));
                x += t.Width + 16;
            }
            return;
        }
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, Tall));
        var hv = _hover.Value(Motion.Now);
        Bar.Draw(dc, new Rect(0, 0, w, Tall), hv > 0 ? Look.B(Look.Lerp(look.Alarm.Color, Colors.White, 0.14 * hv)) : look.Alarm, null, () => { });
        var lead = Ink.Figure(n.Lead, n.Lead.Length > 5 ? 11.25 : 18, look.OnAlarm, ppd);
        dc.DrawText(lead, new Point((SlabWidth - lead.Width) / 2, (Tall - lead.Height) / 2));
        var act = Ink.Line(n.Act, 10.5, true, look.OnAlarm, ppd);
        var arrow = Ink.Line(n.Continue ? "\uE768" : "\uE8A7", 9.5, false, look.OnAlarm, ppd, icon: true);
        var right = w - 16 - arrow.Width;
        dc.DrawText(arrow, new Point(right, (Tall - arrow.Height) / 2));
        dc.DrawText(act, new Point(right -= act.Width + 7, (Tall - act.Height) / 2));
        _act = right - 12;
        double at = SlabWidth + 14, room = right - 16 - at;
        var name = Ink.Line(n.Name, 11.25, true, look.OnAlarm, ppd, Math.Max(20, room));
        var says = Ink.Line(n.Says, 9.75, false, look.OnAlarm, ppd);
        if (name.Width + 8 + says.Width <= room)
        {
            var y = Math.Round((Tall - name.Height) / 2);
            dc.DrawText(name, new Point(at, y));
            dc.DrawText(says, new Point(at + name.Width + 8, y + name.Baseline - says.Baseline));
            return;
        }
        says = Ink.Line(n.Says, 9, false, look.OnAlarm, ppd, Math.Max(20, room));
        dc.DrawText(name, new Point(at, 4));
        dc.DrawText(says, new Point(at, 23));
    }

    protected override void KeyPress() => Press();

    /// A click goes to the window; one on its last word does what that says.
    internal void Press(bool act = true)
    {
        if (_need is not { } n) return;
        if (act && n is { Continue: true, Session: { } s }) ContinueClicked?.Invoke(s); else WindowClicked?.Invoke(n.Window);
    }

    void Hover(bool on)
    {
        if (_need == null) return;
        _hover.Set(on ? 1 : 0, on ? Motion.Faster : Motion.Fast, Motion.Fade);
        Animate(now => !_hover.Done(now));
    }

    protected override void OnMouseEnter(MouseEventArgs e) { Hover(true); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(MouseEventArgs e) { Hover(false); _down = null; base.OnMouseLeave(e); }
    // Without a window to go to it is header like the rest: a pinned panel is dragged by it.
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { if (_need != null) { _down = _need; e.Handled = true; } base.OnMouseLeftButtonDown(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { if (_down is { } n) { e.Handled = true; if (n.Window.Pid == _need?.Window.Pid && n.Continue == _need.Continue) Press(e.GetPosition(this).X >= _act); } _down = null; base.OnMouseLeftButtonUp(e); }
}
