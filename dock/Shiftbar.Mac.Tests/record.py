"""Records what panel.py answers, for the C# port to be held against (Recorded.cs reads it, docs/mac-native.md describes it).

    python dock/Shiftbar.Mac.Tests/record.py          every state that tests/test_mac_panel*.py build, dark and light, with the
                                                      tests' own made-up text widths: panel.json.gz, the same on any machine
    python dock/Shiftbar.Mac.Tests/record.py --real   all that unfolds, frame by frame, with the Mac's fonts (on a Mac only):
                                                      panel-mac.json.gz, which Proof.cs plays in the real window

The clock is the tests' own, and every width that was asked for is written down, so the C# layout needs neither. Record again only
when panel.py has changed on purpose.
"""
import copy
import functools
import gzip
import json
import os
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
REAL = "--real" in sys.argv
if os.environ.get("PYTHONHASHSEED") != "0":  # the tests make process ids of names
    os.environ["PYTHONHASHSEED"] = "0"
    os.execv(sys.executable, [sys.executable, *sys.argv]) if os.name != "nt" else sys.exit(__import__("subprocess").call([sys.executable, *sys.argv]))
sys.path[:0] = [str(ROOT / "src"), str(ROOT / "tests")]

import pytest  # noqa: E402

from shiftbar import panel  # noqa: E402

LOOKS = {id(panel.DARK): "dark", id(panel.LIGHT): "light"}
widths, scenes, states, cases, decks, clicks, asked = {}, {}, {}, [], [], [], []
deep = 0


def plain(x):
    """As JSON has it: a dict whose keys are no texts is a list of its pairs."""
    if isinstance(x, panel.Scene):
        return {"scene": known(scenes, scene(x))}
    if isinstance(x, panel.Hold):
        return {k: plain(getattr(x, k)) for k in ("kind", "key", "start", "top", "keys", "sizes", "cli", "now", "by")}
    if isinstance(x, dict):
        return {k: plain(v) for k, v in x.items()} if all(isinstance(k, str) for k in x) else [[plain(k), plain(v)] for k, v in x.items()]
    if isinstance(x, (set, frozenset)):
        return sorted((plain(v) for v in x), key=str)
    if isinstance(x, (list, tuple)):
        return [plain(v) for v in x]
    return x


def scene(s) -> dict:
    hits = [[*h[:5], panel.key_of(h[5]) if h[4] == "window" else plain(h[5])] for h in s.hits]
    return {"ops": plain(s.ops), "hits": hits, "height": s.height, "parts": plain(s.parts), "trips": {k: plain(v) for k, v in s.trips.items()},
            "pieces": {k: plain(v) for k, v in s.pieces.items()}, "ends": s.ends, "field": plain(s.field), "below": plain(s.below)}


def known(where: dict, what) -> int:
    """Its number: the same thing is written down once."""
    return where.setdefault(json.dumps(what, ensure_ascii=False, separators=(",", ":")), len(where))


def shown(s) -> dict | None:
    return s and {k: plain(getattr(s, k)) for k in ("account", "tile", "asking", "trouble", "strip", "settings", "typing", "more")}


def ease(e) -> dict | None:
    return e and {"now": e.now, "still": e.still, "ways": {k: plain(w) for k, w in e.ways.items()}}


def note(measure):
    """`measure`, which writes down what it was asked."""
    if REAL:
        from shiftbar import panel_mac
        measure = panel_mac.measure

    def noted(text, size, bold=False):
        w = measure(text, size, bold)
        widths[text, round(size, 6), int(bold)] = w
        return w
    return noted


def outermost(name):
    """Marks what is called from outside: only that is recorded."""
    def around(take):
        was = getattr(panel, name)

        @functools.wraps(was)
        def call(*args, **more):
            global deep
            if deep:
                return was(*args, **more)
            deep += 1
            try:
                return take(was, args, more)
            finally:
                deep -= 1
        setattr(panel, name, call)
        return call
    return around


def lays(name):
    @outermost(name)
    def call(was, args, more):
        state, measure, look, now, *_ = args
        if id(look) not in LOOKS:
            return was(*args, **more)
        asked.append((copy.deepcopy(state), measure, now)) if name == "body" else None
        first = None
        for one in (look, panel.LIGHT if look is panel.DARK else panel.DARK):
            how = copy.deepcopy(more) if first is None else later
            if first is None:
                later = copy.deepcopy(more)
                how = more
            case = {"call": name, "look": LOOKS[id(one)], "state": known(states, plain(state)), "now": now,
                    **{k: shown(v) if k == "shown" else ease(v) if k == "ease" else plain(v) for k, v in how.items()}}
            answer = was(state, note(measure), one, now, **how)
            cases.append({**case, "gives": known(scenes, scene(answer)), **({"ways": ease(how["ease"])["ways"]} if how.get("ease") else {})})
            first = first or answer
        return first


for _name in ("body", "header", "footer"):
    lays(_name)


