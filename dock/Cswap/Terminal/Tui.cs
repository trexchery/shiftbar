// tui/: the account dashboard (`cswap tui`, `cswap watch`): one list of account cards, polled every 3 s, drawn
// on the console itself. `watch` starts read-only until `s` arms the keys. tui/cards.py and the two helpers it
// takes from menubar.py (SENTINEL_NOTES, usage_windows) are here too.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap;

internal static class Tui
{
    /// <summary>tui.run(switcher, start): start "dashboard" or "watch"; returns the exit code.</summary>
    public static int Run(ClaudeAccountSwitcher switcher, string start = "dashboard") =>
        RunOn(new TuiSwitcherOf(switcher), start);

    internal static int RunOn(ITuiSwitcher switcher, string start)
    {
        var terminal = Sys.World.Local<TuiHost>().Open();
        if (terminal is null)
        {
            Sys.PrintErr("Error: the dashboard needs a terminal (try 'cswap list').");
            return 1;
        }
        using (terminal)
        {
            var dashboard = new Dashboard(switcher, start);
            try { dashboard.Loop(terminal); }
            finally { dashboard.Finish(); }
        }
        return 0;
    }
}

// ---- what the dashboard uses of the switcher --------------------------------------------------------

internal interface ITuiSwitcher
{
    string BackupDir { get; }
    bool ForceUsageRefresh { get; set; }
    AccountsSnapshot AccountsSnapshot();
    /// <summary>switch_recorded(sw, sw.switch_to(number, json_output=True), manual=True)</summary>
    JsonObject? SwitchTo(string number);
    JsonObject? SwitchBest();
    void SetAccountDisabled(string number, bool disabled);
    void RemoveAccount(string number);
    void AddAccount();
    void AddAccountFromToken(string token, string? email, long? slot);
}

internal sealed class TuiSwitcherOf(ClaudeAccountSwitcher inner) : ITuiSwitcher
{
    public string BackupDir => inner.BackupDir;
    public bool ForceUsageRefresh { get => inner.ForceUsageRefresh; set => inner.ForceUsageRefresh = value; }
    public AccountsSnapshot AccountsSnapshot() => inner.AccountsSnapshot();
    public JsonObject? SwitchTo(string number) =>
        AutoSwitch.SwitchRecorded(inner, () => inner.SwitchTo(number, jsonOutput: true), manual: true);
    public JsonObject? SwitchBest() =>
        AutoSwitch.SwitchRecorded(inner, () => inner.Switch(strategy: "best", jsonOutput: true), manual: true);
    public void SetAccountDisabled(string number, bool disabled) => inner.SetAccountDisabled(number, disabled);
    public void RemoveAccount(string number) => inner.RemoveAccount(number, assumeYes: true);
    public void AddAccount() => inner.AddAccount(assumeYes: true);
    public void AddAccountFromToken(string token, string? email, long? slot) =>
        inner.AddAccountFromToken(token, email: email, slot: slot, assumeYes: true);
}

// ---- cards -------------------------------------------------------------------------------------------

/// <summary>A run of text with its colour ("#rrggbb"; null: the theme's foreground).</summary>
internal sealed record Span(string Text, string? Color = null, bool Bold = false);

/// <summary>Lines of coloured text.</summary>
internal sealed class CardText
{
    public List<List<Span>> Lines { get; } = [[]];
    public CardText Add(string text, string? color = null, bool bold = false)
    {
        if (text.Length > 0) Lines[^1].Add(new Span(text, color, bold));
        return this;
    }
    public CardText NewLine()
    {
        Lines.Add([]);
        return this;
    }
    public string Plain => string.Join("\n", Lines.Select(line => string.Concat(line.Select(s => s.Text))));
}

internal sealed record Palette(string Accent, string Fg, string Muted, string Background, string Surface, string Panel,
    string Ok, string Warn, string Crit, string Track)
{
    public string Of(string severity) => severity switch { "crit" => Crit, "warn" => Warn, _ => Ok };
}

internal static class Cards
{
    public const string Filled = "━", Half = "╸", Empty = "─", Tick = "┃";
    public const int BarWidth = 24;
    public const double StaleS = 600;
    private const double WeekS = 7 * 86400;

    public static readonly Palette Dark = new("#d7875f", "#e8e4de", "#8a8a8a", "#141414", "#1e1e1e", "#262626",
        "#87af87", "#d7af5f", "#d75f5f", "#3a3a3a");
    public static readonly Palette Light = new("#954c2a", "#2b2723", "#635d55", "#faf7f2", "#efeae1", "#e2dbcf",
        "#3d6b3d", "#795911", "#ad3128", "#cec7ba");

    // menubar.py
    public static readonly Dictionary<string, string> SentinelNotes = new()
    {
        ["no credentials"] = "no credentials",
        ["token expired"] = "token expired - log in again",
        ["api key"] = "API key (no usage readout)",
        ["keychain unavailable"] = "Keychain unavailable",
        ["re-login needed"] = "re-login needed",
        ["foreign credential"] = "credential belongs to another account",
    };

