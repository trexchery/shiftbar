using System.Windows.Threading;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// A click elsewhere takes the list back to its top, unless the settings say it stays. The first time ever the foot says so, with a
/// button that turns it off and gives the place back.
internal sealed partial class Flyout
{
    /// Whether the settings have it on, and whether it was ever told.
    public Func<(bool On, bool Told)> TopOf { get; set; } = () => (true, true);
    public event Action? TopTold;

    internal enum Hint { None, Asks, Stays }
    static readonly SetupButton KeepButton = new(SettingsList.Names.Keep, false, "keep");
    static readonly TimeSpan Glance = TimeSpan.FromSeconds(1.5), StaysFor = TimeSpan.FromSeconds(5);

    Hint _hint;
    double _placeWas;
    DateTime? _hintSeen;
    DispatcherTimer? _outside, _hintEnds;
    bool _letGo;
    internal Hint HintNow => _hint;

    void WatchTop()
    {
        Deactivated += (_, _) => { if (!IsMouseOver) TurnedToTop(); };
        Activated += (_, _) => _outside?.Stop();
        MouseEnter += (_, _) => { _outside?.Stop(); if (_hint == Hint.Asks) _hintSeen ??= DateTime.UtcNow; };
        MouseLeave += (_, _) => { HintLeft(); if (!IsActive) WatchOutside(); };
    }

    bool MayGoUp => Agents_ && !SettingsOpen && !MenuOpen && HoldOpen == 0 && _agentScroll.Offset > 0.5 && TopOf().On;

    /// The panel was not the active window, as when it was only scrolled under the pointer: Windows does not tell it of a click
    /// elsewhere then. So the button is looked at, only while there is somewhere to go back from.
    void WatchOutside()
    {
        if (!Pinned || !Visible || !MayGoUp) return;
        if (_outside == null)
        {
            _outside = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
            _outside.Tick += (_, _) =>
            {
                if (!Visible || IsMouseOver || _agentScroll.Offset <= 0.5) { _outside.Stop(); return; }
                var (held, pressed) = Button();
                if (!_letGo) { _letGo = !held; return; } // it went down in the panel
                if (!held && !pressed) return;
                _outside.Stop();
                TurnedToTop();
            };
        }
        _letGo = false;
        _outside.Start();
    }

    /// Something else was clicked while the panel stays.
    internal void TurnedToTop()
    {
        if (!Pinned || !Visible || !MayGoUp) return;
        Told();
        _agentScroll.Glide(0);
    }

    /// The panel has gone: it opens at the top again.
    void HiddenToTop()
    {
        _outside?.Stop();
        HintLeft();
        if (_view == null || _agentScroll.Offset <= 0.5 || !TopOf().On) return;
        Told();
        _agentScroll.ResetScroll();
    }

    void Told()
    {
        if (TopOf().Told) return;
        (_placeWas, _hintSeen) = (_agentScroll.Offset, null);
        ShowHint(Hint.Asks);
    }

    /// It stays until somebody has had the pointer on the panel for a moment, and has left it.
    void HintLeft()
    {
        if (_hint == Hint.Asks && _hintSeen is { } at)
        {
            if (DateTime.UtcNow - at < Glance) { _hintSeen = null; return; }
            TopTold?.Invoke();
            ShowHint(Hint.None);
        }
    }

    void KeepPlace()
    {
        TopTold?.Invoke();
        _agents.Settings.Turn("top", false);
        _agentScroll.Glide(_placeWas);
        ShowHint(Hint.Stays);
        _hintEnds ??= new(DispatcherPriority.Background) { Interval = StaysFor };
        _hintEnds.Tick -= HintOver;
        _hintEnds.Tick += HintOver;
        _hintEnds.Start();
    }

    void HintOver(object? sender, EventArgs e)
    {
        _hintEnds!.Stop();
        if (_hint == Hint.Stays) ShowHint(Hint.None);
    }

    void ShowHint(Hint hint)
    {
        _hint = hint;
        ShowSetup();
    }
}
