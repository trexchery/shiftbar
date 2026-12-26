"""The macOS panel as a list of things to draw, and what a click does where.

It knows nothing of AppKit, so it is tested on any system. The words about accounts come from the backend, by the same
rules as on Windows. The look is the Windows panel's: everything is one bar, its figure first on it, large; what needs its
person is the top of the panel.
"""
from __future__ import annotations

from dataclasses import dataclass, field

HERE, UNPLACED = "here", "any"
EDGE, LIST, SIDE = 13, 528, 288  # the margin, the agents' column, the accounts'
WIDE, SLIM, ALONE, HEIGHT, SLIM_HEIGHT = 2 * EDGE + LIST + 16 + SIDE, 440, 2 * EDGE + SIDE, 690, 640
HEAD, TITLE, FOOT = EDGE + 46 + 9, 54, 46  # the top row over the agents; over the accounts alone; the actions
TITLES = {"claude": "Claude", "codex": "Codex", "grok": "Grok", "agy": "Antigravity"}

DARK = dict(back="#121213", card="#1C1C1E", edge="#1C1C1E", frame="#303034", text="#F4F4F5", soft="#C4C4CA", muted="#A2A2AA", faint="#6B6B73",
            core="#2B2B2F", other="#55555C", hot="#FFC53D", warn="#F2B344", lamp="#F2B344", bad="#FF6B74", badge="#1F1F22", thumb="#37373C",
            alarm="#FFC53D", on_alarm="#1A1400", trough="#202022", still="#2E2E31", on_slab="#17110D", on_fill="#F2F2F4",
            ok1="#1D5A40", warn1="#855A0B", bad1="#B3323D", ok0="#193428", warn0="#4B360F", bad0="#51222A",
            claude="#E58A66", codex="#F08FC0", grok="#B79BFF", agy="#79A8FF")
LIGHT = dict(back="#F3F3F3", card="#FFFFFF", edge="#E3E3E6", frame="#D9D9DC", text="#1B1B1D", soft="#45454C", muted="#66666E", faint="#8E8E96",
             core="#E2E2E6", other="#B4B4BC", hot="#7A4A00", warn="#945C00", lamp="#E09400", bad="#C42B3A", badge="#E6E6E9", thumb="#FFFFFF",
             alarm="#FFC94D", on_alarm="#1A1400", trough="#FFFFFF", still="#E9E9EC", on_slab="#FFFFFF", on_fill="#45454C",
             ok1="#A6E0C2", warn1="#F6D183", bad1="#F4A5AA", ok0="#DAF1E5", warn0="#FBEBC8", bad0="#FADCDE",
             claude="#B4532F", codex="#B83A80", grok="#6E45C9", agy="#1F5FD0")


@dataclass
class Scene:
    """`ops`: ("rect", x, y, w, h, radius, fill, line), ("bar", the same, parts) with each part (x, y, w, h, fill) cut to its
    round corners, ("text", x, baseline, text, size, bold, colour), bold 2 the heaviest, and ("icon", centre x, centre y, size,
    name, colour); y goes down. `hits`: (x, y, w, h, what, about)."""
    ops: list = field(default_factory=list)
    hits: list = field(default_factory=list)
    height: float = 0
    density: int = 0

    def rect(self, x, y, w, h, r, fill, line=None):
        self.ops.append(("rect", x, y, w, h, r, fill, line))

    def at(self, x, y):
        """What a click at a point does: the last put there wins."""
        return next(((what, about) for a, b, w, h, what, about in reversed(self.hits) if a <= x < a + w and b <= y < b + h), None)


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


def plan(view: dict, now: float) -> list[dict]:
    """What is shown, top to bottom: windows that need their person, every computer with what runs on it, what waits for a
    computer, and the windows that run nothing."""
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
    home = next((m for m in machines if m["id"] == HERE), machines[0] if machines else None)
    for m in sorted(machines, key=lambda m: m["id"] == HERE):  # this computer last, whatever each is doing
        here = [(w, r) for w, r in runs if r["machine"] == m["id"] or m is home and r["machine"] != UNPLACED and r["machine"] not in ids]
        blocks.append(dict(kind="machine", machine=m, lines=lines(m["id"], here)))
    if queued := [(w, r) for w, r in runs if r["machine"] == UNPLACED]:
        blocks.append(dict(kind="next", title="Up next", lines=lines("", queued)))
    if rest := {key_of(w): w for w in windows if not w.get("runs") and w not in need}:  # one line each, whatever two sources say of it
        blocks.append(dict(kind="rest", windows=list(rest.values())))
    return blocks


