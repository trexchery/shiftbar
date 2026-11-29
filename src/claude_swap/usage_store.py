"""The shared usage cache: what every surface reads instead of asking the API.

One row per slot in ``<cache dir>/usage.json`` (schemaVersion 2), keyed by slot and bound to an
identity ``(email, organizationUuid)``. Readers take no lock; every write is read-modify-write under a
cross-process lock that is never held across network I/O: reserve (lease) -> fetch -> record.
Sentinel states ("token expired", ...) are never stored; callers overlay them on the read model.
"""

from __future__ import annotations

import contextlib
import dataclasses
import json
import math
import secrets
import time
from collections.abc import Iterable, Mapping
from dataclasses import dataclass
from pathlib import Path

from claude_swap import fsutil, poll_policy
from claude_swap.locking import FileLock
from claude_swap.settings import atomic_write_json

SCHEMA_VERSION = 2
SERVE_TTL_S = poll_policy.SERVE_TTL_S  # younger readings are served without a fetch
STALE_OK_S = 300  # a reading this young is decision-grade
TRUST_MAX_AGE_S = 3600  # ceiling on deliberately extended trust
RATE_LIMIT_TRUST_MAX_AGE_S = 7200  # same, while a 429 is the reason for staleness
CLAIM_TTL_S = 90  # lease length
AUTH_DEAD_STRIKES = 1
PERMANENT_AUTH_ERRORS = frozenset({"invalid_grant", "no_refresh_token"})
_HOLD_MAX_AGE_S = 3600


# ---- read model ----------------------------------------------------------------------------


@dataclass
class UsageEntry:
    """What a collector hands out for one account."""

    sentinel: str | None = None
    last_good: dict | None = None
    fetched_at: float | None = None
    age_s: float | None = None  # age of last_good at read time
    last_attempt_at: float | None = None
    consecutive_failures: int = 0
    last_error: str | None = None
    backoff_until: float | None = None
    next_poll_at: float | None = None
    poll_interval_s: float | None = None
    last_429_at: float | None = None
    auth_dead_strikes: int = 0
    struck_fingerprint: str | None = None
    rejected_fingerprint: str | None = None
    trust_extended: bool = False
    claim_until: float | None = None
    held_until: float | None = None

    def _age(self, now: float) -> float | None:
        if self.age_s is not None:
            return self.age_s
        return None if self.fetched_at is None else max(0.0, now - self.fetched_at)

    def fresh(self, now: float, ttl: float = SERVE_TTL_S) -> bool:
        age = self._age(now)
        return age is not None and age <= ttl

    def in_backoff(self, now: float) -> bool:
        return self.backoff_until is not None and now < self.backoff_until

    def held(self, now: float) -> bool:
        return self.held_until is not None and now < self.held_until

    def claimed(self, now: float) -> bool:
        return self.claim_until is not None and now < self.claim_until

    def recent_429(self, now: float) -> bool:
        anchor = self.last_429_at
        if self.last_error == "http-429" and self.backoff_until is not None:
            anchor = self.backoff_until if anchor is None else max(anchor, self.backoff_until)
        return anchor is not None and now < anchor + poll_policy.RECENT_429_WINDOW

    def token_dead(self, threshold: int = AUTH_DEAD_STRIKES, stored_fp=None) -> bool:
        """Refresh token rejected for good. A strike is bound to the credential generation that was
        refused: it lapses when none of the readable stored fingerprints (str or iterable) matches."""
        if self.auth_dead_strikes < threshold:
            return False
        stored = (stored_fp,) if isinstance(stored_fp, str) else tuple(stored_fp or ())
        return not stored or self.struck_fingerprint is None or self.struck_fingerprint in stored

    def decision_value(self) -> dict | str | None:
        """Sentinel, else last_good while young enough to act on (or deliberately extended), else None."""
        if self.sentinel:
            return self.sentinel
        if self.last_good is not None and (
            (self.age_s is not None and self.age_s <= STALE_OK_S) or self.trust_extended
        ):
            return self.last_good
        return None


def with_sentinel(entry: UsageEntry, sentinel: str | None) -> UsageEntry:
    return dataclasses.replace(entry, sentinel=sentinel)


@dataclass
class FetchRecord:
    """Outcome of one fetch: success (usage may be None), failure (error), or sentinel."""

    usage: dict | None = None
    error: str | None = None
    retry_after_s: float | None = None
    sentinel: str | None = None
    struck_fp: str | None = None
    rejected_fp: str | None = None


def plan_oversleeps_interval(entry: UsageEntry, now: float) -> bool:
    """A stored next-poll far beyond what the planner can produce (an old parked-until-reset plan)."""
    if entry.next_poll_at is None:
        return False
    return entry.next_poll_at > now + max(entry.poll_interval_s or 600, 600) * 1.1 + poll_policy.RESET_SLACK


