using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// One live session in the flyout: its folder, then the account it runs as, its state and age. Actions on the right:
/// a terminal in its folder on the same account, and for a stop at a limit "Continue on <account>".
internal sealed class SessionRow : Canvas
{
    public event Action<LiveSession>? TerminalClicked, ContinueClicked;

    const double NamePt = 8.5, MetaPt = 8, Pad = 12, TextX = Pad + 14;
    readonly LiveSession _s;
    readonly string _folder, _meta;
    readonly Color _dot;
    readonly Pill _terminal;
    readonly Pill? _continue;

    public LiveSession Session => _s;
    internal Pill? ContinueButton => _continue;
    internal Pill TerminalButton => _terminal;
    internal string Meta => _meta;

    /// `account`: the one it runs as; `stoppedOn`: the one whose limit stopped it (a default-login window's is the login it
    /// had then, not the one it runs as after a switch).
    public SessionRow(LiveSession s, Account? account, Account? continueOn, DateTimeOffset now, Account? stoppedOn = null)
    {
        _s = s;
        Width = AccountRow.BaseWidth;
        Height = 44;
        Margin = new Thickness(0, 0, 0, 2);
        Background = Brushes.Transparent;
        var pal = Palette.Current;
        _folder = Sessions.ShortFolder(s.Cwd, StoreSecurity.UserProfile);
        var named = s.AtLimit ? stoppedOn : account;
        var who = named != null ? Summary.Name(named) : (s.AtLimit ? s.Stop!.Account : s.Account) is { } n ? $"#{n}" : "default login";
        // A stop says when it resets; its age would read as part of that, so only the others show one.
        _meta = $"{who} · {Sessions.State(s, now)}" + (s.AtLimit ? "" : $" · {Sessions.Age(now.UtcDateTime - s.StartedUtc)}");
        _dot = Look.C(named?.ShownUsage != null ? pal.Meter(ResumeStopped.Peak(named)) : pal.Faint);
        ToolTip = s.Cwd;
        ToolTipService.SetInitialShowDelay(this, 500);

        _terminal = new Pill("", PillStyle.Icon, Ui.Terminal)
        {
            ToolTip = account != null ? $"Terminal in this folder as {account.ShortName}" : "Terminal in this folder",
        };
        SetLeft(_terminal, Width - 12 - _terminal.Width);
        SetTop(_terminal, (Height - _terminal.Height) / 2);
        _terminal.Click += () => TerminalClicked?.Invoke(_s);
        Children.Add(_terminal);
        if (s.AtLimit && (continueOn != null || s.ContinueIn != null))
        {
            var (where, tip) = continueOn != null
                ? ($"on {Summary.Name(continueOn, 16)}", $"Open a new terminal in this folder on {continueOn.ShortName} with the conversation resumed. This window stays open.")
                : ($"in {ProviderCli.Title(s.ContinueIn!)}", $"No Claude account has room. Open {ProviderCli.Title(s.ContinueIn!)} in this folder with notes from this session (not a resume). This window stays open.");
            // The primary action on a line of its own under the text, as an expanded account row has its buttons.
            Height = 74;
            _continue = new Pill($"Continue {where}", PillStyle.Primary, pt: 8, semibold: true, height: 26) { ToolTip = tip };
            _continue.Width = Ink.Width(_continue.Text, 8, semibold: true) + 20;
            SetLeft(_continue, TextX);
            SetTop(_continue, 42);
            _continue.Click += () => ContinueClicked?.Invoke(_s);
            Children.Add(_continue);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var look = Look.Current;
        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawEllipse(Look.B(_dot), null, new Point(Pad + 3, 13 + 3), 3, 3);
        var w = GetLeft(_terminal) - 8 - TextX;
        dc.DrawText(Ink.Line(_folder, NamePt, true, look.Text, ppd, w), new Point(TextX, 6));
        dc.DrawText(Ink.Line(_meta, MetaPt, false, _s.AtLimit ? look.Warn : look.Muted, ppd, w), new Point(TextX, 24));
    }
}
