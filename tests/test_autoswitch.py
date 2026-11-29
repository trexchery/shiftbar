"""Auto-switch engine: decisions, state, events, loop timing and the command line.

Engine tests run against `FakeSwitcher` (the documented switcher surface the engine calls). `EngineHarness` builds a
real `ClaudeAccountSwitcher` in a throwaway home for tests that need one (tests/test_follow_logins_race.py).
All credentials are synthetic.
"""

from __future__ import annotations

import io
import json
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import pytest

from claude_swap import autoswitch as auto
from claude_swap.autoswitch import AutoSwitchEngine, TickOutcome
from claude_swap.exceptions import ConfigError, SwitchError
from claude_swap.oauth import RefreshOutcome
from claude_swap.settings import AutoSwitchSettings
from claude_swap.usage_store import UsageEntry

NOW = 1_800_000_000.0
HOUR = 3600


# ---------------------------------------------------------------- real-switcher harness


class FakeClock:
    def __init__(self):
        self.now = time.time()

    def __call__(self):
        return self.now


class EngineHarness:
    """A real switcher over a throwaway home: file credential backend, roster in `sequence.json`."""

    def __init__(self, home):
        from claude_swap.models import Platform
        from claude_swap.switcher import ClaudeAccountSwitcher

        self.home = Path(home)
        self.switcher = switcher = ClaudeAccountSwitcher()
        switcher.platform = Platform.WINDOWS if sys.platform == "win32" else Platform.OTHER  # never the Keychain
        switcher._setup_directories()
        switcher._init_sequence_file()
        self.clock = FakeClock()
        switcher._usage_store.clock = self.clock

    @staticmethod
    def _credentials(num, expires_at) -> str:
        return json.dumps({"claudeAiOauth": {
            "accessToken": f"at-{num}", "refreshToken": f"rt-{num}", "expiresAt": expires_at, "scopes": ["user:inference"]}})

    @staticmethod
    def _config(num, email) -> str:
        return json.dumps({"oauthAccount": {
            "emailAddress": email, "accountUuid": f"uuid-{num}", "organizationUuid": "", "organizationName": ""}})

    def seed(self, num, email, expires_at=None) -> None:
        """A managed slot: backup credentials, config copy and a roster entry (uuid `uuid-N`)."""
        sw, slot = self.switcher, str(num)
        expires_at = expires_at or int(time.time() * 1000) + 8 * HOUR * 1000
        sw._write_account_credentials(slot, email, self._credentials(num, expires_at))
        sw._write_account_config(slot, email, self._config(num, email))
        data = sw._get_sequence_data() or {"activeAccountNumber": None, "sequence": [], "accounts": {}}
        data["accounts"][slot] = {"email": email, "uuid": f"uuid-{num}", "organizationUuid": "",
                                  "organizationName": "", "added": "2026-01-01T00:00:00Z"}
        data["sequence"] = sorted(int(n) for n in data["accounts"])
        sw._write_json(sw.sequence_file, data)

    def make_live(self, email, num) -> None:
        """The default Claude Code profile logged in as `email` (slot `num`)."""
        expires = int(time.time() * 1000) + 8 * HOUR * 1000
        (self.home / ".claude").mkdir(parents=True, exist_ok=True)
        (self.home / ".claude" / ".credentials.json").write_text(self._credentials(num, expires), encoding="utf-8")
        (self.home / ".claude.json").write_text(self._config(num, email), encoding="utf-8")
        sw = self.switcher
        data = sw._get_sequence_data()
        if data is not None:
            data["activeAccountNumber"] = int(num)
            sw._write_json(sw.sequence_file, data)

    def active_number(self):
        current = self.switcher.current_account_number()
        return None if current is None else int(current)


# ---------------------------------------------------------------- fake switcher and builders


def iso(ts: float) -> str:
    return datetime.fromtimestamp(ts, timezone.utc).isoformat()


def usage(five=0.0, seven=0.0, *, five_reset=NOW + 3 * HOUR, seven_reset=NOW + 3 * 86400, scoped=()) -> dict:
    return {
        "five_hour": {"pct": five, "resets_at": iso(five_reset)},
        "seven_day": {"pct": seven, "resets_at": iso(seven_reset)},
        "scoped": [{"name": name, "pct": pct, "resets_at": iso(seven_reset)} for name, pct in scoped],
    }


def entry(five=0.0, seven=0.0, *, age=1.0, **kw) -> UsageEntry:
    fields = {k: kw.pop(k) for k in list(kw) if k in UsageEntry.__dataclass_fields__}
    return UsageEntry(last_good=usage(five, seven, **kw), fetched_at=NOW - age, age_s=age, **fields)


def credentials(num="2", *, expires_in=8 * HOUR, refresh="rt") -> str:
    return json.dumps({"claudeAiOauth": {
        "accessToken": f"at-{num}", "refreshToken": f"{refresh}-{num}", "expiresAt": int((NOW + expires_in) * 1000)}})


