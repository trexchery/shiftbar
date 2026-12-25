namespace Shiftbar;

/// Dock preferences plus the engine's autoswitch.* keys (written via `cswap config set`), shown inside the flyout
/// in place of the account list, in five sections: Switching, Accounts &amp; sessions, Notifications, Browser, Startup.
/// The search box keeps only the rows whose name, hint or section match every word.
public sealed class SettingsPanel : UserControl
{
    public readonly NumericUpDown SwitchBuffer = new() { Minimum = 0, Maximum = 300, Value = 0 };
    public readonly TextBox TerminalFolder = new() { PlaceholderText = "your user folder" };
    public readonly Toggle Startup = new("");
    public readonly Toggle AutoSwitch = new(""), AutoProject = new(""), QuotaNotify = new(""), AutoPrime = new(""), ReconnectRc = new("");
    public readonly Toggle BrowserFollows = new(""), CloseOldWindows = new(""), CodexLive = new("");
    public readonly ComboBox Browser = new() { DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(BrowserKind.Name) }; // installed browsers only
    public readonly ProviderOrderList ProviderOrder = new();
    public readonly TextBox Search = new() { PlaceholderText = "Search settings" };

    public event Action? SaveClicked, CancelClicked;

    /// Each setting's name, as the panel, the tray menu and the README call it (macOS uses the same words where it has the setting).
    public static class Names
    {
        public const string AutoSwitch = "Auto-switch near a limit", ProviderOrder = "CLIs and fallback order",
            SwitchDelay = "Random delay before a switch", CodexLive = "Move open Codex sessions too",
            AutoPrime = "Start 5-hour windows early (Auto-Prime)", ReconnectRc = "Reconnect Remote Control after a switch",
            AutoProject = "Use a folder's assigned account", TerminalFolder = "Terminal start folder",
            QuotaNotify = "Usage limit alerts",
            BrowserFollows = "Open each account's browser profile", Browser = "Browser to use", CloseOldWindows = "Close the old account's windows",
            Startup = "Start with Windows";
    }

    readonly Palette _pal = Palette.Current;
    readonly SmoothFlowPanel _rows;
    readonly Label _none;
    readonly List<(Control Row, string Text, Label Section)> _all = [];
    Label? _section;
    public const int BaseWidth = 400;
    readonly int _w = Ui.S(BaseWidth), _pad = Ui.S(22);

    /// The theme it was built in: a warm panel from the other theme is rebuilt, not shown.
    internal readonly bool BuiltDark = Palette.Current.IsDark;

    /// Back to the top and unfiltered, for a panel shown again.
    internal void Reset()
    {
        if (Search.Text.Length > 0) Search.Clear();
        _rows.ResetScroll(); // also stops a smooth scroll still running
    }

