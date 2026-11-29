namespace Shiftbar;

/// Dock preferences plus the engine's autoswitch.* keys (written via `cswap config set`), shown inside the flyout
/// in place of the account list. The search box keeps only the rows whose name, hint or section match every word.
public sealed class SettingsPanel : UserControl
{
    public readonly NumericUpDown SwitchBuffer = new() { Minimum = 0, Maximum = 300, Value = 0 };
    public readonly TextBox TerminalFolder = new() { PlaceholderText = "your user folder" };
    public readonly Toggle Startup = new("");
    public readonly Toggle AutoSwitch = new(""), AutoProject = new(""), QuotaNotify = new(""), AutoPrime = new(""), ReconnectRc = new("");
    public readonly Toggle BrowserFollows = new(""), CloseOldWindows = new(""), CodexLive = new("");
    public readonly ComboBox Browser = new() { DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(BrowserKind.Name) }; // installed browsers only
    public readonly TextBox ProviderOrder = new() { PlaceholderText = ProviderSwitch.DefaultOrder };
    public readonly TextBox Search = new() { PlaceholderText = "Search settings" };

    public event Action? SaveClicked, CancelClicked;

    readonly Palette _pal = Palette.Current;
    readonly FlowLayoutPanel _rows;
    readonly Label _none;
    readonly List<(Control Row, string Text, Label Section)> _all = [];
    Label? _section;
    public const int BaseWidth = 400;
    readonly int _w = Ui.S(BaseWidth), _pad = Ui.S(22);

    public SettingsPanel()
    {
        Font = Ui.Font(9f);

        Search.Location = new Point(_pad, Ui.S(10));
        Search.Width = _w - 2 * _pad;
        var top = new Panel { Dock = DockStyle.Top, Height = Search.PreferredHeight + Ui.S(18) };
        top.Controls.Add(Search);

        _rows = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        Buffer(_rows); // scrolling paints the list once, not each row in turn
        _none = new Label { Text = "No setting matches.", Tag = "muted", AutoSize = true, Visible = false, Margin = new Padding(_pad, Ui.S(8), 0, 0) };

        Section("Accounts");
        Row("Start with Windows", null, Startup, Ui.S(34));
        Row("Terminal folder", "Where Open terminal starts", TerminalFolderPicker(), Ui.S(200));
        Row("Use project accounts", "A folder's assigned account", AutoProject, Ui.S(34));
        Row("Quota notifications", "Near, at or past a limit", QuotaNotify, Ui.S(34));
        Row("Reconnect Remote Control", "In idle windows a login change dropped it in", ReconnectRc, Ui.S(34));

        Section("Upkeep");
        Row("Auto-switch near limit", "Earlier on a busy account; one you pick stays until it runs out", AutoSwitch, Ui.S(34));
        Row("Random switch delay", "0 = at once; a random wait up to this many seconds", SwitchBuffer, Ui.S(72), "s");
        Row("Fallback order", "CLIs covered, in order: when every account of one is out, its work can continue in the next with room", ProviderOrder, Ui.S(150));
        Row("Move open Codex sessions", "A switch reaches open Codex sessions at their next turn: Codex asks Shiftbar for the active login (adds a provider to ~/.codex/config.toml; some Codex extras tied to its own login may be missing)",
            CodexLive, Ui.S(34));
        Row("Auto-Prime", "Start 5-hour windows early", AutoPrime, Ui.S(34));

        Section("Browser");
        Row("Open each account's browser profile", "When Shiftbar switches accounts it opens the new account's profile; name each profile after its Claude email or pick one per account",
            BrowserFollows, Ui.S(34));
        Row("Browser", null, Browser, Ui.S(150));
        Row("Close the old account's windows", "Once every Claude session that started before the switch has ended", CloseOldWindows, Ui.S(34));

        var about = new Label
        {
            Text = "Shiftbar is an independent open-source project, not affiliated with or endorsed by Anthropic, OpenAI, xAI or Google. " +
                   "Built on claude-swap by Onur Cetinkol (MIT).",
            Tag = "muted",
            Font = Ui.Font(7.5f),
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
        save.Location = new Point(_w - _pad - save.Width, Ui.S(10));
        cancel.Location = new Point(save.Left - Ui.S(8) - cancel.Width, Ui.S(10));
        save.Click += (_, _) => SaveClicked?.Invoke();
        cancel.Click += (_, _) => CancelClicked?.Invoke();
        bottom.Paint += (_, e) => { using var pen = new Pen(_pal.Border); e.Graphics.DrawLine(pen, Ui.S(20), 0, bottom.Width - Ui.S(20), 0); };
        bottom.Controls.AddRange([cancel, save]);

        Controls.Add(_rows);
        Controls.Add(top);
        Controls.Add(bottom);
        Width = _w;
        Ui.ThemeDialog(this, _pal);
    }

    /// The height every row needs, unfiltered: the flyout grows to it (up to its screen cap).
    public int ContentHeight => Controls.OfType<Panel>().Sum(p => p.Height) + _rows.Controls.Cast<Control>().Where(c => c.Visible).Sum(c => c.Height + c.Margin.Vertical);

    internal void Filter(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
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
            Text = title.ToUpperInvariant(), Tag = "muted", Font = Ui.Font(7.5f, semibold: true), AutoSize = true,
            Margin = new Padding(_pad, _rows.Controls.Count == 0 ? Ui.S(4) : Ui.S(12), 0, Ui.S(8)),
        };
        _rows.Controls.Add(_section);
    }

    void Row(string label, string? hint, Control input, int inputWidth, string? suffix = null)
    {
        var row = new Panel { Width = _w - SystemInformation.VerticalScrollBarWidth - Ui.S(2), Margin = Padding.Empty }; // room for the scrollbar: no sideways scrolling
        Buffer(row);
        var textWidth = _w - 2 * _pad - inputWidth - Ui.S(40);
        row.Controls.Add(new Label { Text = label, AutoSize = true, MaximumSize = new Size(textWidth + Ui.S(20), 0), Location = new Point(_pad, 0) });
        var hintHeight = 0;
        if (hint != null)
        {
            var h = new Label { Text = hint, Tag = "muted", Font = Ui.Font(8f), AutoSize = true, MaximumSize = new Size(textWidth, 0), Location = new Point(_pad, Ui.S(19)) };
            row.Controls.Add(h);
            hintHeight = Ui.S(19) + h.PreferredHeight;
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
