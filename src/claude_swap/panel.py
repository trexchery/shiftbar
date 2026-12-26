"""The macOS panel as a list of things to draw, and what a click does where.

It knows nothing of AppKit, so it is tested on any system. The words about accounts come from the backend, by the same
rules as on Windows. The look is the Windows panel's: every figure at the left, in fixed columns, what it is of beside it.
"""
from __future__ import annotations

from dataclasses import dataclass, field

HERE, UNPLACED = "here", "any"
WIDE, SLIM, HEIGHT, SLIM_HEIGHT, HEAD = 824, 446, 640, 584, 52
TITLES = {"claude": "Claude", "codex": "Codex", "grok": "Grok", "agy": "Antigravity"}

DARK = dict(back="#121213", card="#1C1C1E", edge="#29292C", frame="#303034", alert="#72572A", text="#F4F4F5", soft="#C4C4CA", muted="#A2A2AA", faint="#6B6B73", track="#2F2F34",
            core="#2B2B2F", ok="#46C98B", warn="#F2B344", lamp="#F2B344", bad="#FF6B74", hover="#28282B", badge="#1F1F22", thumb="#37373C",
            claude="#E58A66", codex="#F08FC0", grok="#B79BFF", agy="#79A8FF")
LIGHT = dict(back="#F3F3F3", card="#FFFFFF", edge="#E3E3E6", frame="#D9D9DC", alert="#E09400", text="#1B1B1D", soft="#45454C", muted="#66666E", faint="#8E8E96", track="#E3E3E6",
             core="#E7E7EA", ok="#0F8A5F", warn="#945C00", lamp="#E09400", bad="#C42B3A", hover="#F2F2F4", badge="#E6E6E9", thumb="#FFFFFF",
             claude="#B4532F", codex="#B83A80", grok="#6E45C9", agy="#1F5FD0")


@dataclass
class Scene:
    """`ops`: ("rect", x, y, w, h, radius, fill, line), ("text", x, baseline, text, size, bold, colour) and
    ("icon", centre x, centre y, size, name, colour); y goes down. `hits`: (x, y, w, h, what, about)."""
    ops: list = field(default_factory=list)
    hits: list = field(default_factory=list)
    height: float = 0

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


def state_of(w: dict, now: float) -> str:
    word = {"busy": "working", "waiting": "waiting", "": "open"}.get(w.get("status"), "idle")
    return f"{word} {age(now - w['since'])}".strip() if w.get("since") else word


def known(view: dict, run: dict) -> bool:
    """A computer that does not answer says nothing true about its runs any more."""
    return next((m.get("up") for m in view["machines"] if m["id"] == run["machine"]), True) is not False


def plan(view: dict, now: float) -> list[dict]:
    """What is shown, top to bottom: windows that need their person, every computer with what runs on it, what waits for a
    computer, and the windows that run nothing."""
    windows, machines = view.get("windows") or [], view.get("machines") or []
    need = [w for w in windows if w.get("stopped")] + [w for w in windows if not w.get("stopped") and w.get("status") == "waiting"]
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
    if rest := [w for w in windows if not w.get("runs") and w not in need]:
        blocks.append(dict(kind="rest", title="Other windows" if len(rest) < len(windows) else "Open windows", windows=rest))
    return blocks


def pills(view: dict | None, now: float) -> list[tuple[str, str]]:
    """"5 working", "2 need you", "1 late", each with its colour."""
    if not view:
        return []
    windows = view.get("windows") or []
    need = sum(1 for w in windows if w.get("stopped") or w.get("status") == "waiting")
    working = sum(1 for w in windows if any(not r.get("waiting") and known(view, r) for r in w["runs"]) or not w["runs"] and w.get("status") == "busy" and not w.get("stopped"))
    late = sum(1 for w in windows if any(known(view, r) and overdue(r, now) for r in w["runs"]))
    return [(f"{working} working" if working else "Nothing working", "ok" if working else "muted")] + \
        ([("1 needs you" if need == 1 else f"{need} need you", "lamp")] if need else []) + ([(f"{late} late", "lamp")] if late else [])


