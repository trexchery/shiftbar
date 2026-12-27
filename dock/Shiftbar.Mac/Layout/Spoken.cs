using Shiftbar.Fly;

namespace Shiftbar.Mac;

/// What a screen reader hears of an account: the words of its bar (Spoken.cs has the Windows panel's).
internal sealed partial class Painter
{
    static string Said(PanelAccount a)
    {
        var meters = a.Meters.Where(m => m.Pct != null).Select(m => Shiftbar.Fly.Spoken.Join(
            $"{Window(m.Kind)} {Py.F0(m.Pct!.Value)}%".TrimStart(), Shiftbar.Fly.Spoken.Level(m.Pct.Value),
            m.Left is "" or "ready" ? m.Left : (m.Pct >= 99.5 ? "back in " : "resets in ") + m.Left)).ToArray();
        return Shiftbar.Fly.Spoken.Join([a.Alias, a.Email, a.Active ? "in use" : "", a.Meta?.Replace(" · ", ", "),
            .. meters.Length == 0 ? ["no usage yet"] : meters, a.Hot]);
    }
}
