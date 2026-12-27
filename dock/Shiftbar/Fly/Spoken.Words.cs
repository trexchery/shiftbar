namespace Shiftbar.Fly;

/// How a screen reader's words are put together, the same on both systems.
internal static partial class Spoken
{
    public static string Join(params string?[] words) => string.Join(", ", words.Where(w => !string.IsNullOrWhiteSpace(w)));

    /// The bar's colour in words: red, then amber.
    public static string Level(double pct) => pct >= 99.5 ? "used up" : pct >= 95 ? "nearly used up" : pct >= Palette.WarnPct ? "running high" : "";
}
