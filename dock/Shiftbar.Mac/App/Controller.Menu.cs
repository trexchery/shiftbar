namespace Shiftbar.Mac;

/// The menu of the menu bar item, made when it opens. The accounts and the settings are in the panel; this is what it has not.
internal sealed partial class Controller
{
    internal IReadOnlyList<Entry?> Menu()
    {
        List<Entry?> all = [];
        if (_stopped) all.Add(new("Restart backend", Restart));
        if (UpdateEntry() is { } newer) all.AddRange([newer, null]);
        var primes = _status?.PrimeStatus is { Count: > 0 } lines ? lines : ["No fresh 5-hour windows right now"];
        var log = Path.Combine(_places.Backup, "claude-swap.log");
        var names = (_status?.Accounts?.Accounts ?? []).ToDictionary(a => $"{a.Number}", a => a.Email);
        var history = Menubar.History(Menubar.Lines(log), names) is { Count: > 0 } found ? found : ["No switches logged yet"];
        var every = _status?.Config.RefreshSeconds ?? 180;
        all.AddRange(
        [
            new("Settings\u2026", _front.PanelSettings), null,
            new("Open account dashboard", () => Guard(() => Terminal(EngineCommand("tui")))),
            new("Prime fresh 5-hour windows", () => Track(Prime())),
            new("Auto-Prime status") { Inside = [.. primes.Select(l => new Entry(l))] }, null,
            new("Rotate to next", () => Switch()),
            new("Switch to best", () => Switch("--strategy", "best")),
            new("Next available", () => Switch("--strategy", "next-available")), null,
            new("Add account")
            {
                Inside = [new("From current login", RefreshCredentials), new("From setup-token\u2026", AddFromToken)],
            },
            new("Refresh current credentials", RefreshCredentials),
            new("Switch history")
            {
                Inside = [.. history.Select(l => new Entry(l)), null, new("Open full log\u2026", () => _front.Run("/usr/bin/open", ["-R", log]))],
            }, null,
            new("Title in the menu bar")
            {
                Inside =
                [
                    new("Show account name in menu bar", () => Mine(() => _settings.ShowAccountName = !_settings.ShowAccountName)) { On = _settings.ShowAccountName },
                    new("Title percentage")
                    {
                        Inside = [.. Menubar.TitleChoices.Select(c => new Entry(c.Label, () => Mine(() => _settings.TitlePct = c.Value)) { On = _settings.TitlePct == c.Value })],
                    },
                    new("Show model limits in title", () => Mine(() => _settings.TitleScoped = !_settings.TitleScoped)) { On = _settings.TitleScoped },
                ],
            },
            new("Refresh interval")
            {
                Inside = [.. Menubar.Intervals.Select(i => new Entry(i.Label, () => Track(Every_(i.Seconds))) { On = every == i.Seconds })],
            }, null,
            new(Report.Title, () => Track(ReportAsync())),
            new("Quit", Quit),
        ]);
        return all;
    }

    void Mine(Action change)
    {
        change();
        SaveMine();
        ShowTitle();
    }

    void SaveMine()
    {
        try { _settings.Save(_settingsFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Program.Log(e); }
    }

    async Task Every_(int seconds)
    {
        await Quietly(_backend.Save("refreshSeconds", seconds));
        await RefreshNow();
    }

    /// What the menu asked of the engine; its own words when it could not, and the accounts are listed anew either way.
    async Task Work(Func<Task<(string Title, string Body)?>> act)
    {
        try
        {
            if (await act() is { } note) _front.Notify(note.Title, "", note.Body);
        }
        catch (Exception e) when (Expected(e)) { _front.Alert(Engine.Redact(e.Message)); }
        catch (Exception e)
        {
            Program.Log(e);
            _front.Alert(Failed);
        }
        await Look();
    }

    void Switch(params string[] which) => Track(Work(async () =>
    {
        var said = await _engine.Ask(["switch", .. which]);
        return said.TryGetProperty("switched", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.False
            ? ("No switch", said.TryGetProperty("message", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String ? m.GetString()! : "Already on that account.")
            : ("Account switched", Menubar.SwitchedNote);
    }));

    void RefreshCredentials() => Track(Work(async () =>
    {
        await _engine.Call(["add"]);
        return ("Credentials refreshed", "The current login is stored for its account.");
    }));

    void AddFromToken()
    {
        if (_front.Ask("Add account", "Email for this token:", "Next") is not { } email) return;
        if (_front.Ask("Add account", "Setup-token or API key:", "Add") is not { } token) return;
        string[] who = email.Trim() is { Length: > 0 } e ? ["--email", e] : [];
        Track(Work(async () =>
        {
            await _engine.Call(["add-token", "-", .. who], token.Trim() + "\n");
            return null;
        }));
    }

    async Task Prime()
    {
        try
        {
            var lines = await _backend.Prime();
            _front.Notify("Auto-Prime", "", lines.Count > 0 ? string.Join('\n', lines) : "No fresh 5-hour windows right now.");
        }
        catch (Exception e)
        {
            Program.Log(e);
            _front.Alert(Failed);
        }
        await RefreshNow();
    }
}