def answers(name, measured=None):
    @outermost(name)
    def call(was, args, more):
        args = list(args)
        said = [LOOKS.get(id(a)) or plain(a) for i, a in enumerate(args) if i != measured]
        if measured is not None:
            args[measured] = note(args[measured])
        answer = was(*args, **more)
        cases.append({"call": name, "args": said, **{k: plain(v) for k, v in more.items()}, "gives": plain(answer)})
        return answer


for _name in ("trips", "out", "homing", "moved", "lifted", "ghost", "parted", "between", "way", "accounts_in", "take", "in_hand", "steps"):
    answers(_name)
answers("places", 1)


def follows(cls, methods, log, sees):
    """Everything an object is asked, in turn, with how it then is."""
    made = cls.__init__

    @functools.wraps(made)
    def init(self, *args, **more):
        made(self, *args, **more)
        self.told = []
        if not deep:
            log.append({"made": plain(args) or plain(list(more.values())), "asked": self.told})
    cls.__init__ = init
    for name in methods:
        def around(was, name=name):
            @functools.wraps(was)
            def call(self, *args, **more):
                global deep
                if deep:
                    return was(self, *args, **more)
                deep += 1
                try:
                    said = [plain(a) for a in args]
                    answer = was(self, *args, **more)
                    self.told.append([name, said, plain(more), plain(answer), sees(self)])
                    return answer
                finally:
                    deep -= 1
            return call
        setattr(cls, name, around(getattr(cls, name)))


follows(panel.Deck, ("place", "split", "seen", "says", "head", "reach", "shows", "over", "press", "end", "settle", "moving"), decks,
        lambda d: {"spots": plain(d.spots), "last": d.last})
follows(panel.Shown, ("click", "leave", "shows"), clicks, shown)


def unfolding():
    """What unfolds, on its way: every place a click leads to, with the agents and with the accounts alone."""
    import test_mac_panel_settings as t
    for agents in (True, False):
        at = t.state(t.one(more=["Sonnet 12% resets Sat 10:00"]), t.one("other", 2, False), view=t.VIEW if agents else None, config={**t.CONFIG, "takeTurns": False})
        for clicks_ in t.EVERY.values():
            s, e = panel.Shown(), panel.Ease(100.0)
            panel.body(at, t.measure, panel.DARK, t.NOW, shown=s, ease=e)
            for i, click in enumerate(clicks_):
                s.click(*click)
                for after in [i / 60 for i in range(25)] if REAL else (0, 0.02, 0.05, 0.1, 0.17, 0.4):  # every frame, to be played
                    e.now = 101.0 + i + after
                    panel.body(at, t.measure, panel.DARK, t.NOW, shown=s, ease=e)


def rest():
    """The head, the foot and the tiles' places of every state that a body was asked for."""
    seen = set()
    for state, measure, now in list(asked):
        if (n := known(states, plain(state))) in seen:
            continue
        seen.add(n)
        view = state.get("view")
        panel.header({**state, "headline": "12% left on work"}, measure, panel.DARK, now)
        panel.footer(state, measure, panel.DARK, now, pinned=bool(n % 2), settings=n % 3 == 0)
        panel.places(state.get("accounts") or [], measure)
        panel.places(state.get("accounts") or [], measure, {g["cli"]: g["accounts"][-1]["number"] for g in state.get("accounts") or [] if g["accounts"]})
        if view:
            panel.trips(view, now)
            panel.out(view, now)


def main():
    tests = [str(p) for p in sorted((ROOT / "tests").glob("test_mac_panel*.py"))]
    code = pytest.main(["-q", "-x" if not REAL else "-q", "-o", "addopts=", "-p", "no:cacheprovider", "--no-header", "--tb=line" if not REAL else "--tb=no", *tests])
    if code and not REAL:  # with the Mac's fonts a test's own figures need not hold
        sys.exit(f"The tests fail ({code}): nothing is recorded.")
    played = len(cases)
    unfolding()
    rest()
    if REAL:
        cases[:] = cases[played:]  # only what is to be played; the tests' states are in the other file
        decks.clear(), clicks.clear()
    looks = {name: dict(look) for name, look in (("dark", panel.DARK), ("light", panel.LIGHT))}
    whole = {"looks": looks, "widths": [[*k, w] for k, w in widths.items()], "states": [json.loads(s) for s in states], "scenes": [json.loads(s) for s in scenes],
             "cases": cases, "decks": [d for d in decks if d["asked"]], "clicks": [c for c in clicks if c["asked"]]}
    path = HERE / ("panel-mac.json.gz" if REAL else "panel.json.gz")
    with open(path, "wb") as raw, gzip.GzipFile(filename="", mode="wb", fileobj=raw, compresslevel=9, mtime=0) as out:
        out.write(json.dumps(whole, ensure_ascii=False, separators=(",", ":")).encode())
    count = {}
    for c in cases:
        count[c["call"]] = count.get(c["call"], 0) + 1
    print(path.name, path.stat().st_size, "bytes:", len(states), "states,", len(scenes), "scenes,", len(widths), "widths,", len(decks), "lists,", len(clicks), "sets of clicks;", count)


if __name__ == "__main__":
    main()