    public static double? PctOf(JsonNode? window) => window.Get("pct") is { } value && value.Bool() is null ? value.Num() : null;

    /// <summary>A weekly window whose reset has passed shows 0% with the reset advanced to the next future boundary.</summary>
    public static JsonNode? RollForward(JsonNode? window, double now)
    {
        if (window is not JsonObject w || PollPolicy.ParseResetTs(w.Get("resets_at")) is not { } reset || reset > now) return window;
        reset += (Math.Floor((now - reset) / WeekS) + 1) * WeekS;
        var rolled = (JsonObject)w.DeepClone();
        rolled["pct"] = 0;
        rolled["resets_at"] = PyCompat.UtcFromUnix(reset).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return rolled;
    }

    /// <summary>(label, window, ahead) for 5h, 7d and each scoped weekly window, weekly ones rolled forward.</summary>
    public static List<(string Label, JsonNode Window, bool Ahead)> UsageWindows(JsonObject usage, double? fetchedAt, double now)
    {
        var result = new List<(string, JsonNode, bool)>();
        if (PctOf(usage.Get("five_hour")) is not null) result.Add(("5h", usage["five_hour"]!, false));
        void Weekly(string label, JsonNode? window)
        {
            var week = RollForward(window, now)!;
            result.Add((label, week, Pace.ComputePace(week, fetchedAt) is { Ahead: true }));
        }
        if (PctOf(usage.Get("seven_day")) is not null) Weekly("7d", usage["seven_day"]);
        if (usage.Get("scoped") is JsonArray scoped)
            foreach (var item in scoped)
                if (PctOf(item) is not null)
                    Weekly(item.Get("name") is { } name && name.Truthy() ? name.Str() ?? PyCompat.Repr(name) : "limit", item);
        return result;
    }

    public static string Severity(double pct) => pct >= 90 ? "crit" : pct >= 70 ? "warn" : "ok";

    /// <summary>Filled/half/empty cells in the severity colour; the auto-switch threshold is a tick on the track.</summary>
    public static List<Span> Bar(double pct, double? threshold, Palette colors)
    {
        var halves = (int)Math.Max(0, Math.Min(BarWidth * 2, PyCompat.Round(pct / 100 * BarWidth * 2)));
        var (full, half) = (halves / 2, halves % 2);
        var color = colors.Of(Severity(pct));
        var cells = new List<(string Glyph, string Color)>();
        for (var i = 0; i < full; i++) cells.Add((Filled, color));
        for (var i = 0; i < half; i++) cells.Add((Half, color));
        while (cells.Count < BarWidth) cells.Add((Empty, colors.Track));
        if (threshold is { } t and > 0 and < 100) cells[Math.Min(BarWidth - 1, (int)(t / 100 * BarWidth))] = (Tick, colors.Fg);
        return [.. cells.Select(c => new Span(c.Glyph, c.Color))];
    }

    public static string ResetText(JsonNode? window, double now)
    {
        if (PollPolicy.ParseResetTs(window.Get("resets_at")) is not { } reset || reset <= now) return "";
        var minutes = (long)Math.Floor((reset - now) / 60);
        var (days, rest) = (minutes / 1440, minutes % 1440);
        var (hours, mins) = (rest / 60, rest % 60);
        var left = days > 0 ? $"{days}d {hours}h" : hours > 0 ? $"{hours}h {mins}m" : $"{mins}m";
        var when = PyCompat.LocalFromUnix(reset);
        var clock = days == 0 && when.Date == PyCompat.LocalFromUnix(now).Date
            ? when.ToString("HH:mm", CultureInfo.InvariantCulture)
            : when.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
        return $"resets in {left} ({clock})";
    }

    private static string Percent(double pct) => ((long)PyCompat.Round(pct)).ToString(CultureInfo.InvariantCulture).PadLeft(3);

    /// <summary>One account: header line, then a bar line per window (5h, 7d, each model limit, spend).</summary>
    public static CardText Card(AccountSnapshot account, double now, double? threshold, Palette colors)
    {
        var entry = account.Usage;
        var sentinel = entry.Sentinel;
        var usage = entry.LastGood;
        var fetched = entry.FetchedAt;
        var stale = fetched is not null && now - fetched > StaleS;
        var dim = stale ? colors.Muted : null;
        var text = new CardText();
        text.Add(account.IsActive ? "● " : "  ", colors.Accent);
        text.Add($"{account.Number}  ", bold: true);
        text.Add(account.Alias.Length > 0 ? account.Alias : account.Email, bold: true);
        if (account.Alias.Length > 0) text.Add($"  {account.Email}", colors.Muted);
        if (account.Disabled) text.Add("  disabled", colors.Warn);
        if (!string.IsNullOrEmpty(sentinel)) text.Add($"  {SentinelNotes.GetValueOrDefault(sentinel, sentinel)}", colors.Crit);
        var windows = usage is not null ? UsageWindows(usage, fetched, now) : [];
        void BarLine(string label, double pct, double? tick)
        {
            var runes = string.Concat(label.EnumerateRunes().Take(10));
            text.NewLine().Add($"    {runes}{new string(' ', Math.Max(0, 10 - runes.EnumerateRunes().Count()))} ", dim);
            foreach (var span in Bar(pct, tick, colors)) text.Add(span.Text, span.Color);
            text.Add($" {Percent(pct)}%", dim ?? colors.Of(Severity(pct)));
        }
        foreach (var (label, window, ahead) in windows)
        {
            BarLine(label, PctOf(window)!.Value, threshold);
            if (ResetText(window, now) is { Length: > 0 } note) text.Add($"  {note}", colors.Muted);
            if (ahead) text.Add("  ahead of pace", colors.Warn);
        }
        var spend = usage.Get("spend");
        if (spend.Get("pct") is { } value && (value.Bool() is { } flag ? flag ? 1 : 0 : value.Num()) is { } spent)
            BarLine("spend", spent, null);
        if (windows.Count == 0 && string.IsNullOrEmpty(sentinel)) text.NewLine().Add("    usage unavailable", colors.Muted);
        return text;
    }
}

