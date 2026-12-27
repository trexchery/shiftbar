using System.Windows;
using System.Windows.Controls;

namespace Shiftbar.Fly;

/// The text of "Report a problem", over the whole card: what was copied, to be read before anything else happens.
internal sealed class ReportSheet : DockPanel
{
    public readonly Pill Go = new(Report.Go, PillStyle.Primary), Shut = new(Report.Close);
    readonly TextBlock _title = new() { Text = Report.Title, FontFamily = Ink.TextFamily, FontWeight = Ink.Strong, FontSize = Ink.Pt(10.5) };
    readonly TextBlock _note = new() { FontFamily = Ink.TextFamily, FontSize = Ink.Pt(9), Margin = new Thickness(0, 2, 0, 8), TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _text = new() { FontFamily = Ink.TextFamily, FontSize = Ink.Pt(9), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(9, 7, 9, 7) };
    readonly Border _box;

    public ReportSheet()
    {
        LastChildFill = true;
        MinHeight = 440; // a card of one account is too short to read it in
        Visibility = Visibility.Collapsed;
        var head = new StackPanel { Margin = new Thickness(Flyout.Edge + 1, 9, Flyout.Edge, 0) };
        head.Children.Add(_title);
        head.Children.Add(_note);
        SetDock(head, Dock.Top);
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(Flyout.Edge, 9, Flyout.Edge, 9) };
        Go.Margin = new Thickness(0, 0, 6, 0);
        foot.Children.Add(Go);
        foot.Children.Add(Shut);
        SetDock(foot, Dock.Bottom);
        _box = new Border { Margin = new Thickness(Flyout.Edge, 0, Flyout.Edge, 0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Child = new Scroller(_text) };
        Children.Add(head);
        Children.Add(foot);
        Children.Add(_box);
    }

    public bool Open => Visibility == Visibility.Visible;
    internal string Said => _text.Text;
    internal string Note => _note.Text;

    public void Show(string text, bool copied)
    {
        _text.Text = text.TrimEnd();
        _note.Text = copied ? Report.Note : "Could not copy it: the clipboard is in use. Try again.";
        var look = Look.Current;
        Background = look.Back;
        _title.Foreground = look.Text;
        _note.Foreground = look.Muted;
        _text.Foreground = look.Soft;
        _box.Background = look.Box;
        _box.BorderBrush = look.BoxEdge;
        Go.InvalidateVisual();
        Shut.InvalidateVisual();
        Visibility = Visibility.Visible;
    }

    public void Hide() => Visibility = Visibility.Collapsed;
}
