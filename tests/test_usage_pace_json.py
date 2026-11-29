"""Pace math, the JSON usage object, account rows and the poll policy (synthetic data only)."""

from datetime import datetime, timedelta, timezone

import pytest

from claude_swap import json_output as jo
from claude_swap import pace, poll_policy

DAY = 86400.0
FETCHED = 1_800_000_000.0  # an arbitrary measurement time


def iso(ts: float, fraction: bool = False) -> str:
    d = datetime.fromtimestamp(ts, timezone.utc)
    return d.isoformat() if fraction else d.strftime("%Y-%m-%dT%H:%M:%SZ")


def week(pct: float, elapsed: float, fetched=FETCHED) -> dict:
    """A weekly window ``elapsed`` seconds into its cycle at ``fetched``."""
    return {"pct": pct, "resets_at": iso(fetched + pace.WEEKLY_PERIOD_S - elapsed)}


# ---- pace --------------------------------------------------------------------------------


def test_one_day_in_expects_about_14_3():
    p = pace.compute_pace(week(20, DAY), FETCHED)
    assert p.expected == pytest.approx(100 / 7)
    assert p.ahead is False  # 20 - 14.3 < 15


def test_suppressed_inside_first_day_but_not_at_exactly_one_day():
    assert pace.compute_pace(week(50, DAY - 1), FETCHED) is None
    assert pace.compute_pace(week(50, DAY), FETCHED) is not None
    assert pace.compute_pace(week(50, 0), FETCHED) is None  # exact boundary


def test_stale_reset_many_cycles_old_still_resolves():
    w = {"pct": 10, "resets_at": iso(FETCHED + 2 * DAY - 3 * pace.WEEKLY_PERIOD_S)}
    assert pace.compute_pace(w, FETCHED).elapsed == pytest.approx(5 * DAY)


@pytest.mark.parametrize("window,fetched", [
    (None, FETCHED), ({"pct": 5}, FETCHED), ({"pct": "x", "resets_at": iso(FETCHED + DAY)}, FETCHED),
    ({"pct": 5, "resets_at": "garbage"}, FETCHED), ({"pct": 5, "resets_at": iso(FETCHED + DAY)}, None),
])
def test_uncomputable_inputs_give_none(window, fetched):
    assert pace.compute_pace(window, fetched) is None


def test_ahead_flag_flips_at_expected_plus_15():
    expected = 100 * 3 / 7
    assert pace.compute_pace(week(expected + 14.9, 3 * DAY), FETCHED).ahead is False
    assert pace.compute_pace(week(expected + 15, 3 * DAY), FETCHED).ahead is True
    behind = pace.compute_pace(week(1, 3 * DAY), FETCHED)
    assert behind.ahead is False and behind.actual == 1


def test_projection_is_linear_and_pins_at_fetch_time_when_full():
    p = pace.compute_pace(week(50, 2 * DAY), FETCHED)
    assert pace.projected_exhaustion_ts(p, FETCHED) == pytest.approx(FETCHED + 2 * DAY)
    full = pace.compute_pace(week(100, 2 * DAY), FETCHED)
    assert pace.projected_exhaustion_ts(full, FETCHED) == FETCHED
    idle = pace.compute_pace(week(0, 2 * DAY), FETCHED)
    assert pace.projected_exhaustion_ts(idle, FETCHED) is None
    assert pace.will_last_to_reset(idle) is True


def test_will_last_flips_exactly_at_expected_and_can_differ_from_ahead():
    exp = 100 * 2 / 7
    assert pace.will_last_to_reset(pace.compute_pace(week(exp, 2 * DAY), FETCHED)) is True
    slightly = pace.compute_pace(week(exp + 1, 2 * DAY), FETCHED)
    assert pace.will_last_to_reset(slightly) is False and slightly.ahead is False


# ---- usage_to_json -------------------------------------------------------------------------


