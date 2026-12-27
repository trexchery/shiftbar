using System.Globalization;

namespace Shiftbar.Mac;

/// A colour, "#RRGGBB".
public readonly record struct Tint(int Rgb)
{
    public static Tint Of(string text) => new(int.Parse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    public override string ToString() => $"#{Rgb:X6}";

    /// `part` of this one, the rest `other`.
    public Tint Mix(Tint other, double part)
    {
        static int One(int a, int b, double part, int shift) => (int)Math.Round((a >> shift & 255) * part + (b >> shift & 255) * (1 - part)) << shift;
        return new(One(Rgb, other.Rgb, part, 16) | One(Rgb, other.Rgb, part, 8) | One(Rgb, other.Rgb, part, 0));
    }
}

/// How heavy letters are: regular, semibold, bold.
public enum Heft { Plain, Bold, Heavy }

/// A place: y goes down.
public readonly record struct Box(double X, double Y, double W, double H);

/// One colour within a bar, cut to the bar's round corners; `Round`: its own.
public readonly record struct Part(double X, double Y, double W, double H, Tint Fill, double? Round = null);

/// One thing to draw.
public abstract record Op
{
    /// The same, further down.
    public abstract Op Down(double dy);
    /// The same in paler colours: `part` of each, the rest `ground`.
    public abstract Op Pale(Tint ground, double part);
}

/// Null for `Line`: no edge; for `Fill`: nothing within, and a thicker edge.
public sealed record RectOp(double X, double Y, double W, double H, double R, Tint? Fill, Tint? Line = null) : Op
{
    /// Nothing at all, where something was taken out.
    public static readonly RectOp Gone = new(0, 0, 0, 0, 0, null);
    /// How thick its edge is, where that is not the usual.
    public double? Thick { get; init; }
    public override Op Down(double dy) => this with { Y = Y + dy };
    public override Op Pale(Tint ground, double part) => this with { Fill = Fill?.Mix(ground, part), Line = Line?.Mix(ground, part) };
}

/// A rectangle with parts in it, drawn between its ground and its edge.
public sealed record BarOp(double X, double Y, double W, double H, double R, Tint? Fill, Tint? Line, IReadOnlyList<Part> Parts) : Op
{
    public override Op Down(double dy) => this with { Y = Y + dy, Parts = [.. Parts.Select(p => p with { Y = p.Y + dy })] };
    public override Op Pale(Tint ground, double part) =>
        this with { Fill = Fill?.Mix(ground, part), Line = Line?.Mix(ground, part), Parts = [.. Parts.Select(p => p with { Fill = p.Fill.Mix(ground, part) })] };
    public bool Equals(BarOp? o) => o != null && (X, Y, W, H, R, Fill, Line) == (o.X, o.Y, o.W, o.H, o.R, o.Fill, o.Line) && Parts.SequenceEqual(o.Parts);
    public override int GetHashCode() => HashCode.Combine(X, Y, W, H, Parts.Count);
}

/// A shade over what is there, round-cornered: `Strong`, 0 to 1.
public sealed record WashOp(double X, double Y, double W, double H, double R, Tint Colour, double Strong) : Op
{
    public override Op Down(double dy) => this with { Y = Y + dy };
    public override Op Pale(Tint ground, double part) => this with { Strong = Strong * part };
}

/// A dashed outline.
public sealed record DashOp(double X, double Y, double W, double H, double R, Tint Colour) : Op
{
    public override Op Down(double dy) => this with { Y = Y + dy };
    public override Op Pale(Tint ground, double part) => this with { Colour = Colour.Mix(ground, part) };
}

public sealed record LineOp(double X, double Y, double X2, double Y2, double Width, Tint Colour) : Op
{
    public override Op Down(double dy) => this with { Y = Y + dy, Y2 = Y2 + dy };
    public override Op Pale(Tint ground, double part) => this with { Colour = Colour.Mix(ground, part) };
}

/// From so strong a colour above to nothing; `Up`: below.
public sealed record FadeOp(double X, double Y, double W, double H, Tint Colour, double Strong) : Op
{
    public bool Up { get; init; }
    public override Op Down(double dy) => this with { Y = Y + dy };
    public override Op Pale(Tint ground, double part) => this with { Colour = Colour.Mix(ground, part) };
}

/// Other things, as far as they lie in this round-cornered place.
public sealed record ClipOp(double X, double Y, double W, double H, double R, IReadOnlyList<Op> Inside) : Op
{
    public override Op Down(double dy) => this with { Y = Y + dy, Inside = [.. Inside.Select(o => o.Down(dy))] };
    public override Op Pale(Tint ground, double part) => this; // a clip stays as it is
    public bool Equals(ClipOp? o) => o != null && (X, Y, W, H, R) == (o.X, o.Y, o.W, o.H, o.R) && Inside.SequenceEqual(o.Inside);
    public override int GetHashCode() => HashCode.Combine(X, Y, W, H, Inside.Count);
}

/// Letters that stand on `Base`.
public sealed record TextOp(double X, double Base, string Text, double Size, Heft Bold, Tint Colour) : Op
{
    public override Op Down(double dy) => this with { Base = Base + dy };
    public override Op Pale(Tint ground, double part) => this with { Colour = Colour.Mix(ground, part) };
}

/// A symbol of the system's (SF Symbols) around its middle.
public sealed record IconOp(double X, double Y, double Size, string Name, Tint Colour) : Op
{
    /// Turned so far about its middle, in degrees, clockwise.
    public double Turn { get; init; }
    public override Op Down(double dy) => this with { Y = Y + dy };
    public override Op Pale(Tint ground, double part) => this with { Colour = Colour.Mix(ground, part) };
}

/// What a click in a place does: `What`, and what it is about, null or one of these: a text, a number, or `Whose`, `Include`,
/// `FolderOf`, `Picked`, `SetTo`, `Chip`, `PanelWindow`. Each `What` and its type stand in docs/mac-native.md.
public readonly record struct Hit(double X, double Y, double W, double H, string What, object? About)
{
    /// Not on screen now, so no click finds it; a screen reader does.
    public bool Unseen { get; init; }
}

/// An account: its CLI and its number there.
public readonly record struct Whose(string Cli, int Number);
/// Whether auto-switch may use this account.
public readonly record struct Include(string Cli, int Number, bool On);
/// A folder that belongs to a Claude account.
public readonly record struct FolderOf(int Number, string Folder);
/// A browser profile for an account; `Dir` null: the one that has its address.
public readonly record struct Picked(int Number, string? Email, string? Dir);
/// A setting and what it is to be: a bool, an int or a string.
public readonly record struct SetTo(string Key, object? Value);
/// A CLI in the order's strip; `Rest`: the order after a click on it.
public readonly record struct Chip(string Cli, bool On, string Rest);
/// The name an account gets.
public readonly record struct Renamed(Whose Whose, string Name);

/// A thing that keeps its look when it moves: the window it is of, where it stands, and its first and last op.
public readonly record struct Piece(string Key, string? Window, double Y, int First, int Last);

/// What a piece is to the list's end (`Deck`). `Edge`: which slice of it is its edge; `Is`: "busy", "late" or "idle" for a window.
public readonly record struct PieceIs(double Tall, bool Heads, double Edge, string? Is);

/// How a window's work stands with another computer. `Home`: over, and its workers are flying back.
public enum Leg { Going, There, Returning, Home }

/// A window at work on another computer: its bar in the list, and the cores it has there.
public sealed record Trip
{
    public Leg? Leg { get; init; }
    public string? Cli { get; init; }
    public Box? Bar { get; init; }
    public IReadOnlyList<Box> Cores { get; init; } = [];
    public bool Out => Leg is Mac.Leg.There or Mac.Leg.Returning;
}

/// Where something is typed: the key of its part, its place, how large, what stands in it, and what it asks for.
public sealed record Field(string Key, double X, double Y, double W, double H, double Size, string Text, string Hint);

/// Where the settings begin: how much of a scene is before them.
public readonly record struct Below(double Y, int Ops, int Hits, int Parts);

/// What a screen reader is told of a thing that can be clicked, where the words on it do not say it all: its name, whether a switch
/// is on, whether it is the one chosen, whether it is unfolded.
public sealed record Told(string? Name = null, bool? On = null, bool? Chosen = null, bool? Open = null);

/// What a screen reader hears of words that are only drawn. `Heading`: it heads what follows. `Asks`: a question, by what it is;
/// one that has just opened is said at once.
public readonly record struct Read(double X, double Y, double W, double H, string Words, bool Heading = false, string? Asks = null);

/// All there is to draw, and what a click does where.
public sealed record Scene
{
    public List<Op> Ops { get; init; } = [];
    public List<Hit> Hits { get; init; } = [];
    public List<Read> Reads { get; init; } = [];
    public double Height { get; set; }
    public List<Piece> Parts { get; init; } = [];
    public Dictionary<string, Trip> Trips { get; init; } = [];
    public Dictionary<string, PieceIs> Pieces { get; init; } = [];
    /// The last part of all that has unfolded, by what it is.
    public Dictionary<string, string> Ends { get; init; } = [];
    public Field? Field { get; set; }
    public Below? Below { get; set; }
    public Dictionary<(string What, object? About), Told> Told { get; init; } = [];

    /// What a click at a point does: the last put there wins.
    public Hit? At(double x, double y)
    {
        for (var i = Hits.Count - 1; i >= 0; i--)
            if (Hits[i] is { Unseen: false } h && h.X <= x && x < h.X + h.W && h.Y <= y && y < h.Y + h.H) return h;
        return null;
    }

    /// Ops from one index to another; one below zero counts from the end.
    internal IEnumerable<Op> Slice(int first, int last)
    {
        for (var i = Math.Max(0, first); i < Math.Min(last, Ops.Count); i++) yield return Ops[i];
    }
}
