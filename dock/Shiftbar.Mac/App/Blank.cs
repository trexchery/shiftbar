namespace Shiftbar.Mac;

/// Stands in for the layout until panel.py is ported (docs/mac-native.md): `Program.Layout` names the real one then, and this goes.
internal sealed class Blank : ILayout
{
    static Scene Says(string text, Look look, double height) => new() { Height = height, Ops = [new TextOp(Panel.Edge, Panel.Middle(height / 2, 13), text, 13, Heft.Plain, look["soft"])] };
    public Scene Body(PanelState state, Look look, double now, BodyHow how) => Says($"{state.Accounts.Sum(g => g.Accounts.Count)} accounts, {state.View?.Machines.Count ?? 0} computers", look, 120);
    public Scene Header(PanelState state, Look look, double now) => Says(state.Headline ?? "Shiftbar", look, Panel.Title);
    public Scene Footer(PanelState state, Look look, double now, bool pinned, bool settings) => Says("Shiftbar", look, Panel.Foot);
    public IReadOnlyDictionary<Whose, Place> Places(IReadOnlyList<PanelGroup> groups, IReadOnlyDictionary<string, int> told) => new Dictionary<Whose, Place>();
    public IReadOnlyDictionary<string, Leg> Trips(PanelView view, double now) => new Dictionary<string, Leg>();
    public IReadOnlyDictionary<string, WorkLine> Out(PanelView view, double now) => new Dictionary<string, WorkLine>();
    public PanelView Homing(PanelView view, IEnumerable<WorkLine> lines) => view;
}
