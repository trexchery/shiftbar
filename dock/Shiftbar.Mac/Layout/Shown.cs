namespace Shiftbar.Mac;

/// What the person has unfolded, and what a click there does. `wait`: how long, in seconds, a question that has just come takes no
/// answer, for the second click of a double click may land on it.
public sealed class Shown(double wait = 0.6)
{
    double _asked = -9;
    /// Whose actions show.
    public Whose? Account { get; set; }
    /// Which of them has unfolded or taken the tiles' place.
    public string? Tile { get; set; }
    /// What needs a yes: a setting's name, or "part:" and a computer (`Part`).
    public string? Asking { get; set; }
    /// What went wrong and when, by what it is about: a setting's name, "computers" or an account (`Of`). It stands there until that
    /// is asked for again.
    public Dictionary<string, (string Why, double When)> Trouble { get; init; } = [];
    public bool Settings { get; set; }
    /// A computer's address is typed.
    public bool Typing { get; set; }
    /// The list of sessions is shown whole.
    public bool AllSessions { get; set; }
    /// The settings that are unfolded.
    public HashSet<string> More { get; init; } = [];

    /// Whether to part with a computer, as `Asking` has it.
    public static string Part(string host) => "part:" + host;

    /// An account in `Trouble`, written as the recorded layouts have it, for the parts' names have it in them.
    public static string Of(Whose whose) => $"('account', '{whose.Cli}', {whose.Number})";

    /// The settings that show only while another one is unfolded.
    static readonly Dictionary<string, string> PartOf = new()
    {
        ["codexLiveSwap"] = "autoSwitch", ["providerOrder"] = "autoSwitch", ["switchDelay"] = "autoSwitch",
        ["browser"] = "browserFollowsAccount", ["computers"] = "takeTurns",
    };

    /// Whether what this is about is there to be seen.
    public bool Shows(string about) => about[0] == '(' ? Account is { } a && Of(a) == about : Settings && (!PartOf.TryGetValue(about, out var above) || More.Contains(above));

    /// What there is to do now; null: something has only unfolded or folded. `now`: seconds, null: as if no time were short.
    public (string What, object? About)? Click(string what, object? about, string typed = "", double? now = null)
    {
        var asked = Clicked(what, about, typed, now);
        if (asked is { } a) Trouble.Remove(a is { What: "set", About: SetTo to } ? to.Key : a.What is "connect" or "addhost" or "unhost" ? "computers" : Account is { } mine ? Of(mine) : "");
        return asked;
    }

    (string What, object? About)? Clicked(string what, object? about, string typed, double? now)
    {
        if (what is "yes" or "sure" or "gone" && now - _asked < wait) return null;
        if (what is "ask" or "do" or "part" && now is { } at) _asked = at;
        switch (what)
        {
            case "allsessions": AllSessions = true; break;
            case "unfold": (Account, Tile) = (about is Whose w && w == Account ? null : (Whose?)about, null); break;
            case "settings": (Settings, Asking, Typing) = (!Settings, null, false); More.Clear(); break;
            case "more":
                if (!More.Remove((string)about!)) More.Add((string)about!);
                (Asking, Typing) = (null, false);
                break;
            case "ask": Asking = (string?)about == Asking ? null : (string?)about; break;
            case "sure": Asking = null; return ("set", new SetTo((string)about!, true));
            case "part": (Asking, Typing) = (Part((string)about!), false); break; // with a computer
            case "gone": Asking = null; return ("unhost", about);
            case "ssh": (Asking, Typing, Tile) = (null, true, Tile == "rename" ? null : Tile); break;
            case "do" when about is "terminal": return ("terminal", Account);
            case "do": (Tile, Typing) = ((string?)about == Tile ? null : (string?)about, false); break;
            case "keep" when about is string { Length: > 0 }: Asking = null; break;
            case "keep": Tile = null; break;
            case "yes": // a removal is seen by the account going; until then its question stays
                Tile = about is "remove" ? Tile : null;
                return ((string)about!, Account);
            case "save" when Typing: Typing = false; return typed.Trim() is { Length: > 0 } host ? ("addhost", host) : null;
            case "save": Tile = null; return ("rename", new Renamed(Account!.Value, typed.Trim()));
            case "order": return ((Chip)about!).Rest is { Length: > 0 } rest ? ("set", new SetTo("providerOrder", rest)) : null;
            default:
                if (what == "connect") Settings = false; // it is asked under the accounts
                return (what, about);
        }
        return null;
    }

