namespace Shiftbar.Mac;

/// The menu of the menu bar item, made when it opens: the Windows tray menu's lines, in its words and order (TrayApp.cs,
/// `BuildMenu`), and among them what neither that menu nor the panel has: a token, the switch history, and the menu bar's own
/// settings.
internal sealed partial class Controller
{
    internal IReadOnlyList<Entry?> Menu()
    {
        List<Entry?> all = [];
        if (_stopped) all.Add(new("Restart backend", Restart));
        all.Add(new("Open dashboard", _front.PanelOpen));
        if (UpdateEntry() is { } newer) all.Add(newer);
        var config = _status?.Config;
        void Header(string title) => all.AddRange([null, new(title.ToUpperInvariant())]);

        Header("Team");
        var accounts = _status?.Accounts?.Accounts ?? [];
        List<Entry?> to = [.. accounts.Select(a => SwitchTo(ProviderSwitch.Claude, a, $"#{a.Number} {(string.IsNullOrEmpty(a.Alias) ? a.Email : a.Alias)}"))];
        foreach (var cli in ProviderCli.All)
            foreach (var a in _status?.Providers.GetValueOrDefault(cli) ?? [])
                to.Add(SwitchTo(cli, a, $"{ProviderCli.Title(cli)} #{a.Number} {a.ShortName}"));
        all.Add(new("Switch to") { Inside = to.Count > 0 ? to : null });
        all.Add(new("Add Claude account\u2026", () => AddEntries()[0]!.Do!()));
        foreach (var cli in ProviderCli.All.Where(c => _status?.Providers.ContainsKey(c) == true))
            all.Add(new($"Add {ProviderCli.Title(cli)} account\u2026", () => SignInTo(cli)));
        all.Add(new("Add from setup-token\u2026", AddFromToken));
        var log = Path.Combine(_places.Backup, "claude-swap.log");
        var names = accounts.ToDictionary(a => $"{a.Number}", a => a.Email);
        var history = Menubar.History(Menubar.Lines(log), names) is { Count: > 0 } found ? found : ["No switches logged yet"];
        all.Add(new("Switch history")
        {
            Inside = [.. history.Select(l => new Entry(l)), null, new("Open full log\u2026", () => _front.Run("/usr/bin/open", ["-R", log]))],
        });

        Header("Terminals");
        all.Add(new("Open terminal", FolderPlace));
        List<Entry?> projects = [.. ProjectMap.Load(Mappings).Select(m => new Entry($"{m.Leaf} \u00b7 {m.Email}", () => ProjectTerminal(m)))];
        if (projects.Count > 0) all.Add(new("Project terminals") { Inside = projects });

        Header("Upkeep");
        all.Add(new(Fly.SettingsList.Names.Auto, ToggleAuto) { On = config?.AutoSwitch == true });
        if (config?.AutoPrime == true && _status!.Accounts != null)
        {
            if (_status.PrimeReady is { Count: > 0 } ready)
                all.Add(new($"Prime {ready.Count} fresh 5-hour window{(ready.Count == 1 ? "" : "s")}", () => Track(Prime())));
            var lines = _status.PrimeStatus is { Count: > 0 } said ? said : ["No fresh 5-hour windows right now"];
            all.Add(new("Auto-Prime") { Inside = [.. lines.Select(l => new Entry(l))] });
        }
        var every = config?.RefreshSeconds ?? 180;
        all.AddRange(
        [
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
            new("Refresh now", () => Track(Look(looked: true))),
            new("Settings\u2026", _front.PanelSettings),
            new(Report.Title, () => Track(ReportAsync())),
            new("Quit", Quit),
        ]);
        return all;
    }

    string Mappings => Path.Combine(_places.Backup, "mappings.json");

    /// The account in use is ticked and greyed.
    Entry SwitchTo(string cli, Account a, string label) => new(label, a.Active ? null : () => Act("account", new Whose(cli, a.Number))) { On = a.Active };

    /// As the tray: on asks first where no yes was said, in the panel.
    void ToggleAuto()
    {
        var config = _status?.Config;
        var on = config?.AutoSwitch != true;
        if (on && config is not { AutoSwitchPolicyAccepted: true, AutoSwitchAnyCliAccepted: true }) _front.PanelAsk("autoSwitch");
        else ChangeSetting("autoSwitch", on);
    }

    /// A terminal in a folder that is picked: the account assigned to it, else the default login as it is at launch.
    void FolderPlace() => Guard(() =>
    {
        if (ChooseFolder("Open a terminal in\u2026") is not { } folder) return;
        var config = _status?.Config;
        var named = ProjectMap.ForMenu(folder, config?.AutoProjectAccount == true, _status?.Accounts?.Accounts ?? [], ProjectMap.Load(Mappings));
        Terminal(EngineCommand(Launch.Run(named?.Number, config?.PreserveRemoteControl ?? true)), folder);
    });

    /// `cswap run` with no account in the folder: the engine resolves the assignment itself.
    void ProjectTerminal(ProjectMapping m) => Guard(() =>
    {
        if (!Directory.Exists(m.Folder)) throw new EngineException($"{m.Folder} is not there any more.");
        Terminal(EngineCommand(Launch.Run(null, _status?.Config.PreserveRemoteControl ?? true)), m.Folder);
    });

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
