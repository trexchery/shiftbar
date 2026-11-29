"""When to poll next: the throttle every surface inherits through the usage store.

After each successful fetch a plan ``(next_poll_at, interval)`` is computed and stored with the
reading, so a dashboard, a one-shot ``list`` and the auto engine all poll the same way. Budget:
about one request per three minutes per identity. Also holds the helpers that read a usage dict's
windows (shared with the auto-switch engine) and the pacer the provider engines use between requests.
"""

from __future__ import annotations

import random
import time
from collections.abc import Callable, Iterable
from datetime import datetime

# Plan constants (seconds unless noted).
SERVE_TTL_S = 180  # a reading younger than this is served without a fetch
MIN_INTERVAL = 180
URGENT_INTERVAL = 60
ACTIVE_MAX_INTERVAL = 300
CANDIDATE_DEFAULT_INTERVAL = 300
CANDIDATE_MAX_INTERVAL = 600
EXHAUSTED_INTERVAL = 600
EXHAUSTED_INTERVAL_S = EXHAUSTED_INTERVAL
MOVEMENT_DELTA_PCT = 1.0
JITTER_FRAC = 0.1
POST_429_MIN_INTERVAL = 360
RECENT_429_WINDOW = 3600
POST_429_BACKOFF_MULT = 1.5
POST_429_MAX_INTERVAL = 1800
EDGE_BACKOFF = 300  # probe floor when the endpoint answers 429 with Retry-After 0
ESCALATION_MARGIN_PCT = 15
RESET_SLACK = 60

# Gap between consecutive requests of one sequential pass (empty tuple disables gaps).
USAGE_GAP_S: tuple = (2.0, 7.0)
USAGE_SPREAD_MAX_S = 30


# ---- reading a usage dict ------------------------------------------------------------------


def parse_reset_ts(value) -> float | None:
    """ISO-8601 reset time (``Z`` accepted; naive means local) to epoch seconds, None on garbage."""
    if not isinstance(value, str):
        return None
    try:
        return datetime.fromisoformat(value.strip()).timestamp()
    except (ValueError, OverflowError, OSError):
        return None


def relevant_windows(usage, models: Iterable[str] = ()) -> list[tuple[str, dict]]:
    """``(label, window)`` for 5h, 7d and the scoped windows named in ``models`` (``all`` = every one)."""
    if not isinstance(usage, dict):
        return []
    wanted = {str(m).casefold() for m in models}
    found = []
    for label, key in (("5h", "five_hour"), ("7d", "seven_day")):
        found.append((label, usage.get(key)))
    for item in usage.get("scoped") or ():
        if isinstance(item, dict) and (
            "all" in wanted or str(item.get("name", "")).casefold() in wanted
        ):
            found.append((str(item.get("name")), item))
    return [
        (label, w) for label, w in found
        if isinstance(w, dict) and isinstance(w.get("pct"), (int, float)) and not isinstance(w.get("pct"), bool)
    ]


def binding_pct(usage, models: Iterable[str] = ()) -> float | None:
    """Highest utilisation over the relevant windows (None when there are none)."""
    pcts = [float(w["pct"]) for _, w in relevant_windows(usage, models)]
    return max(pcts) if pcts else None


def account_headroom(usage, models: Iterable[str] = ()) -> float | None:
    """100 minus the binding utilisation; None when unknown."""
    pct = binding_pct(usage, models)
    return None if pct is None else 100.0 - pct


def limiting_reset_ts(usage, models: Iterable[str] = ()) -> float | None:
    """Epoch when the last of the windows at >= 100% resets (None if none is full or no reset is known)."""
    resets = [
        parse_reset_ts(w.get("resets_at")) for _, w in relevant_windows(usage, models) if w["pct"] >= 100
    ]
    resets = [r for r in resets if r is not None]
    return max(resets) if resets else None


def earliest_future_reset_ts(usage, models: Iterable[str], now: float) -> float | None:
    """Soonest reset after ``now`` among the relevant windows."""
    resets = [parse_reset_ts(w.get("resets_at")) for _, w in relevant_windows(usage, models)]
    future = [r for r in resets if r is not None and r > now]
    return min(future) if future else None


# ---- the plan ------------------------------------------------------------------------------


def plan_after_fetch(
    prev_interval: float | None,
    prev_usage,
    new_usage,
    is_active: bool,
    threshold: float,
    models: Iterable[str],
    recent_429: bool,
    now: float,
    rng: Callable[[], float] | None = None,
) -> tuple[float, float]:
    """Return ``(next_poll_at, interval)`` for an account that was just fetched successfully."""
    rng = rng or random.random
    default = MIN_INTERVAL if is_active else CANDIDATE_DEFAULT_INTERVAL
    ceiling = ACTIVE_MAX_INTERVAL if is_active else CANDIDATE_MAX_INTERVAL
    base = prev_interval or default
    old_pct = binding_pct(prev_usage, models)
    new_pct = binding_pct(new_usage, models)

    moving = False
    if old_pct is None or new_pct is None:
        interval = default
    elif abs(new_pct - old_pct) >= MOVEMENT_DELTA_PCT:
        moving = True
        interval = max(MIN_INTERVAL, base / 2)
    else:
        interval = min(ceiling, max(MIN_INTERVAL, 1.5 * base))

    if is_active and moving and not recent_429 and new_pct >= threshold - ESCALATION_MARGIN_PCT:
        interval = URGENT_INTERVAL
    if recent_429:
        interval = min(POST_429_MAX_INTERVAL, max(interval, POST_429_BACKOFF_MULT * base, POST_429_MIN_INTERVAL))
    exhausted = new_pct is not None and new_pct >= 100
    if exhausted:
        interval = max(interval, EXHAUSTED_INTERVAL)

    next_at = now + interval * (1 + JITTER_FRAC * (2 * rng() - 1))
    if exhausted:
        reset = limiting_reset_ts(new_usage, models)
        cap = reset if reset is not None and reset > now else None
    else:
        cap = earliest_future_reset_ts(new_usage, models, now)
    if cap is not None:
        next_at = min(next_at, cap + RESET_SLACK)
    return next_at, interval


# ---- pacing between requests of one pass -----------------------------------------------------


def usage_gap() -> float:
    """A random pause before a request (0 when gaps are disabled)."""
    return random.uniform(*USAGE_GAP_S) if USAGE_GAP_S else 0.0


def pacer() -> Callable[[], None]:
    """Callable to invoke right before each request of a sequential pass.

    The first call returns at once; later ones sleep a random gap, with the pass's total sleep
    capped at USAGE_SPREAD_MAX_S (after that requests go back to back).
    """
    state = {"calls": 0, "slept": 0.0}

    def pace() -> None:
        state["calls"] += 1
        if state["calls"] == 1:
            return
        gap = min(usage_gap(), USAGE_SPREAD_MAX_S - state["slept"])
        if gap > 0:
            state["slept"] += gap
            time.sleep(gap)

    return pace
