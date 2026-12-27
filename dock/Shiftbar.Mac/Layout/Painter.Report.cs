using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// "Report a problem", over the whole panel: what was copied, to be read before anything else happens. The words are Report's, as in
/// the Windows panel (Fly/ReportSheet.cs).
internal sealed partial class Painter
{
    public Scene ProblemHead(Problem problem)
    {
        Text(Edge + 1, 23, Report.Title, 14, c["text"], Heft.Bold);
        Text(Edge + 1, 42, problem.Copied ? Report.Note : "Could not copy it: the clipboard is in use. Try again.", 11.7, c["muted"], room: Wide - 2 * Edge - 1);
        s.Height = Title;
        return s;
    }

    public Scene ProblemBody(Problem problem)
    {
        var room = List - 18.0;
        List<string> lines = [];
        foreach (var line in problem.Text.TrimEnd().Split('\n'))
        {
            var rest = line.TrimEnd();
            // Whole words where they fit; what is longer than a line, a path or an exception's name, is cut.
            while (Wides(rest, 12) > room)
            {
                var fits = rest.Length - 1;
                while (fits > 1 && Wides(rest[..fits], 12) > room) fits--;
                var cut = rest.LastIndexOf(' ', fits) is var space && space > fits / 2 ? space : fits;
                lines.Add(rest[..cut]);
                rest = rest[cut..].TrimStart();
            }
            lines.Add(rest);
        }
        var tall = 16 * lines.Count + 14;
        Hear(Edge, 0, List, tall, problem.Text.TrimEnd());
        Rect(Edge, 0, List, tall, 6, c["box"], c["line"]);
        for (var i = 0; i < lines.Count; i++) Text(Edge + 9, 19 + 16 * i, lines[i], 12, c["soft"]);
        s.Height = tall + 6;
        return s;
    }

    public Scene ProblemFoot()
    {
        double y = Foot / 2.0, go = Math.Max(48, Wides(Report.Go, 12, Heft.Bold) + 22), shut = Math.Max(48, Wides(Report.Close, 12, Heft.Bold) + 22);
        Button(Edge + go, y, Report.Go, true, "report-go", null);
        Button(Edge + go + 6 + shut, y, Report.Close, false, "report-close", null);
        s.Height = Foot;
        return s;
    }
}
