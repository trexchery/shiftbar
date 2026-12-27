using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// The fallback order as a list of the four CLIs: a switch to include each one, arrows to move it. Reads and writes the
/// saved text form (`DockSettings.ProviderOrder`, parsed by `ProviderSwitch.Order`): the included CLIs, in list order.
/// At least one CLI stays included, since an empty order would read back as the default (all four). A moved row glides.
internal sealed class ProviderOrderList : Canvas
{
    /// Every CLI the order can name, in the default order.
    public static readonly string[] Clis = [ProviderSwitch.Claude, .. ProviderCli.All];

    sealed record Item(string Id, Grid Row, Toggle Include, TextBlock Name, Pill Up, Pill Down, TranslateTransform Shift);

    const double RowHeight = 30;
    readonly List<Item> _items = [];
    bool _loading;

    public event EventHandler? Changed;

    public ProviderOrderList()
    {
        foreach (var id in Clis) _items.Add(NewItem(id));
        Height = RowHeight * _items.Count;
        SizeChanged += (_, _) => { foreach (var i in _items) i.Row.Width = ActualWidth; };
        Arrange(glide: false);
    }

    /// The CLIs in list order, each with whether it is included.
    public IReadOnlyList<(string Id, bool Included)> Items => [.. _items.Select(i => (i.Id, i.Include.Checked))];

    /// The saved form: included CLIs in list order, comma-separated. Setting it puts the included CLIs first, in the
    /// saved order, then the left-out ones in the default order; unreadable text reads as the default order.
    public string Value
    {
        get => ProviderSwitch.Text(_items.Where(i => i.Include.Checked).Select(i => i.Id));
        set
        {
            var order = ProviderSwitch.Order(value);
            _loading = true;
            try
            {
                var sorted = _items.OrderBy(i => order.IndexOf(i.Id) is var at and >= 0 ? at : order.Count + Array.IndexOf(Clis, i.Id)).ToList();
                _items.Clear();
                _items.AddRange(sorted);
                foreach (var i in _items) i.Include.Checked = order.Contains(i.Id);
            }
            finally { _loading = false; }
            Arrange(glide: false);
        }
    }