class FakeSwitcher:
    def __init__(self, backup_dir: Path, slots=("1", "2"), active="1"):
        self.backup_dir = backup_dir
        self.slots = list(slots)
        self.active = active
        self.live_login = True
        self.emails = {n: f"acct{n}@example.com" for n in slots}
        self.kinds: dict[str, str] = {}
        self.identities: dict[str, dict] = {}
        self.disabled: set[str] = set()
        self.entries: dict[str, UsageEntry] = {n: entry(10.0) for n in slots}
        self.creds: dict[str, str] = {n: credentials(n) for n in slots}
        self.grants: dict[str, RefreshOutcome] = {}
        self.live_pids: dict[str, list] = {}
        self.calls: list[tuple] = []
        self.switches: list[str] = []
        self.inputs = None
        self.switch_error: Exception | None = None
        self.on_switch = None

    def set_poll_policy_inputs(self, threshold, models):
        self.inputs = (threshold, tuple(models))

    def follows_logins(self):
        return False

    def follow_logins(self):
        return {"status": "alone"}

    def current_account_number(self):
        return self.active

    def has_live_login(self):
        return self.live_login

    def switchable_account_numbers(self):
        return [n for n in self.slots if n not in self.disabled]

    def account_email(self, num):
        return self.emails.get(num, "")

    def account_kind_for(self, num):
        return self.kinds.get(num, "oauth")

    def account_identity(self, num):
        return self.identities.get(num, {"email": self.emails.get(num), "organizationUuid": "", "uuid": f"uuid-{num}"})

    def live_session_pids_for(self, num, email):
        return self.live_pids.get(num, [])

    def read_account_credentials(self, num, email):
        return self.creds.get(num, "")

    def consume_backup_grant(self, num, email, snapshot):
        return self.grants.get(num, RefreshOutcome(self.creds.get(num), None))

    def backfill_account_uuid(self, num, uuid, expected_email=None, expected_org=None):
        self.identities[num] = {**self.account_identity(num), "uuid": uuid}

    def usage_entries_by_account(self, fetch=None, *, scheduled=False):
        self.calls.append((None if fetch is None else set(fetch), scheduled))
        return dict(self.entries)

    def switch_to(self, identifier, json_output=False, **kw):
        if self.switch_error:
            raise self.switch_error
        if self.on_switch:
            self.on_switch()
        before, self.active = self.active, str(identifier)
        self.switches.append(self.active)
        ref = lambda n: {"number": int(n), "email": self.emails[n]}
        return {"schemaVersion": 1, "switched": before != self.active, "from": ref(before), "to": ref(self.active),
                "strategy": "direct", "reason": "switched", "warnings": []}


class Rig:
    def __init__(self, tmp_path, slots=("1", "2"), **settings):
        self.sw = FakeSwitcher(tmp_path, slots)
        self.now = NOW
        self.events: list = []
        defaults = dict(cooldown_seconds=0.0)
        self.settings = AutoSwitchSettings(**{**defaults, **settings})
        self.engine = self.make_engine()

    def make_engine(self, **kw):
        engine = AutoSwitchEngine(self.sw, self.settings, self.events.append, clock=lambda: self.now, **kw)
        return engine

    def tick(self):
        self.events.clear()
        return self.engine.tick()

    @property
    def kinds(self):
        return [e.kind for e in self.events]

    def event(self, kind):
        return next(e for e in self.events if e.kind == kind)

    @property
    def reason(self):
        return self.event("no-switch").reason

    @property
    def state(self):
        return auto._read_state(self.engine.state_path)


@pytest.fixture
def rig(tmp_path):
    return Rig(tmp_path)


# ---------------------------------------------------------------- the decision


def test_below_threshold_stays_and_reports_exact_numbers(rig):
    rig.sw.entries["1"] = entry(85.555555)
    assert rig.tick() is TickOutcome.NO_ACTION
    assert rig.kinds == ["poll", "no-switch"]
    assert rig.event("no-switch").detail == "85.555555% < 90%"
    rig.sw.entries["1"] = entry(89.9)
    rig.tick()
    assert rig.event("no-switch").detail == "89.9% < 90%"


def test_proactive_switch_to_a_candidate_with_hysteresis(rig):
    rig.sw.entries.update({"1": entry(92.0), "2": entry(40.0)})
    assert rig.tick() is TickOutcome.SWITCHED
    event = rig.event("switch")
    assert (event.trigger, event.dry_run) == ("proactive", False)
    assert event.to_json()["to"] == {"number": 2, "email": "acct2@example.com"}
    assert rig.sw.switches == ["2"]
    state = rig.state
    assert (state["lastSwitchTo"], state["lastSwitchFrom"], state["leftTrigger"]) == ("2", 1, "proactive")
    assert state["lastSwitchAt"] == NOW and "manualPin" not in state