def due_candidate(candidates: Iterable[str], entries: Mapping[str, UsageEntry], now: float) -> str | None:
    """The one candidate to fetch next: stalest first, never-seen first; None if none is due."""
    best, best_key = None, None
    for slot in candidates:
        e = entries.get(slot) or UsageEntry()
        if e.sentinel or e.token_dead() or e.in_backoff(now) or e.held(now):
            continue
        if e.next_poll_at is not None and now < e.next_poll_at and not plan_oversleeps_interval(e, now):
            continue
        key = max(e.fetched_at or 0.0, e.last_attempt_at or 0.0)
        if best_key is None or key < best_key:
            best, best_key = slot, key
    return best


def backoff_s(failures: int, retry_after_s: float | None = None, rate_limited: bool = False) -> float:
    """Wait after the ``failures``-th consecutive failure (a 429's Retry-After is honoured with a margin)."""
    base = min(30.0 * 2 ** min(max(failures, 1) - 1, 32), 600.0)
    r = retry_after_s
    if r is None or r < 0:
        return base
    if r == 0:
        return min(max(base, poll_policy.EDGE_BACKOFF), 600.0) if rate_limited else base
    asked = r + 900 if (r > 600 and rate_limited) else r
    return max(min(asked, 4500 if rate_limited else 3600), base)


# ---- row helpers ---------------------------------------------------------------------------


def _num(value) -> float | None:
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
        return None
    return float(value)


def _int(value) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return 0


def _str(value) -> str | None:
    return value if isinstance(value, str) else None


def _new_row(ident) -> dict:
    return {
        "email": ident[0], "organizationUuid": ident[1] or "", "fetchedAt": None, "lastGood": None,
        "lastAttemptAt": None, "claimId": None, "claimUntil": 0.0, "consecutiveFailures": 0,
        "lastError": None, "backoffUntil": None, "nextPollAt": None, "pollIntervalS": None,
        "last429At": 0.0, "authDeadStrikes": 0, "struckFingerprint": None, "rejectedFingerprint": None,
    }


def _same_identity(row: dict, ident) -> bool:
    return row.get("email") == ident[0] and (row.get("organizationUuid") or "") == (ident[1] or "")


def _entry(row: dict, now: float, models=()) -> UsageEntry:
    fetched = _num(row.get("fetchedAt"))
    good = row.get("lastGood") if isinstance(row.get("lastGood"), dict) else None
    entry = UsageEntry(
        last_good=good, fetched_at=fetched,
        age_s=None if fetched is None else max(0.0, now - fetched),
        last_attempt_at=_num(row.get("lastAttemptAt")),
        consecutive_failures=_int(row.get("consecutiveFailures")),
        last_error=_str(row.get("lastError")), backoff_until=_num(row.get("backoffUntil")),
        next_poll_at=_num(row.get("nextPollAt")), poll_interval_s=_num(row.get("pollIntervalS")),
        last_429_at=_num(row.get("last429At")), auth_dead_strikes=_int(row.get("authDeadStrikes")),
        struck_fingerprint=_str(row.get("struckFingerprint")),
        rejected_fingerprint=_str(row.get("rejectedFingerprint")),
        claim_until=_num(row.get("claimUntil")), held_until=_num(row.get("heldUntil")),
    )
    entry.trust_extended = _trust_extended(entry, now, models)
    return entry


def _trust_extended(e: UsageEntry, now: float, models) -> bool:
    """Old but deliberately so (failing, not yet due, leased or held) and still within a ceiling."""
    if e.last_good is None or e.age_s is None or e.age_s <= STALE_OK_S:
        return False
    deliberate = (
        e.consecutive_failures > 0
        or (e.next_poll_at is not None and now < e.next_poll_at)
        or e.claimed(now) or e.held(now)
    )
    if not deliberate:
        return False
    if e.last_error == "http-429":
        # A 429 only throttles polling, and usage within a window only grows: the reading is a lower
        # bound until the soonest relevant window resets.
        limit = e.fetched_at + RATE_LIMIT_TRUST_MAX_AGE_S
        resets = [poll_policy.parse_reset_ts(w.get("resets_at")) for _, w in poll_policy.relevant_windows(e.last_good, models)]
        resets = [r for r in resets if r is not None]
        if resets:
            limit = min(limit, min(resets))
        return now < limit
    return e.age_s <= TRUST_MAX_AGE_S


# ---- the store -----------------------------------------------------------------------------


