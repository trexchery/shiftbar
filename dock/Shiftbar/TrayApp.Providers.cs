namespace Shiftbar;

/// Auto-switch for the other CLIs (Codex, Grok, Antigravity) and the step across CLIs: when every account of one is out,
/// its interrupted work can carry on in the next one with room, from hand-off notes. Nothing here closes, restarts or
/// types into a running session: a switch moves only the login new sessions read, and a continue opens a new terminal.
public sealed partial class TrayApp
{
    /// The CLIs auto-switch covers, in fallback order (the one setting).
    List<string> Providers => ProviderSwitch.Order(_settings.ProviderOrder);
    readonly HashSet<string> _providerOut = []; // CLIs already reported as out of accounts, until one has room again
    readonly Dictionary<string, string> _providerError = []; // CLI → the engine error last shown for it

    Snapshot? SnapOf(string provider) => provider == ProviderSwitch.Claude ? _snap : _others.GetValueOrDefault(provider).Snap;

    /// The automatic line of a CLI's active login, from its own burn rate, as Claude's.
    double LineOf(string provider) => provider == ProviderSwitch.Claude ? Threshold
        : SnapOf(provider)?.Accounts.FirstOrDefault(a => a.Active) is { } on ? _line.For(on, null) : SwitchLine.Unknown;

    /// Where work stopped in `from` can carry on: the next CLI in the order whose active login has room.
    string? FallbackFrom(string from) => ProviderSwitch.Fallback(from, Providers, p => ProviderSwitch.HasRoom(SnapOf(p), LineOf(p)));

    /// With auto-switch on, after the other CLIs are listed: each one whose active login reads at its line is checked. An
    /// account with room: the engine moves the login (its rule, its exclusions, its hold on a hand-picked account). None:
    /// said once, with the next CLI that has room.
    async Task OthersAutoAsync()
    {
        var hysteresis = _engineHysteresis ?? 10;
        foreach (var p in Providers.Where(p => p != ProviderSwitch.Claude))
        {
            if (_others.GetValueOrDefault(p).Snap is not { } snap) continue;
            var line = LineOf(p);
            switch (ProviderSwitch.Check(snap, line, hysteresis))
            {
                case ProviderState.Room:
                    _providerOut.Remove(p);
                    _providerError.Remove(p);
                    break;
                case ProviderState.Out:
                    TellProviderOut(p, snap, line - hysteresis);
                    break;
                case ProviderState.Ask:
                    await ProviderAutoAsync(p, line, hysteresis);
                    break;
            }
        }
    }

    async Task ProviderAutoAsync(string p, double line, double hysteresis)
    {
        List<AutoEvent> events;
        try { events = await _engine.ProviderAutoAsync(p, line, hysteresis); }
        catch (Exception e) when (e is EngineException or IOException or System.ComponentModel.Win32Exception) { Program.Log(e); return; }
        foreach (var e in events)
        {
            switch (e.Event)
            {
                case "switch" when !e.DryRun:
                    _providerOut.Remove(p);
                    _providerError.Remove(p);
                    Notify("", ProviderSwitch.Notice(p, e.From, e.To) + $"\nNew {ProviderCli.Title(p)} sessions use it; running ones keep their account.", ToolTipIcon.None);
                    try { _others[p] = (await _engine.ListAsync(false, p), null); }
                    catch (Exception x) when (x is EngineException or IOException or System.Text.Json.JsonException) { Program.Log(x); }
                    break;
                case "all-exhausted" when _others.GetValueOrDefault(p).Snap is { } snap:
                    TellProviderOut(p, snap, line - hysteresis);
                    break;
                case "error" when _providerError.GetValueOrDefault(p) != e.Message:
                    _providerError[p] = e.Message ?? "";
                    Notify($"Auto-switch can't move the {ProviderCli.Title(p)} login", e.Message ?? "engine error", ToolTipIcon.Warning);
                    break;
            }
        }
    }

    /// Once per spell: "All Codex accounts near their limits", when the first frees up, and the CLI to carry on in.
    void TellProviderOut(string p, Snapshot snap, double roomLine)
    {
        if (!_providerOut.Add(p)) return;
        var title = ProviderCli.Title(p);
        var text = ProviderSwitch.NextReset(snap.Accounts, roomLine, DateTimeOffset.Now) is { } t ? $"Earliest reset {Format.When(t, DateTimeOffset.Now)}." : "No reset time known.";
        if (FallbackFrom(p) is { } next)
            Notify($"All {title} accounts near their limits", $"{text} {ProviderCli.Title(next)} has room: continue interrupted {title} work there, in a new terminal.",
                ToolTipIcon.Warning, ($"Continue in {ProviderCli.Title(next)}", () => _ = ContinueInAsync(p, next, null, null)));
        else Notify($"All {title} accounts near their limits", text, ToolTipIcon.Warning);
    }

    /// A new session of `target` in the interrupted work's folder, started with notes the engine builds locally from the
    /// `source` session (`cswap handoff`). Not a resume: only the notes carry over. `folder` null: asked for. The stopped
    /// session, if it still has a window, is left as it is.
    async Task<bool> ContinueInAsync(string source, string target, string? folder, string? transcript)
    {
        folder ??= PickFolder($"Folder of the interrupted {ProviderCli.Title(source)} work", _settings.TerminalFolder ?? StoreSecurity.UserProfile);
        if (folder == null) return false;
        try
        {
            var who = SnapOf(target)?.Accounts.FirstOrDefault(a => a.Active);
            var exe = target == ProviderSwitch.Claude ? null
                : await Task.Run(() => ProviderCli.Find(target)) ?? throw new EngineException($"{ProviderCli.Title(target)} CLI ({target}) not found on PATH.");
            var notes = await _engine.HandoffAsync(source, folder, transcript);
            var prompt = ProviderSwitch.Prompt(notes.Path);
            var title = $"{ProviderCli.Title(target)} · continued" + (who == null ? "" : $" · {who.ShortName}");
            // Claude through `cswap run` on the active account (plain claude, the default login); another CLI as itself, on its own login.
            if (exe == null) _engine.LaunchConsole(title, folder, Launch.Run(who?.Number, _settings.PreserveRemoteControl, prompt));
            else Engine.LaunchConsoleWith(exe, title, folder, ProviderSwitch.CliArgs(target, prompt));
            Notify("", $"{Path.GetFileName(folder.TrimEnd('\\', '/'))} continues in {ProviderCli.Title(target)}, from notes of the {ProviderCli.Title(source)} session.", ToolTipIcon.None);
            return true;
        }
        catch (Exception e) { Error("Could not continue", e); return false; }
    }
}
