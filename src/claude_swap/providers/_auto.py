"""Auto-switch shared by the provider engines (Codex, Grok, Antigravity).

``cswap <provider> auto [--threshold T] [--hysteresis H] [--dry-run] --json``
prints one event per line, shaped like ``cswap auto --once --json``:
``switch``, ``no-switch``, ``all-exhausted`` or ``error``; exit 0 switched,
2 nothing to do, 3 blocked.  ``cswap <provider> enable|disable N`` keeps an
account out of it.

The rule is Claude's ``best`` strategy: the active account is left only at or
past the line (never while it has room), for the account with the most room,
which must sit ``hysteresis`` below the line so two accounts never trade
places.  An account switched to by hand stays until it runs out (100 %).
Excluded accounts, those without a live reading (expired login, API key, no
credentials) and those a ``cswap <provider> run N`` session is using (two
processes on one rotating login revoke each other) are never chosen.

A provider module needs only ``main(argv)``, ``cmd_list(refresh) -> dict``,
``cmd_switch(n) -> dict`` and ``store_dir() -> Path``.  State (no secrets) is
``<store_dir>/auto.json``: ``{"disabled": [n], "manualPin": n}``.
"""

from __future__ import annotations

import argparse
import contextlib
import io
import json
import os
import tempfile
from datetime import datetime
from pathlib import Path

from claude_swap.json_output import SCHEMA_VERSION, error_envelope

FULL = 100.0
WRAPPED = ("list", "switch", "remove")  # run through the provider's own main, output post-processed


# -- state ---------------------------------------------------------------------

def _state_path(mod) -> Path:
    return mod.store_dir() / "auto.json"


