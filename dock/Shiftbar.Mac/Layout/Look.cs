using Shiftbar;

namespace Shiftbar.Mac;

/// The panel's colours by name, dark or light: the Windows panel's (Tones.cs), under the names panel.py has for them.
public sealed class Look
{
    readonly Dictionary<string, Tint> _all;
    public bool Dark { get; }

    /// `own`: where the Mac's panel is still a shade off the Windows one. To make a colour the same, take it out there.
    Look(Tones t, params (string Name, int Rgb)[] own)
    {
        Dark = t.IsDark;
        _all = new()
        {
            ["back"] = new(t.Back), ["card"] = new(t.Card), ["edge"] = new(t.TileEdge), ["frame"] = new(t.Frame), ["text"] = new(t.Text), ["soft"] = new(t.Soft), ["muted"] = new(t.Muted),
            ["faint"] = new(t.Faint), ["core"] = new(t.Core), ["other"] = new(t.OtherCore), ["hot"] = new(t.Hot), ["warn"] = new(t.Warn), ["ok"] = new(t.Ok), ["lamp"] = new(t.Lamp),
            ["bad"] = new(t.Critical), ["alarm"] = new(t.Alarm), ["on_alarm"] = new(t.OnAlarm), ["trough"] = new(t.Trough), ["still"] = new(t.Trough2), ["on_slab"] = new(t.OnSlab), ["on_fill"] = new(t.OnFill),
            ["ok1"] = new(t.Used[0]), ["warn1"] = new(t.Used[1]), ["bad1"] = new(t.Used[2]), ["ok0"] = new(t.Rests[0]), ["warn0"] = new(t.Rests[1]), ["bad0"] = new(t.Rests[2]),
            ["claude"] = new(t.Claude), ["codex"] = new(t.Codex), ["grok"] = new(t.Grok), ["agy"] = new(t.Agy), ["switch"] = new(t.SwitchOn), ["knob"] = new(0xFFFFFF), ["rest"] = new(t.KnobOff),
            ["lift"] = new(t.Lifted), ["open"] = new(t.LiftedOn), ["box"] = new(t.Box), ["line"] = new(t.BoxEdge),
        };
        foreach (var (name, rgb) in own) _all[name] = new(rgb);
    }

    public Tint this[string name] => _all[name];
    public Tint? Find(string? name) => name != null && _all.TryGetValue(name, out var t) ? t : null;
    /// A CLI's colour; grey for a check typed in a plain terminal.
    public Tint Cli(string? cli) => Find(cli) ?? _all["soft"];
    public IReadOnlyCollection<string> Names => _all.Keys;

    public static readonly Look Night = new(Tones.Dark, ("edge", 0x1C1C1E), ("text", 0xF4F4F5), ("muted", 0xA2A2AA), ("faint", 0x6B6B73));
    public static readonly Look Day = new(Tones.Light, ("back", 0xF3F3F3), ("text", 0x1B1B1D), ("muted", 0x66666E), ("faint", 0x8E8E96), ("ok", 0x1B7F55), ("switch", 0x1B7F55),
        ("rest", 0x8E8E96), ("box", 0xF2F2F2), ("line", 0xC4C4CA));
}