def test_candidate_must_be_below_the_line_and_beat_hysteresis(rig):
    rig.sw.entries.update({"1": entry(92.0), "2": entry(85.0)})  # only 7 points better
    assert rig.tick() is TickOutcome.BLOCKED
    assert rig.reason == "no-qualifying-candidate"
    rig.sw.entries.update({"1": entry(99.0), "2": entry(91.0)})  # better, but above the line
    assert rig.tick() is TickOutcome.BLOCKED and rig.sw.switches == []


def test_at_limit_takes_any_candidate_with_room(rig):
    rig.sw.entries.update({"1": entry(100.0), "2": entry(97.0)})
    assert rig.tick() is TickOutcome.SWITCHED
    assert rig.event("switch").trigger == "at-limit"


def test_the_weekly_window_binds_too(rig):
    rig.sw.entries.update({"1": entry(10.0, 95.0), "2": entry(10.0, 20.0)})
    assert rig.tick() is TickOutcome.SWITCHED and rig.sw.switches == ["2"]


def test_cooldown_blocks_proactive_but_not_at_limit(tmp_path):
    rig = Rig(tmp_path, cooldown_seconds=300.0)
    auto._write_state(rig.engine.state_path, {"lastSwitchAt": NOW - 10})
    rig.sw.entries.update({"1": entry(92.0), "2": entry(40.0)})
    assert rig.tick() is TickOutcome.NO_ACTION and rig.reason == "cooldown"
    rig.sw.entries["1"] = entry(100.0)
    assert rig.tick() is TickOutcome.SWITCHED
    assert rig.state["lastSwitchAt"] == NOW


def test_two_accounts_hovering_at_the_line_never_trade_places(rig):
    rig.sw.entries.update({"1": entry(90.5), "2": entry(89.5)})
    for _ in range(5):
        assert rig.tick() is TickOutcome.BLOCKED
    assert rig.sw.switches == []


def test_the_account_just_left_is_not_returned_to_unless_it_recovered(rig):
    rig.sw.entries.update({"1": entry(95.0), "2": entry(40.0)})
    assert rig.tick() is TickOutcome.SWITCHED  # 1 -> 2, leaving at 5% headroom
    rig.sw.entries.update({"1": entry(60.0), "2": entry(92.0)})  # 1 has room again but only +35: wait, that recovered
    assert rig.tick() is TickOutcome.SWITCHED and rig.sw.switches == ["2", "1"]
    # now 1 -> 2 again would be the barred direction only when 2 has not recovered
    rig.sw.entries.update({"1": entry(93.0), "2": entry(88.0)})
    assert rig.tick() is TickOutcome.BLOCKED and rig.sw.switches == ["2", "1"]


def test_everyone_over_the_line_moves_to_whoever_resets_sooner(tmp_path):
    rig = Rig(tmp_path)
    soon, late = NOW + HOUR, NOW + 3 * HOUR
    rig.sw.entries.update({"1": entry(95.0, five_reset=late), "2": entry(93.0, five_reset=soon)})
    assert rig.tick() is TickOutcome.SWITCHED and rig.sw.switches == ["2"]
    rig.sw.entries.update({"1": entry(95.0, five_reset=soon), "2": entry(93.0, five_reset=late)})
    assert rig.tick() is TickOutcome.BLOCKED  # the other one is no sooner: stay


def test_unmanaged_or_missing_active_account_never_acts(rig):
    rig.sw.active = None
    assert rig.tick() is TickOutcome.NO_ACTION and rig.reason == "unmanaged-active-account"
    assert rig.events[0].to_json()["headroomPct"] == {} and rig.events[0].to_json()["active"] is None
    rig.sw.live_login = False
    rig.tick()
    assert rig.reason == "no-active-account"


# ---------------------------------------------------------------- unknown usage, hand-picked hold, failover


def test_unknown_active_usage_counts_ticks_then_fails_over(rig):
    rig.sw.entries.update({"1": UsageEntry(last_error="http-500"), "2": entry(30.0)})
    for k in (1, 2):
        assert rig.tick() is TickOutcome.NO_ACTION
        assert (rig.reason, rig.event("no-switch").detail) == ("active-usage-unknown", f"{k}/3 before failover")
    assert rig.event("poll").to_json()["fetchErrors"] == {"1": "http-500"}
    assert rig.tick() is TickOutcome.SWITCHED
    assert rig.event("switch").trigger == "failover"


def test_token_expired_active_idles_for_half_an_hour_then_counts(rig):
    rig.sw.entries.update({"1": UsageEntry(sentinel="token expired"), "2": entry(30.0)})
    assert rig.tick() is TickOutcome.NO_ACTION and rig.reason == "active-idle"
    rig.now += 1800
    assert rig.tick() is TickOutcome.NO_ACTION and rig.reason == "active-idle"
    rig.now += 1
    assert rig.tick() is TickOutcome.NO_ACTION and rig.reason == "active-usage-unknown"


