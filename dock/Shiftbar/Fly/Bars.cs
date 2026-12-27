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
    public const double Corner = Measures.Corner;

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
