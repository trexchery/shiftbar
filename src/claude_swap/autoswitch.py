"""The ``cswap auto`` engine: decide, once per tick, whether the live Claude login should move to another account.

``AutoSwitchEngine.tick()`` does one decision and reports through ``on_event``; ``run_loop()`` repeats it with a
cadence that follows the usage store's poll plans. ``run_auto(argv)`` is the command-line entry (``cswap auto ...``).
Decisions run on store-backed usage readings; the switcher does the fetching, the switching and the credential work.
"""

from __future__ import annotations

import argparse
import dataclasses
import json
import logging
import math
import os
import random
import signal
import sys
import threading
import time
from dataclasses import dataclass, field
from datetime import datetime, timezone
from enum import Enum
from pathlib import Path
from typing import Callable, ClassVar

from claude_swap import oauth, poll_policy
from claude_swap.exceptions import ClaudeSwitchError, SwitchError
from claude_swap.json_output import SCHEMA_VERSION, USAGE_TOKEN_EXPIRED, account_ref, dumps, error_envelope, iso_z
from claude_swap.locking import FileLock
from claude_swap.fsutil import read_text_with_retry
from claude_swap.poll_policy import account_headroom, binding_pct, parse_reset_ts, relevant_windows
from claude_swap.settings import AutoSwitchSettings, atomic_write_json, load_settings, merged_with_cli, parse_model_names
from claude_swap.usage_store import UsageEntry, due_candidate, plan_oversleeps_interval

_log = logging.getLogger("claude-swap")

STATE_FILENAME = "autoswitch_state.json"
STATE_LOCK_FILENAME = ".autoswitch_state.lock"
MANUAL_PIN = "manualPin"

UNGATED = ("at-limit", "failover")
IDLE_HOLD_MAX_S = 1800  # how long an active account with an expired token (a live Claude Code owns it) is left alone
SLOW_INTERVAL_S = 300
MAX_SLEEP_S = poll_policy.EXHAUSTED_INTERVAL_S
FRESH_S = 180  # consume-first only acts on readings this young
EXPIRY_SOON_MS = 10 * 60 * 1000  # refresh a target whose token dies within this (twice Claude Code's own buffer)
RECOVERY_HORIZON_S = 4 * 3600
RECOVERY_GAIN_S = 300
SPENT_PCT = 3.0
SYSTEMIC = ("store-unmirrored", "invalid_client", "stash-unreadable", "consume-busy")  # most actionable first
SYSTEMIC_TEXT = {
    "store-unmirrored": "CLAUDE_SECURESTORAGE_CONFIG_DIR redirects secure storage; unset it or run from a normal shell",
    "invalid_client": "the OAuth client registration was rejected (systemic, not the account)",
    "stash-unreadable": "a stashed successor credential is unreadable; unlock the keychain or fix the file "
                        "('cswap unclaimed' inspects it)",
    "consume-busy": "another cswap surface holds the slot; retrying next pass",
}


class TickOutcome(Enum):
    SWITCHED = 0
    ERROR = 1
    NO_ACTION = 2
    BLOCKED = 3


def pct_label(pct: float) -> str:
    """A percentage with 10 significant digits (85.555555 stays, 99.9 never shows as 100)."""
    return f"{pct:.10g}"


# ---- events ---------------------------------------------------------------------------------


@dataclass
class AutoSwitchEvent:
    kind: ClassVar[str] = ""
    ts: str = field(default_factory=lambda: iso_z(time.time()), init=False)

    def _body(self) -> dict:
        return {}

    def to_json(self) -> dict:
        return {"schemaVersion": SCHEMA_VERSION, "event": self.kind, "ts": self.ts, **self._body()}

    def human(self) -> str:
        return self.kind


@dataclass
class PollEvent(AutoSwitchEvent):
    kind: ClassVar[str] = "poll"
    active: dict | None = None
    headroom_pct: dict = field(default_factory=dict)
    threshold: float = 90.0
    fetch_errors: dict = field(default_factory=dict)
    windows_pct: dict = field(default_factory=dict)

    def _body(self) -> dict:
        body = {"active": self.active, "headroomPct": self.headroom_pct, "threshold": self.threshold}
        if self.fetch_errors:
            body["fetchErrors"] = self.fetch_errors
        if self.windows_pct:
            body["windowsPct"] = self.windows_pct
        return body

    def human(self) -> str:
        if not self.active:
            return "no active managed account"
        head = self.headroom_pct.get(str(self.active["number"]))
        used = "? (error)" if head is None else f"{pct_label(round(100 - head, 1))}% used"
        line = f"Account-{self.active['number']} ({self.active['email']}): {used} (switch at {pct_label(self.threshold)}%)"
        others = [
            f"#{n}: " + " · ".join(f"{k} {pct_label(v)}%" for k, v in w.items())
            for n, w in self.windows_pct.items() if n != str(self.active["number"])
        ]
        return line + (" | others: " + ", ".join(others) if others else "")


