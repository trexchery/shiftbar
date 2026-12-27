using static Shiftbar.Mac.Panel;

namespace Shiftbar.Mac;

/// What unfolds under an account: its tools, what they open, and their questions.
internal sealed partial class Painter
{
    /// The tools, as the tiles stand: what a click on one does, its name and its symbol.
    static readonly (string What, string Name, string Icon)[] Tiles = [("terminal", "Terminal", "terminal"), ("folders", "Folders", "folder"), ("browser", "Browser", "globe"),
        ("rename", "Rename", "character.cursor.ibeam"), ("signin", "Sign in", "key"), ("remove", "Remove", "trash")];

    /// A switch, what it switches, and what that means. `more`: whether what belongs to it shows; null: nothing does.
    void SwitchBar(string key, double x, double y, double w, double h, string name, string says, string what, object? about, bool on = false, string? icon = null, bool? more = null, string ground = "card")
    {
        using (Part(key, null, y, h))
        {
            // On an account's card it has no ground of its own: the name over it stays the loudest thing there.
            var bare = ground.Length == 0;
            if (!bare) Bar(x, y, w, h, ground);
            Click(x, y, w, h, what, about);
            Tell(what, about, new(Shiftbar.Fly.Spoken.Join(name, says), On: icon == null ? on : null, Open: what == "more" ? more : null));
            if (icon != null) Icon(x + Slab / 2, y + h / 2, 15, icon);
            else Switch(key, on, bare ? x + 12 + 23 : x + Slab / 2, y + h / 2);
            double tx = x + Slab + 14, room = w - Slab - 14 - (more == null ? 14 : 40);
            Text(tx, says.Length > 0 ? y + 16.5 : Middle(y + h / 2, 13.6), name, bare ? 13 : 13.6, c["text"], bare ? Heft.Plain : Heft.Bold, room);
            if (says.Length > 0) Shrink(tx, y + 31, says, 12, c["muted"], Heft.Plain, room);
            if (more is not { } open) return;
            Icon(x + w - 19, y + h / 2, 10, open ? "chevron.up" : "chevron.down", "muted");
            Click(x + w - 40, y, 40, h, "more", key[1..]);
            if (what != "more") Tell("more", key[1..], new($"More: {name}", Open: open));
            if (what != "more") Tell("more", key[1..], new($"More: {name}", Open: open));
        }
    }

    /// One of what has unfolded: on a bar of its own under an account, on none under a setting. `on`: it is a switch.
    double One(string key, double x, double y, double w, string name, string? what, object? about, bool? on = null, string? icon = null, string note = "",
        (string What, object? About)? cross = null, bool ground = true)
    {
        using (Part(key, null, y, 30))
        {
            if (ground) Bar(x, y, w, 30, "lift");
            if (what != null)
            {
                Click(x, y, w, 30, what, about);
                Tell(what, about, new(Shiftbar.Fly.Spoken.Join(name, note), On: on, Chosen: icon == "checkmark" ? true : what == "profile" ? false : null));
            }
            if (on is { } set) Switch(key, set, x + Slab / 2, y + 15, true);
            else if (icon != null) Icon(x + Slab / 2, y + 15, 12, icon);
            double tx = x + Slab + 14, right = x + w - (cross != null ? 40 : 14), size = ground ? 13.6 : 13;
            var used = Text(tx, Middle(y + 15, size), name, size, c[ground ? "text" : "soft"], ground ? Heft.Bold : Heft.Plain, right - tx);
            if (note.Length > 0 && right - tx - used - 10 > 24) Text(tx + used + 10, Middle(y + 15, size), note, 12, c["muted"], room: right - tx - used - 10);
            if (cross is { } x_)
            {
                Icon(x + w - 19, y + 15, 10, "xmark", "muted");
                Click(x + w - 40, y, 40, 30, x_.What, x_.About);
            }
        }
        return y + (ground ? 33 : 32);
    }

    /// Where something is typed, and the button that ends it.
    void Box(string key, double x, double y, double w, double h, string says, double size, string text, string hint)
    {
        var left = Button(x + w - 11, y + h / 2, says, true, "save", null);
        Rect(x + Slab + 6.5, y + h / 2 - 15, left - 8 - x - Slab - 6.5, 30, 7, c["box"], c["line"]);
        s.Field = new(key, x + Slab + 14, y, left - 16 - x - Slab - 14, h, size, text, hint);
    }

    /// What was drawn from there on steps back while it has no effect. It can be clicked all the same.
    void Dimmed(string key, bool off, int begun)
    {
        var strong = 1 - 0.55 * Ease.To("dim " + key, off ? 1 : 0, 0.16);
        if (strong < 1)
            for (var i = begun; i < s.Ops.Count; i++) s.Ops[i] = s.Ops[i].Pale(c["back"], strong);
    }