// ---- the terminal ------------------------------------------------------------------------------------

/// <summary>Name: up down left right enter escape tab backtab backspace ctrl+c ctrl+q, or "char" with Char.</summary>
internal readonly record struct TuiKey(string Name, char Char = '\0')
{
    public static TuiKey Of(char c) => new("char", c);
}

internal interface ITuiTerminal : IDisposable
{
    (int Width, int Height) Size { get; }
    /// <summary>The next key, or null when none came within the time.</summary>
    TuiKey? ReadKey(int milliseconds);
    void Write(string text);
}

/// <summary>Opens the console for the dashboard; a test replaces it on the World.</summary>
internal sealed class TuiHost
{
    public Func<ITuiTerminal?> Open = ConsoleTerminal.Open;
}

// ---- the dashboard -----------------------------------------------------------------------------------

internal sealed class Dashboard
{
    private const double PollS = 3;
    private const double AgeNoteS = 60;
    private const double ToastS = 5;
    private const string Empty = "No managed accounts. Press a to store the current Claude Code login.";

    private sealed record Toast(string Title, string Message, string Severity, double Until);
    private sealed record Confirm(string Question, Action Yes);
    private sealed class TokenForm
    {
        public readonly StringBuilder[] Fields = [new(), new(), new()];
        public int Focus;
    }

    private readonly ITuiSwitcher _switcher;
    private readonly ConcurrentQueue<Action> _posted = new();
    private readonly List<Toast> _toasts = [];
    private readonly SemaphoreSlim _acting = new(1, 1);
    private volatile bool _fetching;
    private bool _placed;
    private Confirm? _confirm;
    private TokenForm? _form;
    private double? _threshold;
    private int _scroll;

    /// <summary>How blocking work is run (a thread); a test runs it in place.</summary>
    public Action<Action> Worker { get; set; } = work => new Thread(() => work()) { IsBackground = true }.Start();

    /// <summary>Waits for a switch or a look at the limits that still runs: both can renew a login, and ended halfway it would be lost.</summary>
    public void Finish()
    {
        while (Busy) Thread.Sleep(20);
    }

    public string Title { get; set; } = "cswap";
    public string SubTitle { get; private set; } = "";
    public string Theme { get; }
    public Palette Colors { get; }
    public bool Armed { get; private set; }
    public AccountsSnapshot? Snapshot { get; set; }
    /// <summary>The number of the card under the cursor; null when there is none.</summary>
    public string? Highlighted { get; private set; }
    public bool Quit { get; private set; }
    public string? Asking => _confirm?.Question;
    public bool FormOpen => _form is not null;
    public List<(string Title, string Message, string Severity)> Toasts => [.. _toasts.Select(t => (t.Title, t.Message, t.Severity))];
    public bool Busy => _fetching || _acting.CurrentCount == 0;

    public Dashboard(ITuiSwitcher switcher, string start = "dashboard")
    {
        _switcher = switcher;
        Armed = start != "watch";
        // auto has no probe here: dark
        Theme = Settings.LoadUiSettings(switcher.BackupDir).Theme == "light" ? "light" : "dark";
        Colors = Theme == "light" ? Cards.Light : Cards.Dark;
    }

    // ---- polling ----------------------------------------------------------------------------------

    public void Poll(bool full = false)
    {
        if (_fetching) return;
        _fetching = true;
        Worker(() => Fetch(full));
    }

    private void Fetch(bool full)
    {
        AccountsSnapshot? snapshot = null;
        try
        {
            _switcher.ForceUsageRefresh = full;
            snapshot = _switcher.AccountsSnapshot();
        }
        catch (Exception) { } // keep the cards already shown (nothing may escape a thread)
        finally
        {
            _switcher.ForceUsageRefresh = false;
            _fetching = false;
        }
        if (snapshot is not null) _posted.Enqueue(() => Show(snapshot));
    }

    /// <summary>What the workers handed back, applied on the thread that draws.</summary>
    public bool Drain()
    {
        var any = false;
        while (_posted.TryDequeue(out var action))
        {
            action();
            any = true;
        }
        return any;
    }

