"""The usage cache: freshness, last-good, leasing, backoff, quarantine, adoption (synthetic data only)."""

import json
import threading
from datetime import datetime, timezone

import pytest

from claude_swap import usage_store as us
from claude_swap.usage_store import FetchRecord, UsageEntry, UsageStore

IDENT = {"1": ("a@x.com", ""), "2": ("b@x.com", "org-2")}
NOW = 1_800_000_000.0


def iso(ts):
    return datetime.fromtimestamp(ts, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def usage(pct=10.0, reset=None):
    w = {"pct": pct}
    if reset is not None:
        w["resets_at"] = iso(reset)
    return {"five_hour": w}


class Clock:
    def __init__(self, now=NOW):
        self.now = now

    def __call__(self):
        return self.now


@pytest.fixture
def clock():
    return Clock()


@pytest.fixture
def store(tmp_path, clock):
    return UsageStore(tmp_path / "cache", clock=clock)


def row(store, slot="1"):
    return json.loads(store.path.read_text(encoding="utf-8"))["accounts"][slot]


# ---- file -----------------------------------------------------------------------------------


def test_unknown_schema_or_garbage_reads_as_empty(store):
    store.path.parent.mkdir(parents=True)
    for text in ("{not json", "[]", json.dumps({"accounts": {"1": {"email": "a@x.com"}}}),
                 json.dumps({"schemaVersion": 1, "accounts": {"1": {"email": "a@x.com"}}})):
        store.path.write_text(text, encoding="utf-8")
        assert store.entries(IDENT)["1"].last_good is None
    assert UsageStore(store.path.parent / "missing").entries(IDENT)["1"] == UsageEntry()


def test_record_writes_schema_2_with_on_disk_names(store):
    store.record({"1": FetchRecord(usage=usage(5))}, IDENT, plans={"1": (NOW + 200, 180.0)})
    doc = json.loads(store.path.read_text(encoding="utf-8"))
    assert doc["schemaVersion"] == 2
    r = doc["accounts"]["1"]
    assert (r["email"], r["organizationUuid"], r["fetchedAt"], r["lastGood"]) == ("a@x.com", "", NOW, usage(5))
    assert (r["nextPollAt"], r["pollIntervalS"], r["consecutiveFailures"], r["claimUntil"]) == (NOW + 200, 180.0, 0, 0.0)


def test_other_identity_is_invisible_and_replaced_on_write(store):
    store.record({"1": FetchRecord(usage=usage(5))}, IDENT)
    other = {"1": ("someone@else.com", "")}
    assert store.entries(other)["1"].last_good is None
    store.record({"1": FetchRecord(usage=usage(7))}, other)
    assert row(store)["email"] == "someone@else.com" and row(store)["lastGood"] == usage(7)


def test_rows_for_unnamed_slots_are_untouched(store):
    store.record({"1": FetchRecord(usage=usage(5)), "2": FetchRecord(usage=usage(6))}, IDENT)
    store.record({"1": FetchRecord(error="timeout")}, {"1": IDENT["1"]})
    assert row(store, "2")["lastGood"] == usage(6)


# ---- freshness, last-good, trust -----------------------------------------------------------------


def test_fresh_within_serve_ttl_and_decision_grade_for_five_minutes(store, clock):
    store.record({"1": FetchRecord(usage=usage(5))}, IDENT)
    clock.now += 179
    e = store.entries(IDENT)["1"]
    assert e.fresh(clock.now) and e.decision_value() == usage(5)
    clock.now += 2  # 181 s
    e = store.entries(IDENT)["1"]
    assert not e.fresh(clock.now) and e.decision_value() == usage(5)
    clock.now += 120  # 301 s, nothing deliberate about it
    e = store.entries(IDENT)["1"]
    assert e.decision_value() is None and e.last_good == usage(5)  # still shown as last-good
    assert e.age_s == pytest.approx(301)


def test_failure_keeps_last_good_and_extends_trust_up_to_an_hour(store, clock):
    store.record({"1": FetchRecord(usage=usage(5))}, IDENT)
    clock.now += 400
    store.record({"1": FetchRecord(error="timeout")}, IDENT)
    e = store.entries(IDENT)["1"]
    assert e.fetched_at == NOW and e.consecutive_failures == 1 and e.last_error == "timeout"
    assert e.trust_extended and e.decision_value() == usage(5)
    clock.now = NOW + 3601
    assert store.entries(IDENT)["1"].decision_value() is None


def test_a_429_reading_is_trusted_until_the_soonest_relevant_reset_or_two_hours(store, clock):
    store.record({"1": FetchRecord(usage={**usage(50, NOW + 5000), "scoped": [{"name": "Fable", "pct": 10, "resets_at": iso(NOW + 900)}]})}, IDENT)
    clock.now += 400
    store.record({"1": FetchRecord(error="http-429")}, IDENT)
    clock.now = NOW + 4000  # past the one-hour ceiling that other errors get
    assert store.entries(IDENT)["1"].decision_value() is not None
    clock.now = NOW + 5001  # past the 5h window's reset
    assert store.entries(IDENT)["1"].decision_value() is None
    clock.now = NOW + 1000  # a scoped reset (900) has passed, but only counts when the model is named
    assert store.entries(IDENT)["1"].decision_value() is not None
    assert store.entries(IDENT, models=("fable",))["1"].decision_value() is None
    assert store.entries(IDENT, models=("all",))["1"].decision_value() is None


def test_a_429_reading_without_reset_info_is_capped_at_two_hours(store, clock):
    store.record({"1": FetchRecord(usage=usage(50))}, IDENT)
    clock.now += 400
    store.record({"1": FetchRecord(error="http-429")}, IDENT)
    clock.now = NOW + 7100
    assert store.entries(IDENT)["1"].decision_value() is not None
    clock.now = NOW + 7201
    assert store.entries(IDENT)["1"].decision_value() is None


def test_success_with_no_windows_stores_null_last_good(store):
    store.record({"1": FetchRecord(usage=None)}, IDENT)
    e = store.entries(IDENT)["1"]
    assert e.last_good is None and e.fetched_at == NOW and e.fresh(NOW)


def test_sentinel_overlay_wins_and_is_never_persisted(store):
    store.record({"1": FetchRecord(usage=usage(5))}, IDENT)
    e = us.with_sentinel(store.entries(IDENT)["1"], "token expired")
    assert e.decision_value() == "token expired"
    store.record({"1": FetchRecord(sentinel="api key", rejected_fp="fp1")}, IDENT)
    assert row(store)["rejectedFingerprint"] == "fp1" and "sentinel" not in json.dumps(row(store))
    assert row(store)["lastGood"] == usage(5)


# ---- backoff ---------------------------------------------------------------------------------


def test_backoff_curve():
    assert [us.backoff_s(n) for n in (1, 2, 3, 6, 40)] == [30, 60, 120, 600, 600]


def test_retry_after_rules():
    f = us.backoff_s
    assert f(1, 0, rate_limited=True) == 300 and f(1, 0) == 30 and f(5, 0, True) == 480
    assert f(1, 120) == 120 and f(1, 120, True) == 120
    assert f(1, 1000, True) == 1900 and f(1, 1000) == 1000  # 429 gets a 900 s margin
    assert f(1, 99999, True) == 4500 and f(1, 99999) == 3600
    assert f(8, 10) == 600  # never below the curve


def test_failure_sets_backoff_and_429_marker_and_success_clears_everything(store, clock):
    store.record({"1": FetchRecord(error="http-429", retry_after_s=0)}, IDENT)
    r = row(store)
    assert r["backoffUntil"] == NOW + 300 and r["last429At"] == NOW and r["lastGood"] is None
    clock.now += 400
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT)
    r = row(store)
    assert (r["consecutiveFailures"], r["lastError"], r["backoffUntil"], r["authDeadStrikes"]) == (0, None, None, 0)
    assert r["last429At"] == NOW  # never cleared by success