    /// How long, in seconds, what was looked at stays once the panel is left.
    public const double Stay = 6;
    double? _until;

    /// `away`: something else was clicked and the pointer has gone, while the panel stays. After a while the account that is unfolded
    /// folds, unless a name is being typed there. True: it has just folded.
    public bool Left(bool away, double now)
    {
        if (!away || Account == null || Tile == "rename") { _until = null; return false; }
        if (now <= (_until ??= now + Stay)) return false;
        (_until, Account, Tile) = (null, null, null);
        return true;
    }

    /// Esc: what is typed or asked is given up first, then the settings. False: there is nothing left but the panel.
    public bool Leave()
    {
        var asks = Tile is "rename" or "signin" or "remove";
        if (Typing || Asking != null || asks) (Typing, Asking, Tile) = (false, null, asks ? null : Tile);
        else if (Settings) Settings = false;
        else return false;
        return true;
    }
}

/// What is on its way, by name: quick at first, then ever slower, as everything here comes to rest. `now`: seconds.
public sealed class Ease(double now = 0, bool still = false)
{
    public readonly record struct Way(double Start, double Goal, double Since, double Takes);
    public double Now { get; set; } = now;
    public bool Still { get; set; } = still;
    public Dictionary<string, Way> Ways { get; } = [];
    /// How what is on its way comes to rest; another for one name; and how long what unfolds takes.
    public Func<double, double> Curve { get; init; } = Motion.Settle;
    public Dictionary<string, Func<double, double>> Curves { get; } = [];
    public double Unfolding { get; init; } = 0.2;
    /// What a new reading changes moves too: the meters, their figures, and the wash over an account that has just been switched to.
    public bool Rich { get; init; }
    /// The words that stood under a name before, for what rolls from them into the new ones.
    public Dictionary<string, (string Now, string Was)> Words { get; } = [];

    /// Where it is now, on its way to `goal`; `first`: where it comes from when it was never seen (null: it is there).
    public double To(string key, double goal, double takes = 0.2, double? first = null)
    {
        if (!Ways.TryGetValue(key, out var way)) way = new(first ?? goal, first ?? goal, Now - 9, takes);
        if (way.Goal != goal) way = new(At(way), goal, Now, takes);
        Ways[key] = way = Still ? new(goal, goal, Now - 9, takes) : way;
        return At(way, Curves.GetValueOrDefault(key));
    }

    /// `name`'s words are `now`: those they roll from and how far they are (null: they stand).
    public (string Was, double Part)? Roll(string name, string now, double takes)
    {
        if (Words.TryGetValue(name, out var w) && w.Now != now)
        {
            Words[name] = (now, w.Now);
            if (!Still) Ways["roll " + name] = new(0, 1, Now, takes);
        }
        else if (!Words.ContainsKey(name)) Words[name] = (now, now);
        if (!Ways.TryGetValue("roll " + name, out var way)) return null;
        var part = At(way);
        return part >= 1 ? null : (Words[name].Was, part);
    }

    public double At(Way w, Func<double, double>? curve = null) =>
        w.Start + (w.Goal - w.Start) * (curve ?? Curve)(Math.Min(1, Math.Max(0, (Now - w.Since) / w.Takes)));

    public bool Moving => Ways.Values.Any(w => Now - w.Since < w.Takes + 0.05);
}
