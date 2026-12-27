using Shiftbar;

namespace Shiftbar.Mac;

/// The panel's colours by name, dark or light: the Windows panel's (Tones.cs), under short names.
public sealed class Look
{
    readonly Dictionary<string, Tint> _all;
    public bool Dark { get; }

    /// `own`: colours that are other ones, for the recordings of the panel before this one.
    internal Look(Tones t, params (string Name, int Rgb)[] own)
    {
        Dark = t.IsDark;
        _all = new()
        {
            ["back"] = new(t.Back), ["card"] = new(t.Card), ["edge"] = new(t.IsDark ? t.Card : t.TileEdge), ["frame"] = new(t.Frame), ["text"] = new(t.Text), ["soft"] = new(t.Soft), ["muted"] = new(t.Muted),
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

    public static readonly Look Night = new(Tones.Dark), Day = new(Tones.Light);
}