    private void Show(AccountsSnapshot snapshot)
    {
        Snapshot = snapshot;
        var keep = Highlighted;
        try { _threshold = Settings.LoadSettings(_switcher.BackupDir).Threshold; }
        catch (Exception e) when (!Errors.IsFlow(e)) { }
        var ids = snapshot.Accounts.Select(a => a.Number).ToList();
        if (ids.Count > 0)
        {
            var want = _placed && keep is not null ? keep : snapshot.ActiveNumber;
            Highlighted = want is not null && ids.Contains(want) ? want : ids[0];
            _placed = true;
        }
        else Highlighted = null;
        ShowAge();
    }

    public void ShowAge()
    {
        var age = Snapshot is { } s ? Sys.Time() - s.TakenAt : 0;
        SubTitle = age > AgeNoteS ? $"updated {(long)age}s ago" : "";
    }

    private void Notify(string message, string severity = "information", string title = "") =>
        _toasts.Add(new Toast(title, message, severity, Sys.Monotonic() + ToastS));

    // ---- keys ---------------------------------------------------------------------------------------

    public void Press(TuiKey key)
    {
        if (key.Name == "ctrl+q") Quit = true;
        else if (key.Name == "ctrl+c") Notify("Press ctrl+q to quit the app", title: "Do you want to quit?");
        else if (_confirm is not null) Answer(key);
        else if (_form is not null) Type(key);
        else if (key.Name == "up" || key is { Name: "char", Char: 'k' }) Move(-1);
        else if (key.Name == "down" || key is { Name: "char", Char: 'j' }) Move(1);
        else if (key.Name == "enter")
        {
            if (Armed) Switch();
        }
        else if (key.Name == "char")
        {
            if (key.Char == 'q') Quit = true;
            else if (key.Char == 'f') Poll(full: true);
            else if (key.Char == 's') Armed = true;
            else if (Armed)
                switch (key.Char)
                {
                    case 'b': SwitchCall(_switcher.SwitchBest); break;
                    case 'd': ToggleDisabled(); break;
                    case 'x': Remove(); break;
                    case 'a': AddCurrent(); break;
                    case 't': _form = new TokenForm(); break;
                }
        }
    }

    private void Move(int step)
    {
        if (Snapshot is not { Accounts.Count: > 0 } snapshot) return;
        var ids = snapshot.Accounts.Select(a => a.Number).ToList();
        var at = Highlighted is null ? 0 : Math.Max(0, ids.IndexOf(Highlighted));
        Highlighted = ids[(at + step + ids.Count) % ids.Count];
    }

    private void Answer(TuiKey key)
    {
        var confirm = _confirm!;
        if (key is { Name: "char", Char: 'y' })
        {
            _confirm = null;
            confirm.Yes();
        }
        else if (key.Name == "escape" || key is { Name: "char", Char: 'n' }) _confirm = null;
    }

    private void Type(TuiKey key)
    {
        var form = _form!;
        switch (key.Name)
        {
            case "escape": _form = null; break;
            case "tab" or "down": form.Focus = (form.Focus + 1) % 3; break;
            case "backtab" or "up": form.Focus = (form.Focus + 2) % 3; break;
            case "backspace":
                if (form.Fields[form.Focus].Length > 0) form.Fields[form.Focus].Length--;
                break;
            case "enter": Submit(form); break;
            case "char":
                var digits = char.IsAsciiDigit(key.Char) && form.Fields[2].Length < 9 || key.Char == '-' && form.Fields[2].Length == 0;
                if (!char.IsControl(key.Char) && (form.Focus != 2 || digits))
                    form.Fields[form.Focus].Append(key.Char);
                break;
        }
    }

    private void Submit(TokenForm form)
    {
        var token = form.Fields[0].ToString().Trim();
        var slotText = form.Fields[2].ToString().Trim();
        long? slot = slotText.Length == 0 ? null : long.TryParse(slotText, CultureInfo.InvariantCulture, out var typed) ? typed : 0;
        if (token.Length == 0) Notify("A token is required", "error");
        else if (slot < 1) Notify("The slot must be 1 or more", "error");
        else
        {
            var email = form.Fields[1].ToString().Trim() is { Length: > 0 } label ? label : null;
            _form = null;
            void Go() => Act("Add account", () =>
            {
                _switcher.AddAccountFromToken(token, email, slot);
                return ("Account stored", "information");
            });
            if (slot is { } taken && Account(taken.ToString(CultureInfo.InvariantCulture)) is not null)
                _confirm = new Confirm($"Slot {taken} is in use. Overwrite it?", Go);
            else Go();
        }
    }

    // ---- actions --------------------------------------------------------------------------------------