def test_window_recomputes_countdown_and_clock_from_resets_at_not_the_cache():
    now = FETCHED
    usage = {"five_hour": {"pct": 12.5, "resets_at": iso(now + 3 * 3600 + 5 * 60 + 30, True),
                           "countdown": "OLD", "clock": "OLD"}}
    w = jo.usage_to_json(usage, now=now)["fiveHour"]
    assert w["pct"] == 12.5 and w["resetsAt"] == usage["five_hour"]["resets_at"]
    assert w["countdown"] == "3h 5m"
    at = datetime.fromtimestamp(now + 3 * 3600 + 5 * 60 + 30)
    same_day = at.date() == datetime.fromtimestamp(now).date()
    assert w["clock"] == (at.strftime("%H:%M") if same_day else f"{at.strftime('%b')} {at.day} {at.strftime('%H:%M')}")


def test_countdown_formats_and_past_reset_reads_zero():
    now = FETCHED
    cd = lambda secs: jo.usage_to_json({"five_hour": {"pct": 1, "resets_at": iso(now + secs)}}, now=now)["fiveHour"]["countdown"]  # noqa: E731
    assert cd(2 * DAY + 3 * 3600 + 59) == "2d 3h"
    assert cd(59 * 60 + 59) == "59m"
    assert cd(-500) == "0m"


def test_clock_uses_month_day_for_another_local_date():
    now = FETCHED
    reset = now + 5 * DAY
    at = datetime.fromtimestamp(reset)
    clock = jo.usage_to_json({"five_hour": {"pct": 1, "resets_at": iso(reset)}}, now=now)["fiveHour"]["clock"]
    assert clock == f"{at.strftime('%b')} {at.day} {at.strftime('%H:%M')}"


def test_missing_reset_falls_back_to_cached_strings_or_omits():
    cached = jo.usage_to_json({"five_hour": {"pct": 1, "countdown": "1h 0m", "clock": "10:00"}})["fiveHour"]
    assert (cached["countdown"], cached["clock"]) == ("1h 0m", "10:00") and "resetsAt" not in cached
    bare = jo.usage_to_json({"five_hour": {"pct": 1}})["fiveHour"]
    assert bare == {"pct": 1}


def test_empty_usage_is_an_empty_object():
    assert jo.usage_to_json({}) == {}


def test_pace_only_on_weekly_windows_and_only_with_a_fetch_time():
    usage = {
        "five_hour": {"pct": 90, "resets_at": iso(FETCHED + 3600)},
        "seven_day": week(60, 3 * DAY),
        "scoped": [{"name": "Fable", **week(10, 3 * DAY)}],
        "spend": {"used": 12.5, "limit": 50.0, "pct": 25.0, "currency": "EUR"},
    }
    out = jo.usage_to_json(usage, FETCHED, now=FETCHED)
    assert {"expectedPct", "aheadOfPace", "willLastToReset"} <= set(out["sevenDay"])
    assert out["sevenDay"]["expectedPct"] == round(100 * 3 / 7, 1) and out["sevenDay"]["aheadOfPace"] is True
    assert out["scoped"][0]["name"] == "Fable" and "aheadOfPace" in out["scoped"][0]
    assert not {"expectedPct", "aheadOfPace"} & set(out["fiveHour"]) and "aheadOfPace" not in out["spend"]
    assert out["spend"]["used"] == 12.5 and out["spend"]["currency"] == "EUR"
    assert "aheadOfPace" not in jo.usage_to_json(usage, now=FETCHED)["sevenDay"]  # no fetch time
    soon = {"seven_day": week(60, DAY / 2)}
    assert "aheadOfPace" not in jo.usage_to_json(soon, FETCHED)["sevenDay"]  # inside the first day


