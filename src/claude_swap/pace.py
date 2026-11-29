"""Weekly pace: is a window being used faster than an even spread across its week?

Only weekly windows (seven_day and scoped) have a pace. The measurement time, not the wall
clock, anchors every judgement, so a stale reading is judged by the moment it was taken.
"""

from __future__ import annotations

import math
from dataclasses import dataclass

from claude_swap.poll_policy import parse_reset_ts

WEEKLY_PERIOD_S = 7 * 86400.0
SUPPRESS_AFTER_RESET_S = 86400.0
AHEAD_THRESHOLD_PCT = 15.0


@dataclass(frozen=True)
class PaceResult:
    expected: float  # percent an even spread would have used by now
    actual: float  # percent actually used
    elapsed: float  # seconds into the current cycle
    period: float
    ahead: bool  # at least AHEAD_THRESHOLD_PCT points over the expected line


def _is_number(value) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def compute_pace(
    window,
    fetched_at: float | None,
    *,
    period: float = WEEKLY_PERIOD_S,
    suppress: float = SUPPRESS_AFTER_RESET_S,
    ahead_threshold: float = AHEAD_THRESHOLD_PCT,
) -> PaceResult | None:
    """Pace of one weekly window, or None when it cannot be judged (or is too soon after a reset)."""
    if not isinstance(window, dict) or fetched_at is None or not _is_number(window.get("pct")):
        return None
    reset = parse_reset_ts(window.get("resets_at"))
    if reset is None:
        return None
    remaining = (reset - fetched_at) % period  # tolerates a reset time many cycles out of date
    elapsed = 0.0 if remaining == 0 else period - remaining
    if elapsed < suppress:
        return None
    expected = min(100.0, 100.0 * elapsed / period)
    actual = float(window["pct"])
    return PaceResult(expected, actual, elapsed, period, actual - expected >= ahead_threshold)


def projected_exhaustion_ts(pace: PaceResult, fetched_at: float) -> float | None:
    """Epoch at which the window hits 100% at the burn rate so far (None without a measurable rate)."""
    if pace.elapsed <= 0 or pace.actual <= 0:
        return None
    left = 100.0 - pace.actual
    if left <= 0:
        return fetched_at
    return fetched_at + left / (pace.actual / pace.elapsed)


def will_last_to_reset(pace: PaceResult) -> bool | None:
    """True when the current burn rate stays within 100% until the reset."""
    if pace.actual <= 0:
        return True
    if pace.elapsed <= 0:
        return None
    return pace.actual * pace.period / pace.elapsed <= 100.0
