namespace Shiftbar.Mac;

/// How wide a text is.
public delegate double Measure(string text, double size, Heft bold = Heft.Plain);

/// Where an account's tile lies in its app's row and how wide it is; `Full`: that width again for the one told in full, else 0.
public readonly record struct Place(double X, double W, double Full);

/// A window's line under a computer (`Plan`): its first command, the others, and the workers of them all.
/// What the foot says of the list that went back to its top: that it did, with a button against it; or that it no longer will.
public enum Hint { None, Asks, Stays }

public sealed record WorkLine(string Key, PanelWindow Window, PanelRun Run, IReadOnlyList<PanelRun> More, double Workers);

/// What the panel has unfolded and what is on its way while a body is laid out.
public sealed record BodyHow
{
    /// The windows whose commands are all listed, by the key of their line.
    public IReadOnlySet<string> Opened { get; init; } = new HashSet<string>();
    /// The tiles' places; null: at rest.
    public IReadOnlyDictionary<Whose, Place>? At { get; init; }
    /// Lines whose workers have only just come to another computer; and those whose workers still fly there.
    public IReadOnlySet<string> Fresh { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> Due { get; init; } = new HashSet<string>();
    /// The account whose tile is in the hand.
    public Whose? Held { get; init; }
    public Shown Shown { get; init; } = new();
    /// How far the pointer's light has come up on each window, by its key: 0 to 1.
    public IReadOnlyDictionary<string, double> Over { get; init; } = new Dictionary<string, double>();
    public Ease Ease { get; init; } = new(still: true);
    /// What is in the hand, for the order's strip.
    public Hold? Hold { get; init; }
    /// The runs that have just ended, and their lines' ticks; the cores on their way; and, in ms, since when the panel has been
    /// opening. All null or empty: everything stands.
    public Endings? Endings { get; init; }
    public CoreFades? Cores { get; init; }
    public double? Opening { get; init; }
}

/// The panel's layout: what turns a state into scenes. The window asks for nothing else, so a recording can
/// stand in for it. `now`: seconds since 1970.
public interface ILayout
{
    Scene Body(PanelState state, Look look, double now, BodyHow how);
    Scene Header(PanelState state, Look look, double now);
    /// `onTop`: pinned, and over every other window. `anew`: pinned, and the pin's next click is the first again.
    Scene Footer(PanelState state, Look look, double now, bool pinned, bool settings, bool onTop = false, bool anew = false, Hint hint = Hint.None);
    /// `told`: the account told in full, by CLI, where it is not the one in use.
    IReadOnlyDictionary<Whose, Place> Places(IReadOnlyList<PanelGroup> groups, IReadOnlyDictionary<string, int> told);
    /// How each window's work on other computers stands, by the key of its line.
    IReadOnlyDictionary<string, Leg> Trips(PanelView view, double now);
    /// The lines of the work that is on other computers.
    IReadOnlyDictionary<string, WorkLine> Out(PanelView view, double now);
}