def test_projected_exhaustion_is_iso_z_and_omitted_without_burn():
    out = jo.usage_to_json({"seven_day": week(50, 2 * DAY)}, FETCHED)["sevenDay"]
    assert out["projectedExhaustionAt"] == iso(FETCHED + 2 * DAY)
    assert "projectedExhaustionAt" not in jo.usage_to_json({"seven_day": week(0, 2 * DAY)}, FETCHED)["sevenDay"]


# ---- usage_from_json -----------------------------------------------------------------------


def test_usage_from_json_roundtrips_measured_fields_only():
    doc = jo.usage_to_json({"five_hour": {"pct": 5, "resets_at": iso(FETCHED + 100)},
                            "scoped": [{"name": "Opus", "pct": 3}]}, FETCHED)
    back = jo.usage_from_json(doc)
    assert back["five_hour"]["pct"] == 5.0 and back["five_hour"]["resets_at"] == doc["fiveHour"]["resetsAt"]
    assert back["scoped"][0]["name"] == "Opus" and "expectedPct" not in back["scoped"][0]


@pytest.mark.parametrize("bad", [
    [], {}, {"fiveHour": None}, {"fiveHour": {"pct": -1}}, {"fiveHour": {"pct": True}},
    {"fiveHour": {"pct": float("inf")}}, {"fiveHour": {"pct": 1, "resetsAt": "nope"}},
    {"fiveHour": {"pct": 1, "resetsAt": 5}}, {"scoped": {"a": 1}}, {"scoped": [{"pct": 1, "name": ""}]},
    {"spend": {"pct": 1, "used": 1}}, {"spend": {"pct": 1, "used": 1, "limit": 2}},
])
def test_usage_from_json_rejects(bad):
    with pytest.raises(ValueError):
        jo.usage_from_json(bad)


def test_usage_from_json_accepts_missing_or_null_reset_and_z_suffix():
    out = jo.usage_from_json({"fiveHour": {"pct": 1, "resetsAt": None}, "sevenDay": {"pct": 2, "resetsAt": "2030-01-01T00:00:00Z"}})
    assert "resets_at" not in out["five_hour"] and out["seven_day"]["resets_at"].endswith("Z")


# ---- rows and payloads -------------------------------------------------------------------


@pytest.mark.parametrize("entry,status", [
    ({"five_hour": {"pct": 1}}, "ok"), (jo.USAGE_TOKEN_EXPIRED, "token_expired"), (jo.USAGE_API_KEY, "api_key"),
    (jo.USAGE_KEYCHAIN_UNAVAILABLE, "keychain_unavailable"), (jo.USAGE_RELOGIN_REQUIRED, "relogin_required"),
    (jo.USAGE_FOREIGN_CREDENTIAL, "foreign_credential"), (jo.USAGE_NO_CREDENTIALS, "no_credentials"),
    ("something else", "no_credentials"), (None, "unavailable"),
])
def test_usage_fields_status_mapping(entry, status):
    s, usage = jo.usage_fields(entry, FETCHED)
    assert s == status and (usage is not None) == (status == "ok")


def test_account_row_optional_keys_only_when_set():
    ok = {"five_hour": {"pct": 1}}
    plain = jo.account_row(1, "a@x.com", "", "", True, ok, usage_fetched_at=FETCHED, usage_age_s=12.34)
    assert plain["isOrganization"] is False and plain["usageAgeSeconds"] == 12.3
    assert plain["usageFetchedAt"] == iso(FETCHED)
    assert not {"alias", "disabled", "loginExpiresAt", "lastGoodUsage"} & set(plain)
    full = jo.account_row(2, "b@x.com", "Org", "uuid-1", False, ok, usage_fetched_at=FETCHED, usage_age_s=1,
                          alias="work", disabled=True, login_expires_at=1_900_000_000_000)
    assert full["isOrganization"] is True and full["alias"] == "work" and full["disabled"] is True
    assert full["loginExpiresAt"] == iso(1_900_000_000)
    assert "disabled" not in jo.account_row(3, "c@x.com", "", "", False, ok, disabled=False)