    /// <summary>Run blocking switcher work on a worker, one at a time; the result comes back as a notice.</summary>
    private void Act(string label, Func<(string Message, string Severity)> call)
    {
        if (!_acting.Wait(0))
        {
            Notify("Another action is still running", "warning");
            return;
        }
        Worker(() =>
        {
            var world = Sys.World;
            var (error, input) = (world.Err, world.In);
            try
            {
                (string Message, string Severity) result;
                // what the switcher prints or asks must not land on the dashboard
                using (Sys.CaptureOut())
                {
                    world.Err = TextWriter.Null;
                    world.In = TextReader.Null;
                    try { result = call(); }
                    finally { (world.Err, world.In) = (error, input); }
                }
                _posted.Enqueue(() => Notify(result.Message, result.Severity, label));
            }
            catch (ClaudeSwitchError e) { _posted.Enqueue(() => Notify(e.Message, "error", $"{label} - failed")); }
            catch (Exception e) // nothing may escape a thread
            {
                _posted.Enqueue(() => Notify($"{Errors.PyName(e)}: {e.Message}", "error", $"{label} - failed"));
            }
            finally
            {
                _acting.Release();
                _posted.Enqueue(() => Poll());
            }
        });
    }

    private void SwitchCall(Func<JsonObject?> call) => Act("Switch", () =>
    {
        var payload = call();
        var message = payload.Get("message") is { } m && m.Truthy() ? m.Str() ?? PyCompat.Repr(m) : "Switched";
        var switched = payload is null || !payload.ContainsKey("switched") || payload.Get("switched").Truthy();
        return (message, switched ? "information" : "warning");
    });

    private void Switch()
    {
        if (Highlighted is { } number) SwitchCall(() => _switcher.SwitchTo(number));
    }

    private AccountSnapshot? Account(string? number) => Snapshot?.Accounts.FirstOrDefault(a => a.Number == number);

    private void ToggleDisabled()
    {
        if (Account(Highlighted) is not { } account) return;
        Act(account.Disabled ? "Enable" : "Disable", () =>
        {
            _switcher.SetAccountDisabled(account.Number, !account.Disabled);
            return ($"Account {account.Number} {(account.Disabled ? "enabled" : "disabled")}", "information");
        });
    }

    private void Remove()
    {
        if (Account(Highlighted) is not { } account) return;
        _confirm = new Confirm(
            $"Remove account {account.Number} ({account.Email})? Its stored login is deleted; its conversations stay.",
            () => Act("Remove", () =>
            {
                _switcher.RemoveAccount(account.Number);
                return ($"Removed account {account.Number}", "information");
            }));
    }

    private void AddCurrent() => _confirm = new Confirm(
        "Back up the current Claude Code login as a managed account? " +
        "If this account is already managed, its stored credentials are refreshed in place.",
        () => Act("Add account", () =>
        {
            _switcher.AddAccount();
            return ("Current login stored", "information");
        }));

    // ---- drawing ----------------------------------------------------------------------------------------