def test_a_hand_picked_account_holds_until_it_runs_out(rig):
    auto._write_state(rig.engine.state_path, {"manualPin": 1})
    rig.sw.entries.update({"1": entry(95.0), "2": entry(30.0)})
    assert rig.tick() is TickOutcome.NO_ACTION and rig.reason == "manual-pin"
    rig.sw.entries["1"] = UsageEntry(last_error="http-500")  # failover is held too
    for _ in range(4):
        rig.tick()
        assert rig.reason in ("manual-pin", "active-usage-unknown")
    assert rig.sw.switches == []
    rig.sw.entries["1"] = entry(100.0)
    assert rig.tick() is TickOutcome.SWITCHED and "manualPin" not in rig.state


def test_switch_recorded_pins_only_a_real_manual_change(rig):
    path = rig.engine.state_path
    auto.switch_recorded(rig.sw, lambda: rig.sw.switch_to("2"), manual=True, state_path=path)
    assert rig.state["manualPin"] == 2
    auto.switch_recorded(rig.sw, lambda: rig.sw.switch_to("2"), manual=True, state_path=path)  # no change
    assert rig.state["manualPin"] == 2
    auto.switch_recorded(rig.sw, lambda: rig.sw.switch_to("1"), manual=False, state_path=path)
    assert "manualPin" not in rig.state
    auto.switch_recorded(rig.sw, lambda: rig.sw.switch_to("1"), manual=True, state_path=path)
    assert "manualPin" not in rig.state  # nothing changed, so nothing pinned
    with pytest.raises(RuntimeError):
        auto.switch_recorded(rig.sw, lambda: (_ for _ in ()).throw(RuntimeError("boom")), manual=True, state_path=path)


def test_state_keeps_unknown_keys_and_survives_a_corrupt_file(rig):
    path = rig.engine.state_path
    auto._write_state(path, {"somethingNew": [1, 2], "manualPin": 9})
    rig.sw.entries.update({"1": entry(95.0), "2": entry(30.0)})
    rig.tick()
    assert rig.state["somethingNew"] == [1, 2]
    path.write_text("{not json", encoding="utf-8")
    assert auto._read_state(path) == {}


# ---------------------------------------------------------------- exhaustion, candidates, API keys


def test_all_exhausted_reports_the_earliest_usable_moment(rig):
    r1, r2, r3 = NOW + 2 * HOUR, NOW + 5 * HOUR, NOW + 9 * HOUR
    rig.sw.slots.append("3")
    rig.sw.emails["3"] = "acct3@example.com"
    rig.sw.entries.update({
        "1": entry(100.0, 100.0, five_reset=r1, seven_reset=r2),  # usable again at r2 (its last full window)
        "2": entry(100.0, five_reset=r3, seven_reset=r3),
        "3": entry(100.0, 100.0, five_reset=r1, seven_reset=r3),
    })
    assert rig.tick() is TickOutcome.BLOCKED
    assert rig.event("all-exhausted").earliest_reset_at == iso(r2).replace("+00:00", "Z")
    assert rig.engine._until == r2 + 60


def test_all_exhausted_with_an_unknown_reset_is_null_and_slow(rig):
    rig.sw.entries.update({"1": entry(100.0), "2": entry(100.0)})
    rig.sw.entries["2"].last_good["five_hour"]["resets_at"] = None
    assert rig.tick() is TickOutcome.BLOCKED
    assert rig.event("all-exhausted").to_json()["earliestResetAt"] is None
    assert rig.engine._delay(TickOutcome.BLOCKED) == 300


def test_candidates_without_readable_usage_cannot_be_compared(rig):
    rig.sw.entries.update({"1": entry(95.0), "2": UsageEntry(last_error="timeout")})
    assert rig.tick() is TickOutcome.BLOCKED
    assert (rig.reason, rig.event("no-switch").detail) == ("no-comparison", "no candidate has readable usage")


def test_no_candidates_and_disabled_accounts(rig):
    rig.sw.entries["1"] = entry(95.0)
    rig.sw.disabled.add("2")
    assert rig.tick() is TickOutcome.BLOCKED and rig.reason == "no-candidates"
    assert rig.engine._delay(TickOutcome.BLOCKED) == 300


def test_api_key_accounts_are_a_last_resort_and_only_when_opted_in(tmp_path):
    rig = Rig(tmp_path, slots=("1", "2", "3"), include_api_key_accounts=True)
    rig.sw.kinds["3"] = "api_key"
    rig.sw.entries.update({"1": entry(100.0), "2": entry(100.0), "3": UsageEntry(sentinel="api key")})
    assert rig.tick() is TickOutcome.SWITCHED and rig.sw.switches == ["3"]
    off = Rig(tmp_path / "off", slots=("1", "2", "3"))
    off.sw.kinds["3"] = "api_key"
    off.sw.entries.update({"1": entry(100.0), "2": entry(100.0), "3": UsageEntry(sentinel="api key")})
    assert off.tick() is TickOutcome.BLOCKED and off.sw.switches == []
    off.sw.active = "3"
    assert off.tick() is TickOutcome.NO_ACTION and off.reason == "active-api-key"