@dataclass
class SwitchEvent(AutoSwitchEvent):
    kind: ClassVar[str] = "switch"
    trigger: str = ""
    from_ref: dict | None = None
    to_ref: dict | None = None
    warnings: list = field(default_factory=list)
    dry_run: bool = False

    def _body(self) -> dict:
        return {"trigger": self.trigger, "from": self.from_ref, "to": self.to_ref,
                "warnings": list(self.warnings), "dryRun": self.dry_run}

    def human(self) -> str:
        def name(ref):
            return f"Account-{ref['number']}" if ref and ref.get("number") is not None else "(unmanaged)"
        to = self.to_ref or {}
        text = f"Switched {name(self.from_ref)} -> {name(self.to_ref)} ({to.get('email', '')}) ({self.trigger})"
        return text.replace("Switched", "[dry-run] would switch", 1) if self.dry_run else text


@dataclass
class NoSwitchEvent(AutoSwitchEvent):
    kind: ClassVar[str] = "no-switch"
    reason: str = ""
    detail: str = ""

    def _body(self) -> dict:
        return {"reason": self.reason, "detail": self.detail}

    def human(self) -> str:
        return f"no switch: {self.reason}" + (f" ({self.detail})" if self.detail else "")


@dataclass
class QuarantineEvent(AutoSwitchEvent):
    kind: ClassVar[str] = "account-quarantined"
    number: str = ""
    email: str = ""
    reason: str = ""

    def _body(self) -> dict:
        return {"number": self.number, "email": self.email, "reason": self.reason}

    def human(self) -> str:
        return (f"Account-{self.number} ({self.email}) quarantined: {self.reason}. "
                f"Log in with it and run 'cswap --add-account --slot {self.number}' to recover.")


@dataclass
class UnquarantineEvent(QuarantineEvent):
    kind: ClassVar[str] = "account-unquarantined"

    def human(self) -> str:
        return f"Account-{self.number} ({self.email}) back in rotation ({self.reason})"


@dataclass
class AllExhaustedEvent(AutoSwitchEvent):
    kind: ClassVar[str] = "all-exhausted"
    earliest_reset_at: str | None = None

    def _body(self) -> dict:
        return {"earliestResetAt": self.earliest_reset_at}

    def human(self) -> str:
        when = f"earliest reset {self.earliest_reset_at}" if self.earliest_reset_at else "no reset time known"
        return f"all accounts exhausted; {when}"


@dataclass
class SleepEvent(AutoSwitchEvent):
    kind: ClassVar[str] = "sleep"
    seconds: float = 0.0
    until: str = ""

    def _body(self) -> dict:
        return {"seconds": self.seconds, "until": self.until}

    def human(self) -> str:
        return f"sleeping {self.seconds:g}s (until {self.until})"


@dataclass
class ErrorEvent(AutoSwitchEvent):
    kind: ClassVar[str] = "error"
    message: str = ""
    transient: bool = True

    def _body(self) -> dict:
        return {"message": self.message, "transient": self.transient}

    def human(self) -> str:
        return f"error: {self.message} (will retry)"


@dataclass
class ConfigWarningEvent(AutoSwitchEvent):
    kind: ClassVar[str] = "config-warning"
    message: str = ""

    def _body(self) -> dict:
        return {"message": self.message}

    def human(self) -> str:
        return f"warning: {self.message}"


# ---- state file -----------------------------------------------------------------------------


def _state_lock(state_path: Path) -> FileLock:
    return FileLock(Path(state_path).with_name(STATE_LOCK_FILENAME))


def _read_state(path: Path) -> dict:
    try:
        data = json.loads(read_text_with_retry(path))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def _write_state(path: Path, state: dict) -> None:
    state.setdefault("schemaVersion", 1)
    atomic_write_json(Path(path), state)


def _default_state_path(switcher) -> Path:
    return Path(switcher.backup_dir) / STATE_FILENAME


def switch_recorded(switcher, run: Callable[[], object], manual: bool, state_path=None):
    """Run a switch made outside a tick under the tick's state lock; pin the new slot when ``manual``.

    A switch that changes nothing never pins; a non-manual one removes any pin.
    """
    path = Path(state_path) if state_path else _default_state_path(switcher)
    with _state_lock(path):
        before = switcher.current_account_number()
        try:
            return run()
        finally:
            after = switcher.current_account_number()
            if after is not None and after != before:
                state = _read_state(path)
                if manual:
                    state[MANUAL_PIN] = int(after)
                else:
                    state.pop(MANUAL_PIN, None)
                _write_state(path, state)


