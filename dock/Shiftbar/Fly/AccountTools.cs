namespace Shiftbar.Fly;

/// A profile an account can have in the browser. `Do`: what picks it.
internal sealed record BrowserChoice(string Name, string Note, string Do, bool On);

/// What can be done with an account, unfolded under it: whether auto-switch may use it, and a tile for each other thing. What asks
/// something first, or lists something, does so right there.
internal sealed class AccountTools
{
    public readonly Sheet Sheet = new();
    public event Action<Account, string>? Act;
    public Func<Account, IReadOnlyList<BrowserChoice>?>? Browsers;
    /// Whether it is its app's only account: then there is nothing to switch to, and nothing to say about it.
    public Func<Account, bool>? Alone;

    Account? _a;
    IReadOnlyList<ProjectMapping> _folders = [];
    IReadOnlyList<BrowserChoice> _browsers = [];
    /// What stands in the tiles' place, or unfolds under them: "folders", "browser", "rename", "signin", "remove"; "": nothing.
    string _mode = "";
    /// Asked for, and not done yet: the switch shows it at once.
    (bool On, DateTime Until)? _included;
    readonly bool _notes;

    /// `notes`: with what the row over it does not say.
    public AccountTools(bool notes = true)
    {
        _notes = notes;
        Sheet.Pressed += Press;
    }

    internal string Mode => _mode;
    /// A name is being typed: it is not to be taken away.
    public bool Busy => _mode == "rename";
    public Account? Of => _a;

    /// The tools of `a`; null: they fold away.
    public void Show(Account? a, IReadOnlyList<ProjectMapping>? folders = null, bool animate = true)
    {
        if (a == null || a.Number != _a?.Number || a.Provider != _a.Provider) (_mode, _included) = ("", null);
        if (_included is { } i && a != null && (i.On == !a.Disabled || DateTime.UtcNow > i.Until)) _included = null;
        _a = a;
        if (a == null) { Sheet.Show([], animate); return; }
        _folders = folders ?? [];
        _browsers = a.Provider == ProviderSwitch.Claude ? Browsers?.Invoke(a) ?? [] : [];
        if (_mode == "browser" && _browsers.Count == 0) _mode = "";
        Lay(animate);
    }

    void Lay(bool animate = true) =>
        Sheet.Show([.. Lines(_a!, _mode, _included?.On ?? !_a!.Disabled, Alone?.Invoke(_a!) == true && _included == null && !_a!.Disabled, _folders, _browsers, _notes ? Notes(_a!, DateTimeOffset.Now, plan: false) : "").Select(l => l with { Lifted = true })], animate, after: _notes ? AccountStrip.Under : 10);

    /// What was asked for could not be done.
    public void Refused() { if (_included == null) return; _included = null; if (_a != null) Lay(); }

    /// Esc: what is asked is given up; false: nothing is.
    public bool Leave()
    {
        if (_a == null || _mode.Length == 0) return false;
        _mode = "";
        Lay();
        return true;
    }

    internal static IReadOnlyList<Line> Lines(Account a, string mode, bool included, bool alone, IReadOnlyList<ProjectMapping> folders, IReadOnlyList<BrowserChoice> browsers, string notes)
    {
        List<Line> all = [];
        if (notes.Length > 0) all.Add(new("notes", LineKind.Note, notes));
        if (!alone) all.Add(new("include", LineKind.Bar, "Include in auto-switch", Do: "include") { On = included });
        switch (mode)
        {
            case "rename":
                all.Add(new("rename", LineKind.Field, a.Alias ?? "", "A name for it") { Icon = "\uE8AC", Choices = [new("name:", "Save")] });
                return all;
            case "signin":
                all.Add(new("signin", LineKind.Ask, $"Sign in again as {a.Email}?", a.Provider == "agy" ? "Use a private window. Then type /exit." : "Open its link in a private browser window.") { Choices = [new("signin", "Open"), new("back", "Cancel")] });
                return all;
            case "remove":
                // Where the Remove tile was, "Keep" stands: a second click there never removes.
                all.Add(new("remove", LineKind.Ask, $"Remove {a.Email}?", a.Active ? $"{ProviderCli.Title(a.Provider)} stays signed in." : "Its conversations stay.") { Loud = true, Tall = a.Provider == ProviderSwitch.Claude ? 2 * LineRow.TileTall + LineRow.Between : 0, Choices = [new("remove", "Remove"), new Choice("back", "Keep") { Wide = LineRow.TileWide - 9 }] });
                return all;
        }
        Choice Tile(string what, string name, string icon) => new("open:" + what, name, mode == what, icon);
        // Folders, names and browsers are for Claude's accounts alone.
        var claude = a.Provider == ProviderSwitch.Claude;
        // What one of them opens lies right under it: the tiles of the second row make way.
        var lists = mode is "folders" or "browser";
        IReadOnlyList<Choice> tiles = [new("terminal", "Terminal", Icon: "\uE756"), .. claude ? [Tile("folders", "Folders", "\uE8B7")] : Array.Empty<Choice>(),
            .. browsers.Count > 0 ? [Tile("browser", "Browser", "\uE774")] : Array.Empty<Choice>(), .. claude ? [Tile("rename", "Rename", "\uE8AC")] : Array.Empty<Choice>(),
            Tile("signin", "Sign in", "\uE8D7"), Tile("remove", "Remove", "\uE74D") with { Quiet = true }];
        all.Add(new("tiles", LineKind.Tiles) { Choices = lists ? [.. tiles.Take(LineRow.Across)] : tiles });
        if (mode == "folders")
        {
            all.AddRange(folders.Select(f => new Line("f" + f.Folder, LineKind.Row, f.Leaf, f.Folder, "project-open:" + f.Folder) { Icon = "\uE8B7", SideIcon = Ui.Close, Side = "project-remove:" + f.Folder }));
            all.Add(new("add", LineKind.Row, "Add a folder", Do: "map") { Icon = Ui.Add });
        }
        if (mode == "browser") all.AddRange(browsers.Select(b => new Line("b" + b.Do, LineKind.Row, b.Name, b.Note, b.Do) { Icon = b.On ? Ui.Check : "" }));
        return all;
    }

