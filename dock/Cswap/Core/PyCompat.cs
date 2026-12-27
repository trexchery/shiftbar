// Python behaviours .NET does differently: round, float repr and %g, repr(str), int()/float(), casefold,
// datetime parsing and local time, shlex.
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>A datetime.fromisoformat result: <see cref="Offset"/> null means naive (local time).</summary>
internal readonly record struct IsoDateTime(DateTime Local, TimeSpan? Offset)
{
    /// <summary>Seconds since 1970 (Python's .timestamp()).</summary>
    public double Timestamp => Offset is { } o
        ? (Local.Ticks - o.Ticks - DateTime.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerSecond
        : PyCompat.LocalToUnix(Local);
}

internal static class PyCompat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>round(x, ndigits): ties to even on the exact binary value.</summary>
    public static double Round(double x, int digits = 0)
    {
        if (!double.IsFinite(x) || x == 0) return x;
        var bits = BitConverter.DoubleToInt64Bits(x);
        var exponent = (int)((bits >> 52) & 0x7ff);
        var mantissa = bits & 0xfffffffffffffL;
        if (exponent == 0) exponent = 1;
        else mantissa |= 1L << 52;
        exponent -= 1075;
        // |x| = mantissa * 2^exponent; q = round-half-even(|x| * 10^digits)
        BigInteger numerator = mantissa, denominator = 1;
        if (exponent >= 0) numerator <<= exponent;
        else denominator <<= -exponent;
        if (digits >= 0) numerator *= BigInteger.Pow(10, digits);
        else denominator *= BigInteger.Pow(10, -digits);
        var q = BigInteger.DivRem(numerator, denominator, out var rest);
        var twice = rest * 2;
        if (twice > denominator || (twice == denominator && !q.IsEven)) q++;
        var result = double.Parse(q.ToString(Inv) + "E" + (-digits).ToString(Inv), NumberStyles.Float, Inv);
        return bits < 0 ? -result : result;
    }

    /// <summary>repr(float): the shortest text that reads back, Python's choice of notation.</summary>
    public static string Repr(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        var s = d.ToString("R", Inv); // shortest digits; e.g. "1E+16", "1E-05", "0.0001"
        var sign = "";
        if (s[0] == '-') { sign = "-"; s = s[1..]; }
        var e = 0;
        var mark = s.IndexOf('E');
        if (mark >= 0)
        {
            e = int.Parse(s[(mark + 1)..], NumberStyles.AllowLeadingSign, Inv);
            s = s[..mark];
        }
        var dot = s.IndexOf('.');
        var whole = dot < 0 ? s : s[..dot];
        var fraction = dot < 0 ? "" : s[(dot + 1)..];
        var digits = (whole + fraction).TrimStart('0');
        if (digits.Length == 0) return sign + "0.0";
        var leading = (whole + fraction).Length - (whole + fraction).TrimStart('0').Length;
        var point = whole.Length + e - leading; // position of the decimal point within digits
        digits = digits.TrimEnd('0');
        var exp = point - 1;
        if (exp < -4 || exp >= 16)
        {
            var m = digits.Length == 1 ? digits : digits[..1] + "." + digits[1..];
            return sign + m + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", Inv);
        }
        if (point <= 0) return sign + "0." + new string('0', -point) + digits;
        if (point >= digits.Length) return sign + digits + new string('0', point - digits.Length) + ".0";
        return sign + digits[..point] + "." + digits[point..];
    }

    /// <summary>format(x, "g") with the given precision (significant digits, trailing zeros dropped).</summary>
    public static string G(double d, int precision = 6)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
        if (d == 0) return double.IsNegative(d) ? "-0" : "0";
        var s = d.ToString("E" + (precision - 1).ToString(Inv), Inv);
        var mark = s.IndexOf('E');
        var exp = int.Parse(s[(mark + 1)..], NumberStyles.AllowLeadingSign, Inv);
        if (exp < -4 || exp >= precision)
        {
            var m = s[..mark];
            if (m.Contains('.')) m = m.TrimEnd('0').TrimEnd('.');
            return m + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", Inv);
        }
        var fixedText = d.ToString("F" + Math.Max(0, precision - 1 - exp).ToString(Inv), Inv);
        return fixedText.Contains('.') ? fixedText.TrimEnd('0').TrimEnd('.') : fixedText;
    }

    /// <summary>repr(str).</summary>
    public static string Repr(string s)
    {
        var quote = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder().Append(quote);
        foreach (var rune in s.EnumerateRunes())
        {
            var c = rune.Value;
            if (c == quote || c == '\\') sb.Append('\\').Append((char)c);
            else if (c == '\t') sb.Append("\\t");
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (Printable(rune)) sb.Append(rune.ToString());
            else if (c <= 0xff) sb.Append("\\x").Append(c.ToString("x2", Inv));
            else if (c <= 0xffff) sb.Append("\\u").Append(c.ToString("x4", Inv));
            else sb.Append("\\U").Append(c.ToString("x8", Inv));
        }
        return sb.Append(quote).ToString();
    }

    private static bool Printable(Rune r) => r.Value == ' ' || Rune.GetUnicodeCategory(r) is not
        (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or
         UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or
         UnicodeCategory.SpaceSeparator);

    /// <summary>repr() of a parsed JSON value.</summary>
    public static string Repr(JsonNode? node) => node switch
    {
        null => "None",
        JsonObject o => "{" + string.Join(", ", o.Select(p => Repr(p.Key) + ": " + Repr(p.Value))) + "}",
        JsonArray a => "[" + string.Join(", ", a.Select(Repr)) + "]",
        _ when node.Str() is { } s => Repr(s),
        _ when node.Bool() is { } b => b ? "True" : "False",
        _ when node.IsInt() => PyJson.Dumps(node),
        _ => Repr(node.Num()!.Value),
    };

    /// <summary>str.isdigit() (also the superscript digits).</summary>
    public static bool IsDigit(string s) => s.Length > 0 && s.All(c => char.IsDigit(c) || c is '²' or '³' or '¹' or (>= '⁰' and <= '⁹') or (>= '₀' and <= '₉'));

    public static string CaseFold(string s) => s.ToUpperInvariant().ToLowerInvariant().Replace("ß", "ss").Replace("ẞ", "ss");

    private static string? Digits(string text)
    {
        // Python allows single underscores between digits.
        var sb = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '_') { sb.Append(text[i]); continue; }
            if (i == 0 || i == text.Length - 1 || !char.IsAsciiDigit(text[i - 1]) || !char.IsAsciiDigit(text[i + 1])) return null;
        }
        return sb.ToString();
    }

    /// <summary>float(text).</summary>
    public static bool TryFloat(string text, out double value)
    {
        value = 0;
        var t = Digits(text.Trim());
        if (string.IsNullOrEmpty(t)) return false;
        var body = t[0] is '+' or '-' ? t[1..] : t;
        var negative = t[0] == '-';
        switch (body.ToLowerInvariant())
        {
            case "inf" or "infinity": value = negative ? double.NegativeInfinity : double.PositiveInfinity; return true;
            case "nan": value = double.NaN; return true;
        }
        if (body.Length == 0 || !(char.IsAsciiDigit(body[0]) || body[0] == '.')) return false;
        return double.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, Inv, out value);
    }

    /// <summary>int(text), within a long.</summary>
    public static bool TryInt(string text, out long value)
    {
        value = 0;
        var t = Digits(text.Trim());
        return t is not null && long.TryParse(t, NumberStyles.AllowLeadingSign, Inv, out value);
    }

    // ---- time --------------------------------------------------------------------------------

    /// <summary>datetime.fromisoformat (3.11+), with Z; null on anything it would refuse.</summary>
    public static IsoDateTime? FromIsoFormat(string text)
    {
        var p = 0;
        bool Number(int n, out int v)
        {
            v = 0;
            if (p + n > text.Length) return false;
            for (var i = 0; i < n; i++)
            {
                var c = text[p + i];
                if (!char.IsAsciiDigit(c)) return false;
                v = v * 10 + (c - '0');
            }
            p += n;
            return true;
        }
        bool Is(char c)
        {
            if (p >= text.Length || text[p] != c) return false;
            p++;
            return true;
        }
        if (!Number(4, out var year)) return null;
        var dashed = Is('-');
        DateTime date;
        try
        {
            if (Is('W'))
            {
                if (!Number(2, out var week)) return null;
                var day = 1;
                if (dashed ? Is('-') : p < text.Length && char.IsAsciiDigit(text[p]))
                    if (!Number(1, out day)) return null;
                if (day is < 1 or > 7 || week < 1 || week > ISOWeek.GetWeeksInYear(year)) return null;
                date = ISOWeek.ToDateTime(year, week, day == 7 ? DayOfWeek.Sunday : (DayOfWeek)day);
            }
            else
            {
                if (!Number(2, out var month) || (dashed && !Is('-')) || !Number(2, out var day)) return null;
                date = new DateTime(year, month, day);
            }
        }
        catch (ArgumentOutOfRangeException) { return null; }
        if (p == text.Length) return new IsoDateTime(date, null);
        p++; // any one separator

        // A time of day, or (zone) an offset, whose fields Python does not range-check.
        (long Ticks, bool Ok) Clock(bool zone = false)
        {
            if (!Number(2, out var h)) return (0, false);
            int m = 0, s = 0;
            long fraction = 0;
            var colon = p < text.Length && text[p] == ':';
            if (colon || (p < text.Length && char.IsAsciiDigit(text[p])))
            {
                if (colon) p++;
                if (!Number(2, out m)) return (0, false);
                var more = colon ? Is(':') : p < text.Length && char.IsAsciiDigit(text[p]);
                if (more)
                {
                    if (!Number(2, out s)) return (0, false);
                    if (p < text.Length && text[p] is '.' or ',')
                    {
                        p++;
                        var n = 0;
                        for (; p < text.Length && char.IsAsciiDigit(text[p]); p++, n++)
                            if (n < 6) fraction = fraction * 10 + (text[p] - '0');
                        if (n == 0 && !(p < text.Length && text[p] is 'Z' or '+' or '-')) return (0, false);
                        for (; n < 6; n++) fraction *= 10;
                    }
                }
            }
            // 24:00 is the next day's midnight
            if (!zone && (h > 24 || m > 59 || s > 59 || (h == 24 && (m != 0 || s != 0 || fraction != 0)))) return (0, false);
            return ((h * 3600L + m * 60 + s) * TimeSpan.TicksPerSecond + fraction * 10, true);
        }

        var time = Clock();
        if (!time.Ok) return null;
        TimeSpan? offset = null;
        if (p < text.Length)
        {
            if (Is('Z')) offset = TimeSpan.Zero;
            else if (text[p] is '+' or '-')
            {
                var sign = text[p++] == '-' ? -1 : 1;
                var o = Clock(zone: true);
                if (!o.Ok || o.Ticks >= TimeSpan.TicksPerDay) return null;
                offset = TimeSpan.FromTicks(sign * o.Ticks);
            }
            else return null;
        }
        if (p != text.Length || (time.Ticks >= TimeSpan.TicksPerDay && date >= DateTime.MaxValue.Date)) return null;
        return new IsoDateTime(date.AddTicks(time.Ticks), offset);
    }

    /// <summary>A naive local time to epoch seconds (the earlier instant when the hour repeats).</summary>
    public static double LocalToUnix(DateTime local)
    {
        var zone = TimeZoneInfo.Local;
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return (local.Ticks - offset.Ticks - DateTime.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerSecond;
    }

    /// <summary>datetime.fromtimestamp(ts, timezone.utc), rounded to the microsecond as Python does.</summary>
    public static DateTime UtcFromUnix(double ts)
    {
        var micro = Math.Round(ts * 1e6, MidpointRounding.ToEven);
        return new DateTime(DateTime.UnixEpoch.Ticks + (long)micro * 10, DateTimeKind.Utc);
    }

    /// <summary>datetime.fromtimestamp(ts): local, naive.</summary>
    public static DateTime LocalFromUnix(double ts) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(UtcFromUnix(ts), TimeZoneInfo.Local), DateTimeKind.Unspecified);

    /// <summary>aware_utc.isoformat(): "2030-01-01T00:00:00+00:00", microseconds only when there are any.</summary>
    public static string IsoFormatUtc(DateTime utc)
    {
        var micro = utc.Ticks % TimeSpan.TicksPerSecond / 10;
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss", Inv) + (micro == 0 ? "" : "." + micro.ToString("000000", Inv)) + "+00:00";
    }

    // ---- shlex ------------------------------------------------------------------------------

    public static string ShlexQuote(string s)
    {
        if (s.Length == 0) return "''";
        if (s.All(c => char.IsAsciiLetterOrDigit(c) || "@%+=:,./-_".Contains(c))) return s;
        return "'" + s.Replace("'", "'\"'\"'") + "'";
    }

    /// <summary>shlex.split (POSIX rules); ValueError on an open quote or a trailing backslash.</summary>
    public static List<string> ShlexSplit(string s)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var any = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                if (any) { words.Add(word.ToString()); word.Clear(); any = false; }
                continue;
            }
            any = true;
            if (c == '\'')
            {
                var end = s.IndexOf('\'', i + 1);
                if (end < 0) throw new ValueError("No closing quotation");
                word.Append(s, i + 1, end - i - 1);
                i = end;
            }
            else if (c == '"')
            {
                for (i++; ; i++)
                {
                    if (i >= s.Length) throw new ValueError("No closing quotation");
                    if (s[i] == '"') break;
                    if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] is '"' or '\\') i++;
                    word.Append(s[i]);
                }
            }
            else if (c == '\\')
            {
                if (i + 1 >= s.Length) throw new ValueError("No escaped character");
                word.Append(s[++i]);
            }
            else word.Append(c);
        }
        if (any) words.Add(word.ToString());
        return words;
    }
}
