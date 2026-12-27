using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Threading;

namespace Shiftbar.Fly;

/// What a screen reader is told of a drawn element, or of one part of its picture (a tile, a choice, a resting account).
/// Made only when one asks, and every word is put together at that moment, of what is drawn then.
internal sealed class Told(FrameworkElement owner, bool part = false) : FrameworkElementAutomationPeer(owner),
    IInvokeProvider, IToggleProvider, IExpandCollapseProvider, ISelectionItemProvider
{
    public required Func<string> Says { get; init; }
    public AutomationControlType Type { get; init; } = AutomationControlType.Button;
    /// Where a part lies in its element.
    public Func<Rect>? At { get; init; }
    /// What a click does; null: nothing.
    public Func<Action?>? Click { get; init; }
    public Func<bool?>? Switched { get; init; }
    public Func<bool?>? Chosen { get; init; }
    /// Whether it is unfolded, and what folds or unfolds it.
    public Func<(bool Open, Action Turn)?>? Fold { get; init; }
    public Func<IEnumerable<AutomationPeer>>? Parts { get; init; }
    public Func<bool>? Can { get; init; }
    public AutomationHeadingLevel Heading { get; init; }
    public AutomationLiveSetting Live { get; init; }

    /// The same part is the same peer for as long as its element has one.
    public static Told Part(Dictionary<string, Told> kept, string key, Func<Told> make) => kept.TryGetValue(key, out var p) ? p : kept[key] = make();

    /// A question has opened: a screen reader that listens says it.
    public static void Asked(FrameworkElement e)
    {
        if (!ListenerExists(AutomationEvents.LiveRegionChanged)) return;
        e.Dispatcher.BeginInvoke(() => { if (e.IsVisible) UIElementAutomationPeer.CreatePeerForElement(e)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged); }, DispatcherPriority.Loaded);
    }

    /// Its parts, or what is in it, are not the ones they were.
    public static void Changed(UIElement e) => UIElementAutomationPeer.FromElement(e)?.ResetChildrenCache();

    protected override string GetNameCore() => Says();
    protected override AutomationControlType GetAutomationControlTypeCore() => Type;
    protected override string GetClassNameCore() => Owner.GetType().Name;
    protected override bool IsEnabledCore() => Owner.IsEnabled && (Can?.Invoke() ?? true);
    protected override bool IsControlElementCore() => base.IsControlElementCore() && Says().Length > 0; // nothing of what is not shown
    protected override bool IsContentElementCore() => base.IsContentElementCore() && Says().Length > 0; // nothing of what is not shown
    protected override AutomationHeadingLevel GetHeadingLevelCore() => Heading;
    protected override AutomationLiveSetting GetLiveSettingCore() => Live;
    protected override bool IsKeyboardFocusableCore() => !part && base.IsKeyboardFocusableCore();
    protected override bool HasKeyboardFocusCore() => !part && base.HasKeyboardFocusCore();
    protected override void SetFocusCore() { if (!part) base.SetFocusCore(); }

    /// The element's own controls, then the parts of its picture. One that is on its way out has none.
    protected override List<AutomationPeer>? GetChildrenCore()
    {
        if (!Owner.IsHitTestVisible && Owner is LineRow) return null;
        List<AutomationPeer> all = [.. (part ? null : base.GetChildrenCore()) ?? [], .. Parts?.Invoke() ?? []];
        return all.Count > 0 ? all : null;
    }

    protected override Rect GetBoundingRectangleCore() =>
        At == null ? base.GetBoundingRectangleCore()
        : PresentationSource.FromVisual(Owner) == null ? Rect.Empty
        : At() is var r ? new Rect(Owner.PointToScreen(r.TopLeft), Owner.PointToScreen(r.BottomRight)) : default;

    protected override Point GetClickablePointCore() =>
        At == null ? base.GetClickablePointCore() : GetBoundingRectangleCore() is { IsEmpty: false } r ? new Point(r.X + r.Width / 2, r.Y + r.Height / 2) : new Point(double.NaN, double.NaN);

    public override object? GetPattern(PatternInterface pattern) => pattern switch
    {
        PatternInterface.Invoke when Click?.Invoke() != null && Switched?.Invoke() == null => this,
        PatternInterface.Toggle when Switched?.Invoke() != null => this,
        PatternInterface.SelectionItem when Chosen?.Invoke() != null => this,
        PatternInterface.ExpandCollapse when Fold?.Invoke() != null => this,
        _ => null,
    };

    /// As a click: afterwards, so that the one who asked is not kept waiting.
    void Do(Action? what)
    {
        if (!IsEnabled()) throw new ElementNotEnabledException();
        if (what != null) Owner.Dispatcher.BeginInvoke(() => { if (Owner.IsEnabled && (Owner is not LineRow || Owner.IsHitTestVisible)) what(); }, DispatcherPriority.Input);
    }

    void IInvokeProvider.Invoke() => Do(Click?.Invoke());
    ToggleState IToggleProvider.ToggleState => Switched?.Invoke() == true ? ToggleState.On : ToggleState.Off;
    void IToggleProvider.Toggle() => Do(Click?.Invoke());
    ExpandCollapseState IExpandCollapseProvider.ExpandCollapseState => Fold?.Invoke()?.Open == true ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
    void IExpandCollapseProvider.Expand() { if (Fold?.Invoke() is (false, var turn)) Do(turn); }
    void IExpandCollapseProvider.Collapse() { if (Fold?.Invoke() is (true, var turn)) Do(turn); }
    bool ISelectionItemProvider.IsSelected => Chosen?.Invoke() == true;
    IRawElementProviderSimple? ISelectionItemProvider.SelectionContainer => null;
    void ISelectionItemProvider.Select() { if (Chosen?.Invoke() == false) Do(Click?.Invoke()); }
    void ISelectionItemProvider.AddToSelection() => ((ISelectionItemProvider)this).Select();
    void ISelectionItemProvider.RemoveFromSelection() { }
}

/// What a screen reader hears of an account, the words of its bar.
internal static class Spoken
{
    public static string Join(params string?[] words) => string.Join(", ", words.Where(w => !string.IsNullOrWhiteSpace(w)));

    /// The bar's colour in words: red, then amber.
    static string Level(double pct) => pct >= 99.5 ? "used up" : pct >= 95 ? "nearly used up" : pct >= Palette.WarnPct ? "running high" : "";

    public static string Of(Account a)
    {
        var meters = AccountFacts.Meters(a, DateTimeOffset.Now);
        var (meta, plain) = AccountFacts.Meta(a);
        var hidden = AccountFacts.Hidden(a);
        var scoped = hidden == null ? 0 : a.ShownUsage!.Scoped!.Max(w => w.Pct);
        return Join([a.Alias, a.Email, a.Active ? "in use" : "", plain ? "" : meta.Replace(" · ", ", "),
            .. meters.All(m => m.Pct == null) ? ["no usage yet"] : meters.Where(m => m.Pct != null).Select(m => Join(
                $"{AccountFacts.Word(m.Kind)} {m.Pct:0}%".TrimStart(), Level(m.Pct!.Value),
                m.Left is "" or "ready" ? m.Left : (m.Pct >= 99.5 ? "back in " : "resets in ") + m.Left)),
            hidden, hidden != null && scoped < 99.5 ? Level(scoped) : ""]);
    }
}