def test_model_scoped_windows_count_only_when_named(tmp_path):
    rig = Rig(tmp_path, model="Fable")
    rig.sw.entries.update({"1": entry(10.0, scoped=[("Fable", 96.0)]), "2": entry(10.0, scoped=[("Fable", 20.0)])})
    assert rig.sw.inputs == (90.0, ("Fable",))
    assert rig.tick() is TickOutcome.SWITCHED
    assert rig.event("poll").to_json()["windowsPct"]["1"] == {"5h": 10.0, "7d": 0.0, "Fable": 96.0}
    plain = Rig(tmp_path / "plain")
    plain.sw.entries.update({"1": entry(10.0, scoped=[("Fable", 96.0)]), "2": entry(10.0)})
    assert plain.tick() is TickOutcome.NO_ACTION


def test_a_model_name_no_account_reports_warns_once(tmp_path):
    rig = Rig(tmp_path, model="Fabel")
    rig.sw.entries.update({"1": entry(10.0, scoped=[("Fable", 5.0)]), "2": entry(10.0)})
    rig.tick()
    assert "config-warning" in rig.kinds and "Fabel" in rig.event("config-warning").message
    rig.tick()
    assert "config-warning" not in rig.kinds


# ---------------------------------------------------------------- freshening and quarantine


def test_an_invalid_grant_quarantines_and_the_next_candidate_is_used(tmp_path):
    rig = Rig(tmp_path, slots=("1", "2", "3"))
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0), "3": entry(30.0)})
    rig.sw.creds["2"] = credentials("2", expires_in=60)  # about to expire: refresh through the consume gate
    rig.sw.grants["2"] = RefreshOutcome(None, "invalid_grant")
    assert rig.tick() is TickOutcome.SWITCHED and rig.sw.switches == ["3"]
    quarantined = rig.event("account-quarantined").to_json()
    assert (quarantined["number"], quarantined["reason"], quarantined["email"]) == ("2", "invalid_grant", "acct2@example.com")
    assert rig.state["quarantine"]["2"]["refreshTokenFingerprint"].startswith("sha256:")
    rig.sw.active = "1"  # a quarantined slot is never a candidate again
    rig.sw.entries["3"] = entry(100.0)
    rig.tick()
    assert "all-exhausted" in rig.kinds and rig.sw.switches == ["3"]  # slot 2 (quarantined, 10% used) is not offered


def test_an_identity_conflict_quarantines(rig):
    rig.sw.entries["1"] = entry(95.0)
    rig.sw.creds["2"] = credentials("2", expires_in=60)
    rig.sw.grants["2"] = RefreshOutcome(credentials("2"), None, {"uuid": "someone-else", "organizationUuid": None})
    assert rig.tick() is TickOutcome.BLOCKED
    assert rig.event("account-quarantined").reason == "identity-conflict"
    assert rig.reason == "no-viable-target" and rig.sw.switches == []


def test_an_empty_slot_uuid_is_backfilled_from_the_token_identity(rig):
    rig.sw.entries["1"] = entry(95.0)
    rig.sw.identities["2"] = {"email": "acct2@example.com", "organizationUuid": "", "uuid": ""}
    rig.sw.creds["2"] = credentials("2", expires_in=60)
    rig.sw.grants["2"] = RefreshOutcome(credentials("2"), None, {"uuid": "u-2", "organizationUuid": None})
    assert rig.tick() is TickOutcome.SWITCHED
    assert rig.sw.identities["2"]["uuid"] == "u-2"


def test_systemic_failures_report_the_most_actionable_cause(tmp_path):
    rig = Rig(tmp_path, slots=("1", "2", "3"))
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0), "3": entry(10.0)})
    for n, kind in (("2", "consume-busy"), ("3", "store-unmirrored")):
        rig.sw.creds[n] = credentials(n, expires_in=60)
        rig.sw.grants[n] = RefreshOutcome(None, kind)
    assert rig.tick() is TickOutcome.ERROR
    error = rig.event("error")
    assert "CLAUDE_SECURESTORAGE_CONFIG_DIR" in error.message and error.transient is True


def test_transient_refresh_failures_are_a_retryable_error(rig):
    rig.sw.entries["1"] = entry(95.0)
    rig.sw.creds["2"] = credentials("2", expires_in=60)
    rig.sw.grants["2"] = RefreshOutcome(None, "timeout")
    assert rig.tick() is TickOutcome.ERROR
    assert rig.event("error").message == "could not freshen any candidate (network?)"


