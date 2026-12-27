"""The macOS panel as a list of things to draw, and what a click does where.

It knows nothing of AppKit, so it is tested on any system. The words about accounts come from the backend, by the same
rules as on Windows. The look is the Windows panel's: everything is one bar, its figure first on it, large; what needs its
person comes first.
"""
from __future__ import annotations

from contextlib import contextmanager
from dataclasses import dataclass, field, replace
from types import SimpleNamespace

HERE, UNPLACED = "here", "any"
EDGE, WIDE, HEIGHT, SLAB = 13, 440, 640, 78  # the margin; the panel, whatever it shows; how long, at the left of a bar
LIST = WIDE - 2 * EDGE
HEAD, TITLE, FOOT = EDGE, 54, 46  # the space over the agents; over the accounts alone; the actions
TILE, TILE_TALL = 34, 38  # an account at rest
TAG = 25  # a window's short name has its own narrow column before its name
BAR, GAP = 32, 4  # every window is as tall as the next one, whatever it does
WORDS = {"wk": "week", "mo": "month"}
TITLES = {"claude": "Claude", "codex": "Codex", "grok": "Grok", "agy": "Antigravity"}

DARK = dict(back="#121213", card="#1C1C1E", edge="#1C1C1E", frame="#303034", text="#F4F4F5", soft="#C4C4CA", muted="#A2A2AA", faint="#6B6B73",
            core="#2B2B2F", other="#55555C", hot="#FFE08A", warn="#F2B344", ok="#46C98B", lamp="#F2B344", bad="#FF6B74",
            alarm="#FFC53D", on_alarm="#1A1400", trough="#202022", still="#2E2E31", on_slab="#17110D", on_fill="#F2F2F4",
            ok1="#1D5A40", warn1="#855A0B", bad1="#B3323D", ok0="#193428", warn0="#4B360F", bad0="#51222A",
            claude="#E58A66", codex="#F08FC0", grok="#B79BFF", agy="#79A8FF", switch="#1D5A40", knob="#FFFFFF", rest="#8A8A93",
            lift="#27272B", open="#3A3A40", box="#121213", line="#4A4A50")
LIGHT = dict(back="#F3F3F3", card="#FFFFFF", edge="#E3E3E6", frame="#D9D9DC", text="#1B1B1D", soft="#45454C", muted="#66666E", faint="#8E8E96",
             core="#E2E2E6", other="#B4B4BC", hot="#6B4000", warn="#945C00", ok="#1B7F55", lamp="#E09400", bad="#C42B3A",
             alarm="#FFC94D", on_alarm="#1A1400", trough="#FFFFFF", still="#E9E9EC", on_slab="#FFFFFF", on_fill="#45454C",
             ok1="#A6E0C2", warn1="#F6D183", bad1="#F4A5AA", ok0="#DAF1E5", warn0="#FBEBC8", bad0="#FADCDE",
             claude="#B4532F", codex="#B83A80", grok="#6E45C9", agy="#1F5FD0", switch="#2C8A60", knob="#FFFFFF", rest="#7E7E86",
             lift="#FFFFFF", open="#E9E9EC", box="#F2F2F2", line="#C4C4CA")

# The settings, in their groups: the name in the desktop's file, what the panel calls it, and what it says under that ("": what is so).
SETTINGS = ((("autoSwitch", "Auto-switch near a limit", ""),
             ("autoPrime", "Start each 5-hour limit right away", "so the next reset comes sooner"),
             ("browserFollowsAccount", "Switch the browser too", ""),
             ("autoProjectAccount", "Give folders their own account", "choose folders under each account")),
            (("showAgents", "Show what every agent runs", "stays on this computer"),
             ("takeTurns", "Run heavy tests in turn", "so agents don't slow this computer"),
             ("computers", "Run tests on other computers", "")),
            (("quotaNotifications", "Alert me about limits", "at 80%, when one is reached, when it resets"),
             ("launchAtLogin", "Start at login", "opens in the menu bar")))
BELONGS = {"codexLiveSwap": "Move open Codex windows too", "preserveRemoteControl": "Reconnect Remote Control in new terminals",
           "closeOldBrowserWindows": "Close the old account's windows"}
PART_OF = {"codexLiveSwap": "autoSwitch", "preserveRemoteControl": "autoSwitch", "providerOrder": "autoSwitch", "switchDelay": "autoSwitch",
           "browser": "browserFollowsAccount", "closeOldBrowserWindows": "browserFollowsAccount"}
UNFOLDS = ("autoSwitch", "browserFollowsAccount", "computers")
AT_FIRST = ("showAgents", "preserveRemoteControl", "closeOldBrowserWindows")  # on, where a file does not say
SURE = {"autoSwitch": "Moves only between your own accounts. Keep to each provider's terms.",
        "takeTurns": "Adds a short note to each CLI's own instructions file. Off takes it out again."}
TILES = (("terminal", "Terminal", "terminal"), ("folders", "Folders", "folder"), ("browser", "Browser", "globe"),
         ("rename", "Rename", "character.cursor.ibeam"), ("signin", "Sign in", "key"), ("remove", "Remove", "trash"))


@dataclass
class Scene:
    """`ops`: ("rect", x, y, w, h, radius, fill, line), ("bar", the same, parts) with each part (x, y, w, h, fill) cut to its
    round corners (a sixth: its own), ("dash", x, y, w, h, radius, colour) an outline, ("line", x, y, x2, y2, width, colour), ("text", x, baseline, text, size, bold, colour), bold 2 the heaviest, ("fade", x, y, w, h, colour, how strong) and ("icon", centre x, centre y, size,
    name, colour); y goes down. `hits`: (x, y, w, h, what, about). `parts`: each thing that keeps its look when it moves, (key, the
    window it is of, y, its first and last op); `trips`: the windows at work on other computers, by key: how that stands, its CLI,
    its bar and its cores, as (x, y, w, h). `pieces`: what each part is to the list's end (`Deck`), by key: (its height, whether it
    is a heading, which slice of it is its edge, "busy", "late" or "idle" for a window). `field`: where something is typed, as (its
    part's key, x, y, w, h, size, what stands in it, what it asks for). `ends`: the last part of all that has unfolded. `below`: where
    the settings begin, (y, how many ops, hits and parts are before them)."""
    ops: list = field(default_factory=list)
    hits: list = field(default_factory=list)
    height: float = 0
    parts: list = field(default_factory=list)
    trips: dict = field(default_factory=dict)
    pieces: dict = field(default_factory=dict)
    ends: dict = field(default_factory=dict)
    field: tuple | None = None
    below: tuple | None = None

    def rect(self, x, y, w, h, r, fill, line=None):
        self.ops.append(("rect", x, y, w, h, r, fill, line))

    def at(self, x, y):
        """What a click at a point does: the last put there wins."""
        return next(((what, about) for a, b, w, h, what, about in reversed(self.hits) if a <= x < a + w and b <= y < b + h), None)


class Shown:
    """What the person has unfolded, and what a click there does. `account`: whose actions show, (CLI, number); `tile`: which of them
    has unfolded or taken the tiles' place; `more`: the settings that are unfolded; `asking`: the one that needs a yes; `typing`:
    a computer's address is typed; `trouble`: what went wrong, (why, when) by what it is about, a setting's name or ("account", CLI,
    number), until that is asked for again; `strip`: how the accounts stood when the
    settings opened, for they stay so meanwhile. `wait`: how long, in seconds, a question that has just come takes no answer, for
    the second click of a double click may land on it."""

    def __init__(self, wait=0.6):
        self.wait, self.asked = wait, -9.0
        self.account = self.tile = self.asking = self.strip = None
        self.trouble = {}
        self.settings, self.typing, self.more = False, False, set()

    def shows(self, about) -> bool:
        """Whether what this is about is there to be seen."""
        if about[0] == "account":
            return self.account == about[1:]
        return self.settings and (about not in PART_OF or PART_OF[about] in self.more)

    def click(self, what, about, typed="", now=None) -> tuple | None:
        """What there is to do now, as (what, about); None: something has only unfolded or folded. `now`: seconds."""
        asked = self.clicked(what, about, typed, now)
        if asked:
            self.trouble.pop(asked[1][0] if asked[0] == "set" else "computers" if asked[0] in ("connect", "addhost", "unhost") else ("account", *(self.account or ())), None)
        return asked

    def clicked(self, what, about, typed, now):
        if what in ("yes", "sure", "gone") and now is not None and now - self.asked < self.wait:
            return None
        if what in ("ask", "do", "part") and now is not None:
            self.asked = now
        if what == "unfold":
            self.account, self.tile = None if about == self.account else about, None
        elif what == "settings":
            self.settings, self.asking, self.typing, self.more = not self.settings, None, False, set()
        elif what == "more":
            self.more ^= {about}
            self.asking, self.typing = None, False
        elif what == "ask":
            self.asking = None if about == self.asking else about
        elif what == "sure":
            self.asking = None
            return "set", (about, True)
        elif what == "part":  # with a computer
            self.asking, self.typing = (what, about), False
        elif what == "gone":
            self.asking = None
            return "unhost", about
        elif what == "ssh":
            self.asking = None
            self.typing, self.tile = True, None if self.tile == "rename" else self.tile
        elif what == "do" and about != "terminal":
            self.tile, self.typing = None if about == self.tile else about, False
        elif what == "do":
            return "terminal", self.account
        elif what == "keep" and about:
            self.asking = None
        elif what == "keep":
            self.tile = None
        elif what == "yes":  # a removal is seen by the account going; until then its question stays
            self.tile = self.tile if about == "remove" else None
            return about, self.account
        elif what == "save" and self.typing:
            self.typing = False
            return ("addhost", typed.strip()) if typed.strip() else None
        elif what == "save":
            self.tile = None
            return "rename", (*self.account, typed.strip())
        elif what == "order":
            return ("set", ("providerOrder", about[2])) if about[2] else None
        else:
            if what == "connect":  # it is asked under the accounts
                self.settings = False
            return what, about
        return None

    def leave(self) -> bool:
        """Esc: what is typed or asked is given up first, then the settings. False: there is nothing left but the panel."""
        if self.typing or self.asking or self.tile in ("rename", "signin", "remove"):
            self.typing, self.asking = False, None
            self.tile = None if self.tile in ("rename", "signin", "remove") else self.tile
        elif self.settings:
            self.settings = False
        else:
            return False
        return True


class Ease:
    """What is on its way, by name: quick at first, then ever slower, as everything here comes to rest. `now`: seconds."""

    def __init__(self, now=0.0, still=False):
        self.now, self.still, self.ways = now, still, {}

    def __call__(self, key, goal, takes=0.2, first=None):
        """Where it is now, on its way to `goal`; `first`: where it comes from when it was never seen (None: it is there)."""
        way = self.ways.get(key) or ((goal if first is None else first,) * 2 + (self.now - 9, takes))
        if way[1] != goal:
            way = (self.at(way), goal, self.now, takes)
        self.ways[key] = way = (goal, goal, self.now - 9, takes) if self.still else way
        return self.at(way)

    def at(self, way):
        start, goal, since, takes = way
        return start + (goal - start) * (1 - (1 - min(1, max(0, (self.now - since) / takes))) ** 3)

    def moving(self) -> bool:
        return any(self.now - since < takes + 0.05 for _, _, since, takes in self.ways.values())


def ticker(seconds: float) -> str:
    s = max(0, int(seconds))
    return f"{s // 3600}:{s // 60 % 60:02}:{s % 60:02}" if s >= 3600 else f"{s // 60}:{s % 60:02}"


def age(seconds: float) -> str:
    """"4m", "7h", "3d"; nothing under a minute."""
    return "" if seconds < 60 else f"{int(seconds // 60)}m" if seconds < 3600 else f"{int(seconds // 3600)}h" if seconds < 86400 else f"{int(seconds // 86400)}d"


def overdue(run: dict, now: float) -> bool:
    est = run.get("estimate")
    return not run.get("waiting") and bool(est) and now - run["started"] - est > max(30, est * 0.25)


def workers_of(run: dict) -> int:
    return 0 if run.get("waiting") else run.get("workers") or max(1, run.get("cores") or 0)


def name_of(w: dict) -> str:
    return w.get("name") or (w.get("folder") or "").rstrip("/").rsplit("/", 1)[-1] or TITLES.get(w["cli"]) or "Your terminal"


def key_of(w: dict) -> str:
    return f"{w['cli']}:{w.get('session') or w.get('pid') or w.get('folder')}:{w.get('pid')}"


def state_of(w: dict) -> str:
    return {"busy": "working", "waiting": "waiting for you", "": "open"}.get(w.get("status"), "idle")


def since(w: dict, now: float) -> str:
    return age(now - w["since"]) if w.get("since") else ""


