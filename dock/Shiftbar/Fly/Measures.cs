namespace Shiftbar.Fly;

/// The panel's measures, the same in the Windows panel and the Mac's. Times are in milliseconds.
internal static class Measures
{
    /// The margin; the list between the margins; how tall the panel is while the agents show, the head of the accounts alone, the foot.
    public const double Edge = 13, List = 412, Tall = 640, Head = 54, Foot = 46;
    /// The most of the screen's height the panel takes.
    public const double Cap = 0.8;
    /// A bar, the coloured slab at its left, its corners, and the space to the next.
    public const double Bar = 32, Slab = 78, Corner = 9, Gap = 4;
    /// An account's tile at rest, and its row.
    public const double Tile = 34, TileTall = 38;
    /// A worker's flight to its core, and how long after the one before it sets out.
    public const double Flight = 520, Apart = 60;
    /// An after-image follows a flying worker this much later.
    public const double Echo = 17;
    /// How far the pointer goes before what it took is dragged.
    public const double DragAt = 5;
    /// How strong the shade over what the pointer is on, and what is held down, out of 255: the latter on a dark ground and a light one.
    public const double HoverShade = 12, PressedDark = 22, PressedLight = 18;
    /// The light under a bar: from one streak to the next, a streak, and how long one step takes.
    public const double Step = 96, Streak = 32, Thin = 4, StepMs = 900;
}