def test_quarantine_is_released_when_the_credential_or_account_changes(rig):
    auto._write_state(rig.engine.state_path, {"quarantine": {
        "2": {"email": "acct2@example.com", "reason": "invalid_grant", "at": "x", "refreshTokenFingerprint": "sha256:old"}}})
    rig.sw.entries["1"] = entry(10.0)
    rig.tick()
    released = rig.event("account-unquarantined")
    assert (released.number, released.reason) == ("2", "credentials-replaced")
    assert rig.state["quarantine"] == {}
    auto._write_state(rig.engine.state_path, {"quarantine": {"2": {"email": "old@example.com", "refreshTokenFingerprint": None}}})
    rig.tick()
    assert rig.event("account-unquarantined").reason == "account-replaced"


def test_a_live_run_session_on_the_target_is_not_refreshed(rig):
    rig.sw.entries["1"] = entry(95.0)
    rig.sw.creds["2"] = credentials("2", expires_in=60)
    rig.sw.grants["2"] = RefreshOutcome(None, "invalid_grant")
    rig.sw.live_pids["2"] = [4242]
    outcome = rig.tick()
    if sys.platform == "darwin":
        assert outcome is TickOutcome.BLOCKED and rig.reason == "no-viable-target"
    else:
        assert outcome is TickOutcome.SWITCHED and "account-quarantined" not in rig.kinds


def test_a_switch_error_with_a_live_session_moves_to_the_next_target(tmp_path):
    rig = Rig(tmp_path, slots=("1", "2", "3"))
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0), "3": entry(30.0)})
    rig.sw.live_pids["2"] = [4242]
    failures = iter([SwitchError("profile is ahead")])

    def fail_once():
        error = next(failures, None)
        if error:
            raise error

    rig.sw.on_switch = fail_once
    if sys.platform == "darwin":  # a live target is skipped up front there, so the switch error cannot reach it
        assert rig.tick() is TickOutcome.ERROR and rig.sw.switches == []
    else:
        assert rig.tick() is TickOutcome.SWITCHED and rig.sw.switches == ["3"]
    rig.sw.active = "1"
    rig.sw.live_pids.clear()
    rig.sw.on_switch = lambda: (_ for _ in ()).throw(SwitchError("other"))
    assert rig.tick() is TickOutcome.ERROR


# ---------------------------------------------------------------- dry run, buffer, errors


def test_dry_run_describes_the_move_and_writes_nothing(tmp_path):
    rig = Rig(tmp_path)
    rig.engine = rig.make_engine(dry_run=True)
    auto._write_state(rig.engine.state_path, {"quarantine": {"2": {"email": "x@example.com"}}})
    before = rig.engine.state_path.read_text(encoding="utf-8")
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0)})
    rig.sw.slots.append("3")
    rig.sw.emails["3"] = "acct3@example.com"
    rig.sw.entries["3"] = entry(20.0)
    assert rig.tick() is TickOutcome.SWITCHED
    event = rig.event("switch").to_json()
    assert event["dryRun"] is True and event["to"]["number"] == 3  # 2 is quarantined and never released in dry-run
    assert rig.sw.switches == [] and rig.engine.state_path.read_text(encoding="utf-8") == before
    assert "account-unquarantined" not in rig.kinds


class RecordingWait:
    def __init__(self, action=None):
        self.action, self.waits = action, []

    def wait(self, timeout=None):
        self.waits.append(timeout)
        if self.action:
            self.action()
        return False

    def is_set(self):
        return False

    def set(self):
        pass


def test_the_random_buffer_applies_to_proactive_only(tmp_path):
    rig = Rig(tmp_path, switch_buffer_seconds=30)
    rig.engine._stop_ev = waits = RecordingWait()
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0)})
    assert rig.tick() is TickOutcome.SWITCHED
    assert len(waits.waits) == 1 and 0 <= waits.waits[0] <= 30
    rig.sw.active = "1"
    rig.sw.entries["1"] = entry(100.0)
    assert rig.tick() is TickOutcome.SWITCHED and len(waits.waits) == 1  # at-limit skips the wait


@pytest.mark.parametrize("change", ["user-switched", "disabled", "quarantined"])
def test_a_decision_changed_during_the_buffer_does_not_switch(tmp_path, change):
    rig = Rig(tmp_path, slots=("1", "2", "3"), switch_buffer_seconds=30)
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0), "3": entry(20.0)})

    def interfere():
        if change == "user-switched":
            rig.sw.active = "3"
        elif change == "disabled":
            rig.sw.disabled.add("2")
        else:
            auto._write_state(rig.engine.state_path, {"quarantine": {"2": {"email": "acct2@example.com"}}})

    rig.engine._stop_ev = RecordingWait(interfere)
    assert rig.tick() is TickOutcome.NO_ACTION
    assert rig.reason == "decision-changed" and rig.sw.switches == []