def needing(view: dict) -> list[dict]:
    """The windows that wait for their person: stopped at a limit first, then those with a question."""
    windows = view.get("windows") or []
    return [w for w in windows if w.get("stopped")] + [w for w in windows if not w.get("stopped") and w.get("status") == "waiting"]


def known(view: dict, run: dict) -> bool:
    """A computer that does not answer says nothing true about its runs any more."""
    return next((m.get("up") for m in view["machines"] if m["id"] == run["machine"]), True) is not False


def weave(first, rest) -> list:
    """`first`, and each of `rest` that is not among them after the one it follows in `rest`. The Windows app has the same rules
    (Arrangement.cs)."""
    out, rest = list(dict.fromkeys(first)), list(rest)
    for i, x in enumerate(rest):
        if x not in out:
            out.insert(out.index(rest[i - 1]) + 1 if i else 0, x)
    return out


def arranged(items, key, saved) -> list:
    """The order the person has dragged things into; what was never dragged keeps the order it comes in."""
    items = list(items)
    keys = [key(x) for x in items]
    order = weave([k for k in saved or [] if k in keys], keys)
    return sorted(items, key=lambda x: order.index(key(x)))


def accounts_in(groups, order: dict | None) -> list[dict]:
    """The accounts as they were arranged: the one in use always first in its app's row."""
    order = order or {}
    return [{**g, "accounts": sorted(arranged(sorted(g["accounts"], key=lambda a: a["number"]), lambda a, cli=g["cli"]: f"{cli}:{a['number']}", order.get("accounts")),
                                     key=lambda a: not a["active"])} for g in arranged(groups, lambda g: g["cli"], order.get("apps"))]


def machines_in(view: dict) -> list[dict]:
    """The other computers first, this one last, unless they were dragged elsewhere (`order`), whatever each is doing."""
    return arranged(sorted(view.get("machines") or [], key=lambda m: m["id"] == HERE), lambda m: m["id"], view.get("order"))


def steps(by: float, before: list, after: list) -> int:
    """How many places something has moved that was dragged `by` this far: past each neighbour once it is over half of it, or over
    this much of a tall one. The neighbours' sizes, the nearest first."""
    n, passed = 0, 0.0
    for size in before if by < 0 else after:
        size = min(size, 120)
        if abs(by) <= passed + size / 2:
            break
        passed += size
        n += 1
    return -n if by < 0 else n


class Hold:
    """What is in the hand: an account's tile ("tile"), an app's row ("row") or a computer ("machine"). `start`: where the pointer took
    it; `top`: where it stood; `keys`: how they all stood, `sizes` how tall (or wide) each is; `now`: how they stand. A CLI in the
    settings' strip ("order") moves as a tile does."""

    def __init__(self, kind, key, start, top, keys, sizes, cli=None):
        self.kind, self.key, self.start, self.top, self.keys, self.sizes, self.cli = kind, key, start, top, list(keys), list(sizes), cli
        self.now, self.by = list(keys), 0.0

    def to(self, by: float) -> bool:
        """It is this far from where it was taken. True: the others have to make room."""
        self.by, i = by, self.keys.index(self.key)
        keys = [k for k in self.keys if k != self.key]
        keys.insert(i + steps(by, self.sizes[:i][::-1], self.sizes[i + 1:]), self.key)
        changed, self.now = keys != self.now, keys
        return changed

    @property
    def moved(self) -> bool:
        return self.now != self.keys


def take(state: dict, scene: Scene, what, about, start, now_at, at: dict) -> Hold | None:
    """Takes hold of what the pointer went down on at `start`, it being at `now_at` by now. None: it has no other place to go to.
    `at`: the tiles' places."""
    stands = {key: y for key, _, y, _, _ in scene.parts}
    if what == "order" and about[1]:
        chips = [h for h in scene.hits if h[4] == "order" and h[5][1]]
        if len(chips) > 1:
            return Hold("order", about[0], start, next(h[0] for h in chips if h[5][0] == about[0]), [h[5][0] for h in chips], [h[2] for h in chips])
    if what in ("tile", "account", "unfold") and state.get("strip", state.get("view")):
        cli, number = about
        groups = state.get("accounts") or []
        accounts = next((g["accounts"] for g in groups if g["cli"] == cli), [])
        rest = [a["number"] for a in accounts if not a["active"]]
        if number in rest and len(rest) > 1 and (abs(now_at[0] - start[0]) > abs(now_at[1] - start[1]) or len(groups) < 2):
            return Hold("tile", number, start, at[cli, number][0], rest, [at[cli, n][1] + 4 for n in rest], cli)
        if len(groups) > 1 and "a" + cli in stands:
            return Hold("row", cli, start, stands["a" + cli], [g["cli"] for g in groups], [TILE_TALL + 4] * len(groups))
    if what == "machine":
        ids = [m["id"] for m in machines_in(state["view"])] if state.get("view") else []
        if len(ids) > 1 and about in ids and all("m" + i in stands for i in ids):
            tops = [stands["m" + i] for i in ids] + [scene.height]
            return Hold("machine", about, start, stands["m" + about], ids, [b - a for a, b in zip(tops, tops[1:])])
    return None


def in_hand(order: dict, hold: Hold | None) -> dict:
    """The order while something is in the hand, and what to save once it is let go: what is not there just now keeps its place."""
    if hold is None or hold.kind == "order":
        return order
    name = {"tile": "accounts", "row": "apps", "machine": "machines"}[hold.kind]
    keys = [f"{hold.cli}:{n}" for n in hold.now] if hold.kind == "tile" else hold.now
    return {**order, name: weave(keys, order.get(name) or [])}


def lifted(scene: Scene, hold: Hold | None, look: dict) -> Scene:
    """The list with a gap where that belongs which is in the hand; of a computer, what runs on it is still there, faintly."""
    if hold is None or hold.kind in ("tile", "order"):
        return scene
    head, ops, inside = ("a" if hold.kind == "row" else "m") + hold.key, list(scene.ops), False
    for key, _, _, first, last in sorted(scene.parts, key=lambda p: p[2]):
        inside = key == head or inside and hold.kind == "machine" and key[0] in "hrw"
        if inside:
            ops[first:last] = [("rect", 0, 0, 0, 0, 0, None, None) if key == head else faded(op, look["back"], 0.35) for op in scene.ops[first:last]]
    return replace(scene, ops=ops)


def faded(op: tuple, ground: str, part: float) -> tuple:
    """The same in paler colours."""
    pale = lambda v: mix(v, ground, part) if isinstance(v, str) and len(v) == 7 and v[0] == "#" else v
    if op[0] == "text":  # its words may look like a colour
        return (*op[:-1], pale(op[-1]))
    if op[0] == "bar":
        return (*(pale(v) for v in op[:-1]), tuple(tuple(pale(v) for v in p) for p in op[-1]))
    return tuple(pale(v) for v in op)


def ghost(scene: Scene, hold: Hold | None, y: float, look: dict) -> list:
    """What is in the hand, drawn at `y`: on a ground of its own, for it passes over the others."""
    if hold is None or hold.kind in ("tile", "order"):
        return []
    key = ("a" if hold.kind == "row" else "m") + hold.key
    part = next((p for p in scene.parts if p[0] == key), None)
    if part is None:
        return []
    tall = scene.pieces[key][0]
    ground = ("rect", EDGE - 3, y - 3, LIST + 6, tall + 6, 12, look["back"], None) if hold.kind == "row" else ("rect", EDGE - 9, y - 2, LIST + 18, tall + 6, 9, look["trough"], look["still"])
    return [ground, *(shifted(op, y - part[2]) for op in scene.ops[part[3]:part[4]])]


def plan(view: dict, now: float) -> list[dict]:
    """What is shown, top to bottom: windows that need their person, every computer with what runs on it, and what
    waits for a computer. The windows that run nothing are on this one too, and simply go on under what runs on it."""
    windows, machines = view.get("windows") or [], view.get("machines") or []
    need = needing(view)
    blocks = [dict(kind="need", window=w) for w in need]
    runs = [(w, r) for w in windows for r in w.get("runs") or []]

    def lines(place, here):
        """One line a window: what is late, else what has run longest."""
        groups: dict = {}
        for w, r in here:
            groups.setdefault(key_of(w), []).append((w, r))
        out = []
        for k, g in sorted(groups.items(), key=lambda x: min(r["started"] for _, r in x[1])):
            g.sort(key=lambda x: (not overdue(x[1], now), bool(x[1].get("waiting")), x[1]["started"]))
            out.append(dict(key=place + "|" + k, window=g[0][0], run=g[0][1], more=[r for _, r in g[1:]], workers=sum(workers_of(r) for _, r in g)))
        return out

    ids = {m["id"] for m in machines}
    rest = {key_of(w): w for w in windows if not w.get("runs") and w not in need}  # one line each, whatever two sources say of it
    home = next((m for m in machines if m["id"] == HERE), machines[0] if machines else None)
    for m in machines_in(view):
        here = [(w, r) for w, r in runs if r["machine"] == m["id"] or m is home and r["machine"] != UNPLACED and r["machine"] not in ids]
        at_work = {key_of(w) for w, r in here if not r.get("waiting") and r.get("phase") != HOME} | ({k for k, w in rest.items() if w.get("status") == "busy"} if m is home else set())
        blocks.append(dict(kind="machine", machine=m, lines=lines(m["id"], here), working=len(at_work), home=m is home, windows=list(rest.values()) if m is home else []))
    if queued := [(w, r) for w, r in runs if r["machine"] == UNPLACED]:
        blocks.append(dict(kind="next", title="Up next", lines=lines("", queued)))
    if rest and not home:
        blocks.append(dict(kind="rest", windows=list(rest.values())))
    return blocks


def out(view: dict, now: float) -> dict:
    """The lines of the work that is on other computers, by key."""
    how = trips(view, now)
    return {line["key"]: line for b in plan(view, now) if b["kind"] == "machine" for line in b["lines"] if how.get(line["key"]) in OUT}


def homing(view: dict, lines: list[dict]) -> dict:
    """The view with `lines` still in it: their work is over, but their workers are not back yet."""
    windows = list(view.get("windows") or [])
    for line in lines:
        runs = [{**r, "phase": HOME} for r in (line["run"], *line["more"]) if not r.get("waiting")]
        i = next((i for i, w in enumerate(windows) if key_of(w) == key_of(line["window"])), None)
        if i is None:
            windows.append({**line["window"], "runs": runs})
        else:
            windows[i] = {**windows[i], "runs": [*(windows[i].get("runs") or []), *runs]}
    return {**view, "windows": windows}


def gb(n: float) -> str:
    return f"{n / 2**40:.2f} TB" if n >= 1000 * 2**30 else f"{n / 2**30:.1f} GB"


def disk_of(m: dict, tight=False) -> str:
    return f"{'' if tight else 'disk '}{gb(m['diskFree'])} free" if m.get("diskTotal") else ""


def ram_of(m: dict, tight=False) -> str:
    """`tight`: where the longer words have no room."""
    return f"RAM {m['ramUsed'] / 2**30:.1f}{'/' if tight else ' of '}{m['ramTotal'] / 2**30:.0f} GB" if m.get("ramTotal") else ""


GOING, THERE, RETURNING, HOME = "going", "there", "returning", "home"  # home: over, and its workers are flying back
OUT = (THERE, RETURNING)


def trip(line: dict, home: bool) -> str | None:
    """How a window's work stands with another computer: on its way there, at work there, or on its way back."""
    runs = [r for r in (line["run"], *line["more"]) if not r.get("waiting")]
    if home or not runs:
        return None
    if all(r.get("phase") == HOME for r in runs):
        return HOME
    if all(r.get("phase") in ("Sending", "Setting up", "Getting ready") for r in runs):
        return GOING
    return RETURNING if all(r.get("phase") == "Bringing results back" for r in runs) else THERE


def trips(view: dict, now: float) -> dict:
    """How each window's work on other computers stands, by the key of its line."""
    return {line["key"]: how for b in plan(view, now) if b["kind"] == "machine"
            for line in b["lines"] if (how := trip(line, b["home"] or not b["machine"].get("up")))}


def journey(run: dict, where: str, fits) -> str:
    """Where its work is between the computers, in the longest words that fit."""
    says = {"Sending": (f"sending to {where}", f"to {where}", "sending"), "Bringing results back": ("bringing results back", "coming back")}.get(run["phase"], ("setting up",))
    return next((s for s in says if fits(s)), says[-1])


def cores(machine: dict, lines: list[dict]) -> list[str | None]:
    return [cli for cli, _, _ in owners(machine, lines)]