class UsageStore:
    def __init__(self, cache_dir: Path, clock=time.time):
        self.path = Path(cache_dir) / "usage.json"
        self.clock = clock

    # persistence
    def _load(self) -> dict[str, dict]:
        try:
            data = json.loads(fsutil.read_text_with_retry(self.path))
        except (OSError, ValueError):
            return {}
        if not isinstance(data, dict) or data.get("schemaVersion") != SCHEMA_VERSION:
            return {}
        accounts = data.get("accounts")
        if not isinstance(accounts, dict):
            return {}
        return {str(k): v for k, v in accounts.items() if isinstance(v, dict)}

    @contextlib.contextmanager
    def _txn(self):
        """Locked read-modify-write; the file is rewritten only if the rows changed."""
        self.path.parent.mkdir(parents=True, exist_ok=True)
        with FileLock(self.path.parent / ".usage.lock"):
            rows = self._load()
            before = json.dumps(rows, sort_keys=True)
            yield rows
            if json.dumps(rows, sort_keys=True) != before:
                atomic_write_json(self.path, {"schemaVersion": SCHEMA_VERSION, "accounts": rows})

    @staticmethod
    def _matching(rows: dict, slot: str, ident) -> dict | None:
        row = rows.get(slot)
        return row if row is not None and _same_identity(row, ident) else None

    # reads
    def entries(self, identities: Mapping[str, tuple], models: Iterable[str] = ()) -> dict[str, UsageEntry]:
        """Read model per slot; a row that belongs to another identity reads as empty."""
        now, rows = self.clock(), self._load()
        out = {}
        for slot, ident in identities.items():
            row = self._matching(rows, slot, ident)
            out[slot] = _entry(row, now, tuple(models)) if row is not None else UsageEntry()
        return out

    # leasing
    def _stamp(self, row: dict, now: float) -> str:
        claim_id = secrets.token_hex(8)
        row.update(lastAttemptAt=now, claimId=claim_id, claimUntil=now + CLAIM_TTL_S)
        return claim_id

    def claim(self, nums: Iterable, identities: Mapping[str, tuple]) -> dict[str, str]:
        """Lease slots unconditionally (for callers that decided eligibility elsewhere)."""
        now, won = self.clock(), {}
        with self._txn() as rows:
            for num in nums:
                slot = str(num)
                if slot in identities:
                    row = self._matching(rows, slot, identities[slot])
                    if row is None:
                        row = rows[slot] = _new_row(identities[slot])
                    won[slot] = self._stamp(row, now)
        return won

    def reserve(
        self,
        nums: Iterable,
        identities: Mapping[str, tuple],
        respect_plans: bool = True,
        repair_overslept: bool = False,
        *,
        ttl_wins: bool = False,
    ) -> dict[str, str]:
        """Atomically pick the slots worth fetching now and lease them (slot -> claim id).

        Never eligible: quarantined, backing off, held, or leased. Beyond that:
        - respect_plans (on-demand callers): stale (older than the serve TTL) AND poll-due;
        - not respect_plans (the auto engine): poll-due OR stale; with repair_overslept, due, or
          stale and (no plan or an overslept one);
        - ttl_wins (``list --refresh``, with respect_plans False): stale alone, ignoring the plan.
        """
        now, won = self.clock(), {}
        with self._txn() as rows:
            for num in nums:
                slot = str(num)
                ident = identities.get(slot)
                if ident is None:
                    continue
                row = self._matching(rows, slot, ident)
                if row is not None and not self._may_fetch(
                    _entry(row, now), now, respect_plans, repair_overslept, ttl_wins
                ):
                    continue
                if row is None:
                    row = rows[slot] = _new_row(ident)
                won[slot] = self._stamp(row, now)
        return won

    @staticmethod
    def _may_fetch(e: UsageEntry, now: float, respect_plans: bool, repair_overslept: bool, ttl_wins: bool) -> bool:
        if e.auth_dead_strikes >= AUTH_DEAD_STRIKES or e.in_backoff(now) or e.held(now) or e.claimed(now):
            return False
        stale = not e.fresh(now)
        overslept = plan_oversleeps_interval(e, now)
        if respect_plans:
            return stale and (e.next_poll_at is None or now >= e.next_poll_at or overslept)
        if ttl_wins:
            return stale
        due = e.next_poll_at is not None and now >= e.next_poll_at
        if repair_overslept:
            return due or (stale and (e.next_poll_at is None or overslept))
        return due or stale

    # writes
    def record(
        self,
        outcomes: Mapping[str, FetchRecord],
        identities: Mapping[str, tuple],
        claims: Mapping[str, str] | None = None,
        plans: Mapping[str, tuple] | None = None,
    ) -> set[str]:
        """Merge fetch outcomes; returns the slots accepted.

        With ``claims`` an outcome applies only while the row still carries the caller's lease (a late
        writer is dropped); without, it yields to any live lease.
        """
        now, accepted = self.clock(), set()
        with self._txn() as rows:
            for slot, out in outcomes.items():
                ident = identities.get(slot)
                if ident is None:
                    continue
                row = self._matching(rows, slot, ident)
                if claims is not None:
                    if row is None or not claims.get(slot) or row.get("claimId") != claims[slot]:
                        continue
                elif row is not None and (_num(row.get("claimUntil")) or 0.0) > now:
                    continue
                if row is None:
                    row = rows[slot] = _new_row(ident)
                self._apply(row, out, (plans or {}).get(slot), now)
                accepted.add(slot)
        return accepted

    @staticmethod
    def _apply(row: dict, out: FetchRecord, plan, now: float) -> None:
        row.update(claimId=None, claimUntil=0.0)
        if out.sentinel is not None:
            if out.rejected_fp:
                row["rejectedFingerprint"] = out.rejected_fp
            return
        if out.error is not None:  # stale-on-error: lastGood and fetchedAt stay
            failures = _int(row.get("consecutiveFailures")) + 1
            limited = out.error == "http-429"
            row.update(
                lastAttemptAt=now, consecutiveFailures=failures, lastError=out.error,
                backoffUntil=now + backoff_s(failures, out.retry_after_s, limited),
            )
            if limited:
                row["last429At"] = now
            if out.error in PERMANENT_AUTH_ERRORS:
                row["authDeadStrikes"] = _int(row.get("authDeadStrikes")) + 1
                row["struckFingerprint"] = out.struck_fp
            return
        row.update(
            lastAttemptAt=now, fetchedAt=now, lastGood=out.usage, consecutiveFailures=0, lastError=None,
            backoffUntil=None, rejectedFingerprint=None, authDeadStrikes=0,
        )
        if plan is not None:
            row["nextPollAt"], row["pollIntervalS"] = plan

    def set_poll_plan(self, plans: Mapping[str, tuple], identities: Mapping[str, tuple]) -> None:
        """Write ``(next_poll_at, interval)`` plans directly (rows that do not exist are left alone)."""
        with self._txn() as rows:
            for slot, (next_at, interval) in plans.items():
                row = self._matching(rows, slot, identities[slot]) if slot in identities else None
                if row is not None:
                    row["nextPollAt"], row["pollIntervalS"] = next_at, interval

    def clear_dead_token(self, nums: Iterable, identities: Mapping[str, tuple]) -> None:
        """Forget a quarantine (after login/add/import refreshed the slot)."""
        with self._txn() as rows:
            for num in nums:
                slot = str(num)
                row = self._matching(rows, slot, identities[slot]) if slot in identities else None
                if row is not None:
                    row.update(
                        authDeadStrikes=0, struckFingerprint=None, consecutiveFailures=0, lastError=None,
                        backoffUntil=None, claimId=None, claimUntil=0.0,
                    )

    def adopt(
        self,
        readings: Mapping[str, tuple],
        identities: Mapping[str, tuple],
        hold_s: float | None = None,
    ) -> set[str]:
        """Take readings measured elsewhere as ``slot -> (usage, age_s)``; a newer local one is kept.

        hold_s: None leaves any hold alone, 0 lifts it, > 0 holds fetching until the soonest of
        now + hold_s, the stored reading's age ceiling and its earliest window reset.
        """
        now, replaced = self.clock(), set()
        with self._txn() as rows:
            for slot, (usage, age_s) in readings.items():
                ident = identities.get(slot)
                if ident is None:
                    continue
                row = self._matching(rows, slot, ident)
                if row is None:
                    row = rows[slot] = _new_row(ident)
                fetched = now - max(0.0, age_s)
                stored = _num(row.get("fetchedAt"))
                if stored is None or fetched > stored:
                    row.update(lastGood=usage, fetchedAt=fetched)
                    replaced.add(slot)
                if hold_s is not None:
                    self._set_hold(row, hold_s, now)
        return replaced

    @staticmethod
    def _set_hold(row: dict, hold_s: float, now: float) -> None:
        until = now + hold_s if hold_s > 0 else 0.0
        if hold_s > 0:
            stored = _num(row.get("fetchedAt"))
            if stored is not None:
                until = min(until, stored + _HOLD_MAX_AGE_S)
            good = row.get("lastGood")
            resets = [poll_policy.parse_reset_ts(w.get("resets_at")) for _, w in poll_policy.relevant_windows(good, ("all",))]
            until = min([until] + [r for r in resets if r is not None])
        if until > now:
            row["heldUntil"] = until
        else:
            row.pop("heldUntil", None)