    /// What there is to know of it that its row has no room for: other limits, paid use, a login that runs out, its plan.
    internal static string Notes(Account a, DateTimeOffset now, bool plan = true)
    {
        List<string> notes = [];
        if (a.StatusNote is { } s) notes.Add(s);
        if (a.Usage == null && a.LastGoodUsage != null) notes.Add("last known usage");
        if (a.LoginExpiresAt is { } e && e - now < TimeSpan.FromDays(5)) notes.Add($"login expires {Format.When(e, now)}");
        if (a.Provider == ProviderSwitch.Claude)
            notes.AddRange((a.ShownUsage?.Scoped ?? []).Where(w => w.Pct >= 0.5 && AccountFacts.Hidden(a)?.StartsWith(Short(w.Name)) != true).Select(w => $"{Short(w.Name)} {w.Pct:0}%{Until(w.ResetsAt, now)}"));
        if (a.ShownUsage?.Spend is { } p) notes.Add($"extra usage {p.Used:0.00} of {p.Limit:0.00} {p.Currency}");
        // Only of the account in use: how fast the others went says nothing of one that rests.
        if (a.Active && Summary.Pace(a, now) is { Warn: true } pace) notes.Add(pace.Text.Replace("weekly runs out", "week used up"));
        if (plan && a.PlanLabel is { } label) notes.Add(label); // the row itself says it while it is unfolded
        var all = string.Join(" · ", notes);
        return all.Length > 0 ? char.ToUpper(all[0]) + all[1..] : "";
    }

    static string Short(string? name) => (name ?? "Limit").Replace(" models", "").Replace(" weekly", "");
    /// " resets 14:05", " resets Mon 14:50"; "" once it has come, or is not known.
    internal static string Until(DateTimeOffset? t, DateTimeOffset now) =>
        t is { } at && at > now ? " resets " + at.ToLocalTime().ToString(at.ToLocalTime().Date == now.ToLocalTime().Date ? "HH:mm" : "ddd HH:mm") : "";

    void Press(string what)
    {
        if (_a is not { } a) return;
        var (verb, on) = what.IndexOf(':') is > 0 and var at ? (what[..at], what[(at + 1)..]) : (what, "");
        switch (verb)
        {
            case "include":
                var to = !(_included?.On ?? !a.Disabled);
                _included = (to, DateTime.UtcNow.AddSeconds(8));
                Lay();
                Act?.Invoke(a, to ? "enable" : "disable");
                return;
            case "open":
                _mode = _mode == on ? "" : on;
                Lay();
                if (_mode == "rename") Sheet.Type("rename");
                return;
            case "back": Leave(); return;
            case "name": Leave(); if (on != (a.Alias ?? "")) Act?.Invoke(a, "alias:" + on); return;
            case "signin": Leave(); Act?.Invoke(a, "reenroll"); return;
            case "remove": Leave(); Act?.Invoke(a, "remove"); return;
            case "terminal": Act?.Invoke(a, "terminal-folder"); return;
            default: Act?.Invoke(a, what); return;
        }
    }
}