# ---- helpers on usage values ----------------------------------------------------------------


def _utc_iso(raw: str) -> str:
    """A reset string as UTC with a trailing Z (fractional seconds kept when present)."""
    stamp = datetime.fromisoformat(raw.strip()).astimezone(timezone.utc)
    return stamp.replace(tzinfo=None).isoformat() + "Z"


def _entry_age(entry: UsageEntry, now: float) -> float | None:
    if entry.age_s is not None:
        return entry.age_s
    return None if entry.fetched_at is None else max(0.0, now - entry.fetched_at)


@dataclass
class _View:
    entries: dict
    values: dict  # slot -> usage dict | sentinel | None
    heads: dict  # slot -> headroom | None


class AutoSwitchEngine:
    def __init__(self, switcher, settings: AutoSwitchSettings, on_event: Callable[[AutoSwitchEvent], None], *,
                 dry_run: bool = False, state_path=None, clock: Callable[[], float] = time.time):
        self.switcher = switcher
        self.settings = settings
        self.on_event = on_event
        self.dry_run = dry_run
        self.clock = clock
        self.state_path = Path(state_path) if state_path else _default_state_path(switcher)
        self.models = parse_model_names(settings.model)
        self._stop_ev = threading.Event()
        self._wake_ev = threading.Event()
        self._unhealthy = 0
        self._idle_since: float | None = None
        self._models_checked = False
        self._reset_cadence()
        switcher.set_poll_policy_inputs(settings.threshold, self.models)

    # ---- control ----

    def stop(self) -> None:
        self._stop_ev.set()
        self._wake_ev.set()

    def wake(self) -> None:
        self._wake_ev.set()

    def apply_threshold(self, pct: float) -> None:
        self.settings = dataclasses.replace(self.settings, threshold=pct)
        self.switcher.set_poll_policy_inputs(pct, self.models)

    def _emit(self, event: AutoSwitchEvent) -> None:
        try:
            self.on_event(event)
        except Exception:  # noqa: BLE001 - a broken consumer never stops the engine
            _log.exception("auto-switch event handler failed")

    def _no_switch(self, reason: str, detail: str = "", outcome: TickOutcome = TickOutcome.NO_ACTION) -> TickOutcome:
        self._emit(NoSwitchEvent(reason=reason, detail=detail))
        return outcome

    def _reset_cadence(self) -> None:
        self._slow = False  # next delay is at least SLOW_INTERVAL_S
        self._until: float | None = None  # blocked until this epoch (known reset)
        self._active_plan: float | None = None  # the active slot's stored nextPollAt

    # ---- the tick ----

    def tick(self) -> TickOutcome:
        try:
            return self._tick()
        except Exception as exc:  # noqa: BLE001 - a tick never raises
            _log.debug("auto-switch tick failed", exc_info=True)
            self._emit(ErrorEvent(message=str(exc) or type(exc).__name__, transient=True))
            return TickOutcome.ERROR

    def _tick(self) -> TickOutcome:
        sw, s = self.switcher, self.settings
        self._reset_cadence()
        if not self.dry_run:
            try:
                if sw.follows_logins():
                    sw.follow_logins()
            except Exception as exc:  # noqa: BLE001
                _log.warning("follow_logins failed: %s", exc)
            self._release_quarantines()
        state = _read_state(self.state_path)
        current = sw.current_account_number()
        if current is None:
            self._emit(PollEvent(threshold=s.threshold))
            return self._no_switch("unmanaged-active-account" if sw.has_live_login() else "no-active-account")

        quarantined = set(state["quarantine"]) if isinstance(state.get("quarantine"), dict) else set()
        cands = [n for n in sw.switchable_account_numbers() if n != current and n not in quarantined]
        view = self._collect(current, cands)
        self._emit(self._poll_event(current, cands, view))
        self._check_models(current, cands, view)
        if sw.account_kind_for(current) == "api_key" and not s.include_api_key_accounts:
            return self._no_switch("active-api-key")

        trigger = self._trigger(current, view, state)
        if isinstance(trigger, TickOutcome):
            return trigger
        now = self.clock()
        if trigger != "at-limit" and str(state.get(MANUAL_PIN)) == current:
            return self._no_switch("manual-pin")
        if trigger not in UNGATED and self._cooling(state, now):
            return self._no_switch("cooldown")

        oauth_c = [n for n in cands if sw.account_kind_for(n) != "api_key"]
        api_c = [n for n in cands if n not in oauth_c] if s.include_api_key_accounts and trigger != "consume-first" else []
        if trigger == "consume-first":
            if not oauth_c:
                return self._no_switch("below-threshold", self._below_detail(view.values[current]))
            targets, why = self._rank_consume(current, oauth_c, view, state, now)
            if targets and not all(self._fresh(view, t, now) for t in targets):
                view = self._collect_all(current, oauth_c, view)  # second phase: re-decide on fresh readings
                targets, why = self._rank_consume(current, oauth_c, view, state, now)
                if targets and not (targets := [t for t in targets if self._fresh(view, t, now)]):
                    return self._no_switch("stale-usage")
            if not targets:
                return self._no_switch(why)
        else:
            if not oauth_c and not api_c:
                self._slow = True
                return self._no_switch("no-candidates", outcome=TickOutcome.BLOCKED)
            targets = self._rank(trigger, current, oauth_c, view, state, now) or api_c
            if not targets:
                return self._nothing_ranked(current, oauth_c, view, now)
        return self._try_targets(current, targets, trigger, view)

    def _trigger(self, current: str, view: _View, state: dict) -> str | TickOutcome:
        s, now = self.settings, self.clock()
        value = view.values[current]
        head = view.heads[current]
        if head is not None:
            self._unhealthy, self._idle_since = 0, None
            util = binding_pct(value, self.models)
            if util < s.threshold:
                if s.strategy == "consume-first":
                    return "consume-first"
                return self._no_switch("below-threshold", self._below_detail(value))
            return "at-limit" if head <= 0 else "proactive"
        if value == USAGE_TOKEN_EXPIRED:  # a live Claude Code owns this login and will refresh it
            if self._idle_since is None:
                self._idle_since = now
            if now - self._idle_since <= IDLE_HOLD_MAX_S:
                self._slow = True
                return self._no_switch("active-idle")
        else:
            self._idle_since = None
        self._unhealthy += 1
        if self._unhealthy < s.unhealthy_ticks:
            return self._no_switch("active-usage-unknown", f"{self._unhealthy}/{s.unhealthy_ticks} before failover")
        return "failover"

    def _below_detail(self, value) -> str:
        return f"{pct_label(binding_pct(value, self.models))}% < {pct_label(self.settings.threshold)}%"

    def _cooling(self, state: dict, now: float) -> bool:
        last = state.get("lastSwitchAt")
        return isinstance(last, (int, float)) and now - last < self.settings.cooldown_seconds

    @staticmethod
    def _fresh(view: _View, slot: str, now: float) -> bool:
        return view.entries.get(slot, UsageEntry()).fresh(now, FRESH_S)

    # ---- usage collection ----

    def _read(self, slots, entries: dict) -> _View:
        values = {n: entries.get(n, UsageEntry()).decision_value() for n in slots}
        heads = {n: account_headroom(v, self.models) if isinstance(v, dict) else None for n, v in values.items()}
        return _View(entries, values, heads)

    def _collect(self, current: str, cands: list[str]) -> _View:
        """Phase A: read the store, fetch the active if due plus one due candidate; phase B: escalate near the line."""
        sw, now, s = self.switcher, self.clock(), self.settings
        entries = sw.usage_entries_by_account(fetch=set(), scheduled=True)
        active = entries.get(current, UsageEntry())
        age = _entry_age(active, now)
        pct = binding_pct(active.last_good, self.models)
        override = (active.poll_interval_s or 0) > poll_policy.ACTIVE_MAX_INTERVAL and (age or 0) >= 300 and (pct or 0) < 100
        due = (
            active.fetched_at is None
            or (active.next_poll_at is not None and now >= active.next_poll_at)
            or (active.next_poll_at is None and (age or 0) >= poll_policy.SERVE_TTL_S)
            or plan_oversleeps_interval(active, now)
        )
        holding = self._idle_since is not None and now - self._idle_since <= IDLE_HOLD_MAX_S
        extra = None if holding else due_candidate(cands, entries, now)
        scheduled = ({current} if due and not override else set()) | ({extra} if extra is not None else set())
        if scheduled:
            entries = sw.usage_entries_by_account(fetch=scheduled, scheduled=True)
        if override:
            entries = sw.usage_entries_by_account(fetch={current}, scheduled=False)
        view = self._read([current, *cands], entries)
        head = view.heads[current]
        if cands and ((head is None and view.values[current] != USAGE_TOKEN_EXPIRED)
                      or (head is not None and 100 - head >= s.threshold - poll_policy.ESCALATION_MARGIN_PCT)):
            view = self._collect_all(current, cands, view)
        self._active_plan = view.entries.get(current, UsageEntry()).next_poll_at
        return view

    def _collect_all(self, current: str, cands: list[str], view: _View) -> _View:
        """Refetch the active and every candidate, except exhausted ones carrying a wide post-429 plan."""
        now = self.clock()
        wide = {
            n for n in cands
            if view.heads[n] is not None and view.heads[n] <= 0
            and (view.entries.get(n, UsageEntry()).next_poll_at or 0) > now + poll_policy.EXHAUSTED_INTERVAL_S
        }
        entries = self.switcher.usage_entries_by_account(fetch={current, *cands} - wide, scheduled=False)
        return self._read([current, *cands], entries)

    def _poll_event(self, current: str, cands: list[str], view: _View) -> PollEvent:
        sw = self.switcher
        heads, errors, windows = {}, {}, {}
        for n, head in view.heads.items():
            heads[n] = None if head is None else round(head, 1)
            value = view.values[n]
            if value is None and view.entries.get(n, UsageEntry()).last_error:
                errors[n] = view.entries[n].last_error
            found = relevant_windows(value, self.models)
            if found:
                windows[n] = {label: round(float(w["pct"]), 1) for label, w in found}
        return PollEvent(active=account_ref(int(current), sw.account_email(current)), headroom_pct=heads,
                         threshold=self.settings.threshold, fetch_errors=errors, windows_pct=windows)

    def _check_models(self, current: str, cands: list[str], view: _View) -> None:
        names = [m for m in self.models if m.casefold() != "all"]
        if self._models_checked or not names:
            return
        slots = [n for n in (current, *cands) if self.switcher.account_kind_for(n) != "api_key"]
        if not all(isinstance(view.values[n], dict) for n in slots):
            return
        self._models_checked = True
        reported = {str(i.get("name", "")).casefold() for n in slots for i in view.values[n].get("scoped") or ()
                    if isinstance(i, dict)}
        missing = [m for m in names if m.casefold() not in reported]
        if missing:
            self._emit(ConfigWarningEvent(
                message=f"model(s) {', '.join(missing)} match no account's usage windows (typo?)"))

    # ---- ranking ----

    def _barred(self, state: dict, current: str, view: _View) -> str | None:
        """The account the engine last left stays out of proactive moves until it is clearly better than when it left."""
        left = state.get("lastSwitchFrom")
        if left is None or ("lastSwitchTo" in state and str(state["lastSwitchTo"]) != current):
            return None
        left = str(left)
        then, now_head = state.get("leftHeadroom"), view.heads.get(left)
        if not isinstance(then, (int, float)) or (now_head is not None and now_head >= then + self.settings.hysteresis_pct):
            return None
        return left

    def _binding_reset(self, value, now: float) -> float:
        windows = relevant_windows(value, self.models)
        if not windows:
            return math.inf
        reset = parse_reset_ts(max(windows, key=lambda lw: lw[1]["pct"])[1].get("resets_at"))
        return reset if reset is not None and reset > now else math.inf

    def _rank(self, trigger: str, current: str, cands: list[str], view: _View, state: dict, now: float) -> list[str]:
        heads, s = view.heads, self.settings
        usable = [c for c in cands if heads[c] is not None and heads[c] > 0]
        if trigger in UNGATED:  # no threshold, hysteresis or bar: any room will do
            return sorted(usable, key=lambda c: -heads[c])
        bar = self._barred(state, current, view)
        pool = [c for c in usable if c != bar]
        mine = heads[current]
        measured = [c for c in cands if heads[c] is not None]
        if mine is not None and measured and all(100 - heads[c] >= s.threshold for c in measured):
            return self._rank_by_recovery(pool, view, current, now)
        return sorted((c for c in pool if 100 - heads[c] < s.threshold and (mine is None or heads[c] - mine >= s.hysteresis_pct)),
                      key=lambda c: -heads[c])

    def _rank_by_recovery(self, pool: list[str], view: _View, current: str, now: float) -> list[str]:
        """Everyone is at the line, so hysteresis is unmeetable: prefer whoever comes back sooner."""
        heads, mine = view.heads, view.heads[current]
        mine_reset = self._binding_reset(view.values[current], now)
        spent = bool(pool) and mine <= SPENT_PCT and max(heads[c] for c in pool) <= SPENT_PCT
        by_reset, by_room = [], []
        for c in pool:
            reset = self._binding_reset(view.values[c], now)
            horizon = now + RECOVERY_HORIZON_S
            if spent or reset <= horizon or mine_reset <= horizon:
                if reset <= mine_reset - RECOVERY_GAIN_S:
                    by_reset.append((reset, -heads[c], c))
            elif heads[c] >= 2 * mine:
                by_room.append((-heads[c], reset, c))
        return [c for *_, c in sorted(by_reset)] + [c for *_, c in sorted(by_room)]

    def _rank_consume(self, current: str, cands: list[str], view: _View, state: dict, now: float):
        """Below the line: move to the account whose weekly window resets soonest. Returns (targets, no-switch reason)."""
        def weekly(value) -> float | None:
            window = value.get("seven_day") if isinstance(value, dict) else None
            ts = parse_reset_ts(window.get("resets_at")) if isinstance(window, dict) else None
            return ts if ts is not None and ts > now else None

        mine = weekly(view.values[current])
        if mine is None:
            return [], "reset-unknown"
        bar = self._barred(state, current, view)
        found = []
        for c in cands:
            head, reset = view.heads[c], weekly(view.values[c])
            if c != bar and head is not None and head > 0 and 100 - head < self.settings.threshold \
                    and reset is not None and reset < mine:
                found.append((reset, -head, c))
        return [c for *_, c in sorted(found)], "already-consuming-soonest"

    def _nothing_ranked(self, current: str, oauth_c: list[str], view: _View, now: float) -> TickOutcome:
        known = [c for c in oauth_c if view.heads[c] is not None]
        if not known:
            return self._no_switch("no-comparison", "no candidate has readable usage", TickOutcome.BLOCKED)
        if len(known) == len(oauth_c) and all(view.heads[c] <= 0 for c in known):
            ts, iso = self._earliest_reset([current, *oauth_c], view, now)
            self._emit(AllExhaustedEvent(earliest_reset_at=iso))
            if ts is None:
                self._slow = True
            else:
                self._until = ts + poll_policy.RESET_SLACK
            return TickOutcome.BLOCKED
        return self._no_switch("no-qualifying-candidate", outcome=TickOutcome.BLOCKED)

    def _earliest_reset(self, slots: list[str], view: _View, now: float) -> tuple[float | None, str | None]:
        """When the first exhausted account is usable again (each: the last of its full windows to reset)."""
        found = []
        for n in slots:
            head = view.heads[n]
            if head is None or head > 0:
                continue
            full = [(parse_reset_ts(w.get("resets_at")), w.get("resets_at"))
                    for _, w in relevant_windows(view.values[n], self.models) if w["pct"] >= 100]
            full = [(ts, raw) for ts, raw in full if ts is not None]
            if not full or max(full)[0] <= now:
                return None, None
            found.append(max(full))
        if not found:
            return None, None
        ts, raw = min(found)
        return ts, _utc_iso(raw)

    # ---- acting ----

    def _try_targets(self, current: str, targets: list[str], trigger: str, view: _View) -> TickOutcome:
        sw = self.switcher
        systemic, transient = [], False
        for target in targets:
            if self.dry_run:
                self._emit(SwitchEvent(trigger=trigger, from_ref=account_ref(int(current), sw.account_email(current)),
                                       to_ref=account_ref(int(target), sw.account_email(target)), dry_run=True))
                return TickOutcome.SWITCHED
            kind = self._freshen(target)
            if kind in ("identity-conflict", "invalid_grant"):
                self._quarantine(target, kind)
                continue
            if kind == "transient":
                transient = True
                continue
            if kind in SYSTEMIC:
                systemic.append(kind)
                continue
            if kind != "ok":  # skip-live-session
                continue
            try:
                return self._perform(current, target, trigger, view)
            except SwitchError:
                if sw.live_session_pids_for(target, sw.account_email(target)):
                    continue  # its profile is ahead of the backup: try the next one
                raise
        if systemic:
            worst = min(systemic, key=SYSTEMIC.index)
            self._emit(ErrorEvent(message=f"could not freshen: {SYSTEMIC_TEXT[worst]}", transient=True))
            return TickOutcome.ERROR
        if transient:
            self._emit(ErrorEvent(message="could not freshen any candidate (network?)", transient=True))
            return TickOutcome.ERROR
        return self._no_switch("no-viable-target", outcome=TickOutcome.BLOCKED)

    def _freshen(self, num: str) -> str:
        """Make sure the target's stored login works before activating it (only the backup is touched)."""
        sw = self.switcher
        if sw.account_kind_for(num) == "api_key":
            return "ok"
        email = sw.account_email(num)
        if sw.live_session_pids_for(num, email):
            return "skip-live-session" if sys.platform == "darwin" else "ok"
        try:
            creds = sw.read_account_credentials(num, email)
        except Exception:  # noqa: BLE001
            return "transient"
        if not creds:
            return "transient"
        data = oauth.extract_oauth_data(creds)
        if data is None:
            return "invalid_grant"
        expires = data.get("expiresAt")
        if not isinstance(expires, (int, float)) or isinstance(expires, bool) or expires - self.clock() * 1000 > EXPIRY_SOON_MS:
            return "ok"
        outcome = sw.consume_backup_grant(num, email, creds)
        if outcome.error is None:
            return "identity-conflict" if self._identity_conflict(num, email, outcome.token_account) else "ok"
        if outcome.error in ("invalid_grant", "no_refresh_token"):
            return "invalid_grant"
        return outcome.error if outcome.error in SYSTEMIC else "transient"

    def _identity_conflict(self, num: str, email: str, token_account: dict | None) -> bool:
        if not token_account:
            return False
        slot = self.switcher.account_identity(num) or {}
        slot_org, got_org = slot.get("organizationUuid") or "", token_account.get("organizationUuid") or ""
        if slot_org and got_org and slot_org != got_org:
            return True
        slot_uuid, got_uuid = slot.get("uuid") or "", token_account.get("uuid") or ""
        if slot_uuid and got_uuid and slot_uuid != got_uuid:
            return True
        if not slot_uuid and got_uuid:
            self.switcher.backfill_account_uuid(num, got_uuid, expected_email=email, expected_org=slot_org)
        return False

    def _changed(self, current: str, target: str) -> str | None:
        """Why the decision no longer holds after the buffer wait (None = still good)."""
        sw = self.switcher
        if self._stop_ev.is_set():
            return "stopped"
        if sw.current_account_number() != current:
            return "active account changed"
        state = _read_state(self.state_path)
        if target not in sw.switchable_account_numbers() or target in (state.get("quarantine") or {}):
            return "target left rotation"
        if self._freshen(target) != "ok":
            return "target no longer freshens"
        return None

    def _perform(self, current: str, target: str, trigger: str, view: _View) -> TickOutcome:
        sw, s = self.switcher, self.settings
        proactive = trigger in ("proactive", "consume-first")
        if proactive and s.switch_buffer_seconds > 0:
            self._stop_ev.wait(random.uniform(0, s.switch_buffer_seconds))
            if why := self._changed(current, target):
                return self._no_switch("decision-changed", why)
            if trigger == "consume-first" and not sw.usage_entries_by_account(fetch=set(), scheduled=True) \
                    .get(target, UsageEntry()).fresh(self.clock(), FRESH_S):
                return self._no_switch("stale-usage")
        with _state_lock(self.state_path):
            state = _read_state(self.state_path)
            if proactive and self._cooling(state, self.clock()):
                return self._no_switch("cooldown")
            if sw.current_account_number() != current:
                return self._no_switch("decision-changed", "active account changed")
            result = sw.switch_to(target, json_output=True)
            if not isinstance(result, dict) or not result.get("switched"):
                return self._no_switch("already-active", str((result or {}).get("reason") or ""))
            state.pop(MANUAL_PIN, None)
            state.pop("leftRecoveryAt", None)
            state.update(lastSwitchAt=self.clock(), lastSwitchTo=target, lastSwitchFrom=int(current),
                         leftHeadroom=view.heads.get(current), leftTrigger=trigger)
            _write_state(self.state_path, state)
        self._unhealthy, self._idle_since = 0, None
        self._emit(SwitchEvent(
            trigger=trigger,
            from_ref=result.get("from", account_ref(int(current), sw.account_email(current))),
            to_ref=result.get("to", account_ref(int(target), sw.account_email(target))),
            warnings=list(result.get("warnings") or []),
        ))
        return TickOutcome.SWITCHED

    # ---- quarantine ----

    def _fingerprint(self, num: str, email: str) -> str | None:
        try:
            return oauth.credential_fingerprint(self.switcher.read_account_credentials(num, email))
        except Exception:  # noqa: BLE001
            return None

    def _quarantine(self, num: str, reason: str) -> None:
        email = self.switcher.account_email(num)
        entry = {"email": email, "reason": reason, "at": iso_z(self.clock()),
                 "refreshTokenFingerprint": self._fingerprint(num, email)}
        with _state_lock(self.state_path):
            state = _read_state(self.state_path)
            if not isinstance(state.get("quarantine"), dict):
                state["quarantine"] = {}
            state["quarantine"][num] = entry
            _write_state(self.state_path, state)
        self._emit(QuarantineEvent(number=num, email=email, reason=reason))

    def _release_quarantines(self) -> None:
        """Let an account back in once its credential was replaced or the slot now holds another account."""
        quarantine = _read_state(self.state_path).get("quarantine")
        if not isinstance(quarantine, dict) or not quarantine:
            return
        released = []
        for num, entry in quarantine.items():
            entry = entry if isinstance(entry, dict) else {}
            email = self.switcher.account_email(num)
            if not email or email != entry.get("email"):
                released.append((num, entry, "account-replaced"))
                continue
            recorded = entry.get("refreshTokenFingerprint")
            now_fp = self._fingerprint(num, email)
            if recorded and now_fp and now_fp != recorded:
                released.append((num, entry, "credentials-replaced"))
        if not released:
            return
        with _state_lock(self.state_path):
            state = _read_state(self.state_path)
            for num, _, _ in released:
                (state.get("quarantine") or {}).pop(num, None)
            _write_state(self.state_path, state)
        for num, entry, reason in released:
            self._emit(UnquarantineEvent(number=num, email=entry.get("email") or "", reason=reason))

    # ---- loop ----

    def _delay(self, outcome: TickOutcome) -> float:
        interval, now = self.settings.interval_seconds, self.clock()
        if self._until is not None:
            return min(max(self._until - now, interval), MAX_SLEEP_S)
        if self._slow:
            return max(interval, SLOW_INTERVAL_S)
        delay = interval * (0.9 + 0.2 * random.random())
        if self._active_plan is not None and outcome is not TickOutcome.SWITCHED:
            delay = min(delay, max(self._active_plan - now, 60.0))  # honour an urgent plan, never lengthen
        return delay

    def run_loop(self) -> int:
        while not self._stop_ev.is_set():
            outcome = self.tick()
            if self._stop_ev.is_set():
                break
            delay = self._delay(outcome)
            if delay > 1.5 * self.settings.interval_seconds:
                self._emit(SleepEvent(seconds=round(delay, 1), until=iso_z(self.clock() + delay)))
            self._wake_ev.wait(delay)
            self._wake_ev.clear()
        return 0