def test_recent_429_window(store, clock):
    store.record({"1": FetchRecord(error="http-429", retry_after_s=3600)}, IDENT)
    e = store.entries(IDENT)["1"]
    assert e.recent_429(NOW) and e.recent_429(NOW + 4400)
    assert not e.recent_429(NOW + 4500 + 3600)


# ---- leasing and fencing --------------------------------------------------------------------


def test_reserve_stamps_a_lease_and_blocks_a_second_reserve(store, clock):
    won = store.reserve(["1", "2"], IDENT)
    assert set(won) == {"1", "2"} and row(store)["claimUntil"] == NOW + 90
    assert store.reserve(["1"], IDENT) == {}
    clock.now += 91
    assert set(store.reserve(["1"], IDENT)) == {"1"}


def test_two_collectors_racing_reserve_one_slot_exactly_one_wins(store):
    results, barrier = [], threading.Barrier(4)

    def go():
        barrier.wait()
        results.append(store.reserve(["1"], IDENT))

    threads = [threading.Thread(target=go) for _ in range(4)]
    [t.start() for t in threads]
    [t.join() for t in threads]
    assert sum(bool(r) for r in results) == 1


def test_fenced_record_drops_a_late_writer(store, clock):
    first = store.reserve(["1"], IDENT)
    clock.now += 100  # lease lapsed; someone else takes over
    second = store.reserve(["1"], IDENT)
    assert store.record({"1": FetchRecord(usage=usage(1))}, IDENT, claims=first) == set()
    assert store.record({"1": FetchRecord(usage=usage(2))}, IDENT, claims=second) == {"1"}
    assert row(store)["lastGood"] == usage(2) and row(store)["claimId"] is None
    other = {"1": ("new@x.com", "")}
    claim = store.reserve(["1"], IDENT)
    assert store.record({"1": FetchRecord(usage=usage(3))}, other, claims=claim) == set()  # identity moved