    private static List<string> Wrap(string text, int width)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width)
            {
                lines.Add(line.ToString());
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
            while (line.Length > width && width > 0)
            {
                lines.Add(line.ToString(0, width));
                line.Remove(0, width);
            }
        }
        lines.Add(line.ToString());
        return lines;
    }

    /// <summary>The whole screen: exactly height lines, each with its background colour.</summary>
    public List<(List<Span> Spans, string Background)> Screen(int width, int height)
    {
        var colors = Colors;
        var head = new List<(List<Span>, string)>
        {
            ([new Span(" " + Title, colors.Accent, true), new Span(SubTitle.Length > 0 ? "  " + SubTitle : "", colors.Muted)], colors.Panel),
        };

        // notices and dialogs sit above the key line
        var foot = new List<(List<Span>, string)>();
        foreach (var toast in _toasts.TakeLast(3))
        {
            var color = toast.Severity == "error" ? colors.Crit : toast.Severity == "warning" ? colors.Warn : colors.Ok;
            var text = toast.Title.Length > 0 ? $"{toast.Title}: {toast.Message}" : toast.Message;
            foreach (var line in Wrap(text, width - 2)) foot.Add(([new Span("▌ ", color), new Span(line)], colors.Surface));
        }
        if (_confirm is not null)
        {
            foreach (var line in Wrap(_confirm.Question, width - 4)) foot.Add(([new Span("  " + line)], colors.Panel));
            foot.Add(([new Span("  "), new Span("y", null, true), new Span(" yes   ", colors.Muted), new Span("n", null, true),
                new Span(" no", colors.Muted)], colors.Panel));
        }
        else if (_form is { } form)
        {
            foot.Add(([new Span("  Add from a setup-token / API key", null, true)], colors.Panel));
            string[] hints = ["token (required)", "email label (optional)", "slot (optional, 1 or more)"];
            for (var i = 0; i < 3; i++)
            {
                var value = i == 0 ? new string('•', form.Fields[0].Length) : form.Fields[i].ToString();
                var room = Math.Max(1, width - 6);
                if (value.Length > room) value = value[^room..];
                var focused = i == form.Focus;
                var spans = new List<Span> { new(focused ? "  > " : "    ", colors.Accent), new(value) };
                if (focused) spans.Add(new Span("▏", colors.Accent));
                if (value.Length == 0) spans.Add(new Span(hints[i], colors.Muted));
                foot.Add((spans, colors.Panel));
            }
        }
        var keys = new List<Span>();
        void Key(string key, string what) => keys.AddRange([new Span(" " + key, colors.Accent, true), new Span(" " + what + " ", colors.Muted)]);
        if (_form is not null)
        {
            Key("enter", "Submit");
            Key("tab", "Next field");
            Key("esc", "Cancel");
        }
        else
        {
            if (Armed)
            {
                Key("b", "Best");
                Key("d", "Disable/enable");
                Key("x", "Remove");
                Key("a", "Add login");
                Key("t", "Add token");
            }
            else Key("s", "Arm keys");
            Key("f", "Refresh");
            Key("q", "Quit");
        }
        foot.Add((keys, colors.Panel));

        var body = new List<(List<Span>, string)>();
        var (top, bottom) = (0, 0);
        if (Snapshot is { } snapshot)
        {
            if (snapshot.Accounts.Count == 0)
                foreach (var line in Wrap(Empty, width - 2)) body.Add(([new Span(" " + line, colors.Muted)], colors.Background));
            foreach (var account in snapshot.Accounts)
            {
                var marked = Armed && account.Number == Highlighted;
                var selected = account.Number == Highlighted;
                if (selected) top = body.Count;
                foreach (var line in Cards.Card(account, Sys.Time(), _threshold, colors).Lines)
                    body.Add(([new Span(marked ? "▌" : " ", colors.Accent), .. line], marked ? colors.Surface : colors.Background));
                if (selected) bottom = body.Count;
            }
        }

        var room2 = Math.Max(0, height - head.Count - foot.Count);
        if (bottom > _scroll + room2) _scroll = bottom - room2;
        if (top < _scroll) _scroll = top;
        _scroll = Math.Max(0, Math.Min(_scroll, body.Count - room2));
        var screen = head.Concat(body.Skip(_scroll).Take(room2)).ToList();
        while (screen.Count < height - foot.Count) screen.Add(([], colors.Background));
        screen.AddRange(foot);
        // a window too small for everything keeps the key line and what is just above it
        return screen.Count <= height ? screen : [screen[0], .. screen.Skip(screen.Count - Math.Max(0, height - 1))];
    }

    private static bool TrueColor() =>
        Sys.IsWindows || Sys.Env("COLORTERM") is "truecolor" or "24bit";

    private static string Code(string color, bool background, bool trueColor)
    {
        int Part(int i) => int.Parse(color.AsSpan(1 + i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        var (r, g, b) = (Part(0), Part(1), Part(2));
        if (trueColor) return $"{(background ? 48 : 38)};2;{r};{g};{b}";
        // the 6x6x6 cube or the grey ramp of 256 colours, whichever is nearer
        int Step(int v) => v < 48 ? 0 : v < 115 ? 1 : (v - 35) / 40;
        int Value(int s) => s == 0 ? 0 : 55 + 40 * s;
        var cube = (Step(r), Step(g), Step(b));
        var grey = Math.Clamp(((r + g + b) / 3 - 3) / 10, 0, 23);
        var level = 8 + 10 * grey;
        int Distance(int x, int y, int z) => (r - x) * (r - x) + (g - y) * (g - y) + (b - z) * (b - z);
        var index = Distance(level, level, level) < Distance(Value(cube.Item1), Value(cube.Item2), Value(cube.Item3))
            ? 232 + grey : 16 + 36 * cube.Item1 + 6 * cube.Item2 + cube.Item3;
        return $"{(background ? 48 : 38)};5;{index}";
    }

    /// <summary>The escape codes that put the screen on the terminal.</summary>
    public string Frame(int width, int height)
    {
        var color = !Sys.HasEnv("NO_COLOR");
        var trueColor = TrueColor();
        var result = new StringBuilder();
        var row = 0;
        foreach (var (spans, background) in Screen(width, height))
        {
            result.Append(CultureInfo.InvariantCulture, $"\x1b[{++row};1H\x1b[0m");
            var back = color ? Code(background, true, trueColor) : "";
            var used = 0;
            foreach (var span in spans)
            {
                if (used >= width) break;
                var runes = span.Text.EnumerateRunes().Take(width - used).ToList();
                if (runes.Count == 0) continue;
                used += runes.Count;
                var codes = new List<string> { "0" };
                if (span.Bold) codes.Add("1");
                if (color) codes.AddRange([Code(span.Color ?? Colors.Fg, false, trueColor), back]);
                result.Append("\x1b[").AppendJoin(';', codes).Append('m').Append(string.Concat(runes));
            }
            if (color) result.Append("\x1b[0;").Append(back).Append('m');
            else result.Append("\x1b[0m");
            result.Append("\x1b[K");
        }
        return result.Append("\x1b[0m").ToString();
    }

    public void Loop(ITuiTerminal terminal)
    {
        double nextPoll = Sys.Monotonic(), nextAge = 0;
        var (size, shown) = ((0, 0), "");
        while (!Quit)
        {
            var now = Sys.Monotonic();
            if (now >= nextPoll)
            {
                Poll();
                nextPoll = now + PollS;
            }
            Drain();
            if (now >= nextAge)
            {
                ShowAge();
                nextAge = now + 1;
            }
            _toasts.RemoveAll(t => t.Until <= now);
            var current = terminal.Size;
            var frame = Frame(current.Width, current.Height);
            if (frame != shown || current != size)
            {
                terminal.Write(current != size ? "\x1b[0m\x1b[2J" + frame : frame);
                (size, shown) = (current, frame);
            }
            if (terminal.ReadKey(100) is { } key)
            {
                Press(key);
                // what is already typed (or pasted) is read before the screen is drawn again
                while (!Quit && terminal.ReadKey(0) is { } more) Press(more);
            }
            Sys.CheckInterrupt();
        }
    }
}

// ---- the real console ---------------------------------------------------------------------------------

internal static class ConsoleTerminal
{
    private const string Enter = "\x1b[?1049h\x1b[?25l", Leave = "\x1b[0m\x1b[?25h\x1b[?1049l";

    public static ITuiTerminal? Open()
    {
        if (!Sys.StdinTty || !Sys.StdoutTty) return null;
        ITuiTerminal terminal;
        if (OperatingSystem.IsWindows())
        {
            var windows = WindowsTerminal.Start();
            if (windows is null) return null;
            terminal = windows;
        }
        else if (OperatingSystem.IsMacOS()) terminal = new MacTerminal(Sys.Out);
        else return null;
        terminal.Write(Enter);
        return terminal;
    }

    private sealed class WindowsTerminal : ITuiTerminal
    {
        private readonly IntPtr _input, _output;
        private readonly uint _inputMode, _outputMode;
        private readonly Queue<TuiKey> _keys = new();

        private WindowsTerminal(IntPtr input, IntPtr output, uint inputMode, uint outputMode) =>
            (_input, _output, _inputMode, _outputMode) = (input, output, inputMode, outputMode);

        public static WindowsTerminal? Start()
        {
            var input = GetStdHandle(-10);
            var output = GetStdHandle(-11);
            if (!GetConsoleMode(input, out var inputMode) || !GetConsoleMode(output, out var outputMode)) return null;
            // no line editing, echo or Ctrl+C processing: every key comes to us; keep the window's own selection
            SetConsoleMode(input, inputMode & ~(0x0001u | 0x0002u | 0x0004u | 0x0010u | 0x0200u) | 0x0008u);
            if (!SetConsoleMode(output, outputMode | 0x0001u | 0x0004u | 0x0008u)) SetConsoleMode(output, outputMode | 0x0005u);
            return new WindowsTerminal(input, output, inputMode, outputMode);
        }

        public (int Width, int Height) Size => GetConsoleScreenBufferInfo(_output, out var info)
            ? (info.Right - info.Left + 1, info.Bottom - info.Top + 1) : (80, 24);

        public void Write(string text)
        {
            for (var i = 0; i < text.Length; i += 16000)
            {
                var part = text.Substring(i, Math.Min(16000, text.Length - i));
                WriteConsoleW(_output, part, part.Length, out _, IntPtr.Zero);
            }
        }

        public TuiKey? ReadKey(int milliseconds)
        {
            if (_keys.Count == 0 && WaitForSingleObject(_input, (uint)milliseconds) == 0) Take();
            return _keys.Count > 0 ? _keys.Dequeue() : null;
        }

        private void Take()
        {
            if (!GetNumberOfConsoleInputEvents(_input, out var waiting) || waiting == 0) return;
            var records = new InputRecord[Math.Min(waiting, 256)];
            if (!ReadConsoleInputW(_input, records, records.Length, out var read)) return;
            foreach (var record in records.Take(read))
            {
                if (record.EventType != 1 || record.KeyDown == 0) continue;
                var control = (record.ControlState & 0x000C) != 0 && (record.ControlState & 0x0001) == 0; // Ctrl, not AltGr
                TuiKey? key = record.VirtualKey switch
                {
                    0x26 => new TuiKey("up"), 0x28 => new TuiKey("down"), 0x25 => new TuiKey("left"), 0x27 => new TuiKey("right"),
                    0x0D => new TuiKey("enter"), 0x1B => new TuiKey("escape"), 0x08 => new TuiKey("backspace"),
                    0x09 => new TuiKey((record.ControlState & 0x0010) != 0 ? "backtab" : "tab"),
                    _ when record.Char == '\x03' || control && record.VirtualKey == 'C' => new TuiKey("ctrl+c"),
                    _ when record.Char == '\x11' || control && record.VirtualKey == 'Q' => new TuiKey("ctrl+q"),
                    _ when record.Char >= ' ' => TuiKey.Of(record.Char),
                    _ => null,
                };
                if (key is { } k)
                    for (var i = 0; i < Math.Max((int)record.Repeat, 1); i++) _keys.Enqueue(k);
            }
        }

        public void Dispose()
        {
            Write(Leave);
            SetConsoleMode(_input, _inputMode);
            SetConsoleMode(_output, _outputMode);
        }

        [StructLayout(LayoutKind.Explicit, Size = 20)]
        private struct InputRecord
        {
            [FieldOffset(0)] public ushort EventType;
            [FieldOffset(4)] public int KeyDown;
            [FieldOffset(8)] public ushort Repeat;
            [FieldOffset(10)] public ushort VirtualKey;
            [FieldOffset(14)] public char Char;
            [FieldOffset(16)] public uint ControlState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ScreenInfo
        {
            public short SizeX, SizeY, CursorX, CursorY;
            public ushort Attributes;
            public short Left, Top, Right, Bottom, MaximumX, MaximumY;
        }

        [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
        [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr handle, uint mode);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll")] private static extern bool GetNumberOfConsoleInputEvents(IntPtr handle, out uint count);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool ReadConsoleInputW(IntPtr handle, [Out] InputRecord[] buffer, int length, out int read);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool WriteConsoleW(IntPtr handle, string text, int length, out int written, IntPtr reserved);
        [DllImport("kernel32.dll")] private static extern bool GetConsoleScreenBufferInfo(IntPtr handle, out ScreenInfo info);
    }

    private sealed class MacTerminal : ITuiTerminal
    {
        private readonly TextWriter _out;
        private readonly byte[] _saved = new byte[72]; // struct termios of macOS
        private readonly Queue<TuiKey> _keys = new();
        private readonly List<byte> _pending = [];

        public MacTerminal(TextWriter output)
        {
            _out = output;
            _ = Size; // .NET sets the terminal up on first use: do that before ours
            if (tcgetattr(0, _saved) != 0) throw new IOException("Cannot read the terminal settings");
            var raw = (byte[])_saved.Clone();
            var input = BitConverter.ToUInt64(raw, 0) & ~(0x200UL | 0x100UL); // IXON, ICRNL
            var local = BitConverter.ToUInt64(raw, 24) & ~(0x100UL | 0x8UL | 0x80UL | 0x400UL); // ICANON ECHO ISIG IEXTEN
            BitConverter.GetBytes(input).CopyTo(raw, 0);
            BitConverter.GetBytes(local).CopyTo(raw, 24);
            raw[32 + 16] = 1; // VMIN
            raw[32 + 17] = 0; // VTIME
            tcsetattr(0, 2 /* TCSAFLUSH */, raw);
        }

        public (int Width, int Height) Size
        {
            get
            {
                try { return (Math.Max(1, Console.WindowWidth), Math.Max(1, Console.WindowHeight)); }
                catch (IOException) { return (80, 24); }
            }
        }

        public void Write(string text)
        {
            _out.Write(text);
            _out.Flush();
        }

        public TuiKey? ReadKey(int milliseconds)
        {
            if (_keys.Count == 0 && Fill(milliseconds))
            {
                while (Fill(30)) { } // the rest of an escape sequence or a paste
                Decode();
            }
            return _keys.Count > 0 ? _keys.Dequeue() : null;
        }

        private bool Fill(int milliseconds)
        {
            var fd = new PollFd { Fd = 0, Events = 1 /* POLLIN */ };
            if (poll(ref fd, 1, milliseconds) <= 0) return false;
            var chunk = new byte[256];
            var n = (int)read(0, chunk, chunk.Length);
            if (n <= 0) return false;
            _pending.AddRange(chunk.AsSpan(0, n).ToArray());
            return _pending.Count < 65536;
        }

        private void Decode()
        {
            var text = Encoding.UTF8.GetString([.. _pending]);
            _pending.Clear();
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\x1b' && i + 1 < text.Length && text[i + 1] is '[' or 'O')
                {
                    var end = i + 2;
                    while (end < text.Length && text[end] is >= '0' and <= '?') end++;
                    var name = end < text.Length ? text[end] switch
                    {
                        'A' => "up", 'B' => "down", 'C' => "right", 'D' => "left", 'Z' => "backtab", _ => null,
                    } : null;
                    if (name is not null) _keys.Enqueue(new TuiKey(name));
                    i = Math.Min(end, text.Length - 1);
                }
                else if (c is '\r' or '\n') _keys.Enqueue(new TuiKey("enter"));
                else if (c == '\x1b') _keys.Enqueue(new TuiKey("escape"));
                else if (c == '\t') _keys.Enqueue(new TuiKey("tab"));
                else if (c is '\x7f' or '\b') _keys.Enqueue(new TuiKey("backspace"));
                else if (c == '\x03') _keys.Enqueue(new TuiKey("ctrl+c"));
                else if (c == '\x11') _keys.Enqueue(new TuiKey("ctrl+q"));
                else if (c >= ' ') _keys.Enqueue(TuiKey.Of(c));
            }
        }

        public void Dispose()
        {
            Write(Leave);
            tcsetattr(0, 1 /* TCSADRAIN */, _saved);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PollFd
        {
            public int Fd;
            public short Events, Returned;
        }

        [DllImport("libc")] private static extern int tcgetattr(int fd, byte[] termios);
        [DllImport("libc")] private static extern int tcsetattr(int fd, int actions, byte[] termios);
        [DllImport("libc")] private static extern int poll(ref PollFd fds, uint count, int timeout);
        [DllImport("libc")] private static extern nint read(int fd, byte[] buffer, nint count);
    }
}