    /// Moves a CLI one place up (-1) or down (+1). False: it is already at that end.
    public bool Move(string id, int delta)
    {
        var at = _items.FindIndex(i => i.Id == id);
        var to = at + Math.Sign(delta);
        if (at < 0 || delta == 0 || to < 0 || to >= _items.Count) return false;
        (_items[at], _items[to]) = (_items[to], _items[at]);
        Arrange(glide: true);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// Includes or leaves out a CLI. False: it is the last one included, which stays.
    public bool SetIncluded(string id, bool included)
    {
        var item = _items.Single(i => i.Id == id);
        if (!included && item.Include.Checked && _items.Count(i => i.Include.Checked) == 1) return false;
        item.Include.Checked = included;
        return true;
    }

    Item NewItem(string id)
    {
        var look = Look.Current;
        var row = new Grid { Height = RowHeight, Background = Brushes.Transparent };
        var include = new Toggle { Checked = true, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        AutomationName(include, $"Include {ProviderCli.Title(id)}");
        var name = new TextBlock
        {
            Text = ProviderCli.Title(id), FontFamily = Ink.TextFamily, FontSize = Ink.Pt(9), Foreground = look.Text,
            Margin = new Thickness(52, 0, 0, 2), VerticalAlignment = VerticalAlignment.Center, // a pixel above the toggle's centre, as before
        };
        var up = new Pill("", PillStyle.Icon, Ui.Up) { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 30, 0) };
        var down = new Pill("", PillStyle.Icon, Ui.Down) { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        AutomationName(up, $"Move {ProviderCli.Title(id)} up");
        AutomationName(down, $"Move {ProviderCli.Title(id)} down");
        up.Click += () => Move(id, -1);
        down.Click += () => Move(id, +1);
        include.CheckedChanged += (_, _) =>
        {
            // The last included CLI cannot be switched off: an empty order would mean all four again.
            if (!_loading && !include.Checked && _items.All(i => !i.Include.Checked)) { include.Checked = true; return; }
            Arrange(glide: false);
            if (!_loading) Changed?.Invoke(this, EventArgs.Empty);
        };
        row.Children.Add(include);
        row.Children.Add(name);
        row.Children.Add(up);
        row.Children.Add(down);
        var shift = new TranslateTransform();
        row.RenderTransform = shift;
        Children.Add(row);
        return new(id, row, include, name, up, down, shift);
    }

    static void AutomationName(DependencyObject o, string name) => System.Windows.Automation.AutomationProperties.SetName(o, name);

    /// Rows in list order, numbered among the included ones; a left-out CLI is greyed and has no number.
    void Arrange(bool glide)
    {
        var look = Look.Current;
        var n = 0;
        var now = Motion.Now;
        for (var k = 0; k < _items.Count; k++)
        {
            var i = _items[k];
            var top = k * RowHeight;
            var was = GetTop(i.Row);
            SetTop(i.Row, top);
            if (glide && IsVisible && Motion.Enabled && !double.IsNaN(was) && Math.Abs(was - top) > 0.5)
            {
                var from = was - top + i.Shift.Y;
                var t = new Tween(from);
                t.Set(0, Motion.Fast, Motion.Enter, now);
                var shift = i.Shift;
                shift.Y = from;
                Frames.Run(shift, at => { shift.Y = t.Value(at); return !t.Done(at); });
            }
            i.Name.Text = i.Include.Checked ? $"{++n}. {ProviderCli.Title(i.Id)}" : $"{ProviderCli.Title(i.Id)} (left out)";
            i.Name.Foreground = i.Include.Checked ? look.Text : look.Muted;
            i.Up.Visibility = k > 0 ? Visibility.Visible : Visibility.Hidden;
            i.Down.Visibility = k < _items.Count - 1 ? Visibility.Visible : Visibility.Hidden;
        }
    }
}

/// Dock preferences plus the engine's autoswitch.* keys (written via `cswap config set`), shown inside the flyout
/// in place of the account list, in six sections: Switching, Agents, Accounts &amp; sessions, Notifications, Browser, Startup.
/// The search box keeps only the rows whose name, hint or section match every word.
internal sealed class SettingsPanel : DockPanel
{
    public readonly NumberBox SwitchBuffer = new() { Minimum = 0, Maximum = 300 };
    public readonly TextBox TerminalFolder = Inputs.Text("your user folder");
    public readonly Toggle Startup = new(), AutoSwitch = new(), AutoProject = new(), QuotaNotify = new(), AutoPrime = new(), ReconnectRc = new(), ShowAgents = new(), TabTags = new(), TakeTurns = new();
    public readonly Toggle BrowserFollows = new(), CloseOldWindows = new(), CodexLive = new();
    public readonly ComboBox Browser = Inputs.Combo(); // installed browsers only
    public readonly ProviderOrderList ProviderOrder = new();
    public readonly ComputerList Computers = new();
    public readonly TextBox Search = Inputs.Text("Search settings");

    public event Action? SaveClicked, CancelClicked;

    /// Each setting's name, as the panel, the tray menu and the README call it (macOS uses the same words where it has the setting).
    public static class Names
    {
        public const string AutoSwitch = "Auto-switch near a limit", ProviderOrder = "CLIs and fallback order",
            SwitchDelay = "Random delay before a switch", CodexLive = "Move open Codex sessions too",
            AutoPrime = "Start 5-hour windows early (Auto-Prime)", ReconnectRc = "Reconnect Remote Control after a switch",
            ShowAgents = "Show what every agent is running", TabTags = "Put each window's short name on its tab", TakeTurns = "Let my agents take turns", Computers = "Other computers",
            AutoProject = "Use a folder's assigned account", TerminalFolder = "Terminal start folder",
            QuotaNotify = "Usage limit alerts",
            BrowserFollows = "Open each account's browser profile", Browser = "Browser to use", CloseOldWindows = "Close the old account's windows",
            Startup = "Start with Windows";
    }

    public const double BaseWidth = Flyout.ListWidth - 2; // one width, whatever is shown
    const double Pad = 22, RowWidth = BaseWidth - 19; // as before: the rows leave a scrollbar's room
    readonly Look _look = Look.Current;
    readonly StackPanel _rows = new();
    readonly Scroller _scroll;
    readonly TextBlock _none;
    readonly List<(FrameworkElement Row, string Name, string Text, TextBlock Section)> _all = [];
    TextBlock? _section;

    /// The theme it was built in: a warm panel from the other theme is rebuilt, not shown.
    internal readonly bool BuiltDark = Palette.Current.IsDark;

    /// Back to the top and unfiltered, for a panel shown again.
    internal void Reset()
    {
        if (Search.Text.Length > 0) Search.Clear();
        _scroll.ResetScroll();
    }

    public SettingsPanel()
    {
        LastChildFill = true;
        Search.Width = BaseWidth - 2 * Pad;
        Search.HorizontalAlignment = HorizontalAlignment.Left;
        var top = new Border { Padding = new Thickness(Pad, 10, 0, 8), Child = Search };
        SetDock(top, Dock.Top);

        _none = new TextBlock { Text = "No setting matches.", Visibility = Visibility.Collapsed, Margin = new Thickness(Pad, 8, 0, 0) };
        Style(_none, 9, _look.Muted);

        // Names and hints say what each setting does; the code behind each one is cited where it is read.
        Section("Switching");
        Row(Names.AutoSwitch, "When the account in use nears a usage limit, move that CLI to another of its accounts with room, " +
            "and carry on work a limit stopped. An account you pick yourself stays until it runs out.", AutoSwitch, 34);
        Row(Names.ProviderOrder, "Codex, Grok and Antigravity are switched automatically only when included (Claude always is). " +
            "When every account of an included CLI is out, its stopped work can continue in the next included CLI below it with room, then from the top.",
            ProviderOrder, 0, below: true);
        Row(Names.SwitchDelay, "Before an automatic Claude switch while the account still works, wait a random time up to this many seconds. " +
            "0 switches at once; an account already at its limit never waits.", SwitchBuffer, 72, "s");
        Row(Names.CodexLive, "Open Codex sessions take a switch at their next turn instead of keeping their account. Shiftbar adds a provider " +
            "to ~/.codex/config.toml (taken out again when off); Codex extras tied to its own login may be missing.", CodexLive, 34);

        Section("Agents");
        Row(Names.ShowAgents, "Lists every open Claude Code, Codex, Antigravity and Grok window with the commands it runs. " +
            "Read from this computer's own process list; nothing leaves it.", ShowAgents, 34);
        Row(Names.TabTags, "Two characters, such as c0, stand first in the tab's title and beside the window's name here, so you find one by the other. " +
            "Codex names its tab itself, so its windows have theirs only here.", TabTags, 34);
        Row(Names.TakeTurns, "Tests and builds wait for each other and share the processor, so several agents never choke this computer. " +
            "Adds a short part to each CLI's own instructions file; switching off takes it out again.", TakeTurns, 34);
        Row(Names.Computers, "When this one is busy, the tests taking turns can run on another one, Mac or PC, and their results come back. " +
            "Files Git ignores never leave this computer, and a project with a file that looks private stays here whole.", Computers, 0, below: true);

        Section("Accounts & sessions");
        Row(Names.AutoPrime, "When a Claude account has no 5-hour window running, start one with a tiny request so it also resets sooner. " +
            "Skips excluded and API-key accounts, ones with paid extra usage, and ones near a weekly limit.", AutoPrime, 34);
        Row(Names.ReconnectRc, "After the login changes, type /remote-control into Claude Code windows that lost their Remote Control link. " +
            "Claude Haiku then names their tabs from your last few prompts in each.",
            ReconnectRc, 34);
        Row(Names.AutoProject, "A terminal Shiftbar opens in a folder you assigned to an account (More, Assign project folder) runs as that account.",
            AutoProject, 34);
        Row(Names.TerminalFolder, "Where the folder picker starts when Shiftbar opens a terminal. Empty: your user folder.", TerminalFolderPicker(), 170);

        Section("Notifications");
        Row(Names.QuotaNotify, $"Notify when an account of any CLI passes {Palette.WarnPct:0}% of a limit, reaches the limit, or resets after reaching it.",
            QuotaNotify, 34);

        Section("Browser");
        Row(Names.BrowserFollows, "After a switch, open the new Claude account's browser profile, so Claude in Chrome uses the same account. " +
            "Name each profile after its Claude email, or pick one under Browser profile in the account's More menu.", BrowserFollows, 34);
        Browser.DisplayMemberPath = nameof(BrowserKind.Name);
        Row(Names.Browser, "Installed Chrome, Chrome Canary, Edge or Brave.", Browser, 150);
        Row(Names.CloseOldWindows, "Once every Claude session that started before the switch has ended. The current account's windows stay open.",
            CloseOldWindows, 34);

        Section("Startup");
        Row(Names.Startup, "Open Shiftbar in the tray when you sign in to Windows.", Startup, 34);

        var about = new TextBlock
        {
            Text = "Shiftbar is an independent open-source project, not affiliated with or endorsed by Anthropic, OpenAI, xAI or Google. MIT license.",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = BaseWidth - 2 * Pad,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(Pad, 8, 0, 12),
        };
        Style(about, 7.5, _look.Muted);
        _rows.Children.Add(_none);
        _rows.Children.Add(about);
        _scroll = new Scroller(_rows) { Gutter = true };

        Search.TextChanged += (_, _) => Filter(Search.Text);

        var cancel = new Pill("Cancel");
        var save = new Pill("Save", PillStyle.Primary);
        save.Width = cancel.Width = Math.Max(Math.Max(cancel.Width, save.Width), 88);
        save.Click += () => SaveClicked?.Invoke();
        cancel.Click += () => CancelClicked?.Invoke();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, Pad, 10) };
        cancel.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        var bottom = new Grid();
        bottom.Children.Add(new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(20, 0, 20, 0), Background = _look.Border });
        bottom.Children.Add(buttons);
        SetDock(bottom, Dock.Bottom);