    public SettingsPanel()
    {
        Font = Ui.CachedFont(9f);
        SuspendLayout();

        Search.Location = new Point(_pad, Ui.S(10));
        Search.Width = _w - 2 * _pad;
        var top = new Panel { Dock = DockStyle.Top, Height = Search.PreferredHeight + Ui.S(18) };
        top.Controls.Add(Search);

        _rows = new SmoothFlowPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        _rows.SuspendLayout();
        _none = new Label { Text = "No setting matches.", Tag = "muted", AutoSize = true, Visible = false, Margin = new Padding(_pad, Ui.S(8), 0, 0) };

        // Names and hints say what each setting does; the code behind each one is cited where it is read.
        Section("Switching");
        Row(Names.AutoSwitch, "When the account in use nears a usage limit, move that CLI to another of its accounts with room, " +
            "and carry on work a limit stopped. An account you pick yourself stays until it runs out.", AutoSwitch, Ui.S(34));
        Row(Names.ProviderOrder, "Codex, Grok and Antigravity are switched automatically only when included (Claude always is). " +
            "When every account of an included CLI is out, its stopped work can continue in the next included CLI below it with room, then from the top.",
            ProviderOrder, 0, below: true);
        Row(Names.SwitchDelay, "Before an automatic Claude switch while the account still works, wait a random time up to this many seconds. " +
            "0 switches at once; an account already at its limit never waits.", SwitchBuffer, Ui.S(72), "s");
        Row(Names.CodexLive, "Open Codex sessions take a switch at their next turn instead of keeping their account. Shiftbar adds a provider " +
            "to ~/.codex/config.toml (taken out again when off); Codex extras tied to its own login may be missing.", CodexLive, Ui.S(34));

        Section("Accounts & sessions");
        Row(Names.AutoPrime, "When a Claude account has no 5-hour window running, start one with a tiny request so it also resets sooner. " +
            "Skips excluded and API-key accounts, ones with paid extra usage, and ones near a weekly limit.", AutoPrime, Ui.S(34));
        Row(Names.ReconnectRc, "After the login changes, type /remote-control into Claude Code windows that lost their Remote Control link.",
            ReconnectRc, Ui.S(34));
        Row(Names.AutoProject, "A terminal Shiftbar opens in a folder you assigned to an account (More, Assign project folder) runs as that account.",
            AutoProject, Ui.S(34));
        Row(Names.TerminalFolder, "Where the folder picker starts when Shiftbar opens a terminal. Empty: your user folder.", TerminalFolderPicker(), Ui.S(170));

        Section("Notifications");
        Row(Names.QuotaNotify, $"Notify when an account of any CLI passes {Palette.WarnPct:0}% of a limit, reaches the limit, or resets after reaching it.",
            QuotaNotify, Ui.S(34));

        Section("Browser");
        Row(Names.BrowserFollows, "After a switch, open the new Claude account's browser profile, so Claude in Chrome uses the same account. " +
            "Name each profile after its Claude email, or pick one under Browser profile in the account's More menu.", BrowserFollows, Ui.S(34));
        Row(Names.Browser, "Installed Chrome, Chrome Canary, Edge or Brave.", Browser, Ui.S(150));
        Row(Names.CloseOldWindows, "Once every Claude session that started before the switch has ended. The current account's windows stay open.",
            CloseOldWindows, Ui.S(34));

        Section("Startup");
        Row(Names.Startup, "Open Shiftbar in the tray when you sign in to Windows.", Startup, Ui.S(34));

        var about = new Label
        {
            Text = "Shiftbar is an independent open-source project, not affiliated with or endorsed by Anthropic, OpenAI, xAI or Google. MIT license.",
            Tag = "muted",
            Font = Ui.CachedFont(7.5f),
            MaximumSize = new Size(_w - 2 * _pad, 0),
            AutoSize = true,
            Margin = new Padding(_pad, Ui.S(8), 0, Ui.S(12)),
        };
        _rows.Controls.AddRange([_none, about]);

        // Inline completion (no dropdown: a separate window would take focus from the flyout and close it).
        Search.AutoCompleteMode = AutoCompleteMode.Append;
        Search.AutoCompleteSource = AutoCompleteSource.CustomSource;
        Search.AutoCompleteCustomSource.AddRange(_all.Select(r => r.Row.Controls[0].Text).ToArray());
        Search.TextChanged += (_, _) => Filter(Search.Text);
        Search.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape && Search.Text.Length > 0) { Search.Clear(); e.SuppressKeyPress = e.Handled = true; } };

        var cancel = new Pill("Cancel");
        var save = new Pill("Save", PillStyle.Primary) { Width = Math.Max(cancel.Width, Ui.S(88)) };
        cancel.Width = save.Width;
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = save.Height + Ui.S(20) };
        FooterHeight = bottom.Height;
        save.Location = new Point(_w - _pad - save.Width, Ui.S(10));
        cancel.Location = new Point(save.Left - Ui.S(8) - cancel.Width, Ui.S(10));
        save.Click += (_, _) => SaveClicked?.Invoke();
        cancel.Click += (_, _) => CancelClicked?.Invoke();
        bottom.Paint += (_, e) => e.Graphics.DrawLine(_pal.BorderPen, Ui.S(20), 0, bottom.Width - Ui.S(20), 0);
        bottom.Controls.AddRange([cancel, save]);

        Controls.Add(_rows);
        Controls.Add(top);
        Controls.Add(bottom);
        Width = _w;
        Ui.ThemeDialog(this, _pal);
        _rows.ResumeLayout(false);
        ResumeLayout(false);
    }

    /// The height every row needs, unfiltered: the flyout grows to it (up to its screen cap).
    /// The Cancel/Save bar's height: the flyout's settings handoff keeps it on the bottom edge.
    internal int FooterHeight { get; private set; }

    public int ContentHeight
    {
        get
        {
            int h = 0;
            for (int i = 0; i < Controls.Count; i++)
                if (Controls[i] is Panel p) h += p.Height; // the list's own height included, as before: settings open tall
            for (int i = 0; i < _rows.Controls.Count; i++)
                if (_rows.Controls[i] is { Visible: true } c) h += c.Height + c.Margin.Vertical;
            return h;
        }
    }

    internal void Filter(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _rows.ResetScroll();
        _rows.SuspendLayout();
        foreach (var (row, text, _) in _all) row.Visible = words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        foreach (var section in _all.Select(r => r.Section).Distinct()) section.Visible = _all.Any(r => r.Section == section && r.Row.Visible);
        _none.Visible = !_all.Any(r => r.Row.Visible);
        _rows.ResumeLayout();
    }

    internal IEnumerable<string> VisibleRows => _all.Where(r => r.Row.Visible).Select(r => r.Row.Controls[0].Text);

    void Section(string title)
    {
        _section = new Label
        {
            Text = title.ToUpperInvariant(), Tag = "muted", Font = Ui.CachedFont(7.5f, semibold: true), AutoSize = true, UseMnemonic = false, // "&" shown as is
            Margin = new Padding(_pad, _rows.Controls.Count == 0 ? Ui.S(4) : Ui.S(12), 0, Ui.S(8)),
        };
        _rows.Controls.Add(_section);
    }

    /// A setting: its name and hint on the left, the control on the right; `below` puts a wide control under the text.
    void Row(string label, string? hint, Control input, int inputWidth, string? suffix = null, bool below = false)
    {
        var row = new Panel { Width = _w - SystemInformation.VerticalScrollBarWidth - Ui.S(2), Margin = Padding.Empty }; // room for the scrollbar: no sideways scrolling
        Buffer(row);
        var textWidth = below ? row.Width - _pad - Ui.S(30) : _w - 2 * _pad - inputWidth - Ui.S(40);
        row.Controls.Add(new Label { Text = label, AutoSize = true, MaximumSize = new Size(textWidth + Ui.S(20), 0), Location = new Point(_pad, 0) });
        var hintHeight = 0;
        if (hint != null)
        {
            var h = new Label { Text = hint, Tag = "muted", Font = Ui.CachedFont(8f), AutoSize = true, MaximumSize = new Size(textWidth, 0), Location = new Point(_pad, Ui.S(19)) };
            row.Controls.Add(h);
            hintHeight = Ui.S(19) + h.PreferredHeight;
        }
        if (below)
        {
            input.Location = new Point(_pad, Math.Max(hintHeight, Ui.S(20)) + Ui.S(8));
            input.Width = row.Width - _pad - Ui.S(10);
            row.Controls.Add(input);
            row.Height = input.Bottom + Ui.S(14);
            _rows.Controls.Add(row);
            _all.Add((row, $"{label} {hint} {_section!.Text}", _section));
            return;
        }
        var right = row.Width - Ui.S(10) - (suffix != null ? Ui.S(20) : 0);
        input.Width = inputWidth;
        input.Location = new Point(right - inputWidth, 0);
        row.Controls.Add(input);
        if (suffix != null)
            row.Controls.Add(new Label { Text = suffix, Tag = "muted", AutoSize = true, Location = new Point(right + Ui.S(6), Ui.S(3)) });
        row.Height = Math.Max(Math.Max(hintHeight, Ui.S(20)), input.Height) + Ui.S(14);
        _rows.Controls.Add(row);
        _all.Add((row, $"{label} {hint} {_section!.Text}", _section));
    }

    /// The terminal folder box with its Browse button; an empty box means the user folder.
    Control TerminalFolderPicker()
    {
        var browse = new Pill("…") { Width = Ui.S(32) };
        var panel = new Panel { Height = Math.Max(TerminalFolder.PreferredHeight, browse.Height) };
        panel.Layout += (_, _) =>
        {
            browse.Location = new Point(panel.Width - browse.Width, 0);
            TerminalFolder.Width = panel.Width - browse.Width - Ui.S(6);
        };
        browse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { Description = "Open terminal starts browsing in…", UseDescriptionForTitle = true };
            if (Directory.Exists(TerminalFolder.Text)) d.InitialDirectory = TerminalFolder.Text;
            var dash = FindForm() as DashboardForm;
            if (dash != null) dash.HoldOpen++; // the dialog takes focus: the flyout must not close under it
            try { if (d.ShowDialog(FindForm()) == DialogResult.OK) TerminalFolder.Text = d.SelectedPath; }
            finally { if (dash != null) dash.HoldOpen--; }
        };
        panel.Controls.AddRange([TerminalFolder, browse]);
        return panel;
    }

    static void Buffer(Control c) =>
        typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(c, true);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Ui.ThemeWindow(_rows, _pal);
    }
}