def words(view: dict | None, now: float) -> list[tuple[str, str]]:
    """"5 working", "2 need you", "1 late", each with its colour."""
    if not view:
        return []
    windows = view.get("windows") or []
    need = len(needing(view))
    working = sum(1 for w in windows if any(not r.get("waiting") and known(view, r) for r in w["runs"]) or not w["runs"] and w.get("status") == "busy" and not w.get("stopped"))
    late = sum(1 for w in windows if any(known(view, r) and overdue(r, now) for r in w["runs"]))
    return [(f"{working} working" if working else "Nothing working", "text" if working else "muted")] + \
        ([("1 needs you" if need == 1 else f"{need} need you", "warn")] if need else []) + ([(f"{late} late", "warn")] if late else [])


def cores(machine: dict, lines: list[dict]) -> list[str | None]:
    """Which CLI each core works for, one at least for each window and no more than it was given; "other" for the rest of the
    load, None for a core at rest."""
    count = machine.get("cores") or 0
    each = max(1, -(-count // 32))  # of a bigger processor, each mark stands for several
    n = -(-count // each)
    given = [-(-x["workers"] // each) for x in lines if x["workers"] > 0][:n]
    who = [x["window"]["cli"] for x in lines if x["workers"] > 0][:n]
    busy = round((machine.get("cpu") or 0) / 100 * n)
    has, left = [1] * len(given), busy - len(given)
    while left > 0:
        before = left
        for i, g in enumerate(given):
            if left > 0 and has[i] < g:
                has[i] += 1
                left -= 1
        if left == before:
            break
    lit = [c for c, k in zip(who, has) for _ in range(k)][:n]
    lit += ["other"] * (busy - len(lit))
    return lit + [None] * (n - len(lit))


class Painter:
    """Lays the panel out. `measure(text, size, bold)`: how wide a text is; `opened`: what the person unfolded."""

    def __init__(self, measure, look: dict, now: float, opened=frozenset(), emails=None, density=0, slim=False):
        self.measure, self.c, self.now, self.opened, self.emails, self.density, self.slim = measure, look, now, opened, emails or {}, density, slim
        self.slab = 78 if slim else 104
        self.s = Scene()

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
        self.text(x, baseline, text, size if width <= room else size * room / width, colour, bold)

    def cli(self, win) -> str:
        """Its CLI's colour; grey for a check typed in a plain terminal."""
        return self.c.get(win["cli"], self.c["soft"])

    def tint(self, win, part=0.2) -> str:
        return mix(self.cli(win), self.c["card"], part)

    def bar(self, x, y, w, h, parts, ground="card"):
        self.s.ops.append(("bar", x, y, w, h, 9, self.c[ground], self.c["edge"] if self.c["edge"] != self.c["card"] else None, tuple(p for p in parts if p[2] > 0)))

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

    def account(self, cli, a, x, y, w, app=None) -> float:
        """One account: a bar as full as the limit closest to running out. In use it is tall and in full colour."""
        strong, h = a["active"] and not app, 30 if app else 32
        pct = max((m.get("pct") if m.get("pct") is not None else -1 for m in a["meters"]), default=-1)
        figure, off = "–" if pct < 0 else f"{pct:.0f}%", a["disabled"]
        ink = "muted" if off or pct < 0 or a["stale"] else "text"
        whole, right = a["name"] + a["from"], x + w - 12
        nx = x + (24 + max(self.measure(t, 27, 2) for t in (figure, "88%")) if strong else 24 + self.measure("100%", 15, 2))
        wide = self.measure(whole, 14 if strong else 13, strong)
        wrong = not strong and (a["disabled"] or a["stale"] or a.get("odd")) and a["under"]  # told whatever else gives way
        two = not app and (wide * 0.92 > right - nx or bool(wrong) and wide * 0.94 + 10 + self.measure(a["under"][-1], 12, False) > right - nx)
        h = (78 if two else 62) if strong else 48 if two else h
        self.bar(x, y, w, h, [(x, y, max(3, w * min(100, pct) / 100) if pct > 0 else 0, h, self.fill(a, pct, a["active"]))], "trough")
        self.s.hits.append((x, y, w, h, "account", (cli, a["number"])))
        self.text(x + 12, middle(y + h / 2, 27 if strong else 15), figure, 27 if strong else 15, ink, 2)
        if strong:
            self.address(a, nx, y + (24 if two else 27), 14, "muted" if off else "text", True, right - nx, 17 if two else 0)
            under = next((u for u in a["under"] if self.measure(u, 12, False) <= right - nx), "")
            hot = a.get("hot") or ""  # a model's own limit about to stop it: the warning in the line
            if hot and hot in under:
                before, after = under.split(hot, 1)
                nx += self.text(nx, y + h - 17, before, 12, "on_fill")
                nx += self.text(nx, y + h - 17, hot, 12, "hot")
                under = after
            self.text(nx, y + h - 17, under, 12, "on_fill")
            return y + h
        base = middle(y + (h / 2 if not two else 16), 13)
        if app:
            nx += self.text(nx, base, app, 13, "text", True) + 10
        # The whole address comes first; beside it what there is room for.
        full = self.measure(a["from"].strip() if two else whole, 13, False) * (1 if two else 0.94)
        under = next((u for u in a["under"] if nx + full + 10 + self.measure(u, 12, False) <= right), a["under"][-1] if wrong and not two else "")
        if two:
            self.text(right - self.measure(under, 12, False), base + 17, under, 12, "muted" if off else "soft")
        elif under:
            wide = self.measure(under, 12, False)
            self.text(right - wide, base, under, 12, "muted" if off else "hot" if under == a.get("hot") else "on_fill" if app else "soft")
            right -= wide + 10
        self.address(a, nx, base, 13, "muted" if off else "text" if app else "soft", False, right - nx, 17 if two else 0)
        return y + h

    def accounts(self, groups, x, y) -> float:
        for g in groups:
            self.text(x + 1, y + 16, TITLES[g["cli"]], 14, g["cli"], True)
            y += 24
            for a in g["accounts"]:
                y = self.account(g["cli"], a, x, y, SIDE) + 5
            y += 9
        return y - 9

    def strip(self, groups, x, y, w) -> float:
        """The accounts in use, for the compact view."""
        rows = [(g["cli"], a) for g in groups for a in g["accounts"] if a["active"]]
        for cli, a in rows:
            y = self.account(cli, a, x, y, w, TITLES[cli]) + 4
        return y + 5 if rows else y

    # ---- Windows ----

    def tall(self, kind) -> float:
        return {"more": (32, 28, 28), "quiet": (42, 38, 32)}.get(kind, (66, 52, 36))[self.density]

    @property
    def gap(self) -> float:
        return 4 if self.density == 2 else 6

    def row(self, win, x, y, w, h, slab, ink, lead, under="", size=None, part=0.0, line=None):
        """The bar itself: how long, on a slab in its app's colour, and along its foot how far the work is."""
        parts = [(x, y, self.slab, h, slab)]
        if part > 0:
            parts += [(x + self.slab, y + h - 4, w - self.slab, 4, self.c["core"]), (x + self.slab, y + h - 4, (w - self.slab) * min(1, part), 4, line)]
        self.bar(x, y, w, h, parts)
        self.s.hits.append((x, y, w, h, "window", win))
        size = size or (25, 21, 18)[self.density]
        size *= min(1, (self.slab - 12) / max(1, self.measure(lead, size, 2)))
        centre = lambda text, s, bold: x + (self.slab - self.measure(text, s, bold)) / 2
        if not under:
            self.text(centre(lead, size, 2), middle(y + h / 2, size), lead, size, ink, 2)
            return
        base = y + (h - 0.7 * size - 15) / 2 + 0.7 * size
        self.text(centre(lead, size, 2), base, lead, size, ink, 2)
        self.text(centre(under, 12, True), base + 15, under, 12, ink, True)

    def need(self, win, x, y, w) -> float:
        """A window stopped at a limit, or waiting for an answer."""
        h, tx, right, stopped = self.tall("need"), x + self.slab + 14, x + w - 14, win.get("stopped")
        self.row(win, x, y, w, h, self.c["alarm"], "on_alarm", "stopped" if stopped else since(win, self.now) or "now", size=18 if stopped else None)
        why = self.why(win)
        if self.density == 2:
            base = middle(y + h / 2, 14)
            used = self.text(tx, base, name_of(win), 14, "text", True, right - tx - 100)
            room = right - tx - used - 14
            say = "waiting for you" if not stopped else why if self.measure(why, 12, False) <= room else self.back(win)
            wide = min(room, self.measure(say, 12, False))
            self.text(right - wide, base, say, 12, "muted", room=room)
        else:
            base = y + (h - 39) / 2 + 15
            self.text(tx, base, name_of(win), 15, "text", True, right - tx)
            self.text(tx, base + 19, why if stopped else "waiting for your answer", 13, "soft", room=right - tx)
        return y + h + self.gap

    def why(self, win) -> str:
        if not (stopped := win.get("stopped")):
            return "waiting for your answer"
        who, resets = self.emails.get(win.get("account")), stopped.get("resets")
        return (f"{who} hit its limit" if who else "at its limit") + (f" · {self.back(win)}" if resets and resets > self.now else "")

    def back(self, win) -> str:
        resets = win["stopped"].get("resets")
        return f"back in {age(resets - self.now) or '1m'}" if resets and resets > self.now else "at its limit"

    def windows(self, view, x, y, w, between=None) -> float:
        """`between(y)`: draws what stands under the windows that need their person, and says where it ended."""
        blocks = plan(view, self.now)
        need = [b for b in blocks if b["kind"] == "need"]
        if self.slim or len(need) > 1:  # the head tells of a single one
            for b in need:
                y = self.need(b["window"], x, y, w)
            y += 4 if need else 0
        if between:
            y = between(y)
        for b in (b for b in blocks if b["kind"] != "need"):
            y = self.block(view, b, x, y, w)
        if not view.get("windows"):
            self.text(x + 1, y + 16, "No agent is open. Start one in any terminal and it shows up here.", 13, "muted", room=w)
            y += 30
        return y

    def block(self, view, b, x, y, w) -> float:
        if b["kind"] == "machine":
            y = self.machine(b["machine"], b["lines"], x, y, w)
        elif b.get("title"):
            self.text(x + 1, y + 18, b["title"], 14, "soft", True)
            y += 28
        elif b["kind"] == "rest":  # those that run nothing: one small line until asked for
            n, all_, is_open = len(b["windows"]), len({key_of(w) for w in view["windows"]}), "rest" in self.opened
            wide = self.text(x + 1, y + 18, f"{n}{' more' if n < all_ else ''} window{'s' * (n > 1)}", 12, "muted")
            self.s.ops.append(("icon", x + wide + 11, y + 14, 8, "chevron.up" if is_open else "chevron.down", self.c["muted"]))
            self.s.hits.append((x, y, wide + 24, 28, "fold", "rest"))
            y += 28
            if not is_open:
                return y
        for line in b.get("lines") or []:
            y = self.line(view, line, x, y, w)
        for win in b.get("windows") or []:
            h, busy, right = self.tall("quiet"), win.get("status") == "busy", x + w - 14
            self.row(win, x, y, w, h, self.tint(win) if busy else self.c["still"], self.cli(win) if busy else "muted", since(win, self.now) or "–", size=17)
            base, say = middle(y + h / 2, 14), state_of(win)
            wide = self.text(right - self.measure(say, 12, False), base, say, 12, "muted")
            self.text(x + self.slab + 14, base, name_of(win), 14, "text" if busy else "soft", True, w - self.slab - 28 - wide - 12)
            y += h + self.gap
        return y + 8

    def machine(self, m, lines, x, y, w) -> float:
        """How busy it is, its name, its memory and disk; and its cores, in the colours of who has them at work."""
        base, up, left, right = y + 21, m.get("up"), x + 1, x + w
        gb = lambda n: f"{n / 2**40:.1f} TB" if n >= 1000 * 2**30 else f"{n / 2**30:.0f} GB"
        if up and m.get("cpu") is not None:
            left += self.text(left, base, f"{m['cpu']:.0f}%", 20, "text", 2) + 9
        aside = []
        if not up:
            note = m.get("note") or ""
            aside = [("not reachable" + (f" · {note[0].lower()}{note[1:]}" if note else ""), "warn")]
        else:
            if m.get("diskTotal"):
                aside.append((f"disk {gb(m['diskFree'])} free", "warn" if 1 - m["diskFree"] / m["diskTotal"] >= 0.96 else "muted"))
            if m.get("ramTotal"):
                aside.append((f"RAM {m['ramUsed'] / 2**30:.0f} of {gb(m['ramTotal'])}", "warn" if m["ramUsed"] / m["ramTotal"] >= 0.92 else "muted"))
        for text, colour in aside:
            wide = min(self.measure(text, 12, False), right - left - 80)
            self.text(right - wide, base, text, 12, colour, room=wide + 0.5)
            right -= wide + 14
        self.text(left, base, m["name"], 15, "text" if up else "muted", True, right - left)
        marks = cores(m, lines) if up else []
        if not marks:
            return y + 34
        part, h = (w + 3) / len(marks), 20 if self.slim else 24
        for i, cli in enumerate(marks):
            self.s.rect(x + i * part, y + 31, part - 3, h, 3.5, self.c["core"] if cli is None else self.c.get(cli, self.c["soft"]))
        return y + 31 + h + (7 if self.slim else 9)

    def line(self, view, line, x, y, w) -> float:
        """A window and what it is doing."""
        win, r, more = line["window"], line["run"], line["more"]
        h, tx, right, two = self.tall("line"), x + self.slab + 14, x + w - 14, self.density < 2
        sure, waiting, late = known(view, r), bool(r.get("waiting")), overdue(r, self.now) and known(view, r)
        ago, est, full = self.now - r["started"], r.get("estimate"), sure and not waiting
        count = f"{line['workers']} worker" + "s" * (line["workers"] != 1) if full else ""
        self.row(win, x, y, w, h, self.cli(win) if full else self.tint(win), "on_slab" if full else self.cli(win), ticker(ago) if sure else "–",
                 ("queued" if waiting and sure else count) if two else "", part=max(0.01, min(1, ago / est)) if full and est else 0, line=self.c["lamp"] if late else mix(self.cli(win), self.c["core"], 0.62))
        note = "" if not sure else "late" if late else r["phase"][0].lower() + r["phase"][1:] if r.get("phase") else "" if waiting else f"usual {short(est)}" if est and two else ""
        size, colour = 15 if two else 14, "text" if sure else "soft"
        base = y + (h - 39) / 2 + 15 if two else middle(y + h / 2, size)
        end = right
        if not two and (last := "queued" if waiting and sure else count):
            end -= self.text(end - self.measure(last, 12, False), base, last, 12, "soft") + 10
        if not two and late:
            end -= self.text(end - self.measure("late", 12, True), base, "late", 12, "warn", True) + 10
        if more:
            says = f"{len(more)} more" + ("" if not two else " run" if len(more) == 1 else " runs")
            wide = self.measure(says, 12, True)
            self.s.ops.append(("icon", end - 4, base - 4, 8, "chevron.up" if line["key"] in self.opened else "chevron.down", self.c["soft"]))
            self.text(end - 13 - wide, base, says, 12, "text", True)
            self.s.hits.append((end - 21 - wide, y, wide + 29, h * 0.56 if two else h, "fold", line["key"]))
            end -= wide + 27
        used = self.text(tx, base, name_of(win), size, colour, True, end - tx)
        if two:
            stop = right
            if note:
                wide = min(self.measure(note, 12, late), (right - tx) / 2)
                self.text(right - wide, base + 19, note, 12, "warn" if late else "muted", late, room=wide + 0.5)
                stop -= wide + 12
            self.text(tx, base + 19, r["label"], 13, "soft", room=stop - tx)
        elif end - tx - used - 28 > 60:
            self.text(tx + used + 14, base, f"{note} · {r['label']}" if note and not late else r["label"], 13, "muted", room=end - tx - used - 28)
        y += h + self.gap
        if more and line["key"] in self.opened:
            for o in more:
                oh, sure, n = self.tall("more"), known(view, o), workers_of(o)
                self.row(win, x, y, w, oh, self.tint(win), self.cli(win), ticker(self.now - o["started"]) if sure else "–", size=14)
                base, late = middle(y + oh / 2, 13), sure and overdue(o, self.now)
                aside = "late" if late else o.get("phase") or (f"{n} worker" + "s" * (n > 1) if n else "queued")
                wide = min(self.measure(aside, 12, False), (right - tx) / 2)
                self.text(right - wide, base, aside, 12, "warn" if late else "muted", room=wide + 0.5)
                self.text(tx, base, o["label"], 13, "soft", room=right - tx - wide - 12)
                y += oh + self.gap
        return y

    def head(self, view, x, y, w):
        """How many are working; or, when one window alone needs its person, that window."""
        need = needing(view)
        if self.slim or len(need) != 1:
            for i, (text, colour) in enumerate(words(view, self.now)):
                x += self.text(x + 2, y + 33, text, 15 if i else 27, colour, True if i else 2) + 16
            return
        (win,), dark = need, "on_alarm"
        self.s.ops.append(("bar", x, y, w, 46, 9, self.c["alarm"], None, ()))
        self.s.hits.append((x, y, w, 46, "window", win))
        lead = "stopped" if win.get("stopped") else since(win, self.now) or "now"
        size = 15 if win.get("stopped") else 24
        self.text(x + (self.slab - self.measure(lead, size, 2)) / 2, middle(y + 23, size), lead, size, dark, 2)
        right = x + w - 16
        self.s.ops.append(("icon", right - 6, y + 23, 12, "arrow.up.forward", self.c[dark]))
        right -= 20 + self.text(right - 20 - self.measure("Open", 14, True), middle(y + 23, 14), "Open", 14, dark, True)
        tx, says = x + self.slab + 14, self.why(win)
        room = right - 16 - tx
        if self.measure(name_of(win), 15, True) + 8 + self.measure(says, 13, False) <= room:
            used = self.text(tx, middle(y + 23, 15), name_of(win), 15, dark, True)
            self.text(tx + used + 8, middle(y + 23, 15), says, 13, dark)
        else:
            self.text(tx, y + 20, name_of(win), 15, dark, True, room)
            self.text(tx, y + 36, says, 12, dark, room=room)


def middle(y: float, size: float) -> float:
    """The baseline of letters whose capitals stand around `y`."""
    return y + 0.355 * size


def short(seconds: float) -> str:
    """"40s", "4m", "1h 20m"."""
    return f"{max(1, round(seconds))}s" if seconds < 90 else f"{round(seconds / 60)}m" if seconds < 5400 else f"{int(seconds // 3600)}h {int(seconds % 3600 // 60)}m"


def mix(a: str, b: str, part: float) -> str:
    """`part` of colour `a`, the rest `b`."""
    return "#" + "".join(f"{round(int(a[i:i + 2], 16) * part + int(b[i:i + 2], 16) * (1 - part)):02X}" for i in (1, 3, 5))


def _emails(groups) -> dict:
    return {a["number"]: a["name"] + a["from"] if a["from"].startswith("@") else a["from"].strip() for g in groups if g["cli"] == "claude" for a in g["accounts"]}


def body(state: dict, measure, look: dict, now: float, *, slim=False, opened=frozenset(), room=HEIGHT - HEAD - FOOT, density=0) -> Scene:
    """What the agents do, under the head; without them, the accounts. `state`: `accounts` (the backend's `panel`), `view` (its
    `agents` event; None: not shown). The bars draw together before the list is taller than `room`; `density`: how close they
    stood, so that a command that comes and goes moves nothing."""
    groups, view = state.get("accounts") or [], state.get("view")
    if not view:
        return side(state, measure, look, now, x=EDGE)
    for d in (1, 2) if slim else (0, 1, 2):
        p = Painter(measure, look, now, opened, _emails(groups), d, slim)
        w = SLIM - 2 * EDGE if slim else LIST
        end = p.windows(view, EDGE, 0, w, (lambda y: p.strip(groups, EDGE, y, w)) if slim else None)
        if end - 8 + (40 if d < density else 0) <= room:
            break
    p.s.height, p.s.density = end, d
    return p.s


def side(state: dict, measure, look: dict, now: float, *, x=0) -> Scene:
    """The accounts, each CLI's under its name."""
    p, groups = Painter(measure, look, now), state.get("accounts") or []
    p.s.height = p.accounts(groups, x, 0) if groups else 40
    if not groups:
        p.text(x + 1, 20, "No accounts yet. Add one from the menu.", 13, "muted", room=SIDE)
    return p.s


def header(state: dict, measure, look: dict, now: float, *, slim=False) -> Scene:
    groups, view = state.get("accounts") or [], state.get("view")
    p = Painter(measure, look, now, emails=_emails(groups), slim=slim and bool(view))
    if view:
        p.head(view, EDGE, EDGE, SLIM - 2 * EDGE if slim else LIST)
    else:
        p.text(EDGE + 1, 23, "Shiftbar", 14, "text", True)
        p.text(EDGE + 1, 42, state.get("headline") or "", 11.7, "muted", room=SIDE)
    p.s.height = HEAD if view else TITLE
    return p.s


def footer(state: dict, measure, look: dict, now: float, *, slim=False, pinned=False) -> Scene:
    """The actions, out of the way at the left; beside them how the accounts are, or for ten minutes what an agent's command
    failed at."""
    p, view, x, y = Painter(measure, look, now), state.get("view"), EDGE, FOOT / 2
    if view:
        p.s.rect(x, y - 13, 60, 26, 7, look["badge"])
        p.s.rect(x + (30 if slim else 2), y - 11, 28, 22, 5, look["thumb"])
        for i, icon in enumerate(("sidebar.left", "list.bullet")):
            p.s.ops.append(("icon", x + 16 + i * 28, y, 12, icon, look["text" if bool(i) == slim else "muted"]))
        p.s.hits.append((x, y - 13, 60, 26, "view", None))
        x += 68
    for what, icon in (("refresh", "arrow.clockwise"), ("menu", "gearshape"), ("pin", "pin.fill" if pinned else "pin"), ("close", "xmark")):
        p.s.ops.append(("icon", x + 14, y, 13, icon, look["text" if what == "pin" and pinned else "muted"]))
        p.s.hits.append((x, y - 14, 28, 28, what, None))
        x += 30
    if view:
        x, base, right, last = x + 16, y + 4, (SLIM if slim else WIDE) - EDGE, view.get("last")
        ago = now - ((last or {}).get("at") or 0)
        if last and last.get("ok") is False and ago < 600:
            what, _, how = last["text"].rpartition(" · ")
            x += p.text(x, base, how if what else "failed", 12, "bad", True) + 8
            if last.get("window"):
                x += p.text(x, base, last["window"], 12, last.get("cli") or "soft", room=(right - x) * 0.6) + 8
            says, colour = (what or last["text"]) + (f" · {age(ago)} ago" if ago >= 60 else ""), "soft"
        else:
            says, colour = state.get("headline") or "", "muted"
        while measure(says, 12, False) > right - x and " · " in says:  # what has no room goes whole
            says = says.rpartition(" · ")[0]
        if colour == "muted" or right - x >= 100 or measure(says, 12, False) <= right - x:
            p.text(x, base, says, 12, colour, room=right - x)
    p.s.height = FOOT
    return p.s