# ---- command line ---------------------------------------------------------------------------


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="cswap auto", description="Switch Claude accounts automatically before a limit hits.")
    p.add_argument("--once", action="store_true", help="run one tick; the exit code is the outcome")
    p.add_argument("--json", action="store_true", help="one JSON event per line on stdout")
    p.add_argument("--interval", type=float, help="seconds between checks (15-3600)")
    p.add_argument("--threshold", type=float, help="switch away at this usage percent (50-99.9)")
    p.add_argument("--cooldown", type=float, help="minimum seconds between proactive switches")
    p.add_argument("--switch-buffer", type=int, help="random wait of up to this many seconds (0-300) before a proactive switch")
    p.add_argument("--model", help="comma-separated scoped-model names to watch, or 'all'")
    p.add_argument("--include-api-key-accounts", action=argparse.BooleanOptionalAction, default=None)
    p.add_argument("--strategy", choices=("best", "consume-first"))
    p.add_argument("--dry-run", action="store_true", help="decide and report; never switch or write state")
    p.add_argument("--debug", action="store_true")
    return p


def run_auto(argv: list[str], *, switcher=None, out=None, err=None) -> int:
    """``cswap auto`` (``argv`` = the arguments after the word ``auto``); returns the process exit code."""
    out, err = out or sys.stdout, err or sys.stderr
    if argv and argv[0] == "auto":
        argv = argv[1:]
    args = build_parser().parse_args(argv)
    try:
        if hasattr(os, "geteuid") and os.geteuid() == 0 and not Path("/.dockerenv").exists():
            raise ClaudeSwitchError("cswap auto must not run as root")
        if switcher is None:
            from claude_swap.switcher import ClaudeAccountSwitcher

            switcher = ClaudeAccountSwitcher(debug=args.debug)
        settings = merged_with_cli(load_settings(Path(switcher.backup_dir)), args)
    except ClaudeSwitchError as exc:
        if args.json:
            print(dumps(error_envelope(exc), compact=True), file=out, flush=True)
        else:
            print(f"\033[31m{exc}\033[0m", file=err, flush=True)
        return 1

    def show(event: AutoSwitchEvent) -> None:
        if args.json:
            print(dumps(event.to_json(), compact=True), file=out, flush=True)
        else:
            print(f"{time.strftime('%H:%M:%S')} {event.human()}", file=out, flush=True)

    engine = AutoSwitchEngine(switcher, settings, show, dry_run=args.dry_run)
    if args.once:
        return engine.tick().value
    if not args.json:
        print(f"Auto-switch running: threshold {pct_label(settings.threshold)}%, every {settings.interval_seconds:g}s"
              f"{' (dry-run)' if args.dry_run else ''} — Ctrl-C to stop", file=out, flush=True)
    try:
        signal.signal(signal.SIGTERM, lambda *_: engine.stop())
    except (ValueError, OSError):  # not the main thread
        pass
    try:
        return engine.run_loop()
    except KeyboardInterrupt:
        print("Stopped.", file=err, flush=True)
        return 130
