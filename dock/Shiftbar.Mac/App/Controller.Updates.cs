using Shiftbar.Fly;

namespace Shiftbar.Mac;

/// A newer version: asked for once a day, told in the panel and the menu, put in place on a click (Updates.cs, MacHandover.cs). The
/// same words and ways as the tray's (TrayApp.Updates.cs).
internal sealed partial class Controller
{
    const double FirstAsk = 10, Daily = 24 * 60 * 60;
    Updates _updates = null!;
    double _askAt;
    /// Why this copy cannot update itself; looked at when a version is learned of, and again at the click.
    string? _cannot;
    int? _percent; // an update is under way
    bool _waits; // for what must not be cut short
    string _updateSays = "";
    /// This app is on its way out: the new version is being put in its place.
    bool _handing;

    bool Wanted => _said.TryGetValue(new("set", "checkForUpdates"), out var said) ? (bool)said.Value : _status?.Config.CheckForUpdates == true;

    void WatchForUpdates(Func<Func<bool>, Updates>? make)
    {
        bool On() => Wanted || _percent != null;
        _updates = make?.Invoke(On) ?? new(_places.Data, typeof(Controller).Assembly.GetName().Version!, mac: true, On);
        _askAt = _since + FirstAsk;
    }

    void AskWhenDue()
    {
        if (_smoke || _status == null || !Wanted || _clock() < _askAt) return;
        _askAt = _clock() + Daily;
        Track(Quietly(AskForUpdate()));
    }

    async Task AskForUpdate()
    {
        if (_percent != null) return;
        _askAt = _clock() + Daily;
        var found = await _updates.CheckAsync();
        if (found != null) _cannot = Updates.CannotInstall(_places.Bundle, mac: true);
        Redraw();
        if (found == null || _status == null || _status.Config.UpdateTold == found.Name) return;
        await _backend.Save("updateTold", found.Name);
        _status.Config.UpdateTold = found.Name;
        _front.NotifyUpdate($"Shiftbar {found.Name} is out", "It is at the top of Shiftbar's settings.");
    }

    void Redraw()
    {
        if (_front.PanelVisible) _front.PanelRefresh();
    }

    Newer? NewerNow() => _updates.Found is { } r ? new(r.Name, _updates.Own) { Installs = _cannot == null, Percent = _percent, Waits = _waits, Says = _cannot ?? _updateSays } : null;

    Entry? UpdateEntry() => _updates.Found is not { } r ? null
        : _percent != null ? new($"Updating to Shiftbar {r.Name}\u2026")
        : new($"Shiftbar {r.Name} is out \u00b7 " + (_cannot == null ? "Update" : "Download page"), () => { _front.PanelSettings(); Track(Update()); });

    async Task Update()
    {
        if (_percent != null || _updates.Found is not { } release) return;
        if ((_cannot = Updates.CannotInstall(_places.Bundle, mac: true)) != null)
        {
            Redraw();
            _front.Run("/usr/bin/open", [Updates.Page]);
            return;
        }
        (_percent, _updateSays) = (0, "");
        Redraw();
        try
        {
            var staged = await _updates.FetchAsync(release, _places.Bundle, new Progress<int>(p => { if (_percent != null) { _percent = p; Redraw(); } }));
            _percent = 100;
            Redraw();
            // Not in the middle of a switch, a sign-in or a line on its way into a window. Shiftbar goes on as ever meanwhile.
            for (var n = 0; await Busy(); n++)
            {
                if (n == 10) { _waits = true; Redraw(); } // a look at the limits is over sooner
                await _delay(TimeSpan.FromMilliseconds(200));
            }
            _handing = true;
            _backend.Stop(); // two never manage the same accounts
            await _front.HandOver(staged);
            return;
        }
        catch (UpdateException e) { _updateSays = e.Message; }
        catch (Exception e) // whatever it was, the person is not left with a line that says it is still going
        {
            Program.Log(e);
            _updateSays = "The update did not work, so nothing was changed.";
        }
        (_percent, _waits, _handing) = (null, false, false);
        Redraw();
    }

    async Task<bool> Busy()
    {
        // The backend is asked first: it goes on until it has answered, and what it began meanwhile counts too.
        try { if (await _backend.Typing()) return true; }
        catch (InvalidOperationException) { } // stopped: it types nothing
        return Underway.Any || _computing || _leaving.Count > 0 || SignIn.Running(_places.Data) || _lines.Values.Any(t => !t.IsCompleted);
    }
}