def test_a_switch_that_changed_nothing_reports_already_active(rig):
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0)})
    rig.sw.switch_to = lambda *a, **k: {"switched": False, "reason": "already-active"}
    assert rig.tick() is TickOutcome.NO_ACTION
    assert (rig.reason, rig.event("no-switch").detail) == ("already-active", "already-active")
    assert "lastSwitchAt" not in rig.state


def test_a_tick_never_raises(rig):
    rig.sw.usage_entries_by_account = lambda *a, **k: (_ for _ in ()).throw(RuntimeError("boom"))
    assert rig.tick() is TickOutcome.ERROR
    assert rig.event("error").to_json()["message"] == "boom" and rig.event("error").transient is True


def test_every_event_carries_schema_version_kind_and_timestamp(rig):
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0)})
    rig.tick()
    for event in rig.events:
        doc = event.to_json()
        assert doc["schemaVersion"] == 1 and doc["event"] == event.kind and doc["ts"].endswith("Z")
        json.dumps(doc)
        assert isinstance(event.human(), str) and event.human()


# ---------------------------------------------------------------- collection


def test_near_the_line_every_candidate_is_refetched_below_it_only_the_active_is(tmp_path):
    rig = Rig(tmp_path, slots=("1", "2", "3"))
    rig.sw.entries.update({"1": entry(40.0), "2": entry(10.0), "3": entry(10.0)})
    rig.tick()
    assert not any(fetch and {"2", "3"} <= fetch for fetch, _ in rig.sw.calls)
    rig.sw.calls.clear()
    rig.sw.entries["1"] = entry(80.0)  # within 15 points of the 90% line
    rig.tick()
    assert any(fetch and {"1", "2", "3"} <= fetch for fetch, _ in rig.sw.calls)


def test_a_stale_or_never_fetched_active_is_nominated(rig):
    rig.sw.entries["1"] = UsageEntry()
    rig.tick()
    assert ({"1"} | {"2"}, True) in rig.sw.calls or any(f and "1" in f for f, _ in rig.sw.calls)


def test_exhausted_candidates_with_a_wide_plan_are_not_hammered(tmp_path):
    rig = Rig(tmp_path, slots=("1", "2", "3"))
    rig.sw.entries.update({"1": entry(80.0), "2": entry(100.0, next_poll_at=NOW + 1500), "3": entry(10.0)})
    rig.tick()
    escalated = [f for f, scheduled in rig.sw.calls if f and not scheduled]
    assert escalated and all("2" not in f for f in escalated) and {"1", "3"} <= escalated[0]


def test_consume_first_moves_to_the_soonest_weekly_reset_with_fresh_usage(tmp_path):
    rig = Rig(tmp_path, strategy="consume-first")
    rig.sw.entries.update({"1": entry(40.0, seven_reset=NOW + 5 * 86400), "2": entry(30.0, seven_reset=NOW + 86400)})
    assert rig.tick() is TickOutcome.SWITCHED
    assert rig.event("switch").trigger == "consume-first"
    rig.sw.active = "1"
    rig.sw.entries["2"] = entry(30.0, age=250.0, seven_reset=NOW + 86400)  # not fresh even after the refetch
    assert rig.tick() is TickOutcome.NO_ACTION and rig.reason == "stale-usage"


def test_consume_first_reasons_when_there_is_nothing_to_do(tmp_path):
    rig = Rig(tmp_path, strategy="consume-first")
    rig.sw.entries.update({"1": entry(40.0, seven_reset=NOW + 86400), "2": entry(30.0, seven_reset=NOW + 5 * 86400)})
    rig.tick()
    assert rig.reason == "already-consuming-soonest"
    rig.sw.entries["1"].last_good["seven_day"]["resets_at"] = None
    rig.tick()
    assert rig.reason == "reset-unknown"
    rig.sw.disabled.add("2")
    rig.tick()
    assert rig.reason == "below-threshold"


# ---------------------------------------------------------------- loop


def test_stop_before_start_exits_at_once(rig):
    rig.engine.stop()
    assert rig.engine.run_loop() == 0 and rig.events == []


def test_loop_ticks_sleeps_and_stops(rig):
    waits = []

    class Waiter:
        def wait(self, timeout=None):
            waits.append(timeout)
            if len(waits) == 3:
                rig.engine.stop()

        def clear(self):
            pass

        def set(self):
            pass

    rig.engine._wake_ev = Waiter()
    rig.sw.entries["1"] = entry(10.0)
    assert rig.engine.run_loop() == 0
    assert len(waits) == 3 and all(54 <= w <= 66 for w in waits)
    assert "sleep" not in [e.kind for e in rig.events]


def test_delay_shapes(rig):
    engine = rig.engine
    engine._active_plan = NOW + 200
    assert 54 <= engine._delay(TickOutcome.NO_ACTION) <= 66  # a later plan never lengthens the wait
    engine._active_plan = NOW + 20
    assert 54 <= engine._delay(TickOutcome.NO_ACTION) <= 60  # an early plan shortens it, but not below 60
    engine._until = NOW + 5000
    assert engine._delay(TickOutcome.BLOCKED) == 600
    engine._until = NOW + 10
    assert engine._delay(TickOutcome.BLOCKED) == 60