def test_unfenced_record_defers_to_a_live_lease_but_not_an_expired_one(store, clock):
    store.reserve(["1"], IDENT)
    assert store.record({"1": FetchRecord(usage=usage(1))}, IDENT) == set()
    clock.now += 91
    assert store.record({"1": FetchRecord(usage=usage(1))}, IDENT) == {"1"}


def test_claim_leases_unconditionally(store):
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT)
    assert set(store.claim(["1"], IDENT)) == {"1"}
    assert store.entries(IDENT)["1"].claimed(NOW)


# ---- reserve eligibility -----------------------------------------------------------------------


def test_on_demand_needs_stale_and_due(store, clock):
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT, plans={"1": (NOW + 500, 300.0)})
    assert store.reserve(["1"], IDENT) == {}  # fresh
    clock.now += 200  # stale, plan not due
    assert store.reserve(["1"], IDENT) == {}
    assert set(store.reserve(["1"], IDENT, respect_plans=False, ttl_wins=True)) == {"1"}  # --refresh
    clock.now += 91
    store.set_poll_plan({"1": (clock.now - 1, 300.0)}, IDENT)
    assert set(store.reserve(["1"], IDENT)) == {"1"}


def test_refresh_never_beats_the_serve_ttl(store, clock):
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT, plans={"1": (NOW + 500, 300.0)})
    clock.now += 60
    assert store.reserve(["1"], IDENT, respect_plans=False, ttl_wins=True) == {}


def test_auto_mode_takes_due_or_stale_and_urgent_plans_beat_the_ttl(store, clock):
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT, plans={"1": (NOW + 60, 60.0)})
    clock.now += 61  # fresh (61 s) but due
    assert set(store.reserve(["1"], IDENT, respect_plans=False)) == {"1"}


def test_scheduled_mode_repairs_only_planless_or_overslept_stale_rows(store, clock):
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT, plans={"1": (NOW + 500, 180.0)})
    clock.now += 200  # stale, plan in the future and plausible
    assert store.reserve(["1"], IDENT, respect_plans=False, repair_overslept=True) == {}
    store.set_poll_plan({"1": (clock.now + 5 * 86400, 180.0)}, IDENT)  # parked until a far reset
    assert set(store.reserve(["1"], IDENT, respect_plans=True)) == {"1"}  # overslept counts as due


@pytest.mark.parametrize("block", ["backoff", "hold", "strike"])
def test_quarantine_backoff_and_hold_each_block_a_fetch(store, clock, block):
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT)
    clock.now += 400
    if block == "backoff":
        store.record({"1": FetchRecord(error="timeout")}, IDENT)
    elif block == "strike":
        store.record({"1": FetchRecord(error="invalid_grant", struck_fp="fp")}, IDENT)
        clock.now += 700
    else:
        store.adopt({"1": (usage(1), 400)}, IDENT, hold_s=1000)
    assert store.reserve(["1"], IDENT) == {} and store.reserve(["1"], IDENT, respect_plans=False) == {}


def test_replaced_identity_row_is_always_eligible(store):
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT)
    assert set(store.reserve(["1"], {"1": ("new@x.com", "")})) == {"1"}


# ---- quarantine -------------------------------------------------------------------------------


def test_one_invalid_grant_quarantines_and_a_replaced_credential_heals(store):
    store.record({"1": FetchRecord(error="invalid_grant", struck_fp="fp-old")}, IDENT)
    e = store.entries(IDENT)["1"]
    assert e.auth_dead_strikes == 1 and e.token_dead()
    assert e.token_dead(stored_fp="fp-old") and e.token_dead(stored_fp=["fp-old", "other"])
    assert not e.token_dead(stored_fp="fp-new")
    assert UsageEntry(auth_dead_strikes=1).token_dead(stored_fp="anything")  # struck before fingerprints existed


def test_clear_dead_token_and_success_reset_strikes(store, clock):
    store.record({"1": FetchRecord(error="no_refresh_token", struck_fp="x")}, IDENT)
    store.clear_dead_token(["1"], IDENT)
    r = row(store)
    assert (r["authDeadStrikes"], r["struckFingerprint"], r["consecutiveFailures"], r["backoffUntil"]) == (0, None, 0, None)
    store.record({"1": FetchRecord(error="invalid_grant", struck_fp="x")}, IDENT)
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT)
    assert row(store)["authDeadStrikes"] == 0


# ---- adopt --------------------------------------------------------------------------------------


