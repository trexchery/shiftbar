namespace Shiftbar.Mac;

/// The keys, as the Windows panel has them (Flyout.cs, `HandleKey`): Up and Down move a ring over the accounts where they stand
/// alone, Enter switches to the ringed one; Tab goes over the buttons, which Enter or Space press. A ring shows only once a key was
/// used. `View`: which scene a button stands in.
public sealed class Keys
{
    public readonly record struct Target(int View, Hit Hit);

    /// The account with the ring; the button Tab is on.
    public Whose? Ring { get; private set; }
    public (int View, string What, object? About)? Focus { get; private set; }

    public void Reset() => (Ring, Focus) = (null, null);
    /// The mouse was used: the focus of the keys is gone, the ring stays.
    public void Clicked() => Focus = null;

    static bool Is(Target t, (int View, string What, object? About) f) => t.View == f.View && t.Hit.What == f.What && Same(t.Hit.About, f.About);
    static bool Same(object? a, object? b) => a is PanelWindow x && b is PanelWindow y ? Panel.KeyOf(x) == Panel.KeyOf(y) : Equals(a, b);

    /// What Tab goes over, in the order it is drawn: each button that shows, once.
    public static List<Target> Buttons(IEnumerable<(int View, Scene Scene)> views) =>
        [.. views.SelectMany(v => v.Scene.Hits.Where(h => !h.Unseen && h.What != "machine" && h.W > 0).Select(h => new Target(v.View, h)))
            .DistinctBy(t => (t.View, t.Hit.What, t.Hit.About is PanelWindow w ? Panel.KeyOf(w) : t.Hit.About))];

    /// The accounts, top to bottom: each row's own button.
    public static List<Hit> Accounts(Scene list) =>
        [.. list.Hits.Where(h => h.What is "account" or "unfold" && h.About is Whose && h.W >= Panel.List).DistinctBy(h => h.About).OrderBy(h => h.Y)];

    public Target? Tab(IReadOnlyList<Target> buttons, bool back)
    {
        if (buttons.Count == 0) return null;
        var at = -1;
        for (var i = 0; i < buttons.Count && Focus is { } f; i++) if (Is(buttons[i], f)) at = i;
        var next = buttons[at < 0 ? back ? buttons.Count - 1 : 0 : (at + (back ? -1 : 1) + buttons.Count) % buttons.Count];
        Focus = (next.View, next.Hit.What, next.Hit.About);
        return next;
    }

    /// Where Tab goes on from, when the keys were elsewhere (in a box).
    public void On(Target t) => Focus = (t.View, t.Hit.What, t.Hit.About);

    public Hit? Step(IReadOnlyList<Hit> accounts, bool down)
    {
        if (accounts.Count == 0) return null;
        var at = -1;
        for (var i = 0; i < accounts.Count; i++) if (Equals(accounts[i].About, Ring)) at = i;
        var next = accounts[at < 0 ? down ? 0 : accounts.Count - 1 : Math.Clamp(at + (down ? 1 : -1), 0, accounts.Count - 1)];
        (Ring, Focus) = ((Whose)next.About!, null);
        return next;
    }

    /// What Enter presses: the button Tab is on, else the ringed account. `space`: the button only.
    public Target? Pressed(IReadOnlyList<Target> buttons, bool space)
    {
        if (Focus is { } f) return buttons.Where(t => Is(t, f)).Select(t => (Target?)t).FirstOrDefault();
        if (space || Ring is not { } ring) return null;
        return buttons.Where(t => t.Hit.What is "account" or "unfold" && Equals(t.Hit.About, ring)).Select(t => (Target?)t).FirstOrDefault();
    }

    /// The scene with the rings of what stands in it, in the text's colour: a thin one on the account, a heavier one a little way
    /// outside the button.
    public Scene Ringed(Scene scene, int view, Look look, IReadOnlyList<Hit>? accounts = null)
    {
        List<Op> over = [];
        if (Ring is { } ring && accounts != null && accounts.FirstOrDefault(h => Equals(h.About, ring)) is { What: not null } row)
            over.Add(new RectOp(row.X + 0.5, row.Y + 0.5, row.W - 1, row.H - 1, Shiftbar.Fly.Measures.Corner, null, look["text"]) { Thick = 1 });
        if (Focus is { } f && f.View == view && scene.Hits.FindIndex(h => Is(new(view, h), f)) is >= 0 and var i && scene.Hits[i] is var b)
            over.Add(new RectOp(b.X - 2, b.Y - 2, b.W + 4, b.H + 4, 6, null, look["text"]));
        return over.Count == 0 ? scene : scene with { Ops = [.. scene.Ops, .. over] };
    }
}