def owners(machine: dict, lines: list[dict], fresh=frozenset(), due=frozenset()) -> list[tuple]:
    """Which CLI each core works for, one at least for each window and no more than it was given; "other" for the rest of the
    load, None for a core at rest; with the window's key, and whether the core is only kept for what is still on its way.
    `fresh`: windows whose workers have only just come: all of them are shown at work."""
    lines = [x for x in lines if x["workers"] > 0 and x.get("trip") != HOME]
    count = machine.get("cores") or 0
    each = max(1, -(-count // 32))  # of a bigger processor, each mark stands for several
    n = -(-count // each)
    given = [-(-x["workers"] // each) for x in lines][:n]
    who = [(x["window"]["cli"], x.get("key"), x.get("trip") in (GOING, RETURNING) or x.get("key") in due) for x in lines][:n]
    idle = {x.get("key") for x in lines if x.get("trip") in (GOING, RETURNING)}  # those still flying count as at work: nothing moves aside when they land
    busy = round((machine.get("cpu") or 0) / 100 * n)
    has = [g if held or key in fresh else 1 for g, (_, key, held) in zip(given, who)]
    left = busy - sum(k for k, (_, key, _) in zip(has, who) if key not in idle)
    while left > 0:
        before = left
        for i, g in enumerate(given):
            if left > 0 and has[i] < g:
                has[i] += 1
                left -= 1
        if left == before:
            break
    lit = [c for c, k in zip(who, has) for _ in range(k)][:n]
    lit += [("other", None, False)] * (busy - sum(key not in idle for _, key, _ in lit))
    return (lit + [(None, None, False)] * (n - len(lit)))[:n]


def low_lane(a) -> int:
    """An app with one limit has it where every other one has that limit: the week below (1), five hours above (0)."""
    return int(len(a["meters"]) == 1 and a["meters"][0].get("kind") != "5h")


class Painter:
    """Lays the panel out. `measure(text, size, bold)`: how wide a text is; `opened`: what the person unfolded."""

    def __init__(self, measure, look: dict, now: float, opened=frozenset(), emails=None, fresh=frozenset(), due=frozenset()):
        self.fresh, self.due = fresh, due  # windows whose workers have just come to another computer; and those still flying there
        self.measure, self.c, self.now, self.opened, self.emails = measure, look, now, opened, emails or {}
        self.s, self.held = Scene(), None  # `held`: the account whose tile is in the hand
        self.shown, self.state, self.ease, self.hold = Shown(), {}, Ease(still=True), None  # `hold`: the CLI in the hand, in the settings

    def text(self, x, baseline, text, size, colour, bold=False, room=None) -> float:
        """Draws a text, cut to `room` with "…", and gives its width."""
        width = self.measure(text, size, bold)
        if room is not None and width > room:
            while text and width > room:
                text = text[:-1].rstrip()
                width = self.measure(text + "…", size, bold)
            text = text + "…" if text else ""
            width = width if text else 0
        if text:
            self.s.ops.append(("text", x, baseline, text, size, bold, self.c.get(colour, colour)))
        return width

    def shrink(self, x, baseline, text, size, colour, bold, room):
        """A text shown whole: in smaller letters where it would not fit."""
        width = self.measure(text, size, bold)
        size = size if width <= room else size * room / width
        while size > 4 and self.measure(text, size, bold) > room + 0.5:  # small letters stand further apart
            size -= 0.2
        self.text(x, baseline, text, size, colour, bold)

    def cli(self, win) -> str:
        """Its CLI's colour; grey for a check typed in a plain terminal."""
        return self.c.get(win["cli"], self.c["soft"])

    def tint(self, win, part=0.2) -> str:
        return mix(self.cli(win), self.c["card"], part)

    def bar(self, x, y, w, h, parts, ground="card"):
        self.s.ops.append(("bar", x, y, w, h, 9, self.c.get(ground, ground), self.c["edge"] if self.c["edge"] != self.c["card"] else None, tuple(p for p in parts if p[2] > 0)))

    # ---- Accounts ----

    def fill(self, a, pct, strong) -> str:
        return self.c["still"] if a["disabled"] else self.c[("bad" if pct >= 95 else "warn" if pct >= 80 else "ok") + ("1" if strong else "0")]

    def address(self, a, x, base, size, colour, bold, room, below=0):
        """The whole of it, always: in smaller letters, or on two lines, where one has no room."""
        if below:
            self.shrink(x, base, a["name"], size, colour, bold, room)
            self.shrink(x, base + below, a["from"].strip(), size, colour, bold, room)
        else:
            self.shrink(x, base, a["name"] + a["from"], size, colour, bold, room)

    def account(self, cli, a, x, y, w) -> float:
        """One account: a bar as full as the limit closest to running out. In use it is tall and in full colour."""
        strong, h = a["active"], 32
        pct = max((m.get("pct") if m.get("pct") is not None else -1 for m in a["meters"]), default=-1)
        figure, off = "–" if pct < 0 else f"{pct:.0f}%", a["disabled"]
        ink = "muted" if off or pct < 0 or a["stale"] else "text"
        whole, right = a["name"] + a["from"], x + w - 12
        nx = x + (24 + max(self.measure(t, 27, 2) for t in (figure, "88%")) if strong else 24 + self.measure("100%", 15, 2))
        wide = self.measure(whole, 14 if strong else 13, strong)
        wrong = not strong and (a["disabled"] or a["stale"] or a.get("odd")) and a["under"]  # told whatever else gives way
        two = wide * 0.92 > right - nx or bool(wrong) and wide * 0.94 + 10 + self.measure(a["under"][-1], 12, False) > right - nx
        h = (78 if two else 62) if strong else 48 if two else h
        self.bar(x, y, w, h, [(x, y, max(3, w * min(100, pct) / 100) if pct > 0 else 0, h, self.fill(a, pct, a["active"]))], "trough")
        whose = cli, a["number"]
        self.s.hits.append((x, y, w, h, "unfold" if a["active"] or whose == self.shown.account else "account", whose))
        self.text(x + 12, middle(y + h / 2, 27 if strong else 15), figure, 27 if strong else 15, ink, 2)
        if strong:
            self.address(a, nx, y + (24 if two else 27), 14, "muted" if off else "text", True, right - nx, 17 if two else 0)
            until = [f"{WORDS.get(m['kind'], m['kind'])} resets {m['until']}".strip() for m in a["meters"] if m.get("until")] if whose == self.shown.account else []
            says = [" · ".join([*([a["hot"]] if a.get("hot") else []), *until]), " · ".join(until)] if until else []
            under = next((u for u in (*says, *a["under"]) if self.measure(u, 12, False) <= right - nx), "")
            hot = a.get("hot") or ""  # a model's own limit about to stop it: the warning in the line
            if hot and hot in under:
                before, after = under.split(hot, 1)
                nx += self.text(nx, y + h - 17, before, 12, "on_fill")
                nx += self.text(nx, y + h - 17, hot, 12, "hot")
                under = after
            self.text(nx, y + h - 17, under, 12, "on_fill")
            return y + h
        base = middle(y + (h / 2 if not two else 16), 13)
        # The whole address comes first; beside it what there is room for.
        full = self.measure(a["from"].strip() if two else whole, 13, False) * (1 if two else 0.94)
        under = next((u for u in a["under"] if nx + full + 10 + self.measure(u, 12, False) <= right), a["under"][-1] if wrong and not two else "")
        if two:
            self.text(right - self.measure(under, 12, False), base + 17, under, 12, "muted" if off else "soft")
        elif under:
            wide = self.measure(under, 12, False)
            self.text(right - wide, base, under, 12, "muted" if off else "hot" if under == a.get("hot") else "soft")
            right -= wide + 10
        self.address(a, nx, base, 13, "muted" if off else "soft", False, right - nx, 17 if two else 0)
        return y + h

    def accounts(self, groups, x, y) -> float:
        for g in groups:
            for i, a in enumerate(g["accounts"]):
                with self.part(f"a{g['cli']}{a['number']}", None, y, edge=30 if i == 0 else 6) as p:
                    if i == 0:
                        self.text(x + 1, y + 16, TITLES[g["cli"]], 14, g["cli"], True)
                        y += 24
                    y = p.end = self.account(g["cli"], a, x, y, LIST)
                y = self.actions(g["cli"], a, x, y + 5, LIST, 5)
            y += 9
        return y - 9

    def strip(self, groups, x, y, w, at) -> float:
        """Every account, a row for each app: the one that is told in full, with both its limits, and each other one a tile whose
        two columns show the same. `at`: where each is just now (`places`; between two of them while it moves)."""
        for g in groups:
            told = max(g["accounts"], key=lambda a: at[g["cli"], a["number"]][2])
            held = next((a for a in g["accounts"] if (g["cli"], a["number"]) == self.held), None)
            with self.part("a" + g["cli"], None, y, TILE_TALL, edge=TILE_TALL / 2 - EDGE_TALL / 2):
                for a in sorted(g["accounts"], key=lambda a: a is held):
                    dx, wide, full = at[g["cli"], a["number"]]
                    if a is held:  # over the others
                        self.s.rect(x + dx - 3, y, wide + 6, TILE_TALL, 11, self.c["back"])
                    part = 1.0 if len(g["accounts"]) == 1 else min(1.0, max(0.0, (wide - TILE) / 150))
                    self.tile(g["cli"], a, x + dx, y, wide, full or wide, part, a is told)
            y += TILE_TALL + 4
            for a in g["accounts"]:
                y = self.actions(g["cli"], a, x, y, w, 4)
        return y + 5 if groups else y

    def tile(self, cli, a, x, y, w, full, part, told):
        """`part`: 0 a tile, 1 told in full; between them the columns empty as the lanes fill. `full`: how wide it is, told."""
        n, h, off, parts = len(a["meters"]), TILE_TALL, a["disabled"], []
        idle = 1 - part if off or a.get("wrong") else 0  # one that cannot be used is no more than an outline, struck through
        ground = mix(self.c["back"], self.c["trough"], idle)
        known = [m for m in a["meters"] if m.get("pct") is not None]
        plain = known and not a.get("wrong")
        if part < 0.45 and plain:
            c, each, high = 1 - part / 0.45, max(1, (w - 6 - 2 * (n - 1)) / n), h - 6
            for i, m in enumerate(a["meters"]):
                if m.get("pct") is None:
                    continue
                pct, left = min(100, m["pct"]), x + 3 + i * (each + 2)
                top = y + 3 + min(high - 3, high * (1 - pct / 100))
                if off:
                    parts.append((left, top, each, 2, mix(self.c["muted"], ground, c * 0.5)))
                    continue
                fill = self.lane_fill(a, pct) if a["active"] or pct < 95 else self.fill(a, pct, False)
                parts += [(left, top, each, y + 3 + high - top, mix(fill, self.c["trough"], c), 3),
                          (left, top, each, 2, mix(self.c["bad" if pct >= 95 else "warn" if pct >= 80 else "ok"], self.c["trough"], c))]
        lane, c = h / max(2, n), max(0.0, (part - 0.1) / 0.9)
        for i, m in enumerate(a["meters"], low_lane(a)):
            if c and m.get("pct"):
                parts.append((x, y + i * lane + (0.5 if i else 0), max(3, w * min(100, m["pct"]) / 100 * c), lane - 0.5, mix(self.lane_fill(a, m["pct"]), self.c["trough"], c)))
        self.bar(x, y, w, h, parts, ground)
        if idle:
            self.s.ops.append(("dash", x, y, w, h, 9, mix(self.c["faint"], self.c["back"], idle)))
            if off and plain and part < 0.45:
                self.s.ops.append(("line", x + 8, y + h - 13, x + w - 8, y + 8, 1.5, mix(self.c["muted"], ground, 1 - part / 0.45)))
        self.s.hits.append((x, y, w + 4, h, "unfold" if told else "tile", (cli, a["number"])))
        if part < 0.45 and not plain:
            mark, ink = ("!", "hot") if a.get("wrong") else ("–", "muted")
            self.text(x + (w - self.measure(mark, 15, True)) / 2, middle(y + h / 2, 15), mark, 15, mix(self.c[ink], self.c["trough"], 1 - part / 0.45), True)
        if a["active"] and not told:
            self.s.rect(x + 0.75, y + 0.75, max(0, w - 1.5), h - 1.5, 8.25, None, self.c["text"])
        if (seen := max(0.0, (c - 0.55) / 0.45)) > 0:
            before = len(self.s.ops)
            self.lanes(cli, a, x, y, full, told, lambda name: mix(self.c[name], self.c["trough"], min(1, seen)))
            # What the tile has not reached yet is not there.
            self.s.ops[before:] = [op for op in self.s.ops[before:] if op[0] != "text" or op[1] + self.measure(op[3], op[4], op[5]) <= x + w]

    def lane_fill(self, a, pct) -> str:
        """Red says it is used up; of one at rest it need not shout."""
        return self.fill(a, pct, True) if a["active"] or a["disabled"] else mix(self.fill(a, pct, True), self.fill(a, pct, False), 0.5)

    def lanes(self, cli, a, x, y, w, told, ink):
        """Its figures first, one for each limit; then whose it is and when they start anew."""
        n, h, off, right, tx = len(a["meters"]), TILE_TALL, a["disabled"], x + w - 12, x + 92
        first, second = y + 15.5, y + 32.5
        low = low_lane(a) == 1
        base = [second if low else first, second]
        for i, m in enumerate(a["meters"][:2]):
            pct = m.get("pct")
            self.text(x + 12, base[i], "–" if pct is None else f"{pct:.0f}%", 14 if pct is None or pct < 99.5 else 12.5, ink("muted" if off or pct is None else "text"), 2)
            self.text(x + 57, base[i], WORDS.get(m["kind"], m["kind"]), 12, ink("muted" if off else "soft"))
        name = self.measure(TITLES[cli], 13, True)
        self.text(tx, first, TITLES[cli], 13, ink("text"), True)
        whole = a["name"] + a["from"]
        # In words, or, where a line has no room for them, all as the time alone.
        brief = ["" if m["left"] == "ready" else m["left"] for m in a["meters"]]
        said = [t and ("back in " if (m.get("pct") or 0) >= 99.5 else "resets in ") + t for t, m in zip(brief, a["meters"])]
        if open_ := self.shown.account == (cli, a["number"]):  # the time itself, once its person has asked for more
            brief = [m.get("until") or "" for m in a["meters"]]
            said = [t and "resets " + t for t in brief]
        last, address = right, self.measure(whole, 13, False)
        if told and not a["active"]:
            wide = self.measure("Switch", 12, True) + 16
            left, top = x + w - wide - 8, y + (h - 26) / 2
            quiet = off or a.get("wrong")  # to one that cannot be used now it is there, but does not invite
            self.s.rect(left, top, wide, 26, 5, None if quiet else ink("text"), ink("faint") if quiet else None)
            self.text(left + 8, middle(y + h / 2, 12), "Switch", 12, ink("soft" if quiet else "back"), True)
            self.s.hits.append((left, top, wide, 26, "account", (cli, a["number"])))
            last = left - 7
        room = last - tx - 10
        # What is out of the ordinary: all of it, or the most telling part.
        meta = a.get("meta") or a.get("hot") or ""
        says = (meta, *meta.split(" · ")[1:], meta.split(" · ")[0])
        least = min(self.measure(t, 12, False) for t in says) + 9 if meta else 0
        fits = lambda t: self.measure(t[0], 12, False) <= room - (address if low else least + name) and (n == 1 or self.measure(t[1], 12, False) <= room - address)
        some = brief if open_ else [t and "in " + t for t in brief]
        rest, edge = said if fits(said) else some if a["active"] and fits(some) else brief, last
        if rest[0]:
            wide = self.measure(rest[0], 12, False)
            self.text(last - wide, base[0], rest[0], 12, ink("muted" if off else "on_fill"))
            edge = last - wide - 10
        extra = next((t for t in says if self.measure(t, 12, False) <= (last if low else edge) - tx - name - 9), "")
        used = self.text(tx + name + 9, first, extra, 12, ink("muted" if off else "hot"))
        if open_ and extra and extra == a.get("hot") and a.get("hotUntil"):
            when = f"resets {a['hotUntil']}"
            if tx + name + 9 + used + 5 + self.measure(when, 12, False) <= (last if low else edge):
                self.text(tx + name + 9 + used + 5, first, when, 12, ink("soft"))
        if not low:
            edge = last
            # The address comes before the time.
            if n > 1 and rest[1] and (a["active"] or address * 0.94 + 10 + self.measure(rest[1], 12, False) <= last - tx):
                wide = self.measure(rest[1], 12, False)
                self.text(last - wide, second, rest[1], 12, ink("muted" if off else "on_fill"))
                edge = last - wide - 10
        self.shrink(tx, second, whole, 13, ink("muted" if off else "text"), False, edge - tx)

    # ---- What unfolds ----

    def unfolds(self, key, open_, y, draw) -> float:
        """What belongs under something: `draw(y)` lays it out, in parts, and says where it ends. As much of it is there as has
        unfolded, and what stands below makes room."""
        if not open_ and key not in self.ease.ways:
            return y
        if (part := self.ease(key, float(open_), first=0.0)) <= 0:
            if not open_:  # folded for good
                del self.ease.ways[key]
            return y
        s, first, begun, hits = self.s, len(self.s.parts), len(self.s.ops), len(self.s.hits)
        end = draw(y)
        if part >= 1:
            s.ends[key] = s.parts[-1][0]
            return end
        edge, ops, parts = y + (end - y) * part, s.ops[begun:], s.parts[first:]
        del s.ops[begun:], s.parts[first:]
        for name, win, top, a, b in parts:
            tall, *rest = s.pieces.pop(name)
            if top >= edge:
                s.trips.get(name[1:], {}).pop("bar", None)
                continue
            mine = ops[a - begun:b - begun]
            s.parts.append((name, win, top, len(s.ops), len(s.ops) + (len(mine) if top + tall <= edge else 1)))
            s.ops += mine if top + tall <= edge else [("clip", 0, top, WIDE, edge - top, 0, mine)]
            s.pieces[name] = (min(tall, edge - top), *rest)
        s.hits[hits:] = [h for h in s.hits[hits:] if h[1] + h[3] <= edge]
        s.field = s.field if s.field and s.field[0] in s.pieces else None
        return edge

    def switch(self, key, on, x, y, small=False):
        """Around the middle (x, y); its knob glides."""
        w, h, r, kw, kh, kr = (36, 18, 6, 15, 12, 3.5) if small else (46, 22, 7, 20, 16, 4.5)
        at = self.ease("knob " + key, float(bool(on)), 0.16)
        ground, knob = mix(self.c["switch"], self.c["still"], at), mix(self.c["knob"], self.c["rest"], at)
        self.s.rect(x - w / 2, y - h / 2, w, h, r, ground)
        self.s.rect(x - w / 2 + 3 + (w - kw - 6) * at, y - kh / 2, kw, kh, kr, mix(knob, ground, 0.8) if small else knob)

    def icon(self, x, y, size, name, colour="text"):
        if name == "computer":  # the system's own is filled in where it has one colour
            w, h = size * 1.15, size * 0.78
            self.s.rect(x - w / 2, y - h / 2 - 1.5, w, h, 2, None, self.c[colour])
            self.s.ops.append(("line", x - w / 5, y + h / 2 + 1.5, x + w / 5, y + h / 2 + 1.5, 1.5, self.c[colour]))
            return
        self.s.ops.append(("icon", x, y, size, name, self.c[colour]))

    def lines(self, text, size, room, most=9) -> list[str]:
        """The text in lines of whole words."""
        out, words = [""], text.split()
        while words:
            if out[-1] and len(out) < most and self.measure(f"{out[-1]} {words[0]}", size, False) > room:
                out.append("")
            out[-1] = f"{out[-1]} {words.pop(0)}".strip()
        return out

    def words(self, key, text, x, y, room, colour, most=9, button=None) -> float:
        """A sentence of small letters, and beside it the button that answers it, ending at `button[0]`."""
        lines = self.lines(text, 12, room, most)
        tall = max(16 * len(lines), 30 if button else 0)
        with self.part(key, None, y, tall):
            for i, line in enumerate(lines):
                self.text(x, y + (tall - 16 * len(lines)) / 2 + 12 + 16 * i, line, 12, colour, room=room)
            if button:
                self.button(button[0], y + tall / 2, *button[1:])
        return y + tall

    def bar_of(self, key, x, y, w, h, name, says, what, about, *, on=None, icon=None, more=None, ground="card"):
        """A switch, what it switches, and what that means. `more`: whether what belongs to it shows; None: nothing does."""
        with self.part(key, None, y, h):
            self.bar(x, y, w, h, (), ground)
            self.s.hits.append((x, y, w, h, what, about))
            self.icon(x + SLAB / 2, y + h / 2, 15, icon) if icon else self.switch(key, on, x + SLAB / 2, y + h / 2)
            tx, room = x + SLAB + 14, w - SLAB - 14 - (14 if more is None else 40)
            self.text(tx, y + 16.5 if says else middle(y + h / 2, 13.6), name, 13.6, "text", True, room)
            if says:
                self.shrink(tx, y + 31, says, 12, "muted", False, room)
            if more is not None:
                self.icon(x + w - 19, y + h / 2, 10, "chevron.up" if more else "chevron.down", "muted")
                self.s.hits.append((x + w - 40, y, 40, h, "more", key[1:]))

    def one(self, key, x, y, w, name, what, about, *, on=None, icon=None, note="", cross=None, ground=True) -> float:
        """One of what has unfolded: on a bar of its own under an account, on none under a setting."""
        with self.part(key, None, y, 30):
            if ground:
                self.bar(x, y, w, 30, (), "lift")
            if what:
                self.s.hits.append((x, y, w, 30, what, about))
            if on is not None:
                self.switch(key, on, x + SLAB / 2, y + 15, True)
            elif icon:
                self.icon(x + SLAB / 2, y + 15, 12, icon)
            tx, right, size = x + SLAB + 14, x + w - (40 if cross else 14), 13.6 if ground else 13
            used = self.text(tx, middle(y + 15, size), name, size, "text" if ground else "soft", ground, right - tx)
            if note and right - tx - used - 10 > 24:
                self.text(tx + used + 10, middle(y + 15, size), note, 12, "muted", room=right - tx - used - 10)
            if cross:
                self.icon(x + w - 19, y + 15, 10, "xmark", "muted")
                self.s.hits.append((x + w - 40, y, 40, 30, *cross))
        return y + (33 if ground else 32)

    def box(self, key, x, y, w, h, says, *field):
        """Where something is typed, and the button that ends it."""
        left = self.button(x + w - 11, y + h / 2, says, True, "save", None)
        self.s.rect(x + SLAB + 6.5, y + h / 2 - 15, left - 8 - x - SLAB - 6.5, 30, 7, self.c["box"], self.c["line"])
        self.s.field = (key, x + SLAB + 14, y, left - 16 - x - SLAB - 14, h, *field)

    def dimmed(self, key, off, begun):
        """What was drawn from there on steps back while it has no effect. It can be clicked all the same."""
        strong = 1 - 0.55 * self.ease("dim " + key, float(off), 0.16)
        fade = lambda v: mix(v, self.c["back"], strong) if isinstance(v, str) and v[:1] == "#" else tuple(map(fade, v)) if isinstance(v, tuple) else v
        if strong < 1:
            self.s.ops[begun:] = [(*op[:-1], fade(op[-1])) if op[0] == "text" else fade(op) for op in self.s.ops[begun:]]

    # ---- An account unfolded ----

    def actions(self, cli, a, x, y, w, air) -> float:
        """What can be done with an account, right under its row; `air`: what `y` has left of it already."""
        whose = cli, a["number"]
        return self.unfolds(f"account {cli} {a['number']}", whose == self.shown.account, y, lambda y: self.acts(cli, a, x, y - air + 3, w, self.shown.tile if whose == self.shown.account else None) + 7)

    def acts(self, cli, a, x, y, w, tile) -> float:
        key, on = f"{cli}{a['number']}", a.get("included", not a["disabled"])
        if a.get("more"):
            y = self.words("n" + key, " · ".join(a["more"]), x + 12, y, w - 24, "muted", 2) + 3
        self.bar_of("i" + key, x, y, w, 32, "Include in auto-switch", "", "include", (cli, a["number"], not on), on=on, ground="lift")
        y += 35
        has = [t for t in TILES if t[0] in ("terminal", "signin", "remove") or cli == "claude" and (t[0] != "browser" or self.profiles())]
        if tile in ("rename", "signin", "remove"):
            y += self.instead(key, cli, a, x, y, w, tile) + 3
        else:
            wide = (w - 15) / 6
            with self.part("d" + key, None, y, 48):
                for i, (what, name, icon) in enumerate(has):
                    left = x + i * (wide + 3)
                    self.bar(left, y, wide, 48, (), "open" if what == tile else "lift")
                    self.s.hits.append((left, y, wide, 48, "do", what))
                    self.icon(left + wide / 2, y + 15, 13.5, icon)
                    self.text(left + (wide - self.measure(name, 12, False)) / 2, y + 38, name, 12, "text")
            y += 51
        y = self.unfolds("folders " + key, tile == "folders", y, lambda y: self.folders(key, a, x, y, w))
        y = self.unfolds("profiles " + key, tile == "browser", y, lambda y: self.browsers(key, a, x, y, w))
        return self.trouble(("account", *self.shown.account), x + 12, y, w - 24) if self.shown.account == (cli, a["number"]) else y

    def trouble(self, about, x, y, room) -> float:
        """What went wrong with it, in the engine's words."""
        said = self.shown.trouble.get(about, ("",))[0]
        return self.unfolds(f"trouble {about}", bool(said), y, lambda y: self.words(f"!{about}", said, x, y + 1, room, "warn", 4) + 5)

    def instead(self, key, cli, a, x, y, w, tile) -> float:
        """What has taken the tiles' place: the name to be typed, or a question; gives how tall it is."""
        if tile == "rename":
            with self.part("d" + key, None, y, 48):
                self.bar(x, y, w, 48, (), "lift")
                self.icon(x + SLAB / 2, y + 24, 13.5, "character.cursor.ibeam")
                self.box("d" + key, x, y, w, 48, "Save", 14, a.get("alias") or "", "A name for it")
            return 48
        mail = a.get("email") or (a["name"] + a["from"]).strip()
        if tile == "remove":
            return self.question("d" + key, x, y, w, f"Remove {mail}?", "Deletes its saved login. " + ("You stay signed in." if a["active"] else "Conversations stay."), "Remove", ("yes", tile), "Keep",
                                 "removing…" if (cli, a["number"]) in self.state.get("leaving", ()) else "", gone=True)
        return self.question("d" + key, x, y, w, f"Sign in again as {mail}?", "Use a private window. Then type /exit." if cli == "agy" else "Open its link in a private browser window.", "Open", ("yes", tile), "Cancel")

    def question(self, key, x, y, w, title, under, yes, does, no, busy="", gone=False, keep=None) -> float:
        """A question and its two answers; `gone`: something goes. Gives how tall it is."""
        # What gives it up stands where the Remove tile (or the computer's x) was, so that a double click there never removes.
        wide = (w - 15) / 6 if gone else self.measure(no, 12.5, True) + 28
        last = x + w - wide
        left = last - 3 - max(48, self.measure(yes, 12, True) + 22)
        room = left - 10 - x - 14
        cut = title.rfind("@")  # an address with no room on one line has two
        asks = [title] if cut < 0 or self.measure(title, 13.6, True) * 0.9 <= room else [title[:cut], title[cut:]]
        under = self.lines(under, 12, room)
        tall = max(48, 17 * len(asks) + 15 * len(under) + 16)
        with self.part(key, None, y, tall):
            self.bar(x, y, w, tall, (), "bad0" if gone else "lift")
            top = y + (tall - 17 * len(asks) - 15 * len(under)) / 2
            for i, line in enumerate(asks):
                self.shrink(x + 14, top + 12.5 + 17 * i, line, 13.6, "text", True, room)
            for i, line in enumerate(under):
                self.text(x + 14, top + 17 * len(asks) + 11.5 + 15 * i, line, 12, mix(self.c["bad"], self.c["text"], 0.35) if gone else "muted")
            if busy:
                self.text(last - 3 - self.measure(busy, 12, False), middle(y + tall / 2, 12), busy, 12, "text")
            else:
                self.button(last - 3, y + tall / 2, yes, True, *does, *(("bad", "on_slab") if gone else ()))
                self.text(last + (wide - self.measure(no, 12.5, True)) / 2, middle(y + tall / 2, 12.5), no, 12.5, "soft" if not gone else mix(self.c["text"], self.c["bad0"], 0.85), True)
                self.s.hits.append((last, y, wide, tall, "keep", keep))
        return tall

    def folders(self, key, a, x, y, w) -> float:
        for folder in a.get("folders") or []:
            y = self.one(f"f{key} {folder}", x, y, w, folder.rstrip("/").rsplit("/", 1)[-1] or folder, "folder", (a["number"], folder), icon="folder",
                         note=folder, cross=("unmap", (a["number"], folder)))
        return self.one(f"f{key}+", x, y, w, "Add a folder", "addfolder", a["number"], icon="plus")

    def profiles(self) -> list:
        """The browser's profiles, while the browser follows a switch."""
        return (self.state.get("browser") or {}).get("profiles") or [] if self.on("browserFollowsAccount") else []

    def browsers(self, key, a, x, y, w) -> float:
        lower = lambda d: {k.lower(): v for k, v in (d or {}).items()}
        mail, profiles = (a.get("email") or "").lower(), self.profiles()
        picked = lower(self.setting("browserProfiles")).get(mail)
        found = lower((self.state.get("browser") or {}).get("resolved")).get(mail)
        own = next((p["name"] or p["dir"] for p in profiles if p["dir"] == found), "no profile yet")
        y = self.one(f"p{key}", x, y, w, "Automatic", "profile", (a["number"], a.get("email"), None), icon="checkmark" if picked is None else None, note=own)
        for p in profiles:
            name, user = p["name"] or p["dir"], p.get("userName") or ""  # Chrome's "Person 1" may be there twice
            y = self.one(f"p{key} {p['dir']}", x, y, w, name, "profile", (a["number"], a.get("email"), p["dir"]), note=user if user != name else "",
                         icon="checkmark" if picked is not None and picked.lower() == p["dir"].lower() else None)
        return y

    # ---- The settings ----

    def setting(self, key):
        return (self.state.get("config") or {}).get(key)

    def on(self, key) -> bool:
        value = self.setting(key)
        return key in AT_FIRST if value is None else bool(value)

    def instead_of_agents(self, x, y, w) -> float:
        self.s.below = y, len(self.s.ops), len(self.s.hits), len(self.s.parts)
        return self.unfolds("under", True, y, lambda y: self.settings(x, y, w))

    def settings(self, x, y, w) -> float:
        allowed = self.setting("autoSwitchPolicyAccepted") and self.setting("autoSwitchAnyCliAccepted")
        for i, group in enumerate(SETTINGS):
            y += 7 if i else 0
            for key, name, says in group:
                on, more = self.on(key), key in self.shown.more if key in UNFOLDS else None
                asks = not on and (key == "takeTurns" or key == "autoSwitch" and not allowed)
                asking = self.shown.asking == key or key == "autoSwitch" and on and not allowed  # on since it was Claude's alone: the others wait for a yes
                what, about = ("more", key) if key == "computers" else ("ask", key) if asks else ("set", (key, not on))
                self.bar_of("s" + key, x, y, w, 38, name, says or getattr(self, "says_" + key)(w - SLAB - 54), what, about, on=on, more=more,
                            icon="computer" if key == "computers" else None)
                y = self.unfolds("sure " + key, asking, y + 41,
                                 lambda y: self.words("?" + key, SURE[key], x + SLAB + 14, y, w - SLAB - 14 - 92, "soft", button=(x + w - 5, "Turn on", True, "sure", key)) + 6)
                y = self.trouble(key, x + SLAB + 14, y, w - SLAB - 28)
                if more is not None:
                    y = self.unfolds("more " + key, more, y, lambda y: getattr(self, "of_" + key)(x, y, w) + 5)
        return y

    def order(self) -> list[str]:
        """The CLIs a switch may go to, the first first."""
        known = [c for c in (self.setting("providerOrder") or "").replace(" ", "").split(",") if c in TITLES]
        order = list(dict.fromkeys(known)) or list(TITLES)
        return list(self.hold.now) if self.hold and self.hold.kind == "order" else order

    def says_autoSwitch(self, room) -> str:
        names = [TITLES[c] for c in self.order()]
        long = ", then ".join(names)
        return long if self.measure(long, 12, False) <= room else ", ".join(names)

    def says_computers(self, room) -> str:
        names = [m["name"] for m in (self.state.get("computers") or {}).get("machines") or []]
        return next((s for n in range(len(names), 0, -1) if self.measure(s := ", ".join(names[:n]) + (f" and {len(names) - n} more" if n < len(names) else "") + " connected", 12, False) <= room),
                    f"{len(names)} connected") if names else "none connected"

    def says_browserFollowsAccount(self, _room) -> str:
        return "needs Chrome, Edge or Brave" if (self.state.get("browser") or {}).get("installed") == [] else "opens each account's own profile"

    def switched(self, key, x, y, w) -> float:
        on = self.on(key)
        return self.trouble(key, x + SLAB + 14, self.one("s" + key, x, y, w, BELONGS[key], "set", (key, not on), on=on, ground=False), w - SLAB - 28)

    def of_autoSwitch(self, x, y, w) -> float:
        order, begun = self.order(), len(self.s.ops)
        off = [c for c in TITLES if c not in order]
        less = lambda c: ", ".join(o for o in order if o != c)
        y = self.strip_of("order", "Order", [(f"{i + 1} {TITLES[c]}", True, "order", (c, True, less(c))) for i, c in enumerate(order)]
                          + [(f"{TITLES[c]} off", False, "order", (c, False, ", ".join([*order, c]))) for c in off], x, y, w)
        y = self.trouble("providerOrder", x + SLAB + 14, y, w - SLAB - 28)
        now = self.state.get("switchDelay") or 0
        y = self.strip_of("delay", "Longest wait", [("none" if not s else f"{s // 60} min" if s % 60 == 0 else f"{s} s", s == now, "set", ("switchDelay", s)) for s in sorted({0, 15, 30, 60, 300, now})], x, y, w)
        self.dimmed("autoSwitch", not self.on("autoSwitch"), begun)
        y = self.trouble("switchDelay", x + SLAB + 14, y, w - SLAB - 28)
        return self.switched("preserveRemoteControl", x, self.switched("codexLiveSwap", x, y, w), w)

    def of_browserFollowsAccount(self, x, y, w) -> float:
        browser, begun = self.state.get("browser") or {}, len(self.s.ops)
        short = lambda name: " ".join(t for t in name.replace("Chrome Canary", "Canary").split() if t not in ("Google", "Microsoft", "Browser")) or name
        choices = [(short(b["name"]), b["id"] == browser.get("browser"), "set", ("browser", b["id"])) for b in browser.get("installed") or []]
        y = self.strip_of("browser", "Browser", choices or [("none found on this computer", False, None, None)], x, y, w)
        y = self.switched("closeOldBrowserWindows", x, self.trouble("browser", x + SLAB + 14, y, w - SLAB - 28), w)
        self.dimmed("browser", not self.on("browserFollowsAccount"), begun)
        return y

    def of_computers(self, x, y, w) -> float:
        known, tx, adding = self.state.get("computers") or {}, x + SLAB + 14, self.state.get("adding")
        for m in known.get("machines") or []:
            if self.shown.asking == ("part", m["host"]):
                y += self.question("c" + m["host"], x, y, w, f"Disconnect {m['name']}?", "Tests no longer run on it.", "Disconnect", ("gone", m["host"]), "Keep", gone=True, keep="computer") + 2
            else:
                y = self.one("c" + m["host"], x, y, w, m["name"], None, None, icon="computer", note=f"{m['cores']} cores" if m.get("cores") else "", cross=("part", m["host"]), ground=False)
        y = self.one("c+", x, y, w, "Connect a computer", "connect", None, icon="plus", ground=False)
        if adding:
            y = self.one("c+ssh", x, y, w, adding, None, None, icon="plus", note="connecting…", ground=False)
        elif not self.shown.typing:
            y = self.one("c+ssh", x, y, w, "Connect over SSH", "ssh", None, icon="plus", ground=False)
        else:
            with self.part("c+ssh", None, y, 36):
                self.icon(x + SLAB / 2, y + 18, 12, "plus")
                self.box("c+ssh", x, y, w, 36, "Connect", 13, "", "name or user@address")
            y += 38
        for host in (known.get("found") or [])[:5] if self.shown.typing and not adding else []:
            y = self.one("c+" + host, x, y, w, host, "addhost", host, icon="plus", note="from your SSH settings", ground=False)
        return self.trouble("computers", tx, y, w - SLAB - 28)

    def strip_of(self, key, label, choices, x, y, w) -> float:
        """One of several, or an order, side by side; `choices`: (its words, whether it is chosen, what a click does, about what)."""
        left, full = x + SLAB + 14, w - SLAB - 14
        with self.part("j" + key, None, y, 30):
            self.shrink(x + max(2, (SLAB - self.measure(label, 12, False)) / 2), middle(y + 15, 12), label, 12, "muted", False, SLAB - 4)
            needs = [self.measure(t, 12.5, on) + 10 for t, on, *_ in choices]
            size, each = 12.5, full / len(choices)
            if max(needs) > each:  # some need more than others
                size, spare = 12.5 * min(1, full / sum(needs)), max(0, full - sum(needs)) / len(choices)
                wides = [n * size / 12.5 + spare for n in needs]
            else:
                wides = [each] * len(choices)
            grounds, texts, at = [], [], left
            for i, ((text, on, what, about), wide) in enumerate(zip(choices, wides)):
                held = self.hold if key == "order" and self.hold and self.hold.kind == "order" and about[0] == self.hold.key else None
                to = min(max(left, held.top + held.by), left + sum(wides[:len(held.now)]) - wide) if held else self.ease(f"chip {about[0]}", at) if key == "order" else at
                if held:
                    self.ease.ways[f"chip {held.key}"] = (to, to, self.ease.now - 9, 0.2)  # let go, it glides from here to its place
                ground = [(to, y + 1, wide, 28, self.c["still"])] if on else []
                line = [(to, y + 1, 1, 28, self.c["back"])] if i or held else []
                line += [(to + wide - 1, y + 1, 1, 28, self.c["back"])] if held else []
                ink = ("text", to + (wide - self.measure(text, size, on)) / 2, middle(y + 15, size), text, size, on, self.c["text" if on else "muted"])
                grounds, texts = (grounds + ground + line, texts + [ink]) if held else (ground + line + grounds, [ink] + texts)
                if what:
                    self.s.hits.append((at, y, wide, 30, what, about))
                at += wide
            self.bar(left, y + 1, full, 28, grounds)
            self.s.ops += texts
        return y + 32

    # ---- Windows ----

    def row(self, win, x, y, w, h, slab, ink, lead, size=17, part=0.0, line=None):
        """The bar itself: how long, on a slab in its app's colour, and along its foot how far the work is."""
        parts = [(x, y, SLAB, h, slab)]
        if part > 0:
            parts += [(x + SLAB, y + h - 4, w - SLAB, 4, self.c["core"]), (x + SLAB, y + h - 4, (w - SLAB) * min(1, part), 4, line)]
        self.bar(x, y, w, h, parts)
        self.s.hits.append((x, y, w, h, "window", win))
        size *= min(1, (SLAB - 12) / max(1, self.measure(lead, size, 2)))
        self.text(x + (SLAB - self.measure(lead, size, 2)) / 2, middle(y + h / 2, size), lead, size, ink, 2)

    def tag(self, win, x, base) -> None:
        if win.get("tag"):
            self.text(x + SLAB + 14, base, win["tag"], 13, "muted", True)

    def need(self, win, x, y, w) -> float:
        """A window stopped at a limit, or waiting for an answer."""
        h, tx, right, stopped = BAR, x + SLAB + 14 + TAG, x + w - 14, win.get("stopped")
        self.row(win, x, y, w, h, self.c["alarm"], "on_alarm", "stopped" if stopped else since(win, self.now) or "now")
        why = self.why(win)
        base = middle(y + h / 2, 14)
        used = self.text(tx, base, name_of(win), 14, "text", True, right - tx - 100)
        self.tag(win, x, base)
        room = right - tx - used - 14
        say = "waiting for you" if not stopped else why if self.measure(why, 12, False) <= room else self.back(win)
        wide = min(room, self.measure(say, 12, False))
        self.text(right - wide, base, say, 12, "muted", room=room)
        return y + h + GAP

    def why(self, win) -> str:
        if not (stopped := win.get("stopped")):
            return "waiting for your answer"
        who, resets = self.emails.get(win.get("account")), stopped.get("resets")
        return (f"{who} hit its limit" if who else "at its limit") + (f" · {self.back(win)}" if resets and resets > self.now else "")

    def back(self, win) -> str:
        resets = win["stopped"].get("resets")
        return f"back in {age(resets - self.now) or '1m'}" if resets and resets > self.now else "at its limit"

    def button(self, right, y, says, bright, what, about, fill=None, ink=None) -> float:
        """A button that ends at `right`, around the middle `y`; gives where it begins."""
        wide = max(48, self.measure(says, 12, True) + 22)
        self.s.rect(right - wide, y - 13, wide, 26, 6, self.c[fill or ("text" if bright else "still")])
        self.text(right - wide / 2 - self.measure(says, 12, True) / 2, middle(y, 12), says, 12, ink or ("back" if bright else "text"), True)
        self.s.hits.append((right - wide, y - 13, wide, 26, what, about))
        return right - wide

    def asked(self, ask, name, x, y, w) -> float:
        """A question of the setup (Runs/Setup.cs) and its bars; `ask`: None, or as the backend's `setup` event says it."""
        rows = (ask or {}).get("rows") or []
        if not rows and not (ask or {}).get("title"):
            return y
        first = 0
        if ask["title"]:
            first = 46
        for i, row in enumerate(rows or [None]):
            with self.part(name if i == 0 else f"{name}:{row['key']}", None, y, edge=3 if i or not first else first + 6) as p:
                if i == 0 and first:
                    end = x + 1 + self.text(x + 1, y + 34, ask["title"], 18, "text", 2, w)
                    wide = min(self.measure(ask["note"], 12, False), max(1, x + w - end - 14))
                    self.text(x + w - wide, y + 34, ask["note"], 12, "muted", room=wide + 0.5)
                    y += first
                if row:
                    y += self.answer(row, x, y, w)
                p.end = y
            y += GAP
        return y - GAP + 10

    def answer(self, row, x, y, w) -> float:
        """One bar of it, as every window has one; gives how tall it is."""
        lead, icon, big = row.get("lead"), row.get("icon"), row.get("big")
        number = bool(lead) and lead not in ("✓", "!")
        h, slab = 104 if big else 48 if number or lead == "✓" else BAR, 132 if number else SLAB
        tx, right, buttons = x + slab + 14, x + w - 14, row.get("buttons") or []
        wides = [max(48, self.measure(b["text"], 12, True) + 22) for b in buttons]
        room = (x + w - 5 - sum(wides) - 5 * len(wides) if buttons else right) - 6 - tx
        text = row["short"] if row.get("short") and self.measure(row["text"], 14, True) > room else row["text"]
        two = lead == "!" and self.measure(text, 14, True) > room
        h = 48 if two else h
        fill, ink = {"✓": ("ok", "on_slab"), "!": ("alarm", "on_alarm")}.get(lead, ("text", "back") if number else ("still", "text"))
        self.bar(x, y, w, h, [(x, y, slab, h, self.c[fill])])
        if lead or icon == "app":
            lead, size = lead or "–", 25 if number else 22 if lead == "✓" else 17
            self.text(x + (slab - self.measure(lead, size, 2)) / 2, middle(y + h / 2, size), lead, size, ink, 2)
        else:
            self.s.ops.append(("icon", x + slab / 2, y + h / 2, 14, {"mac": "desktopcomputer", "pc": "desktopcomputer", "turns": "arrow.left.arrow.right", "net": "network", "more": "chevron.down"}.get(icon, "plus"), self.c["soft"]))
        end = x + w
        for b in reversed(buttons):
            end = self.button(end - 5, y + (18 if big else h / 2), b["text"], b.get("primary"), "setup", b["do"])
        if big:
            self.text(tx, y + 22, text, 13, "text", True, room)
            self.shrink(tx, y + 50, big, 17, "text", 2, right - tx)
            self.shrink(tx, y + 82, row.get("under") or "", 12, "muted", False, right - tx)
        elif two:
            words, one = text.split(), ""
            while words and self.measure(f"{one} {words[0]}".strip(), 12, False) <= room:
                one = f"{one} {words.pop(0)}".strip()
            self.text(tx, y + 20, one, 12, "text")
            self.text(tx, y + 36, " ".join(words), 12, "text", room=room)
        else:
            used, note = self.text(tx, middle(y + h / 2, 14), text, 14, "text", True, room), row.get("note")
            if note and room - used - 14 >= 30:
                wide = min(self.measure(note, 12, False), room - used - 14)
                self.text(tx + used + 10 if icon == "app" else tx + room + 6 - wide, middle(y + h / 2, 12), note, 12, "muted", room=wide + 0.5)
        return h

    def windows(self, view, x, y, w, between=None, under=None) -> float:
        """`between(y)`: draws what stands under the windows that need their person, and says where it ended; `under`: a question
        under it all."""
        blocks = plan(view, self.now)
        self.lay(blocks, w)
        need = [b for b in blocks if b["kind"] == "need"]
        for b in need:
            with self.part("w" + key_of(b["window"]), b["window"], y, BAR, is_="idle"):
                y = self.need(b["window"], x, y, w)
        y += 4 if need else 0
        if between:
            y = between(y)
        if self.shown.settings:
            return self.instead_of_agents(x, y + 3, w)

        def rest(y):
            for b in (b for b in blocks if b["kind"] != "need"):
                y = self.block(view, b, x, y, w)
            y = self.asked(under, "last", x, y, w)
            if not view.get("windows"):
                self.text(x + 1, y + 16, "No agent is open. Start one in any terminal and it shows up here.", 13, "muted", room=w)
                y += 30
            return y
        return self.unfolds("under", True, y, rest)

    def block(self, view, b, x, y, w) -> float:
        if b["kind"] == "machine":
            home = b["home"] or not b["machine"].get("up")
            for line in b["lines"]:
                line["trip"], line["where"] = trip(line, home), b["machine"]["name"]
            with self.part("m" + b["machine"]["id"], None, y, heads=True) as p:
                y = p.end = self.machine(b["machine"], b["lines"], b["working"], x, y, w)
                p.edge = 38 if p.end - p.y > 40 else 12
            if len(view["machines"]) > 1:  # it can be dragged to another place
                self.s.hits.append((x, p.y, w, p.end - p.y, "machine", b["machine"]["id"]))
        elif b.get("title"):
            with self.part("t" + b["title"], None, y, 28, heads=True, edge=12):
                self.text(x + 1, y + 18, b["title"], 14, "soft", True)
            y += 28
        for line in b.get("lines") or []:
            run = line["run"]
            late = known(view, run) and overdue(run, self.now)
            with self.part("h" + line["key"], line["window"], y, BAR, is_="late" if late else "busy"):
                y = self.line(view, line, x, y, w)
            for o in line["more"] if line["key"] in self.opened else ():
                with self.part(f"r{line['key']}:{o['id']}", None, y, 28):
                    y = self.other(view, line, o, x, y, w)
        for win in b.get("windows") or []:
            with self.part("w" + key_of(win), win, y, BAR, is_="busy" if win.get("status") == "busy" else "idle"):
                self.quiet(win, x, y, w)
            y += BAR + GAP
        return y + 8

    @contextmanager
    def part(self, key, win, y, tall=0, *, heads=False, edge=3, is_=None):
        """One piece of the list; how tall it is may be said by `end` once it is known."""
        first, p = len(self.s.ops), SimpleNamespace(y=y, end=y + tall, edge=edge)
        yield p
        self.s.parts.append((key, key_of(win) if win else None, y, first, len(self.s.ops)))
        self.s.pieces[key] = (p.end - y, heads, p.edge, is_)

    def quiet(self, win, x, y, w) -> None:
        """A window that runs nothing."""
        h, busy, right = BAR, win.get("status") == "busy", x + w - 14
        self.row(win, x, y, w, h, self.tint(win) if busy else self.c["still"], self.cli(win) if busy else "muted", since(win, self.now) or "–")
        base, say = middle(y + h / 2, 14), state_of(win)
        wide = self.text(right - self.measure(say, 12, False), base, say, 12, "muted")
        self.text(x + SLAB + 14 + TAG, base, name_of(win), 14, "text" if busy else "soft", True, w - SLAB - 28 - TAG - wide - 12)
        self.tag(win, x, base)

    def lay(self, blocks, w) -> None:
        """Where memory and disk end, from the right, so that they stand under each other on every computer. A part that has no
        room beside a whole name is left out of all of them."""
        up = [b for b in blocks if b["kind"] == "machine" and b["machine"].get("up")]
        widest = lambda says: max((self.measure(says(b["machine"]), 12, False) + 13 for b in up if says(b["machine"])), default=0)
        disk, ram = widest(disk_of), widest(ram_of)
        rest = max((1 + (self.measure(f"{b['machine']['cpu']:.0f}%", 20, 2) + 9 if b["machine"].get("cpu") is not None else 0) + self.measure(b["machine"]["name"], 15, True)
                    + (13 + self.measure(f"{b['working']} working", 12, False) if b["working"] else 0) for b in up), default=0)
        if tight := rest + disk + ram > w:
            disk, ram = widest(lambda m: disk_of(m, True)), widest(lambda m: ram_of(m, True))
        if rest + disk + ram > w:
            disk = 0
        self.places = (disk, ram if rest + disk + ram <= w else 0, tight)

    def machine(self, m, lines, working, x, y, w) -> float:
        """How busy it is, its name, how many windows work on it, its memory and disk; and its cores, in the colours of who has them at work."""
        base, up, left, right = y + 21, m.get("up"), x + 1, x + w
        if up and m.get("cpu") is not None:
            left += self.text(left, base, f"{m['cpu']:.0f}%", 20, "text", 2) + 9
        disk, ram, tight = self.places
        end = right

        def say(text, colour, end):
            nonlocal right
            if text:
                wide = min(self.measure(text, 12, False), end - left - 80)
                self.text(end - wide, base, text, 12, colour, room=wide + 0.5)
                right = min(right, end - wide - 13)

        if not up:
            note = m.get("note") or ""
            say("not reachable" + (f" · {note[0].lower()}{note[1:]}" if note else ""), "warn", end)
        else:
            filled, full = m.get("diskTotal") and 1 - m["diskFree"] / m["diskTotal"] >= 0.96, m.get("ramTotal") and m["ramUsed"] / m["ramTotal"] >= 0.92
            if disk or filled:
                say(disk_of(m, tight), "warn" if filled else "muted", end)
            end = min(end - disk, right) if filled else end - disk
            if ram or full:
                say(ram_of(m, tight), "warn" if full else "muted", end)
            end = min(end - ram, right) if full else end - ram
            if working:
                say(f"{working} working", "soft", end)
        self.text(left, base, m["name"], 15, "text" if up else "muted", True, right - left)
        marks = owners(m, lines, self.fresh, self.due) if up else []
        if not marks:
            return y + 34
        part, h = (w + 3) / len(marks), 20
        for i, (cli, key, held) in enumerate(marks):
            fill = self.c["core"] if cli is None else self.c.get(cli, self.c["soft"])
            self.s.rect(x + i * part, y + 31, part - 3, h, 3.5, mix(fill, self.c["core"], 0.3) if held else fill)
            if key:
                self.s.trips.setdefault(key, {}).setdefault("cores", []).append((x + i * part, y + 31, part - 3, h))
        return y + 31 + h + 7

    def line(self, view, line, x, y, w) -> float:
        """A window and what it is doing."""
        win, r, more = line["window"], line["run"], line["more"]
        h, tx, right = BAR, x + SLAB + 14 + TAG, x + w - 14
        sure, waiting, late = known(view, r), bool(r.get("waiting")), overdue(r, self.now) and known(view, r)
        way = line.get("trip")
        away = way in (GOING, RETURNING) and sure and r.get("phase")
        ago, est, full = self.now - r["started"], r.get("estimate"), sure and not waiting and not (away and way == GOING)
        if way:
            self.s.trips.setdefault(line["key"], {}).update(trip=way, cli=win["cli"], bar=(x, y, w, h))
        count = f"{line['workers']} worker" + "s" * (line["workers"] != 1) if full and way != HOME else ""
        self.row(win, x, y, w, h, self.cli(win) if full else self.tint(win), "on_slab" if full else self.cli(win), ticker(ago) if sure else "–",
                 part=max(0.01, min(1, ago / est)) if full and est and not away else 0, line=self.c["lamp"] if late else mix(self.cli(win), self.c["core"], 0.62))
        note = "" if not sure or away or way == HOME else "late" if late else r["phase"][0].lower() + r["phase"][1:] if r.get("phase") else ""
        size, colour = 14, "text" if sure else "soft"
        base = middle(y + h / 2, size)
        end = right
        if away:
            room = end - tx - self.measure(name_of(win), 14, True) - (self.measure(f"+{len(more)}", 12, True) + 27 if more else 0) - 12
            count = journey(r, line["where"], lambda s: self.measure(s, 12, False) <= room)
        if (last := "queued" if waiting and sure else count):
            wide = self.text(end - self.measure(last, 12, False), base, last, 12, self.cli(win) if away else "soft")
            # Beside "+3" the workers take as much room on every bar, so that all of those stand under each other.
            end -= (max(wide, self.measure("88 workers", 12, False)) if more and last.endswith(("worker", "workers")) else wide) + 10
        if late:
            end -= self.text(end - self.measure("late", 12, True), base, "late", 12, "warn", True) + 10
        if more:
            says = f"+{len(more)}"
            wide = self.measure(says, 12, True)
            self.s.ops.append(("icon", end - 4, base - 4, 8, "chevron.up" if line["key"] in self.opened else "chevron.down", self.c["soft"]))
            self.text(end - 13 - wide, base, says, 12, "text", True)
            self.s.hits.append((end - 21 - wide, y, wide + 29, h, "fold", line["key"]))
            end -= wide + 27
        used = self.text(tx, base, name_of(win), size, colour, True, end - tx)
        self.tag(win, x, base)
        # A stub of a word or two tells nothing.
        says, room = f"{note} · {r['label']}" if note and not late else r["label"], end - tx - used - 28
        if room >= min(110, self.measure(says, 13, False)):
            self.text(tx + used + 14, base, says, 13, "muted", room=room)
        y += h + GAP
        return y

    def other(self, view, line, o, x, y, w) -> float:
        """One more command of a window that is opened."""
        win, h, right, tx = line["window"], 28, x + w - 14, x + SLAB + 14 + TAG
        sure, n = known(view, o), workers_of(o)
        self.row(win, x, y, w, h, self.tint(win), self.cli(win), ticker(self.now - o["started"]) if sure else "–", size=14)
        base, late = middle(y + h / 2, 13), sure and overdue(o, self.now)
        aside = "late" if late else o.get("phase") or (f"{n} worker" + "s" * (n > 1) if n else "queued")
        wide = min(self.measure(aside, 12, False), (right - tx) / 2)
        self.text(right - wide, base, aside, 12, "warn" if late else "muted", room=wide + 0.5)
        self.text(tx, base, o["label"], 13, "soft", room=right - tx - wide - 12)
        return y + h + GAP


def way(start: tuple, end: tuple, turn: float = 12) -> list[tuple]:
    """A worker's way from its bar to its core: straight up, round the corner, and along."""
    (x, y), (tx, ty) = start, end
    turn = min(turn, abs(tx - x), abs(ty - y))
    side, up = (1 if tx >= x else -1), (1 if y >= ty else -1)
    bend = [(x + side * turn * (i / 6) ** 2, ty + up * turn * (1 - i / 6) ** 2) for i in range(7)]
    return [start, *bend, end]


def moved(scene: Scene, was: dict, part: float) -> Scene:
    """The scene on its way: what stood elsewhere (`was`: key or window: y) comes from there, over what stays. `part`: 0 to 1."""
    left = (1 - part) ** 3
    rest, over, at, trips, parts = [], [], 0, dict(scene.trips), []
    for key, win, y, first, last in scene.parts:
        rest += scene.ops[at:first]
        at = last
        old = was.get(key, was.get(win))
        dy = (old - y) * left if old is not None else 0
        if "bar" in trips.get(key[1:], {}):
            x, top, *size = trips[key[1:]]["bar"]
            trips[key[1:]] = {**trips[key[1:]], "bar": (x, top + dy, *size)}
        ops = scene.ops[first:last] if abs(dy) < 0.5 else [shifted(op, dy) for op in scene.ops[first:last]]
        into = over if key not in was and old is not None else rest
        parts.append((key, win, y, into is over, len(into), len(into) + len(ops)))
        into += ops
    rest += scene.ops[at:]
    parts = [(key, win, y, a + len(rest) * up, b + len(rest) * up) for key, win, y, up, a, b in parts]
    return replace(scene, ops=rest + over, parts=parts, trips=trips)


def shifted(op: tuple, dy: float) -> tuple:
    kind, x, y, *more = op
    if kind == "clip":
        more[-1] = [shifted(o, dy) for o in more[-1]]
    if kind == "line":
        more[1] += dy
    elif kind == "bar" and more[-1]:
        more[-1] = [(px, py + dy, *then) for px, py, *then in more[-1]]
    return (kind, x, y + dy, *more)


# ---- The end of the list ----

EDGE_TALL, STEP, MOST, LEAST = 5, 8, 6, 16  # an edge, from one to the next, how many of them show, and what the words beside them need
OVER = 6  # the air over a heading's words goes under the end of the panel
NEAR = 0.6


def room(beyond: int) -> float:
    """What so many pieces take as edges."""
    return max(LEAST, min(beyond, MOST) * STEP) if beyond else 0


class Deck:
    """What has no room below is an edge of itself, in its own colour, and beside the edges stands how many they are; where there
    is room for the whole piece it opens. So none is ever cut in half, and the computer whose windows are passing stays at the top.
    `items`: (key, y, height, whether it is a heading), from the top of the list. The Windows app has the same (Fly/Deck.cs)."""

    def __init__(self):
        self.items, self.spots, self.last, self.at, self.view, self.moves = [], [], -1, 0.0, 0.0, {}

    # Where the list may come to rest, and where everything then lies.

    def stop(self, i) -> float:
        """Where the list stands with this piece the first one whole."""
        _, y, _, heads = self.items[i]
        if heads:
            return y + (OVER if i else 0)
        head = next((k for k in range(i - 1, -1, -1) if self.items[k][3]), None)
        return y if head is None else y - self.items[head][2] + OVER

    def end(self, tall: float, view: float) -> float:
        """The last stop: all of the end shows, and a whole piece is first."""
        most = tall - view
        return 0 if most <= NEAR else min((s for i in range(len(self.items)) if (s := self.stop(i)) >= most - NEAR), default=most)

    def settle(self, to: float, end: float) -> float:
        """The nearest stop."""
        return min([0, end, *(s for i in range(len(self.items)) if 0 <= (s := self.stop(i)) <= end)], key=lambda s: abs(s - to))

    def lay(self, at: float, view: float, tall: float) -> list:
        """For each piece ("open", None), ("held", its place in the view), ("edge", its place) or ("gone", its place)."""
        items, n = self.items, len(self.items)
        self.last = n - 1
        if not n or at < NEAR and tall <= view + NEAR:
            return [("open", None)] * n
        held = max((i for i, (_, y, _, heads) in enumerate(items) if heads and y - at < -OVER), default=None)

        def top(i):
            if items[i][3]:
                return -OVER
            head = next((k for k in range(i - 1, -1, -1) if items[k][3]), None)
            return items[head][2] - OVER if head is not None and items[head][1] - at < -OVER else 0

        whole = [i for i, (_, y, h, _) in enumerate(items) if y - at >= top(i) - NEAR and y + h - at <= view - room(n - 1 - i) + NEAR]
        if not whole:  # the one in the middle shows, as far as it goes
            whole = [min(range(n), key=lambda i: abs(items[i][1] + items[i][2] / 2 - at - view / 2))]
        first, self.last = whole[0], whole[-1]
        after = next((k for k in range(held + 1, n) if items[k][3]), None) if held is not None else None
        place = None if held is None else -OVER if after is None else min(-OVER, items[after][1] - at - items[held][2])
        foot, beyond = items[held][2] - OVER if held is not None else 0, n - 1 - self.last
        start = view - room(beyond) + (room(beyond) - min(beyond, MOST) * STEP) / 2 + STEP - EDGE_TALL
        return [("held", place) if i == held and i < first else ("gone", foot) if i < first else ("open", None) if i <= self.last
                else ("edge" if i - self.last <= MOST else "gone", start + min(i - self.last - 1, MOST - 1) * STEP) for i in range(n)]

    def place(self, scene: Scene, at: float, view: float, now: float, still: bool = False) -> None:
        """The list is at `at`, in a view this tall. `now`: seconds."""
        fresh_view = view != self.view
        self.items = [(key, y, scene.pieces[key][0], scene.pieces[key][1]) for key, _, y, _, _ in scene.parts]
        self.at, self.view = max(0.0, at), view
        self.spots = self.lay(self.at, view, scene.height)
        moves = {}
        for (key, *_), (how, slot) in zip(self.items, self.spots):
            was, opens = self.moves.get(key), how in ("open", "held")
            if was is None or still or fresh_view:
                moves[key] = {"open": opens, "since": now - 9, "slot": slot or 0.0}
            elif was["open"] != opens:
                moves[key] = {"open": opens, "since": now, "slot": was["slot"] if opens else slot}
            else:
                moves[key] = was if opens else {**was, "slot": was["slot"] + (slot - was["slot"]) * 0.45 if abs(slot - was["slot"]) > 0.4 else slot, "goal": slot}
        self.moves = moves

    def moving(self, now: float) -> bool:
        return any(now - m["since"] < 0.22 or m.get("goal", m["slot"]) != m["slot"] for m in self.moves.values())

    def split(self, scene: Scene, now: float, w: float) -> tuple[Scene, Scene]:
        """What scrolls, and what lies over it: the held heading, the edges and what is just opening or folding, from the view's top."""
        rest, over, at, soft = [], [], 0, []
        foot = next((slot + it[2] for it, (how, slot) in zip(self.items, self.spots) if how == "held"), 0)
        for i, ((key, _, y, first, last), (how, slot)) in enumerate(zip(scene.parts, self.spots)):
            ops, m = scene.ops[first:last], self.moves[key]
            tall, _, edge, _ = scene.pieces[key]
            rest += scene.ops[at:first]
            at = last
            ago = now - m["since"]
            if m["open"] and ago >= 0.2:
                if how == "held":
                    over += [shifted(op, slot - y) for op in ops]
                else:
                    rest += ops
                continue
            ease = lambda part: 1 - (1 - min(1, max(0, part))) ** 3
            open_ = ease(ago / 0.09) if m["open"] else 1 - ease(ago / 0.09)
            wide = ease(ago / 0.2) if m["open"] else open_
            if how == "gone" and open_ <= 0.001:
                continue
            low = 0 if how == "gone" else EDGE_TALL
            top, high = m["slot"] + (y - self.at - m["slot"]) * open_, low + (tall - low) * open_
            if m["slot"] < self.view / 2:  # at the top it goes under the heading, never over it
                top = max(top, foot)
                high = min(high, y + tall - self.at - top)
            if high < 0.5:
                continue
            start = edge * (1 - open_)
            # Its words come once there is height for them, and go first: no figure is cut through.
            seen = m["open"] and open_ > 0.85
            inside = [shifted(op, top - start - y) for op in ops if seen or op[0] in ("rect", "bar")]
            soft.append(("clip", EDGE, top, SLAB + (w - SLAB) * wide, high, 2.5 + 6.5 * open_, inside))
        rest += scene.ops[at:]
        return self.seen(replace(scene, ops=rest)), Scene(over + soft)

    def seen(self, scene: Scene) -> Scene:
        """Its lights and flights, where the pieces they belong to now show; none for a piece that is folded."""
        shift = {key: slot - (y - self.at) if how == "held" else 0 if how == "open" else None for (key, y, *_), (how, slot) in zip(self.items, self.spots)}
        by = lambda y: next((shift[key] for key, top, tall, _ in self.items if top <= y < top + tall), 0)
        trips = {}
        for key, t in scene.trips.items():
            t = dict(t)
            if shift.get("h" + key, 0) is None:
                t.pop("bar", None)
            if t.get("cores"):
                move = by(t["cores"][0][1])
                t["cores"] = [] if move is None else [(x, y + move, w, h) for x, y, w, h in t["cores"]]
            trips[key] = t
        return replace(scene, trips=trips)

    def says(self, scene: Scene) -> tuple[str, str]:
        """Beside the edges: how many windows they are, and how many of them are late or else how many work."""
        below = [is_ for (key, *_), (how, _) in list(zip(self.items, self.spots))[self.last + 1:] if (is_ := scene.pieces[key][3])]
        late, busy = below.count("late"), len(below) - below.count("idle")
        if late:
            return f"{len(below)} more, ", f"{late} late"
        return (f"{len(below)} more" + (" working" if busy == len(below) else f", {busy} working" if busy else "") if below else ""), ""

    def head(self, y: float) -> str | None:
        """The heading that is held at the top, if `y` of the view is on it."""
        return next((it[0] for it, (how, slot) in zip(self.items, self.spots) if how == "held" and y < slot + it[2]), None)

    def reach(self, key: str) -> float | None:
        """Where to scroll, the least way, for this piece to be open; None: it is."""
        i = next((i for i, it in enumerate(self.items) if it[0] == key), None)
        if i is None or self.spots[i][0] == "open":
            return None
        return max(min(self.at, max(0, self.stop(i))), self.items[i][1] + self.items[i][2] - self.view + room(len(self.items) - 1 - i))

    def shows(self, key: str, end: float) -> float | None:
        """The nearest stop from which this piece is open; None: it is."""
        to = self.reach(key)
        return None if to is None else min([end, *(s for i in range(len(self.items)) if to <= (s := self.stop(i)) <= end)])

    def over(self, y: float) -> bool | None:
        """Whether a point of the view is no place of the list that scrolls: on the held heading, or beyond the last whole piece."""
        head = next((slot + it[2] for it, (how, slot) in zip(self.items, self.spots) if how == "held"), 0)
        foot = self.items[self.last][1] + self.items[self.last][2] - self.at if self.last + 1 < len(self.items) else self.view
        return True if y < head or y >= foot else None

    def press(self, y: float) -> float | None:
        """A click at `y` of the view: the edges bring the first of what lies below to the top, a held heading its own beginning."""
        beyond = len(self.items) - 1 - self.last
        if beyond and y >= self.view - room(beyond):
            return max(0, self.stop(self.last + 1))
        if self.over(y) is None:
            return None
        return next((max(0, self.stop(i)) for i, (how, slot) in enumerate(self.spots) if how == "held" and y < slot + self.items[i][2]), None)


def middle(y: float, size: float) -> float:
    """The baseline of letters whose capitals stand around `y`."""
    return y + 0.355 * size


def mix(a: str, b: str, part: float) -> str:
    """`part` of colour `a`, the rest `b`."""
    return "#" + "".join(f"{round(int(a[i:i + 2], 16) * part + int(b[i:i + 2], 16) * (1 - part)):02X}" for i in (1, 3, 5))


def _emails(groups) -> dict:
    return {a["number"]: a["name"] + a["from"] if a["from"].startswith("@") else a["from"].strip() for g in groups if g["cli"] == "claude" for a in g["accounts"]}


def places(groups, measure, told: dict | None = None) -> dict:
    """Where each account's tile lies in its app's row, how wide it is and, for the one that is told in full, that width again.
    `told`: that one's number, for each app where it is not the account in use, which stands first."""
    out = {}
    for g in groups:
        accounts, cli = g["accounts"], g["cli"]
        one = next((a for a in accounts if a["number"] == (told or {}).get(cli)), accounts[0])
        needs = 92 + measure(one["name"] + one["from"], 13, False) + 10 + max((measure(m["left"], 12, False) for m in one["meters"]), default=0) + 12
        if not one["active"]:
            needs += measure("Switch", 12, True) + 20
        others, x = len(accounts) - 1, 0
        # Many tiles draw together; a few stay wide enough to be read.
        tile = min(TILE, max(min(24, max(10, 150 // others - 4)), (LIST - needs) // others - 4)) if others else 0
        for a in accounts:
            wide = LIST - others * (tile + 4) if a is one else tile
            out[cli, a["number"]] = (x, wide, wide if a is one else 0)
            x += wide + 4
    return out


def between(a: dict, b: dict, part: float) -> dict:
    """On the way from one set of places to the next: quick away, a breath past, then at rest."""
    p = 1 + 1.9 * (part - 1) ** 3 + 0.9 * (part - 1) ** 2
    return {k: (a[k][0] + (x - a[k][0]) * p, a[k][1] + (w - a[k][1]) * p, full or (a[k][2] if part < 1 else 0)) if k in a else (x, w, full) for k, (x, w, full) in b.items()}


def body(state: dict, measure, look: dict, now: float, *, opened=frozenset(), at=None, fresh=frozenset(), due=frozenset(), held=None,
         shown: Shown | None = None, ease: Ease | None = None, hold: Hold | None = None) -> Scene:
    """The accounts and what the agents do; without the agents, the accounts alone. `state`: `accounts` (the backend's `panel`),
    `view` (its `agents` event; None: not shown), `setup` (its `setup` event), and for the settings `config`, `switchDelay`, `browser`
    and `computers`; `strip`: whether each app's accounts are one row; `at`: their tiles (`places`); `shown`: what is unfolded. """
    groups, view, setup = state.get("accounts") or [], state.get("view"), state.get("setup") or {}
    clis, now_ = setup.get("clis"), setup.get("now")
    over, under = (None, now_) if now_ and now_.get("last") else (now_, None)
    p = Painter(measure, look, now, opened, _emails(groups), fresh, due)
    p.held, p.hold, p.state, p.shown = held, hold, state, shown or Shown()
    p.ease = ease or p.ease
    p.ease("under", 1.0)
    if not p.shown.settings:  # they come back folded
        p.ease.ways = {k: way for k, way in p.ease.ways.items() if k.split()[0] not in ("more", "sure")}
    if not state.get("strip", view):
        top = 0
        for ask, name in ((clis, "clis"), (over, "ask"), (under, "last")):
            top = p.asked(ask, name, EDGE, top, LIST)
        p.s.height = p.accounts(groups, EDGE, top) if groups else top + (0 if clis else 40)
        if p.shown.settings:
            p.s.height = p.instead_of_agents(EDGE, p.s.height + 7, LIST)
        if not groups and not clis:
            p.text(EDGE + 1, top + 20, "No accounts yet. Add one from the menu.", 13, "muted", room=LIST)
        return p.s
    at = at or places(groups, measure)

    def between(y):
        y = p.strip(groups, EDGE, y, LIST, at)
        return p.asked(over, "ask", EDGE, p.asked(clis, "clis", EDGE, y, LIST), LIST)

    p.s.height = p.windows(view or {}, EDGE, 0, LIST, between, under)
    return p.s


def parted(scene: Scene) -> tuple[Scene, Scene]:
    """What stays at the top while the settings scroll under it, and the settings, from their own top."""
    y, ops, hits, parts = scene.below
    above = {key for key, *_ in scene.parts[:parts]}
    mine = lambda has: scene.field if scene.field and (scene.field[0] in above) == has else None
    typed = mine(False)
    return (replace(scene, ops=scene.ops[:ops], hits=scene.hits[:hits], parts=scene.parts[:parts], height=y, field=mine(True), ends={k: v for k, v in scene.ends.items() if v in above}),
            replace(scene, ops=[shifted(op, -y) for op in scene.ops[ops:]], hits=[(x, top - y, *rest) for x, top, *rest in scene.hits[hits:]], height=scene.height - y,
                    parts=[(key, win, top - y, a - ops, b - ops) for key, win, top, a, b in scene.parts[parts:]], field=typed and (*typed[:2], typed[2] - y, *typed[3:]),
                    ends={k: v for k, v in scene.ends.items() if v not in above}, trips={}))


def header(state: dict, measure, look: dict, now: float) -> Scene:
    p, view = Painter(measure, look, now), state.get("strip", state.get("view"))
    if not view:
        p.text(EDGE + 1, 23, "Shiftbar", 14, "text", True)
        p.text(EDGE + 1, 42, state.get("headline") or "", 11.7, "muted", room=WIDE - 2 * EDGE - 1)
    p.s.height = HEAD if view else TITLE
    return p.s


def footer(state: dict, measure, look: dict, now: float, *, pinned=False, settings=False) -> Scene:
    """The actions, out of the way at the left; beside them how the accounts are, or for ten minutes what an agent's command
    failed at. At the right the setup's button, while there is one."""
    now_ = (state.get("setup") or {}).get("now") or {}
    p, view, x, y = Painter(measure, look, now), state.get("view"), EDGE, FOOT / 2
    for what, icon in (("refresh", "arrow.clockwise"), ("settings", "gearshape"), ("pin", "pin.fill" if pinned else "pin"), ("close", "xmark"), ("plus", "plus")):
        lit = what == "settings" and settings
        if lit:
            p.s.rect(x + 1.5, y - 11.5, 25, 23, 6, look["text"])
        p.s.ops.append(("icon", x + 14, y, 13, icon, look["back" if lit else "text" if what == "pin" and pinned else "muted"]))
        p.s.hits.append((x, y - 14, 28, 28, what, None))
        x += 30
    edge = WIDE - EDGE
    if foot := now_.get("foot"):
        edge = p.button(edge, y, foot["text"], foot.get("primary"), "setup", foot["do"]) - 10
    if now_.get("says"):
        p.text(x + 16, y + 4, now_["says"], 12, "muted", room=edge - x - 16)
    elif view:
        x, base, right, last = x + 16, y + 4, edge, view.get("last")
        ago = now - ((last or {}).get("at") or 0)
        if last and last.get("ok") is False and ago < 600:
            what, _, how = last["text"].rpartition(" · ")
            x += p.text(x, base, how if what else "failed", 12, "bad", True) + 8
            if last.get("window"):
                x += p.text(x, base, last["window"], 12, last.get("cli") or "soft", room=right - x) + 8
            says, colour = (what or last["text"]) + (f" · {age(ago)} ago" if ago >= 60 else ""), "soft"
        else:
            says, colour = state.get("headline") or "", "muted"
        while measure(says, 12, False) > right - x and " · " in says:  # what has no room goes whole
            says = says.rpartition(" · ")[0]
        if colour == "muted" or right - x >= 100 or measure(says, 12, False) <= right - x:
            p.text(x, base, says, 12, colour, room=right - x)
    p.s.height = FOOT
    return p.s
