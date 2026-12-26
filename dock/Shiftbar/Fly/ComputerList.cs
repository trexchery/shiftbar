using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// The person's other computers: those in use, with Remove; those their SSH settings name, with Add; and a box for any other.
/// None is contacted before its Add is clicked. A click acts at once, without Save.
internal sealed class ComputerList : StackPanel
{
    /// Reads the list anew; adds or removes one, and gives back what went wrong.
    public Func<Task> Reading = () => Task.CompletedTask;
    public Func<string, Task<string?>> Adding = _ => Task.FromResult<string?>(null), Removing = _ => Task.FromResult<string?>(null);

    const double RowHeight = 32;
    const int MostFound = 5; // a long SSH list stays out of the way; the box takes the rest
    readonly StackPanel _rows = new();
    readonly TextBlock _said;
    internal readonly TextBox Box = Inputs.Text("name or user@address");
    readonly Pill _add = new("Add", height: Inputs.Height);
    bool _busy;

    public ComputerList()
    {
        _said = Text("", Look.Current.Muted, 8);
        _said.TextWrapping = TextWrapping.Wrap;
        _said.Margin = new Thickness(2, 6, 0, 0);
        _said.Visibility = Visibility.Collapsed;
        var other = new Grid { Height = Inputs.Height, Margin = new Thickness(2, 2, 0, 0) };
        Box.Margin = new Thickness(0, 0, _add.Width + 8, 0);
        _add.HorizontalAlignment = HorizontalAlignment.Right;
        _add.Click += () => AddTyped();
        Box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; AddTyped(); } };
        other.Children.Add(Box);
        other.Children.Add(_add);
        Children.Add(_rows);
        Children.Add(other);
        Children.Add(_said);
    }

    /// Each row's name and its button's word.
    internal IReadOnlyList<(string Name, string Button)> Rows => [.. _rows.Children.OfType<Grid>().Select(g => (((TextBlock)g.Children[0]).Text, ((Pill)g.Children[2]).Text))];
    internal string Said => _said.Visibility == Visibility.Visible ? _said.Text : "";

    public void Show(IReadOnlyList<Computer> mine, IReadOnlyList<string> found)
    {
        _rows.Children.Clear();
        foreach (var c in mine) _rows.Children.Add(Row(c.Name, $"{c.Cores} cores", "Remove", () => _ = Do($"Removing {c.Name}…", () => Removing(c.Host))));
        foreach (var h in found.Take(MostFound)) _rows.Children.Add(Row(h, "from your SSH settings", "Add", () => _ = Add(h)));
    }

    void AddTyped()
    {
        if (Box.Text.Trim() is { Length: > 0 } host) _ = Add(host);
    }

    internal Task Add(string host) => Do($"Connecting to {host}…", async () =>
    {
        var wrong = await Adding(host);
        if (wrong == null) Box.Clear();
        return wrong;
    });

    async Task Do(string doing, Func<Task<string?>> what)
    {
        if (_busy) return;
        _busy = true;
        _rows.IsEnabled = _add.IsEnabled = false;
        Say(doing);
        try { Say(await what()); }
        finally { _rows.IsEnabled = _add.IsEnabled = true; _busy = false; }
    }

    void Say(string? text)
    {
        _said.Text = text ?? "";
        _said.Visibility = text is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    }

    static Grid Row(string name, string note, string button, Action click)
    {
        var look = Look.Current;
        var row = new Grid { Height = RowHeight };
        var n = Text(name, look.Text, 9);
        n.TextTrimming = TextTrimming.CharacterEllipsis;
        var pill = new Pill(button, height: 26) { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(pill, $"{button} {name}");
        pill.Click += click;
        n.Margin = new Thickness(2, 0, 0, 0);
        n.MaxWidth = 170;
        n.HorizontalAlignment = HorizontalAlignment.Left;
        var about = Text(note, look.Muted, 8);
        about.HorizontalAlignment = HorizontalAlignment.Right;
        about.Margin = new Thickness(0, 0, pill.Width + 12, 0);
        n.VerticalAlignment = about.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(n);
        row.Children.Add(about);
        row.Children.Add(pill);
        return row;
    }

    static TextBlock Text(string text, System.Windows.Media.Brush brush, double pt) => new() { Text = text, FontFamily = Ink.TextFamily, FontSize = Ink.Pt(pt), Foreground = brush };
}
