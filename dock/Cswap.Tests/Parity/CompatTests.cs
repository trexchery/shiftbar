// JSON, number and time texts are what Python writes and reads: every file of the engine began as Python's.
// The expected texts are Python's own (Recorded.cs).
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class CompatTests
{
    [Fact]
    public void JsonIsWrittenAsPythonWritesIt()
    {
        using var home = new TestHome();
        var documents = new[]
        {
            "{\"b\": 1, \"a\": [1.0, 1.50, -0.0, 1e5, 1E-7, 1e16, 123456789012345678.0, 0.1, 100, -0, 12345678901234567890123]}",
            "{\"text\": \"é \\u0001 \\\" \\\\ / < > + & ' 😀 \\ud800 \u007f\", \"e\": {}, \"f\": [], \"g\": [{}], \"n\": null, \"t\": true}",
            "{\"k\": 1, \"other\": 2, \"k\": 3}",
            "[NaN, Infinity, -Infinity, 1.7976931348623157e308, 5e-324, 2.5, 1e400]",
            "\"top\"",
        };
        var expected = new StringBuilder();
        foreach (var d in documents)
        {
            var v = PyJson.Parse(d);
            foreach (var text in new[]
                     { PyJson.Dumps(v), PyJson.Dumps(v, indent: 2), PyJson.Dumps(v, compact: true), PyJson.Dumps(v, sortKeys: true) })
                expected.Append(text).Append('\n');
        }
        Assert.Equal(Recorded.Said(), expected.ToString());
    }

    [Fact]
    public void BrokenJsonIsRefusedWithPythonsWords()
    {
        using var home = new TestHome();
        var texts = new[]
        {
            "", "{", "{\"a\"", "{\"a\":", "{\"a\": 1,", "{\"a\": 1 \"b\": 2}", "[1,", "[1 2]", "[1,]", "{\"a\":1,}", "\"abc", "\"a\nb\"", "\"\\x\"",
            "01", "1.", "1.e5", "+1", "tru", "{'a': 1}", "{}x", "\n\n  nope", "\ufeff{}", "[\"\\u12\"]",
        };
        var mine = string.Concat(texts.Select(t =>
        {
            try { PyJson.Parse(t); return "ok\n"; }
            catch (JsonError e) { return e.Message + "\n"; }
        }));
        Assert.Equal(Recorded.Said(), mine);
    }

    [Fact]
    public void NumbersRoundAndPrintAsPythonDoes()
    {
        using var home = new TestHome();
        var random = new Random(7);
        var numbers = new List<double>
        {
            0.05, 0.15, 0.25, 0.35, 2.675, 1.005, -2.5, 1e-5, 1e-4, 9999999999999998.0, 1e16, 1e22, 100.0 * 3 / 7, 0.1 + 0.2, -0.0,
        };
        for (var i = 0; i < 400; i++)
            numbers.Add((random.NextDouble() - 0.3) * Math.Pow(10, random.Next(-8, 20)));
        for (var i = 0; i < 200; i++) numbers.Add(random.Next(0, 2000) / 20.0 + 0.05);
        var mine = string.Concat(numbers.Select(x => string.Join(" ", PyCompat.Repr(x), PyCompat.Repr(PyCompat.Round(x, 1)),
            PyCompat.Repr(PyCompat.Round(x, 3)), PyCompat.G(x), PyCompat.G(x, 10), PyCompat.Repr(PyCompat.Round(x))) + "\n"));
        var theirs = Recorded.Said();
        Assert.Equal(theirs.Replace("-0.0\n", "0.0\n"), mine.Replace("-0.0\n", "0.0\n"));
    }

    [Fact]
    public void IsoTimesAreReadAsPythonReadsThem()
    {
        using var home = new TestHome();
        var texts = new[]
        {
            "2030-01-01T00:00:00Z", "2030-01-01T00:00:00+00:00", "2030-06-15T12:30:45.123456789+05:30", "2030-06-15 12:30",
            "2030-06-15T12", "2030-06-15", "20300615T123045Z", "2030-06-15T123045.5-0800", "2030-W24-6", "2030-06-15T12:30:45,5+01",
            "2030-06-15t12:30:00", "2030-6-15", "2030-13-01", "2030-06-15T24:00", "2030-06-15T12:30:45.", "nope", "", "2030-06-15T12:30:45+25:00x",
            "2030-03-30T12:00:00", "2030-10-27T02:30:00", "2030-06-15T24:00:00", "2030-06-15T1230:00", "2030-06-15T12:3000",
            "2030-06-15T12:30+24:00", "2030-06-15T12:30+01:60", "20300615 12", "2030W246", "2030-06-15T24:01",
        };
        var mine = string.Concat(texts.Select(t => (PyCompat.FromIsoFormat(t) is { } v ? PyCompat.Repr(v.Timestamp) : "None") + "\n"));
        Assert.Equal(Recorded.Said(), mine);
    }
}