def test_unavailable_row_carries_last_good_and_error_with_retry_only_while_backing_off():
    good = {"five_hour": {"pct": 40}}
    kw = dict(usage_fetched_at=FETCHED - 4000, usage_age_s=4000, last_good_usage=good, last_error="http-429", now=FETCHED)
    live = jo.account_row(1, "a@x.com", "", "", True, None, backoff_until=FETCHED + 60, **kw)
    assert live["usageStatus"] == "unavailable" and live["usage"] is None
    assert live["lastGoodUsage"]["fiveHour"]["pct"] == 40 and live["lastGoodAgeSeconds"] == 4000.0
    assert live["usageError"] == "http-429" and live["usageRetryAt"] == iso(FETCHED + 60)
    lapsed = jo.account_row(1, "a@x.com", "", "", True, None, backoff_until=FETCHED - 1, **kw)
    assert "usageRetryAt" not in lapsed and lapsed["usageError"] == "http-429"
    explained = jo.account_row(1, "a@x.com", "", "", True, jo.USAGE_TOKEN_EXPIRED, **kw)
    assert "usageError" not in explained and "lastGoodUsage" in explained


def test_last_good_fields_need_a_dict_and_a_fetch_time():
    assert jo.last_good_usage_fields(None, FETCHED, 1) == {}
    assert jo.last_good_usage_fields({"five_hour": {"pct": 1}}, None, 1) == {}


def test_status_switch_list_and_error_shapes():
    row = jo.status_active(1, "a@x.com", "", "", {"five_hour": {"pct": 1}}, usage_fetched_at=FETCHED, usage_age_s=0)
    assert row["managed"] is True and not {"active", "disabled", "loginExpiresAt"} & set(row)
    assert jo.status_payload(None) == {"schemaVersion": 1, "active": None}
    assert jo.status_payload(row, 3)["totalManagedAccounts"] == 3
    a, b = jo.account_ref(1, "a@x.com"), jo.account_ref(2, "b@x.com")
    assert jo.switch_payload(a, b, "best", "switched", "m")["switched"] is True
    noop = jo.switch_payload(a, a, "best", "already-best", "m")
    assert noop["switched"] is False and noop["warnings"] == []
    assert jo.list_payload(None, []) == {"schemaVersion": 1, "activeAccountNumber": None, "accounts": []}
    assert jo.list_payload(1, [], unclaimed=["b", "a"])["unclaimedCredentials"] == ["a", "b"]
    env = jo.error_envelope(ValueError("boom"))
    assert env == {"schemaVersion": 1, "error": {"type": "ValueError", "message": "boom"}}
    assert "\n" not in jo.dumps(env, compact=True) and jo.dumps(env).count("\n") > 1


# ---- poll policy -----------------------------------------------------------------------------


def u5(pct, reset=None):
    w = {"pct": pct}
    if reset is not None:
        w["resets_at"] = iso(reset)
    return {"five_hour": w}


NOW = 1_000_000.0


def plan(prev, old, new, *, active=True, threshold=90, recent=False, now=NOW, models=()):
    return poll_policy.plan_after_fetch(prev, old, new, active, threshold, models, recent, now, lambda: 0.5)


def test_first_fetch_uses_defaults_and_unknown_pct_does_too():
    assert plan(None, None, u5(10)) == (NOW + 180, 180)
    assert plan(None, None, u5(10), active=False) == (NOW + 300, 300)
    assert plan(240, u5(10), {}, active=False)[1] == 300


def test_unmoved_decays_to_ceiling_and_movement_halves_with_floor():
    assert plan(180, u5(10), u5(10.5))[1] == 270
    assert plan(270, u5(10), u5(10))[1] == 300  # active ceiling
    assert plan(600, u5(10), u5(10), active=False)[1] == 600  # candidate ceiling
    assert plan(300, u5(10), u5(20))[1] == 180  # halved, floored at 180
    assert plan(600, u5(10), u5(20), active=False)[1] == 300