    /// What can be done with an account, right under its row; `air`: what `y` has left of it already.
    double Actions(string cli, PanelAccount a, double x, double y, double w, double air)
    {
        var open = Shown.Account == new Whose(cli, a.Number);
        return Unfolds($"account {cli} {a.Number}", open, y, at => Acts(cli, a, x, at - air + 3, w, open ? Shown.Tile : null) + Rim + Off - 3);
    }

    double Acts(string cli, PanelAccount a, double x, double y, double w, string? tile)
    {
        var (key, on) = ($"{cli}{a.Number}", a.Included ?? !a.Disabled);
        if (a.More.Count > 0) y = Words("n" + key, string.Join(" · ", a.More), x + 12, y, w - 24, "muted", 2) + 3;
        // Its app's only account has none to switch to, and nothing to say about it.
        if (on && a.Included == null && State.Accounts.FirstOrDefault(g => g.Cli == cli)?.Accounts.Count == 1) y += 3;
        else
        {
            SwitchBar("i" + key, x, y, w, 32, "Include in auto-switch", "", "include", new Include(cli, a.Number, !on), on, ground: "");
            y += 35;
        }
        var has = Tiles.Where(t => t.What is "terminal" or "signin" or "remove" || cli == "claude" && (t.What != "browser" || Profiles.Count > 0)).ToList();
        if (tile is "rename" or "signin" or "remove") y += Instead(key, cli, a, x, y, w, tile) + 3;
        else
        {
            const int across = 3;
            if (tile is "folders" or "browser") has = [.. has.Take(across)]; // what one of them opens lies right under it
            double wide = (w - 4 * (across - 1)) / across, tall = (has.Count + across - 1) / across * 34 - 4;
            using (Part("d" + key, null, y, tall))
                for (var i = 0; i < has.Count; i++)
                {
                    var (what, name, icon) = has[i];
                    double left = x + i % across * (wide + 4), at = y + i / across * 34;
                    var ink = what == "remove" ? "soft" : "text"; // seldom wanted: it does not call
                    Bar(left, at, wide, 30, what == tile ? "open" : "lift");
                    Click(left, at, wide, 30, "do", what);
                    Tell("do", what, new(name, Open: what == "terminal" ? null : what == tile));
                    Icon(left + 19, at + 15, 13, icon, ink);
                    Text(left + 36, Middle(at + 15, 12.5), name, 12.5, c[ink]);
                }
            y += tall + 3;
        }
        y = Unfolds("folders " + key, tile == "folders", y, at => Folders(key, a, x, at, w));
        y = Unfolds("profiles " + key, tile == "browser", y, at => Browsers(key, a, x, at, w));
        return Shown.Account == new Whose(cli, a.Number) ? Trouble(Shown.Of(Shown.Account.Value), x + 12, y, w - 24) : y;
    }

    /// What went wrong with it, in the engine's words. `about`: as `Shown.Trouble` has it.
    double Trouble(string about, double x, double y, double room)
    {
        var said = Shown.Trouble.GetValueOrDefault(about).Why ?? "";
        return Unfolds($"trouble {about}", said.Length > 0, y, at => Words($"!{about}", said, x, at + 1, room, "warn", 4) + 5);
    }

    /// What has taken the tiles' place: the name to be typed, or a question; gives how tall it is.
    double Instead(string key, string cli, PanelAccount a, double x, double y, double w, string tile)
    {
        if (tile == "rename")
        {
            using (Part("d" + key, null, y, 48))
            {
                Bar(x, y, w, 48, "lift");
                Icon(x + Slab / 2, y + 24, 13.5, "character.cursor.ibeam");
                Box("d" + key, x, y, w, 48, "Save", 14, a.Alias ?? "", "A name for it");
            }
            return 48;
        }
        var mail = !string.IsNullOrEmpty(a.Email) ? a.Email : Full(a).Trim();
        if (tile == "remove")
            return Question("d" + key, x, y, w, $"Remove {mail}?", a.Active ? $"{Titles[cli]} stays signed in." : "Its conversations stay.", "Remove", ("yes", tile), "Keep",
                State.Leaving.Contains(new(cli, a.Number)) ? "removing…" : "", gone: true, tile: true, least: cli == "claude" ? 64 : 48); // as tall as the tiles were
        return Question("d" + key, x, y, w, $"Sign in again as {mail}?", cli == "agy" ? "Use a private window. Then type /exit." : "Open its link in a private browser window.", "Open", ("yes", tile), "Cancel");
    }