        Children.Add(top);
        Children.Add(bottom);
        Children.Add(_scroll);
    }

    static void Style(TextBlock t, double pt, Brush brush, bool semibold = false)
    {
        t.FontFamily = Ink.TextFamily;
        t.FontSize = Ink.Pt(pt);
        t.Foreground = brush;
        if (semibold) t.FontWeight = Ink.Strong;
    }

    /// Focus to the search box once the panel is shown.
    internal void FocusSearch() => Dispatcher.BeginInvoke(() => { if (IsVisible) { Search.Focus(); Keyboard.Focus(Search); } }, System.Windows.Threading.DispatcherPriority.Input);

    /// Escape in a search that has text clears it (true); otherwise Escape is the flyout's (leave settings).
    internal bool EscapeHandled()
    {
        if (!Search.IsKeyboardFocusWithin || Search.Text.Length == 0) return false;
        Search.Clear();
        return true;
    }

    internal void Filter(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _scroll.ResetScroll();
        foreach (var (row, _, text, _) in _all) row.Visibility = words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase)) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var section in _all.Select(r => r.Section).Distinct())
            section.Visibility = _all.Any(r => r.Section == section && r.Row.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        _none.Visibility = _all.Any(r => r.Row.Visibility == Visibility.Visible) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal IEnumerable<string> VisibleRows => _all.Where(r => r.Row.Visibility == Visibility.Visible).Select(r => r.Name);

    void Section(string title)
    {
        _section = new TextBlock
        {
            Text = title.ToUpperInvariant(),
            Margin = new Thickness(Pad + 2, _rows.Children.Count == 0 ? 9 : 12, 0, 12),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        Style(_section, 7.5, _look.Muted, semibold: true);
        _rows.Children.Add(_section);
    }

    /// A setting: its name and hint on the left, the control on the right; `below` puts a wide control under the text.
    void Row(string label, string? hint, FrameworkElement input, double inputWidth, string? suffix = null, bool below = false)
    {
        var row = new Canvas { Width = RowWidth, HorizontalAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent };
        var textWidth = below ? RowWidth - Pad - 36 : BaseWidth - 2 * Pad - inputWidth - 40; // wide text wraps where the WinForms label did
        var name = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = textWidth + 20 };
        Style(name, 9, _look.Text);
        Canvas.SetLeft(name, Pad + 2); // where the WinForms label's text began (its own 2 px inset)
        row.Children.Add(name);
        var hintHeight = 0.0;
        if (hint != null)
        {
            var h = new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Width = textWidth, LineHeight = 14, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
            Style(h, 8, _look.Muted);
            Canvas.SetLeft(h, Pad + 2);
            Canvas.SetTop(h, 20);
            row.Children.Add(h);
            h.Measure(new Size(textWidth, double.PositiveInfinity));
            hintHeight = 20 + h.DesiredSize.Height + 5; // the WinForms label's padding: blocks sit as far apart as they did
        }
        input.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var inputHeight = double.IsNaN(input.Height) ? input.DesiredSize.Height : input.Height;
        if (below)
        {
            var y = Math.Max(hintHeight, 20) + 8;
            input.Width = RowWidth - Pad - 10;
            Canvas.SetLeft(input, Pad);
            Canvas.SetTop(input, y);
            row.Children.Add(input);
            row.Height = y + inputHeight + 14;
            input.SizeChanged += (_, e) => row.Height = y + e.NewSize.Height + 14;
        }
        else
        {
            var right = RowWidth - 10 - (suffix != null ? 20 : 0);
            input.Width = inputWidth;
            Canvas.SetLeft(input, right - inputWidth);
            Canvas.SetTop(input, 0);
            row.Children.Add(input);
            if (suffix != null)
            {
                var s = new TextBlock { Text = suffix };
                Style(s, 9, _look.Muted);
                Canvas.SetLeft(s, right + 6);
                Canvas.SetTop(s, 3);
                row.Children.Add(s);
            }
            row.Height = Math.Max(Math.Max(hintHeight, 20), inputHeight) + 14;
        }
        _rows.Children.Add(row);
        _all.Add((row, label, $"{label} {hint} {_section!.Text}", _section));
    }

    /// The terminal folder box with its Browse button; an empty box means the user folder.
    FrameworkElement TerminalFolderPicker()
    {
        var browse = new Pill("…", height: Inputs.Height) { Width = 32, HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new Grid { Height = Inputs.Height };
        TerminalFolder.Margin = new Thickness(0, 0, 38, 0);
        browse.Click += () =>
        {
            using var d = new System.Windows.Forms.FolderBrowserDialog { Description = "Open terminal starts browsing in…", UseDescriptionForTitle = true };
            if (Directory.Exists(TerminalFolder.Text)) d.InitialDirectory = TerminalFolder.Text;
            var fly = System.Windows.Window.GetWindow(this) as Flyout;
            if (fly != null) fly.HoldOpen++; // the dialog takes focus: the flyout must not close under it
            try { if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK) TerminalFolder.Text = d.SelectedPath; }
            finally { if (fly != null) fly.HoldOpen--; }
        };
        panel.Children.Add(TerminalFolder);
        panel.Children.Add(browse);
        return panel;
    }
}