def test_urgent_only_for_active_in_the_band_and_without_a_recent_429():
    assert plan(180, u5(80), u5(81))[1] == 60
    assert plan(180, u5(60), u5(61))[1] == 180  # below threshold - 15
    assert plan(180, u5(80), u5(81), active=False)[1] != 60
    assert plan(180, u5(80), u5(81), recent=True)[1] != 60
    assert plan(60, u5(81), u5(81))[1] == 180  # snaps back when it stops moving


def test_recent_429_floors_grows_and_caps():
    assert plan(180, u5(10), u5(10), recent=True)[1] == 360
    assert plan(360, u5(10), u5(10), recent=True)[1] == 540
    assert plan(1500, u5(10), u5(10), recent=True)[1] == 1800


def test_exhausted_keeps_a_probe_but_is_pulled_to_an_imminent_reset():
    assert plan(180, u5(100), u5(100))[1] == 600
    assert plan(180, u5(100), u5(100, NOW + 5000))[0] == NOW + 600
    assert plan(180, u5(100), u5(100, NOW + 100))[0] == NOW + 160


def test_next_poll_never_later_than_reset_plus_slack_and_past_resets_ignored():
    assert plan(180, u5(10), u5(10, NOW + 30))[0] == NOW + 90
    assert plan(180, u5(10), u5(10, NOW - 30))[0] == NOW + 270
    assert plan(None, None, u5(10, NOW - 30))[0] == NOW + 180


def test_scoped_models_count_only_when_named():
    scoped = {"five_hour": {"pct": 10}, "scoped": [{"name": "Fable", "pct": 70}]}
    assert poll_policy.binding_pct(scoped, ()) == 10
    assert poll_policy.binding_pct(scoped, ("fable",)) == 70
    assert poll_policy.binding_pct(scoped, ("all",)) == 70
    assert poll_policy.binding_pct({}, ()) is None


def test_jitter_stays_within_ten_percent(monkeypatch):
    lows = poll_policy.plan_after_fetch(None, None, u5(1), True, 90, (), False, NOW, lambda: 0.0)
    highs = poll_policy.plan_after_fetch(None, None, u5(1), True, 90, (), False, NOW, lambda: 1.0)
    assert lows[0] == pytest.approx(NOW + 162) and highs[0] == pytest.approx(NOW + 198)
    monkeypatch.setattr(poll_policy, "JITTER_FRAC", 0.0)
    assert poll_policy.plan_after_fetch(None, None, u5(1), True, 90, (), False, NOW, lambda: 1.0)[0] == NOW + 180


def test_budget_sustained_floor_stays_under_the_hourly_cap():
    interval, polls, t = None, 0, 0.0
    while t < 3600:  # an idle active account at the fastest jitter
        _, interval = poll_policy.plan_after_fetch(interval, u5(50), u5(50), True, 90, (), False, t, lambda: 0.0)
        t += interval * 0.9
        polls += 1
    assert polls <= 28  # the endpoint allows about 28-30 requests per rolling hour


def test_pacer_sleeps_between_calls_and_stops_after_the_spread(monkeypatch):
    slept = []
    monkeypatch.setattr(poll_policy, "USAGE_GAP_S", (2.0, 7.0))
    monkeypatch.setattr(poll_policy.random, "uniform", lambda a, b: b)
    monkeypatch.setattr(poll_policy.time, "sleep", slept.append)
    pace_ = poll_policy.pacer()
    for _ in range(8):
        pace_()
    assert slept == [7.0, 7.0, 7.0, 7.0, 2.0]  # first call free; total capped at 30 s
    monkeypatch.setattr(poll_policy, "USAGE_GAP_S", ())
    del slept[:]
    other = poll_policy.pacer()
    other()
    other()
    assert slept == []
