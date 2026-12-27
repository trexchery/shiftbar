"""Connecting this Mac to another computer (`cswap machines connect --json`), one question at a time.

`step` says what each thing the engine tells means for the person; panel.py draws it in the list, where the computer will stand.
"""

from __future__ import annotations

import contextlib
import json
import subprocess
import threading
import time
from dataclasses import dataclass, field

LONG = 25  # nobody came for so many seconds: the other computer may not have Shiftbar at all
MARKS = 12  # its cores, as long as nobody knows how many it has


@dataclass
class Line:
    """One bar. `slab`: what stands at its left (None: for how long it has been looked for); `short`: what it says where the text
    has no room; `number`: the slab is wide, for the number both computers show; `tell`: all of it is a button; `buttons`: (what it
    says, whether it is the bright one, what the engine is told)."""

    slab: str | None
    text: str
    short: str = ""
    note: str = ""
    number: bool = False
    strong: bool = False
    tell: dict | None = None
    buttons: tuple = ()


@dataclass
class Step:
    """`cores`: "looking" and "waiting" (a light runs over them), "kept", "lit" or "dark"; `stays`: how long it shows once it is over."""

    title: str
    cores: str
    lines: list[Line]
    name: str = ""
    marks: int = MARKS
    over: bool = False
    stays: float | None = None
    at: float = field(default_factory=time.time, compare=False)


AGAIN, STOP = {"again": True}, {"stop": True}


def looking(for_long=False) -> Step:
    return Step("New computer", "looking", [Line(None, "Is Shiftbar installed there?" if for_long else "There: press +, Another computer")])


def step(said: dict, was: Step | None = None) -> Step | None:
    """The next thing to show after `was`; None for what changes nothing."""
    if "looking" in said or said.get("found") == []:
        return looking()
    if found := said.get("found"):
        kinds = {"macOS": "Mac", "Windows": "PC"}
        return Step("Which one?", "looking", [Line(kinds.get(c.get("system"), c.get("system") or "–"), c["name"], tell={"pick": c["id"]}) for c in found[:6]])
    if number := said.get("number"):
        name = said.get("name") or "the other computer"
        return Step(name, "kept", [Line(number, f"Same on {name}?", "Same number there?", number=True, strong=True, buttons=(  # yes to this number, not to one that came since
            ("No", False, {"yes": False, "number": number}), ("Yes", True, {"yes": True, "number": number})))], name)
    if who := said.get("waiting"):
        return Step(who, "waiting", [Line(was.lines[0].slab if was and was.lines[0].number else "–", f"Now press Yes on {who}", "Now press Yes there", number=True, strong=True)], who)
    if done := said.get("done"):
        git, cores = done.get("git") is not False, done.get("cores")
        return Step(done["name"], "lit", [Line("✓", "Connected", note="" if git else "install Git there to run tests", strong=True)], done["name"],
                    cores if isinstance(cores, int) and cores > 0 else MARKS, over=True, stays=2.5 if git else 12)
    if why := said.get("failed"):
        name = was.name if was else ""
        return Step(name or "New computer", "dark", [Line("!", why.rstrip("."), buttons=(("Try again", True, AGAIN),))], name, over=True)
    return None


class Connecting:
    """The engine at work. `heard` gets each step, on a thread of its own."""

    def __init__(self, command: list[str], env: dict, heard):
        self.process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, encoding="utf-8", env=env)
        self.over, self.last = False, None
        threading.Thread(target=self._read, args=(heard,), daemon=True, name="connecting").start()

    def _read(self, heard):
        for line in self.process.stdout:
            with contextlib.suppress(ValueError, KeyError, TypeError, AttributeError):
                if (now := step(json.loads(line), self.last)) and not self.over:
                    self.last = now
                    heard(now)
        if not self.over and not (self.last and self.last.over):
            heard(step({"failed": "It stopped. Try again."}, self.last))

    def tell(self, what: dict) -> None:
        with contextlib.suppress(OSError, ValueError):  # it has just ended, and says so itself
            self.process.stdin.write(json.dumps(what) + "\n")
            self.process.stdin.flush()

    def stop(self) -> None:
        self.over = True
        with contextlib.suppress(OSError):
            self.process.terminate()
