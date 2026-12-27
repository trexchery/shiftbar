using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// Draws a list of things to draw into the view that is just being painted (or any other AppKit context).
internal static unsafe class Draw
{
    static nint _bezier, _context;
    static readonly double[] Dashes = [3, 3];

    static nint Rounded(double x, double y, double w, double h, double r) => Do(_bezier, "bezierPathWithRoundedRect:xRadius:yRadius:", new Rect(x, y, w, h), r, r);

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/AppKit.framework/AppKit")] static extern void NSRectFill(Rect r);

    /// `from`, `to`: only what lies between these two heights has to be drawn anew.
    public static void Ops(IReadOnlyList<Op> ops, double from = double.NegativeInfinity, double to = double.PositiveInfinity)
    {
        if (_bezier == 0) (_bezier, _context) = (Class("NSBezierPath"), Class("NSGraphicsContext"));
        foreach (var op in ops)
            switch (op)
            {
                case RectOp o:
                    if (o.Y <= to && o.Y + o.H >= from) Block(o.X, o.Y, o.W, o.H, o.R, o.Fill, o.Line, [], o.Thick);
                    break;
                case BarOp o:
                    if (o.Y <= to && o.Y + o.H >= from) Block(o.X, o.Y, o.W, o.H, o.R, o.Fill, o.Line, o.Parts);
                    break;
                case WashOp o:
                    if (o.Y > to || o.Y + o.H < from) break;
                    Do(NS.Colour(o.Colour, o.Strong), "setFill");
                    Do(Rounded(o.X, o.Y, o.W, o.H, o.R), "fill");
                    break;
                case DashOp o:
                    Do(NS.Colour(o.Colour), "setStroke");
                    var dash = Rounded(o.X + 0.5, o.Y + 0.5, o.W - 1, o.H - 1, o.R);
                    fixed (double* d = Dashes) Do(dash, "setLineDash:count:phase:", d, 2, 0);
                    Do(dash, "stroke");
                    break;
                case LineOp o:
                    Do(NS.Colour(o.Colour), "setStroke");
                    var line = Do(_bezier, "bezierPath");
                    Do(line, "moveToPoint:", new Point(o.X, o.Y));
                    Do(line, "lineToPoint:", new Point(o.X2, o.Y2));
                    Do(line, "setLineWidth:", o.Width);
                    Do(line, "setLineCapStyle:", 1); // round
                    Do(line, "stroke");
                    break;
                case FadeOp o:
                    var fade = Do(Alloc("NSGradient"), "initWithStartingColor:endingColor:", NS.Colour(o.Colour, o.Strong), NS.Colour(o.Colour, 0));
                    Do(fade, "drawInRect:angle:", new Rect(o.X, o.Y, o.W, o.H), o.Up ? 270.0 : 90.0);
                    Drop(fade);
                    break;
                case ClipOp o:
                    Do(_context, "saveGraphicsState");
                    Do(Rounded(o.X, o.Y, o.W, o.H, Math.Min(o.R, o.H / 2)), "addClip");
                    Ops(o.Inside);
                    Do(_context, "restoreGraphicsState");
                    break;
                case TextOp o:
                    if (o.Base + o.Size < from || o.Base - o.Size > to) continue;
                    var letters = NS.Letters(o.Text, o.Size, o.Bold, o.Colour);
                    Do(letters, "drawAtPoint:", new Point(o.X, o.Base - Num(NS.Font(o.Size, o.Bold), "ascender")));
                    Drop(letters);
                    break;
                case IconOp o:
                    if (NS.Icon(o.Name, o.Size, o.Colour) is not 0 and var image)
                    {
                        var s = Big(image, "size");
                        if (o.Turn != 0) Turned(o);
                        Do(image, "drawInRect:fromRect:operation:fraction:respectFlipped:hints:", new Rect(o.X - s.W / 2, o.Y - s.H / 2, s.W, s.H), default(Rect), 2, 1.0, true, 0); // over
                        if (o.Turn != 0) Do(_context, "restoreGraphicsState");
                    }
                    break;
            }
    }

    /// What follows is drawn turned about the symbol's middle, until the state is restored. The circle of an arrow lies a
    /// little below the middle of its picture, which its head reaches over.
    static void Turned(IconOp o)
    {
        Do(_context, "saveGraphicsState");
        var (x, y) = (o.X, o.Y + o.Size * 0.1);
        var turn = Do(Class("NSAffineTransform"), "transform");
        Do(turn, "translateXBy:yBy:", x, y);
        Do(turn, "rotateByDegrees:", o.Turn);
        Do(turn, "translateXBy:yBy:", -x, -y);
        Do(turn, "concat");
    }

    /// A round-cornered place: its ground, its parts and its edge.
    static void Block(double x, double y, double w, double h, double r, Tint? fill, Tint? line, IReadOnlyList<Part> parts, double? thick = null)
    {
        var inset = line != null ? 0.5 : 0;
        var path = Rounded(x + inset, y + inset, w - 2 * inset, h - 2 * inset, r);
        if (fill is { } f)
        {
            Do(NS.Colour(f), "setFill");
            Do(path, "fill");
        }
        if (parts.Count > 0)
        {
            Do(_context, "saveGraphicsState");
            Do(path, "addClip");
            for (var i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                Do(NS.Colour(p.Fill), "setFill");
                if (p.Round is { } round) Do(Rounded(p.X, p.Y, p.W, p.H, round), "fill");
                else NSRectFill(new(p.X, p.Y, p.W, p.H));
            }
            Do(_context, "restoreGraphicsState");
        }
        if (line is { } l)
        {
            Do(NS.Colour(l), "setStroke");
            Do(path, "setLineWidth:", thick ?? (fill != null ? 1.0 : 1.5));
            Do(path, "stroke");
        }
    }
}
