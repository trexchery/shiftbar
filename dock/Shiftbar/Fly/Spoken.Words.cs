namespace Shiftbar.Fly;

/// How a screen reader's words are put together, the same on both systems.
internal static partial class Spoken
{
    /// What the refresh button says: with when the accounts were last read, once they were.
    public static string Refresh(string updated) => updated.Length > 0 ? "Refresh now · " + updated : "Refresh now";

    public static string Join(params string?[] words) => string.Join(", ", words.Where(w => !string.IsNullOrWhiteSpace(w)));

    /// The bar's colour in words: red, then amber.
    public static string Level(double pct) => pct >= 99.5 ? "used up" : pct >= 95 ? "nearly used up" : pct >= Palette.WarnPct ? "running high" : "";
}
