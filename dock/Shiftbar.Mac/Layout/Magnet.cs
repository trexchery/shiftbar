namespace Shiftbar.Mac;

/// Which edges of the screen's free part the pinned panel lies on; written "right bottom", as Windows saves them.
public readonly record struct Edges(bool Left, bool Top, bool Right, bool Bottom)
{
    public override string ToString() => string.Join(' ', new[] { Left ? "left" : "", Top ? "top" : "", Right ? "right" : "", Bottom ? "bottom" : "" }.Where(s => s.Length > 0));
    public static Edges Of(string? s) => new(s?.Contains("left") == true, s?.Contains("top") == true, s?.Contains("right") == true, s?.Contains("bottom") == true);
}

/// The screen's edges, which pull the panel in as it is dragged past them. Y goes down.
public static class Magnet
{
    /// How near an edge pulls it in.
    public const double Pull = 24;

    /// Where a panel at `c` goes: onto the edges it is near, or across.
    public static (Box At, Edges On) To(Box c, Box area, double pull = Pull)
    {
        double r = area.X + area.W, b = area.Y + area.H;
        bool right = Math.Abs(r - c.X - c.W) <= pull || c.X + c.W > r, left = !right && (Math.Abs(c.X - area.X) <= pull || c.X < area.X);
        bool bottom = Math.Abs(b - c.Y - c.H) <= pull || c.Y + c.H > b, top = !bottom && (Math.Abs(c.Y - area.Y) <= pull || c.Y < area.Y);
        return (c with { X = right ? r - c.W : left ? area.X : c.X, Y = bottom ? b - c.H : top ? area.Y : c.Y }, new(left, top, right, bottom));
    }

    /// On these edges; free of them it only stays on the screen.
    public static Box Put(Box c, Box area, Edges on) => c with
    {
        X = on.Right ? area.X + area.W - c.W : on.Left ? area.X : Math.Max(area.X, Math.Min(c.X, area.X + area.W - c.W)),
        Y = on.Bottom ? area.Y + area.H - c.H : on.Top ? area.Y : Math.Max(area.Y, Math.Min(c.Y, area.Y + area.H - c.H)),
    };
}