def load_state(mod) -> dict:
    try:
        data = json.loads(_state_path(mod).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def save_state(mod, state: dict) -> None:
    path = _state_path(mod)
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=path.parent, prefix=".auto.", suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            json.dump(state, f)
        os.replace(tmp, path)
    except BaseException:
        Path(tmp).unlink(missing_ok=True)
        raise


def _disabled(state: dict) -> set[int]:
    return {n for n in state.get("disabled", []) if isinstance(n, int)}


def in_use(mod) -> set[int]:
    """Accounts a live ``run N`` holds: ``homes/<n>/.pid`` names a running process."""
    from claude_swap.process_detection import is_pid_alive

    held = set()
    for pid_file in (mod.store_dir() / "homes").glob("*/.pid"):
        try:
            if is_pid_alive(int(pid_file.read_text(encoding="utf-8").strip())):
                held.add(int(pid_file.parent.name))
        except (OSError, ValueError):
            continue
    return held


# -- decision (pure) -----------------------------------------------------------

def _windows(usage: object) -> list[dict]:
    if not isinstance(usage, dict):
        return []
    found = [usage.get("fiveHour"), usage.get("sevenDay"), *(usage.get("scoped") or [])]
    return [w for w in found if isinstance(w, dict) and isinstance(w.get("pct"), (int, float))]


def peak(row: dict) -> float | None:
    """The fullest window of a live reading; None without one."""
    if row.get("usageStatus") != "ok":
        return None
    windows = _windows(row.get("usage"))
    return max(float(w["pct"]) for w in windows) if windows else None


def _reset(row: dict, line: float) -> datetime | None:
    """When the account has room again: its last reset among the windows at the line."""
    times = []
    for w in _windows(row.get("usage")):
        if float(w["pct"]) < line:
            continue
        try:
            times.append(datetime.fromisoformat(str(w.get("resetsAt")).replace("Z", "+00:00")))
        except ValueError:
            return None
    return max(times) if times else None


def _ref(row: dict) -> dict:
    return {"number": row["number"], "email": row.get("email", "")}


def decide(rows: list[dict], threshold: float, hysteresis: float,
           disabled: set[int] = frozenset(), pin: int | None = None) -> dict:
    """The event one check would emit; a ``switch`` names its target, nothing is moved here."""
    active = next((r for r in rows if r.get("active")), None)
    if active is None:
        return {"event": "no-switch", "reason": "no-active-account"}
    used = peak(active)
    if used is None:
        return {"event": "no-switch", "reason": "usage-unknown"}
    if used < threshold:
        return {"event": "no-switch", "reason": "below-threshold"}
    if pin == active["number"] and used < FULL:
        return {"event": "no-switch", "reason": "manual-pin"}
    room = threshold - hysteresis
    others = [r for r in rows if not r.get("active") and r["number"] not in disabled]
    fit = [r for r in others if (p := peak(r)) is not None and p < room]
    if fit:
        target = min(fit, key=lambda r: (peak(r), r["number"]))
        return {"event": "switch", "from": _ref(active), "to": _ref(target),
                "trigger": "at-limit" if used >= FULL else "threshold"}
    resets = [t for r in [active, *others] if peak(r) is not None and (t := _reset(r, room))]
    event: dict = {"event": "all-exhausted", "from": _ref(active)}
    if resets:
        event["earliestResetAt"] = min(resets, key=lambda t: t.timestamp()).isoformat()
    return event


# -- commands ------------------------------------------------------------------

def _defaults() -> tuple[float, float]:
    from claude_swap.paths import get_backup_root
    from claude_swap.settings import load_settings

    s = load_settings(get_backup_root())
    return s.threshold, s.hysteresis_pct


def cmd_auto(mod, threshold: float, hysteresis: float, dry_run: bool = False) -> tuple[int, dict]:
    """``(exit code, event)`` of one check."""
    try:
        state = load_state(mod)
        pin = state.get("manualPin")
        event = decide(mod.cmd_list(False).get("accounts", []), threshold, hysteresis,
                       _disabled(state) | in_use(mod), pin if isinstance(pin, int) else None)
        if event["event"] != "switch":
            return 2, event
        if dry_run:
            return 2, dict(event, dryRun=True)
        result = mod.cmd_switch(event["to"]["number"])
        if not result.get("switched"):
            return 2, {"event": "no-switch", "reason": result.get("reason") or "not-switched"}
        if state.pop("manualPin", None) is not None:  # an automatic move ends a hand-picked hold
            save_state(mod, state)
        return 0, event
    except Exception as e:  # each provider has its own error class; the text never holds a credential
        return 3, {"event": "error", "message": f"{type(e).__name__}: {e}"}


def cmd_set_disabled(mod, n: int, disabled: bool) -> dict:
    state = load_state(mod)
    numbers = _disabled(state)
    numbers.add(n) if disabled else numbers.discard(n)
    state["disabled"] = sorted(numbers)
    save_state(mod, state)
    return {"schemaVersion": SCHEMA_VERSION, "number": n, "disabled": disabled}


def _wrapped(mod, argv: list[str]) -> int:
    """The provider's own command, then: ``list`` rows gain ``disabled``, a hand ``switch`` sets the
    hold, ``remove`` forgets the account."""
    out = io.StringIO()
    with contextlib.redirect_stdout(out):
        code = mod.main(argv)
    text = out.getvalue()
    try:
        doc = json.loads(text)
    except ValueError:
        doc = None
    if code == 0 and isinstance(doc, dict):
        state = load_state(mod)
        if argv[0] == "list":
            off = _disabled(state)
            for row in doc.get("accounts", []):
                if row.get("number") in off:
                    row["disabled"] = True
            text = json.dumps(doc) + "\n"
        elif argv[0] == "switch" and isinstance(doc.get("to"), dict):
            state["manualPin"] = doc["to"].get("number")
            save_state(mod, state)
        elif argv[0] == "remove" and isinstance(doc.get("removed"), dict):
            n = doc["removed"].get("number")
            state["disabled"] = sorted(_disabled(state) - {n})
            if state.get("manualPin") == n:
                state.pop("manualPin")
            save_state(mod, state)
    print(text, end="")
    return code


def main(mod, argv: list[str]) -> int:
    cmd = argv[0] if argv else ""
    if cmd in WRAPPED:
        return _wrapped(mod, argv)
    if cmd == "stops":  # sessions stopped at a usage limit (read-only)
        from claude_swap.providers import _stops

        provider = {"antigravity": "agy"}.get(mod.__name__.rsplit(".", 1)[-1], mod.__name__.rsplit(".", 1)[-1])
        since = 0.0
        if "--since" in argv[1:]:
            try:
                since = float(argv[argv.index("--since") + 1])
            except (IndexError, ValueError):
                since = 0.0
        print(json.dumps(_stops.cmd_stops(provider, since)))
        return 0
    if cmd not in ("auto", "enable", "disable"):
        return mod.main(argv)
    p = argparse.ArgumentParser(prog=f"cswap <provider> {cmd}")
    p.add_argument("--json", action="store_true")
    if cmd == "auto":
        p.add_argument("--threshold", type=float)
        p.add_argument("--hysteresis", type=float)
        p.add_argument("--dry-run", action="store_true")
    else:
        p.add_argument("n", type=int)
    try:
        args = p.parse_args(argv[1:])
    except SystemExit:
        print(json.dumps(error_envelope(ValueError("invalid arguments"))))
        return 1
    if cmd == "auto":
        threshold, hysteresis = _defaults()
        code, event = cmd_auto(mod, args.threshold if args.threshold is not None else threshold,
                               args.hysteresis if args.hysteresis is not None else hysteresis, args.dry_run)
        print(json.dumps(event))
        return code
    try:
        print(json.dumps(cmd_set_disabled(mod, args.n, cmd == "disable")))
    except OSError as e:
        print(json.dumps(error_envelope(e)))
        return 1
    return 0