def cores(machine: dict, lines: list[dict]) -> list[str | None]:
    """Which CLI each core works for: never more lit than the load says or were given, and one at least for each window."""
    count = machine.get("cores") or 0
    each = max(1, -(-count // 32))  # of a bigger processor, each mark stands for several
    n = -(-count // each)
    given = [-(-x["workers"] // each) for x in lines if x["workers"] > 0][:n]
    who = [x["window"]["cli"] for x in lines if x["workers"] > 0][:n]
    has, left = [1] * len(given), round((machine.get("cpu") or 0) / 100 * n) - len(given)
    while left > 0:
        before = left
        for i, g in enumerate(given):
            if left > 0 and has[i] < g:
                has[i] += 1
                left -= 1
        if left == before:
            break
    lit = [c for c, k in zip(who, has) for _ in range(k)][:n]
    return lit + [None] * (n - len(lit))


class Painter:
    """Lays the panel out. `measure(text, size, bold)`: how wide a text is; `opened`: what the person unfolded."""

    def __init__(self, measure, look: dict, now: float, opened=frozenset(), emails=None):
        self.measure, self.c, self.now, self.opened, self.emails = measure, look, now, opened, emails or {}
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

    def card(self, x, y, w, h, line="edge"):
        self.s.rect(x, y, w, h, 10, self.c["card"], self.c[line])

    def tone(self, pct, calm):
        return "muted" if pct is None else "bad" if pct >= 95 else "warn" if pct >= 80 else calm

    # ---- Accounts ----

    def accounts(self, groups, x, y, w=320) -> float:
        column, name_x = 62, x + 14 + 2 * 62 + 12
        for g in groups:
            kinds = [k["kind"] for k in g["columns"]]
            second = lambda kind: kind != "5h" and not (len(kinds) > 1 and kind == kinds[0])  # the week is always the second
            room = x + w - 14 - name_x
            split = [self.measure(a["name"], 13.3, a["active"]) + self.measure(a["from"], 13.3, False) > room / 0.92 for a in g["accounts"]]
            tall = [(56 if a["active"] else 48) + (17 if two else 0) for a, two in zip(g["accounts"], split)]
            foot = 3 if g["accounts"][-1]["active"] else 6
            self.card(x, y, w, 28 + sum(tall) + foot)
            for k in g["columns"]:
                self.text(x + 14 + column * second(k["kind"]), y + 22, k["word"], 12, "muted")
            self.text(name_x, y + 22, TITLES[g["cli"]], 12.7, g["cli"], True)
            y += 28
            for i, (a, h, two) in enumerate(zip(g["accounts"], tall, split)):
                on, off = a["active"], a["disabled"]
                if i:
                    self.s.rect(x + 14, y, w - 28, 1, 0, self.c["edge"])
                if on:
                    self.s.rect(x, y + h / 2 - 18, 3, 36, 1.5, self.c[g["cli"]])
                first = y + (25 if on else 21)
                for m in a["meters"]:
                    mx, pct = x + 14 + column * second(m["kind"]), m.get("pct")
                    calm = "faint" if a["stale"] and not off else "text" if on else "soft"
                    self.text(mx, first, "–" if pct is None else f"{pct:.0f}%", 19 if on else 17.3, "muted" if off and pct is not None else self.tone(pct, calm), True)
                    thick, by = (5, first + 7.5) if on else (3.5, first + 8)
                    self.s.rect(mx, by, 48, thick, thick / 2, self.c["track"])
                    if pct:
                        self.s.rect(mx, by, max(thick, 48 * min(100, pct) / 100), thick, thick / 2,
                                    self.c["faint" if off else "bad" if pct >= 95 else "lamp" if pct >= 80 else "ok"])
                front = "muted" if off else "text" if on else "soft"
                if two:
                    self.shrink(name_x, first, a["name"], 13.3, front, on, room)
                    self.shrink(name_x, first + 17, a["from"].strip(), 13.3, "muted", False, room)
                else:
                    size = min(13.3, 13.3 * room / max(1, self.measure(a["name"], 13.3, on) + self.measure(a["from"], 13.3, False)))
                    used = self.text(name_x, first, a["name"], size, front, on)
                    self.text(name_x + used, first, a["from"], size, "muted")
                under = next((u for u in a["under"] if self.measure(u, 12, False) <= room), a["under"][-1])
                self.text(name_x, first + (34 if two else 17), under, 12, "muted", room=room)
                self.s.hits.append((x, y, w, h, "account", (g["cli"], a["number"])))
                y += h
            y += foot + 8
        return y

    def strip(self, groups, x, y, w) -> float:
        """The accounts in use, a line each."""
        rows = [(g["cli"], a) for g in groups for a in g["accounts"] if a["active"]]
        if not rows:
            return y
        cli_x = x + 14 + 122
        name_x = cli_x + 78
        whole = [self.measure(a["name"] + a["from"], 12, True) <= (x + w - 14 - name_x) / 0.92 for _, a in rows]
        self.card(x, y, w, 24 + sum(30 if ok else 50 for ok in whole))
        self.text(x + 14, y + 17, "5h used", 12, "muted")
        self.text(x + 70, y + 17, "week used", 12, "muted")
        y += 24
        for (cli, a), ok in zip(rows, whole):
            self.s.rect(x + 14, y, w - 28, 1, 0, self.c["edge"])
            for kind, mx in (("5h", x + 14), ("wk", x + 70)):
                pct = next((m.get("pct") for m in a["meters"] if m["kind"] == kind), None)
                self.text(mx, y + 19, "–" if pct is None else f"{pct:.0f}%", 14, self.tone(pct, "faint" if a["stale"] else "text"), True)
            self.text(cli_x, y + 19, TITLES[cli], 12, cli, True)
            ax, ay = (name_x, y + 19) if ok else (cli_x, y + 39)
            size = 12 * min(1, (x + w - 14 - ax) / (self.measure(a["name"], 12, True) + self.measure(a["from"], 12, False)))
            used = self.text(ax, ay, a["name"], size, "text", True)
            self.text(ax + used, ay, a["from"], size, "muted")
            h = 30 if ok else 50
            self.s.hits.append((x, y, w, h, "account", (cli, a["number"])))
            y += h
        return y + 8

    # ---- Windows ----

    def windows(self, view, x, y, w, slim=False, between=None) -> float:
        """`between(y)`: draws what stands under the windows that need their person, and says where it ended."""
        blocks = plan(view, self.now)
        for b in (b for b in blocks if b["kind"] == "need"):
            y = self.need(b["window"], x, y, w, slim)
        if between:
            y = between(y)
        for b in (b for b in blocks if b["kind"] != "need"):
            y = self.block(view, b, x, y, w, slim)
        if not view.get("windows"):
            self.text(x + 14, y + 20, "No agent is open. Start one in any terminal and it shows up here.", 12.5, "muted", room=w - 28)
            y += 36
        return y

    def lead(self, x, slim):
        return x + (92 if slim else 96)

    def need(self, win, x, y, w, slim) -> float:
        tx, right, cli = self.lead(x, slim), x + w - 14, self.cli(win)
        stopped = win.get("stopped")
        h = (44 if slim else 58) if stopped else (33 if slim else 42)
        self.card(x, y, w, h, "alert")
        base = y + ((18 if slim else 23) if stopped else h / 2 + 5)
        since = age(self.now - win["since"]) if win.get("since") and not stopped else ""
        self.text(x + 14, base, "stopped" if stopped else since or "waiting", 13.3 if since else 12.5, "warn", True)
        used = self.text(tx, base, name_of(win), 14, cli, True, right - tx - 100)
        if stopped:
            who, resets = self.emails.get(win.get("account")), stopped.get("resets")
            why = f"{who} hit its limit" if who else "at its limit"
            if resets and resets > self.now:
                why += f" · back in {age(resets - self.now) or '1m'}"
            self.text(tx, base + (17 if slim else 20), why, 12.5, "soft", room=right - tx)
        elif since:
            self.text(tx + used + 12, base, "waiting for you", 12.5, "soft", room=right - tx - used - 12)
        self.s.hits.append((x, y, w, h, "window", win))
        return y + h + (6 if slim else 8)

    def block(self, view, b, x, y, w, slim) -> float:
        top, tx, right = y, self.lead(x, slim), x + w - 14
        slot = len(self.s.ops)  # the card lies under what it holds, and is as tall as that turns out
        if b["kind"] == "machine":
            y = self.machine(b["machine"], b["lines"], x, y, w, slim)
        else:
            self.text(x + 14, y + 22, b["title"], 12.5, "muted", True)
            y += 32
        for i, line in enumerate(b.get("lines") or []):
            y = self.line(view, line, x, y, w, slim, i > 0)
        for win in b.get("windows") or []:
            h = 27 if slim else 30
            busy, base = win.get("status") == "busy", y + h / 2 + 4.5
            self.text(x + 14, base, state_of(win, self.now), 12.5 if not slim else 12, "soft" if busy else "muted", room=tx - x - 18)
            colour = self.cli(win) if busy else mix(self.cli(win), self.c["card"], 0.9)
            self.text(tx, base, name_of(win), 12.5 if not slim else 12, colour, room=right - tx)
            self.s.hits.append((x + 5, y, w - 10, h, "window", win))
            y += h
        up = b["kind"] != "machine" or b["machine"].get("up")
        y += 1 if b.get("lines") else 7 if up else 1  # a line keeps its own room below
        self.s.ops.insert(slot, ("rect", x, top, w, y - top, 10, self.c["card"], self.c["edge"]))
        return y + 8

    def machine(self, m, lines, x, y, w, slim) -> float:
        top, base = y, y + (21 if slim else 26)
        up = m.get("up")
        nx = x + 14 + self.text(x + 14, base, m["name"], 13.7 if slim else 15, "text" if up else "muted", True, w - 230) + 11
        if not up:
            note = m.get("note") or ""
            self.text(nx, base, "not reachable" + (f" · {note[0].lower()}{note[1:]}" if note else ""), 13, "warn", room=x + w - 14 - nx)
            return y + (32 if slim else 39)
        if m.get("cpu") is not None:
            nx += self.text(nx, base, f"{m['cpu']:.0f}% busy", 13, "soft") + 14
        ram = 100 * m["ramUsed"] / m["ramTotal"] if m.get("ramTotal") else 0
        disk = 100 - 100 * m["diskFree"] / m["diskTotal"] if m.get("diskTotal") else 0
        free = f"{m.get('diskFree', 0) / 2**30:.0f}G"
        if ram >= 92 or disk >= 96:
            self.text(nx, base, "memory almost full" if ram >= 92 else f"{free} of disk left", 13, "warn", room=x + w - 14 - nx)
        y += 32 if slim else 39
        marks = cores(m, lines)
        if marks:
            part, h = (w - 28 + 3) / len(marks), 8 if slim else 10
            for i, cli in enumerate(marks):
                self.s.rect(x + 14 + i * part, y, part - 3, h, 2.5, self.c["core"] if cli is None else self.c.get(cli, self.c["soft"]))
            y += 14 if slim else 17
        if "m" + m["id"] in self.opened:
            part = (w - 28 - 40) / 3
            total = m.get("ramTotal") or 0
            for i, (figure, label, pct, warn, bad) in enumerate(((f"{m.get('cpu') or 0:.0f}%", "CPU", m.get("cpu") or 0, 90, 101),
                                                                 (f"{m['ramUsed'] / 2**30:.0f} of {total / 2**30:.0f}G" if total else "–", "Memory", ram, 75, 90), (free + " free", "Disk", disk, 85, 95))):
                px = x + 14 + i * (part + 20)
                self.text(px + self.text(px, y + 16, figure, 12, "text", True) + 7, y + 16, label, 12, "muted")
                self.s.rect(px, y + 24, part, 5, 2.5, self.c["track"])
                if pct > 0.5:
                    self.s.rect(px, y + 24, max(5, part * min(100, pct) / 100), 5, 2.5, self.c["bad" if pct >= bad else "lamp" if pct >= warn else "ok"])
            y += 40
        self.s.hits.append((x, top, w, y - top, "fold", "m" + m["id"]))
        return y

    def line(self, view, line, x, y, w, slim, rule) -> float:
        win, r, more = line["window"], line["run"], line["more"]
        tx, right, h = self.lead(x, slim), x + w - 14, 48 if slim else 59
        small = 12 if slim else 12.5
        one, two = (y + 19, y + 37) if slim else (y + 24, y + 44)
        sure, waiting, late = known(view, r), bool(r.get("waiting")), overdue(r, self.now) and known(view, r)
        if rule:
            self.s.rect(x + 14, y, w - 28, 1, 0, self.c["edge"])
        self.s.hits.append((x + 5, y + 3, w - 10, h - 5, "window", win))
        calm = sure and not waiting
        self.text(x + 14, one, ticker(self.now - r["started"]) if sure else "–", 15 if slim else 16.7, "warn" if late else "text" if calm else "muted", True)
        if waiting and sure:
            self.text(x + 14, two, "waiting", small, "muted")
        elif sure:
            used = self.text(x + 14, two, str(line["workers"]), small, "text", True)
            self.text(x + 14 + used, two, " worker" if line["workers"] == 1 else " workers", small, "soft")
        nx = tx + self.text(tx, one, name_of(win), 13.3 if slim else 14, self.cli(win) if sure else mix(self.cli(win), self.c["card"], 0.9), True, right - tx - 110) + 12
        if more:
            open_ = line["key"] in self.opened
            used = self.text(nx, one, f"+{len(more)} more", small, "soft")
            self.s.ops.append(("icon", nx + used + 10, one - 4, 8, "chevron.up" if open_ else "chevron.down", self.c["soft"]))
            self.s.hits.append((nx - 7, y, used + 28, h / 2, "fold", line["key"]))
            nx += used + 28
        if late:
            nx += self.text(nx, one, "late", small, "warn") + 12
        if r.get("phase") and sure:
            self.text(nx, one, r["phase"][0].lower() + r["phase"][1:], small, "soft", room=max(0, right - nx))
        self.text(tx, two, r["label"], small, "soft" if calm else "muted", room=right - tx)
        y += h
        if more and line["key"] in self.opened:
            for o in more:
                oh = 27 if slim else 29
                base, calm = y + oh / 2 + 4.5, not o.get("waiting") and known(view, o)
                self.text(x + 14, base, ticker(self.now - o["started"]), small, "warn" if overdue(o, self.now) else "text" if calm else "muted")
                n = workers_of(o)
                aside = o.get("phase") or ("waiting its turn" if not n else f"{n} worker" + "s" * (n > 1))
                used = self.text(tx, base, o["label"], small, "soft" if calm else "muted", room=right - tx - self.measure(aside, small, False) - 12)
                self.text(tx + used + 12, base, aside, small, "muted")
                self.s.hits.append((x + 5, y, w - 10, oh, "window", win))
                y += oh
        return y


def mix(a: str, b: str, part: float) -> str:
    """`part` of colour `a`, the rest `b`."""
    return "#" + "".join(f"{round(int(a[i:i + 2], 16) * part + int(b[i:i + 2], 16) * (1 - part)):02X}" for i in (1, 3, 5))


def body(state: dict, measure, look: dict, now: float, *, slim=False, opened=frozenset()) -> Scene:
    """All under the header. `state`: `accounts` (the backend's `panel`), `view` (its `agents` event; None: not shown)."""
    groups, view = state.get("accounts") or [], state.get("view")
    emails = {a["number"]: a["name"] + a["from"] if a["from"].startswith("@") else a["from"].strip() for g in groups if g["cli"] == "claude" for a in g["accounts"]}
    p = Painter(measure, look, now, opened, emails)
    if slim and view:
        end = p.windows(view, 12, 0, SLIM - 24, True, lambda y: p.strip(groups, 12, y, SLIM - 24))
    else:
        end = p.accounts(groups, 10, 0)
        if not groups:
            p.text(24, 24, "No accounts yet. Add one from the menu.", 12.5, "muted")
            end = 40
        if view:
            end = max(end, p.windows(view, 348, 0, 462))
    p.s.height = end
    return p.s


def header(state: dict, measure, look: dict, now: float, *, slim=False, pinned=False) -> Scene:
    p, view = Painter(measure, look, now), state.get("view")
    width = SLIM if slim and view else WIDE if view else 340
    x = 14
    if not (slim and view):
        p.s.ops.append(("logo", 14, 14, 24))
        p.text(48, 24, "Shiftbar", 13.7, "text", True)
        p.text(48, 41, state.get("headline") or "", 11.7, "muted", room=(300 if view else 190))
        x = 350
    for text, colour in pills(view, now):
        p.s.rect(x, 22, 8, 8, 4, look[colour])
        x += 13 + p.text(x + 13, 30.5, text, 12 if slim else 12.5, "warn" if colour == "lamp" else "text", True) + (12 if slim else 18)
    x = width - 24
    for what, icon in (("close", "xmark"), ("pin", "pin.fill" if pinned else "pin"), ("menu", "gearshape"), ("refresh", "arrow.clockwise")):
        p.s.ops.append(("icon", x, 26, 13, icon, look["text" if what == "pin" and pinned else "muted"]))
        p.s.hits.append((x - 14, 12, 28, 28, what, None))
        x -= 29
    if view:
        x -= 48
        p.s.rect(x, 13, 60, 26, 7, look["badge"])
        p.s.rect(x + (30 if slim else 2), 15, 28, 22, 5, look["thumb"])
        for i, icon in enumerate(("sidebar.left", "list.bullet")):
            p.s.ops.append(("icon", x + 16 + i * 28, 26, 12, icon, look["text" if bool(i) == slim else "muted"]))
        p.s.hits.append((x, 13, 60, 26, "view", None))
    p.s.height = HEAD
    return p.s


def footer(state: dict, measure, look: dict, now: float, *, slim=False) -> Scene:
    """The check that ended last, in one line under the runs and in their columns: how long ago, in which window, what.
    Nothing after an hour."""
    p, last, left = Painter(measure, look, now), (state.get("view") or {}).get("last"), 12 if slim else 348
    ago = now - ((last or {}).get("at") or 0)
    if last and ago <= 3600:
        p.text(left + 14, 17, f"{age(ago)} ago" if ago >= 60 else "just now", 12, "muted")
        x, right = p.lead(left, slim), (SLIM if slim else WIDE) - 26
        if last.get("window"):
            x += p.text(x, 17, last["window"], 12, last.get("cli") or "soft", room=(right - x) / 2) + 10
        p.text(x, 17, last["text"], 12, "soft" if last.get("ok", True) else "bad", room=right - x)
    return p.s