def test_sleep_event_only_when_the_delay_is_long(rig):
    rig.sw.entries.update({"1": entry(100.0), "2": entry(100.0)})
    rig.sw.entries["1"].last_good["five_hour"]["resets_at"] = None
    seen = []
    rig.engine.on_event = seen.append

    class Waiter:
        def wait(self, timeout=None):
            rig.engine.stop()

        def clear(self):
            pass

        def set(self):
            pass

    rig.engine._wake_ev = Waiter()
    rig.engine.run_loop()
    sleep = next(e for e in seen if e.kind == "sleep").to_json()
    assert sleep["seconds"] == 300.0 and sleep["until"].endswith("Z")


def test_apply_threshold_takes_effect_on_the_next_tick(rig):
    rig.sw.entries.update({"1": entry(80.0), "2": entry(10.0)})
    assert rig.tick() is TickOutcome.NO_ACTION
    rig.engine.apply_threshold(70.0)
    assert rig.sw.inputs[0] == 70.0
    assert rig.tick() is TickOutcome.SWITCHED


# ---------------------------------------------------------------- command line


def run(rig_or_sw, *argv):
    out, err = io.StringIO(), io.StringIO()
    code = auto.run_auto(list(argv), switcher=rig_or_sw, out=out, err=err)
    return code, out.getvalue(), err.getvalue()


def test_once_json_prints_poll_first_and_exits_with_the_outcome(rig):
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0)})
    code, out, _ = run(rig.sw, "auto", "--once", "--json", "--strategy", "best", "--threshold", "80")
    lines = [json.loads(line) for line in out.splitlines()]
    assert code == 0 and [d["event"] for d in lines] == ["poll", "switch"]
    assert lines[0]["threshold"] == 80.0 and lines[1]["dryRun"] is False
    assert all("\n" not in line and ": " not in line for line in out.splitlines())  # compact


def test_exit_codes_for_once(rig):
    rig.sw.entries["1"] = entry(10.0)
    assert run(rig.sw, "--once", "--json")[0] == 2
    rig.sw.entries.update({"1": entry(100.0), "2": entry(100.0)})
    assert run(rig.sw, "--once", "--json")[0] == 3
    rig.sw.entries.update({"1": UsageEntry(), "2": entry(10.0)})
    rig.sw.usage_entries_by_account = lambda *a, **k: (_ for _ in ()).throw(RuntimeError("x"))
    assert run(rig.sw, "--once", "--json")[0] == 1


def test_dry_run_flag_exits_zero_and_writes_no_state(rig):
    rig.sw.entries.update({"1": entry(95.0), "2": entry(10.0)})
    code, out, _ = run(rig.sw, "--once", "--json", "--dry-run")
    assert code == 0 and json.loads(out.splitlines()[-1])["dryRun"] is True
    assert rig.sw.switches == [] and not rig.engine.state_path.exists()


def test_cli_overrides_settings_and_clamps(rig):
    rig.sw.entries["1"] = entry(10.0)
    code, out, _ = run(rig.sw, "--once", "--json", "--threshold", "5", "--model", "all", "--include-api-key-accounts")
    assert json.loads(out.splitlines()[0])["threshold"] == 50.0 and rig.sw.inputs == (50.0, ("all",))


def test_startup_failure_prints_the_error_envelope(tmp_path):
    class Broken(FakeSwitcher):
        @property
        def backup_dir(self):
            raise ConfigError("no store")

        @backup_dir.setter
        def backup_dir(self, value):
            pass

    code, out, err = run(Broken(tmp_path), "--json")
    assert code == 1 and json.loads(out) == {"schemaVersion": 1, "error": {"type": "ConfigError", "message": "no store"}}
    code, out, err = run(Broken(tmp_path))
    assert code == 1 and out == "" and "no store" in err


def test_human_mode_prints_timestamped_lines(rig):
    rig.sw.entries["1"] = entry(40.0)
    code, out, _ = run(rig.sw, "--once")
    assert code == 2 and "no switch: below-threshold (40% < 90%)" in out and out.splitlines()[0][2] == ":"


# ---------------------------------------------------------------- the real switcher harness


def test_harness_seeds_slots_and_a_live_login(temp_home):
    pytest.importorskip("claude_swap.switcher")
    h = EngineHarness(temp_home)
    h.seed(1, "a@example.com")
    h.seed(2, "b@example.com")
    h.make_live("a@example.com", 1)
    assert h.active_number() == 1
    assert json.loads(h.switcher._store._read_account_credentials("2", "b@example.com"))["claudeAiOauth"]["refreshToken"] == "rt-2"
    assert h.switcher.switchable_account_numbers() == ["1", "2"]
    assert h.switcher.account_identity("2")["uuid"] == "uuid-2"
