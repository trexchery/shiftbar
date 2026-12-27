using System.Globalization;

namespace Shiftbar.Mac;

/// Python's way with numbers and letters, where C#'s own is another: the layout has to come out the same to the last letter.
public static class Py
{
    /// f"{x:.0f}": a half goes to the even neighbour.
    public static string F0(double x) => Math.Round(x).ToString("0", CultureInfo.InvariantCulture);
    /// f"{x:.1f}" and f"{x:.2f}": only a number that lies exactly between two goes to the even one.
    public static string F1(double x) => (x * 4 % 1 == 0 ? Math.Round(x * 10) / 10 : x).ToString("F1", CultureInfo.InvariantCulture);
    public static string F2(double x) => (x * 8 % 1 == 0 ? Math.Round(x * 100) / 100 : x).ToString("F2", CultureInfo.InvariantCulture);

    /// text[:-1]: without its last character, which may be two of C#'s.
    public static string Less(string text) => text.Length == 0 ? "" : text[..^(text.Length > 1 && char.IsSurrogatePair(text, text.Length - 2) ? 2 : 1)];

    /// text.rpartition(" · "): what is before the last one, and what comes after; without one it is all after.
    public static (string Before, string After) LastPart(string text, string at) => text.LastIndexOf(at, StringComparison.Ordinal) is >= 0 and var i ? (text[..i], text[(i + at.Length)..]) : ("", text);

    /// a // b for whole numbers: down, also below nought.
    public static int Floor(int a, int b) => (int)Math.Floor((double)a / b);

    /// text.split(): the words, whatever stands between them.
    public static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