    /// A question and its two answers; `gone`: something goes. Gives how tall it is.
    double Question(string key, double x, double y, double w, string title, string under, string yes, (string What, object? About) does, string no, string busy = "", bool gone = false, string? keep = null, bool tile = false, double least = 48)
    {
        // What gives it up stands where the Remove tile (or the computer's x) was, so that a double click there never removes.
        var wide = gone ? tile ? (w - 8) / 3 : (w - 15) / 6 : Wides(no, 12.5, Heft.Bold) + 28;
        var last = x + w - wide;
        var left = last - 3 - Math.Max(48, Wides(yes, 12, Heft.Bold) + 22);
        var room = left - 10 - x - 14;
        var cut = title.LastIndexOf('@'); // an address with no room on one line has two
        string[] asks = cut < 0 || Wides(title, 13.6, Heft.Bold) * 0.9 <= room ? [title] : [title[..cut], title[cut..]];
        var lines = Lines(under, 12, room);
        double tall = Math.Max(least, 17 * asks.Length + 15 * lines.Count + 16);
        using (Part(key, null, y, tall))
        {
            Hear(x, y, w, tall, Shiftbar.Fly.Spoken.Join(title, under), asks: key);
            Tell(does.What, does.About, new($"{yes}: {title}"));
            Bar(x, y, w, tall, gone ? "bad0" : "lift");
            var top = y + (tall - 17 * asks.Length - 15 * lines.Count) / 2;
            for (var i = 0; i < asks.Length; i++) Shrink(x + 14, top + 12.5 + 17 * i, asks[i], 13.6, c["text"], Heft.Bold, room);
            for (var i = 0; i < lines.Count; i++) Text(x + 14, top + 17 * asks.Length + 11.5 + 15 * i, lines[i], 12, gone ? c["bad"].Mix(c["text"], 0.35) : c["muted"]);
            if (busy.Length > 0) Text(last - 3 - Wides(busy, 12), Middle(y + tall / 2, 12), busy, 12, c["text"]);
            else
            {
                Button(last - 3, y + tall / 2, yes, true, does.What, does.About, gone ? "bad" : null, gone ? "on_slab" : null);
                var its = tile ? wide - 9 : wide;
                if (tile) Rect(last, y + tall / 2 - 13, its, 26, 5, c["text"].Mix(c["bad0"], 0.09)); // it is seen to be a button, and where the tile was
                Text(last + (its - Wides(no, 12.5, Heft.Bold)) / 2, Middle(y + tall / 2, 12.5), no, 12.5, gone ? c["text"].Mix(c["bad0"], 0.85) : c["soft"], Heft.Bold);
                Click(last, y, wide, tall, "keep", keep);
            }
        }
        return tall;
    }

    double Folders(string key, PanelAccount a, double x, double y, double w)
    {
        foreach (var folder in a.Folders)
        {
            var at = new FolderOf(a.Number, folder);
            var name = Py.LastPart(folder.TrimEnd('/'), "/").After;
            y = One($"f{key} {folder}", x, y, w, name.Length > 0 ? name : folder, "folder", at, icon: "folder", note: folder, cross: ("unmap", at));
        }
        return One($"f{key}+", x, y, w, "Add a folder", "addfolder", a.Number, icon: "plus");
    }

    /// The browser's profiles, while the browser follows a switch.
    IReadOnlyList<PanelProfile> Profiles => On("browserFollowsAccount") ? State.Browser?.Profiles ?? [] : [];

    double Browsers(string key, PanelAccount a, double x, double y, double w)
    {
        static Dictionary<string, string?> Lower(IEnumerable<KeyValuePair<string, string?>>? d)
        {
            var lower = new Dictionary<string, string?>();
            foreach (var (k, v) in d ?? []) lower[k.ToLowerInvariant()] = v;
            return lower;
        }
        var mail = (a.Email ?? "").ToLowerInvariant();
        var picked = Lower(State.Config.BrowserProfiles!).GetValueOrDefault(mail);
        var found = Lower(State.Browser?.Resolved).GetValueOrDefault(mail);
        var own = "no profile yet";
        if (Profiles.FirstOrDefault(p => p.Dir == found) is { } its) own = Named(its);
        y = One($"p{key}", x, y, w, "Automatic", "profile", new Picked(a.Number, a.Email, null), icon: picked == null ? "checkmark" : null, note: own);
        foreach (var p in Profiles)
        {
            var (name, user) = (Named(p), p.UserName ?? ""); // Chrome's "Person 1" may be there twice
            y = One($"p{key} {p.Dir}", x, y, w, name, "profile", new Picked(a.Number, a.Email, p.Dir), note: user != name ? user : "",
                icon: picked?.ToLowerInvariant() == p.Dir.ToLowerInvariant() ? "checkmark" : null);
        }
        return y;

        static string Named(PanelProfile p) => !string.IsNullOrEmpty(p.Name) ? p.Name : p.Dir;
    }
}