def test_adopt_newer_wins_older_is_kept_and_fetch_state_is_untouched(store, clock):
    store.record({"1": FetchRecord(error="timeout")}, IDENT)
    assert store.adopt({"1": (usage(70), 30)}, IDENT) == {"1"}
    assert row(store)["lastGood"] == usage(70) and row(store)["fetchedAt"] == NOW - 30
    assert row(store)["consecutiveFailures"] == 1
    assert store.adopt({"1": (usage(10), 100)}, IDENT) == set()  # older than what is stored
    assert row(store)["lastGood"] == usage(70)
    assert store.adopt({"1": (usage(20), -50)}, IDENT) == {"1"} and row(store)["fetchedAt"] == NOW  # negative age = now


def test_adopt_hold_is_the_min_of_request_age_ceiling_and_earliest_reset(store, clock):
    reset = NOW + 600
    store.adopt({"1": ({**usage(5, NOW + 9999), "scoped": [{"name": "Fable", "pct": 1, "resets_at": iso(reset)}]}, 0)}, IDENT, hold_s=5000)
    assert row(store)["heldUntil"] == reset  # a scoped window counts here
    store.adopt({"1": (usage(5), 0)}, IDENT, hold_s=None)
    assert row(store)["heldUntil"] == reset  # None leaves it alone
    store.adopt({"1": (usage(5), 3000)}, IDENT, hold_s=99999)
    assert row(store)["heldUntil"] == reset  # the older reading was kept, so its reset still bounds the hold
    store.adopt({"1": (usage(5), 0)}, IDENT, hold_s=0)
    assert "heldUntil" not in row(store)


def test_hold_caps_at_an_hour_of_reading_age(store):
    store.adopt({"1": (usage(5), 3000)}, IDENT, hold_s=10000)
    assert row(store)["heldUntil"] == NOW - 3000 + 3600


def test_held_slot_keeps_its_old_reading_trusted(store, clock):
    store.adopt({"1": (usage(5), 400)}, IDENT, hold_s=1000)
    e = store.entries(IDENT)["1"]
    assert e.held(clock.now) and e.trust_extended and e.decision_value() == usage(5)
    assert store.entries(IDENT)["1"].age_s == pytest.approx(400)
    clock.now += 4000
    assert not store.entries(IDENT)["1"].held(clock.now) and store.entries(IDENT)["1"].decision_value() is None


# ---- plans and due_candidate ----------------------------------------------------------------------


def test_set_poll_plan_writes_directly(store):
    store.record({"1": FetchRecord(usage=usage(1))}, IDENT)
    store.set_poll_plan({"1": (NOW + 7, 42.0), "2": (NOW, 1.0)}, IDENT)  # slot 2 has no row: ignored
    assert (row(store)["nextPollAt"], row(store)["pollIntervalS"]) == (NOW + 7, 42.0)


def test_due_candidate_picks_the_stalest_and_skips_the_blocked():
    e = lambda **k: UsageEntry(**k)  # noqa: E731
    entries = {
        "1": e(fetched_at=NOW - 500), "2": e(fetched_at=NOW - 900), "3": e(),
        "4": e(sentinel="api key"), "5": e(auth_dead_strikes=1), "6": e(backoff_until=NOW + 5),
        "7": e(held_until=NOW + 5), "8": e(fetched_at=NOW - 2000, next_poll_at=NOW + 100),
    }
    assert us.due_candidate(list("12345678"), entries, NOW) == "3"  # never seen first
    del entries["3"]
    assert us.due_candidate(list("1245678"), entries, NOW) == "2"
    assert us.due_candidate(["4", "5", "6", "7", "8"], entries, NOW) is None
    entries["8"] = e(fetched_at=NOW - 2000, next_poll_at=NOW + 5 * 86400, poll_interval_s=180)
    assert us.due_candidate(["8"], entries, NOW) == "8"  # overslept plan counts as due
    assert us.due_candidate([], entries, NOW) is None


def test_plan_oversleeps_interval():
    assert not us.plan_oversleeps_interval(UsageEntry(), NOW)
    assert not us.plan_oversleeps_interval(UsageEntry(next_poll_at=NOW + 600, poll_interval_s=300), NOW)
    assert us.plan_oversleeps_interval(UsageEntry(next_poll_at=NOW + 3600, poll_interval_s=300), NOW)


def test_tolerant_reading_of_a_damaged_row(store):
    store.path.parent.mkdir(parents=True)
    bad = {"email": "a@x.com", "organizationUuid": "", "fetchedAt": "yesterday", "lastGood": "x",
           "consecutiveFailures": "many", "nextPollAt": True, "backoffUntil": None}
    store.path.write_text(json.dumps({"schemaVersion": 2, "accounts": {"1": bad, "2": "junk"}}), encoding="utf-8")
    e = store.entries(IDENT)["1"]
    assert (e.fetched_at, e.last_good, e.consecutive_failures, e.next_poll_at) == (None, None, 0, None)
