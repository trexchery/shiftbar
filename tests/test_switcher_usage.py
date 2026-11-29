"""Usage collection, list/status JSON, the consume gate, active refresh and follow_logins. Synthetic, no network."""

from __future__ import annotations

import json
import time
from unittest.mock import patch

import pytest

from claude_swap import oauth, session
from claude_swap.exceptions import ClaudeCodeLockTimeout
from claude_swap.oauth import RefreshOutcome, UsageOutcome
from tests._switcher_rig import FAR, Rig, account_config, creds

USAGE = {"five_hour": {"pct": 12.0, "resets_at": "2099-01-01T00:00:00Z"}, "seven_day": {"pct": 30.0}}
ACTIVE_FETCH = "claude_swap.oauth.try_fetch_usage_for_account"


@pytest.fixture
def rig(temp_home):
    r = Rig(temp_home)
    r.seed(1, "a@example.com")
    r.seed(2, "b@example.com")
    return r


def fetcher(calls, outcome=None, **by_slot):
    def fake(num, email, credentials, is_active, **kwargs):
        calls.append((str(num), is_active))
        return by_slot.get(str(num), outcome or UsageOutcome(USAGE))

    return fake


class TestListAndStatus:
    def test_list_json_rows(self, rig):
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        rig.sw.set_alias("2", "second")
        rig.sw.set_account_disabled("2", True)
        calls = []
        with patch(ACTIVE_FETCH, side_effect=fetcher(calls)):
            payload = rig.sw.list_accounts(json_output=True)
        assert payload["schemaVersion"] == 1 and payload["activeAccountNumber"] == 1
        first, second = payload["accounts"]
        assert first["active"] and first["usageStatus"] == "ok" and first["usage"]["fiveHour"]["pct"] == 12.0
        assert first["usage"]["fiveHour"]["resetsAt"] == "2099-01-01T00:00:00Z" and "usageFetchedAt" in first
        assert second["alias"] == "second" and second["disabled"] is True and "disabled" not in first
        assert sorted(calls) == [("1", True), ("2", False)]

    def test_empty_roster_json_and_no_prompt(self, temp_home):
        r = Rig(temp_home)
        assert r.sw.list_accounts(json_output=True) == {"schemaVersion": 1, "activeAccountNumber": None, "accounts": []}

    def test_sentinels_never_fetch(self, rig):
        rig.seed(3, "k@example.com", kind="api_key")
        rig.sw._store._write_account_credentials("3", "k@example.com", "sk-ant-api03-KEY")
        rig.sw._store._delete_account_credentials("2", "b@example.com")
        calls = []
        with patch(ACTIVE_FETCH, side_effect=fetcher(calls)):
            rows = {r["number"]: r for r in rig.sw.list_accounts(json_output=True)["accounts"]}
        assert rows[3]["usageStatus"] == "api_key" and rows[2]["usageStatus"] == "no_credentials"
        assert [c[0] for c in calls] == ["1"]

    def test_failed_fetch_is_unavailable_with_its_error(self, rig):
        with patch(ACTIVE_FETCH, side_effect=fetcher([], UsageOutcome(None, error="http-429", retry_after_s=120))):
            row = rig.sw.list_accounts(json_output=True)["accounts"][0]
        assert row["usageStatus"] == "unavailable" and row["usageError"] == "http-429" and "usageRetryAt" in row

    def test_duplicate_credentials_warn(self, rig):
        rig.sw._store._write_account_credentials("2", "b@example.com", rig.backup(1, "a@example.com"))
        with patch(ACTIVE_FETCH, side_effect=fetcher([])):
            payload = rig.sw.list_accounts(json_output=True)
        assert len(payload["duplicateAccountWarnings"]) == 1

    def test_human_list_prints_accounts_and_usage(self, rig, capsys):
        with patch(ACTIVE_FETCH, side_effect=fetcher([])):
            rig.sw.list_accounts(show_token_status=True)
        out = capsys.readouterr().out
        assert "Accounts:" in out and "1: a@example.com [personal]" in out and "5h" in out and "stored backup" in out

    def test_status_shapes(self, rig):
        assert rig.sw.status(json_output=True) == {"schemaVersion": 1, "active": None}
        rig.make_live("zed@example.com")
        assert rig.sw.status(json_output=True)["active"] == {"email": "zed@example.com", "managed": False}
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        with patch(ACTIVE_FETCH, side_effect=fetcher([])):
            payload = rig.sw.status(json_output=True)
        assert payload["totalManagedAccounts"] == 2 and payload["active"]["number"] == 1 and payload["active"]["managed"]
        assert payload["active"]["usageStatus"] == "ok" and "active" not in payload["active"]

    def test_snapshot_and_stamps(self, rig):
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        with patch(ACTIVE_FETCH, side_effect=fetcher([])):
            snap = rig.sw.accounts_snapshot()
        assert snap.active_number == "1" and [a.number for a in snap.accounts] == ["1", "2"]
        assert snap.accounts[0].is_active and snap.accounts[1].switchable and snap.accounts[0].kind == "oauth"
        assert set(rig.sw.usage_fetch_stamps()) == {"1", "2"} and rig.sw.usage_fetch_stamps()["1"] is not None


class TestSessionProfiles:
    def profile(self, rig, text):
        p = rig.sw._session_dir("2", "b@example.com")
        p.mkdir(parents=True)
        (p / ".credentials.json").write_text(text, encoding="utf-8")
        (p / ".claude.json").write_text(account_config("b@example.com"), encoding="utf-8")
        return p

    def test_live_session_is_read_only_and_a_401_is_remembered(self, rig):
        self.profile(rig, creds("2-live"))
        calls = []
        seen = []

        def fake(num, email, credentials, is_active, **kw):
            calls.append((str(num), is_active))
            seen.append(credentials)
            return UsageOutcome(None, error="http-401") if str(num) == "2" else UsageOutcome(USAGE)

        with patch.object(rig.sw, "_live_session_pids", side_effect=lambda n, e: [4242] if n == "2" else []), \
                patch(ACTIVE_FETCH, side_effect=fake):
            rows = {r["number"]: r for r in rig.sw.list_accounts(json_output=True)["accounts"]}
            assert rows[2]["usageStatus"] == "token_expired"
            assert ("2", True) in calls and "rt-2-live" in "".join(seen)  # the profile's own login, never refreshed
            rig.sw._usage_store.clock = lambda: time.time() + 400
            calls.clear()
            rig.sw.list_accounts(json_output=True)
        assert ("2", True) not in calls  # not asked again until the credential changes

    def test_idle_profile_with_a_newer_login_is_adopted_into_the_backup(self, rig):
        self.profile(rig, creds("2-new", expires=FAR + 9000))
        with patch(ACTIVE_FETCH, side_effect=fetcher([])):
            rig.sw.list_accounts(json_output=True)
        assert "rt-2-new" in rig.backup(2, "b@example.com")

    def test_drifted_profile_is_ignored(self, rig):
        p = self.profile(rig, creds("2-live"))
        (p / ".claude.json").write_text(account_config("other@example.com"), encoding="utf-8")
        seen = []

        def fake(num, email, credentials, is_active, **kw):
            seen.append((str(num), credentials))
            return UsageOutcome(USAGE)

        with patch.object(rig.sw, "_live_session_pids", return_value=[1]), patch(ACTIVE_FETCH, side_effect=fake):
            rig.sw.list_accounts(json_output=True)
        assert [c for n, c in seen if n == "2"] == [rig.backup(2, "b@example.com")]


class TestDeadTokens:
    def test_permanent_rejection_strikes_and_quarantines_until_the_slot_is_rewritten(self, rig):
        outcome = UsageOutcome(None, error="invalid_grant", struck_fp=oauth.credential_fingerprint(rig.backup(2, "b@example.com")))
        with patch(ACTIVE_FETCH, side_effect=fetcher([], **{"2": outcome})):
            rows = {r["number"]: r for r in rig.sw.list_accounts(json_output=True)["accounts"]}
        assert rows[2]["usageStatus"] == "relogin_required"
        assert rig.sw._slot_token_dead("2") and not rig.sw._slot_token_dead("1")
        calls = []
        rig.sw._usage_store.clock = lambda: time.time() + 4000
        with patch(ACTIVE_FETCH, side_effect=fetcher(calls)):
            rig.sw.list_accounts(json_output=True)
        assert "2" not in [c[0] for c in calls]  # quarantined: no fetching
        rig.sw._store._write_account_credentials("2", "b@example.com", creds("2-relogin"))  # a re-login lands
        with patch(ACTIVE_FETCH, side_effect=fetcher(calls)):
            rows = {r["number"]: r for r in rig.sw.list_accounts(json_output=True)["accounts"]}
        assert rows[2]["usageStatus"] == "ok" and not rig.sw._slot_token_dead("2")


class TestActiveRefresh:
    NOW = int(time.time() * 1000)

    def expired_live(self, rig):
        text = creds("1", expires=self.NOW - 60_000)
        rig.sw._store._write_account_credentials("1", "a@example.com", text)
        rig.make_live("a@example.com", text=text)
        return text

    def fresh(self):
        return creds("1-fresh", expires=self.NOW + 3_600_000)

    def run(self, rig, post, env_clear=True):
        seen = []

        def fake(num, email, credentials, is_active, **kw):
            if str(num) == "1":  # accounts are fetched concurrently: the other slot's reads must not interleave
                seen.append(credentials)
            return UsageOutcome(USAGE)

        with patch("claude_swap.oauth.try_refresh_oauth_credentials", side_effect=post) as refresh, \
                patch(ACTIVE_FETCH, side_effect=fake):
            payload = rig.sw.list_accounts(json_output=True)
        return payload["accounts"][0], refresh, seen

    def test_expired_active_token_is_refreshed_and_reaches_both_stores(self, rig):
        self.expired_live(rig)
        row, refresh, seen = self.run(rig, lambda text, timeout_s=10: RefreshOutcome(self.fresh(), None))
        assert row["usageStatus"] == "ok" and refresh.call_count == 1
        assert "rt-1-fresh" in rig.live_text() and "rt-1-fresh" in rig.backup(1, "a@example.com")
        assert "rt-1-fresh" in seen[-1]

    def test_a_degraded_read_never_spends_the_grant(self, rig):
        self.expired_live(rig)
        from claude_swap.credentials import ActiveCredentials

        degraded = ActiveCredentials(rig.live_text(), False, True)
        with patch.object(rig.sw._store, "_read_active_credentials", return_value=degraded):
            row, refresh, _ = self.run(rig, lambda *a, **k: RefreshOutcome(self.fresh(), None))
        assert refresh.call_count == 0 and row["usageStatus"] == "token_expired"

    def test_unmirrored_store_consumes_nothing(self, rig, monkeypatch):
        self.expired_live(rig)
        monkeypatch.setenv("CLAUDE_SECURESTORAGE_CONFIG_DIR", "")
        row, refresh, _ = self.run(rig, lambda *a, **k: RefreshOutcome(self.fresh(), None))
        assert refresh.call_count == 0 and row["usageError"] == "store-unmirrored"

    def test_unattributable_live_bytes_are_not_posted(self, rig):
        self.expired_live(rig)
        other = creds("someone-else", expires=self.NOW - 60_000)
        rig.live_file.write_text(other, encoding="utf-8")
        # the collector read `other`; by the time of the refresh the live file moved again: another actor is at work
        real = rig.sw._refresh_active
        with patch.object(rig.sw, "_refresh_active", side_effect=lambda n, e, o, seen: real(n, e, o, creds("older", expires=1))):
            row, refresh, _ = self.run(rig, lambda *a, **k: RefreshOutcome(self.fresh(), None))
        assert refresh.call_count == 0 and row["usageStatus"] == "token_expired"

    def test_a_live_claude_that_already_rotated_is_adopted_without_a_post(self, rig):
        self.expired_live(rig)
        live_now = self.fresh()
        real = rig.sw._refresh_active

        def late(num, email, org, seen):
            rig.live_file.write_text(live_now, encoding="utf-8")
            return real(num, email, org, seen)

        with patch.object(rig.sw, "_refresh_active", side_effect=late):
            row, refresh, seen = self.run(rig, lambda *a, **k: RefreshOutcome(None, "transient"))
        assert refresh.call_count == 0 and "rt-1-fresh" in seen[-1] and row["usageStatus"] == "ok"

    def test_invalid_grant_strikes_the_posted_generation(self, rig):
        text = self.expired_live(rig)
        row, refresh, _ = self.run(rig, lambda *a, **k: RefreshOutcome(None, "invalid_grant"))
        assert row["usageStatus"] == "relogin_required"
        entry = rig.sw._usage_store.entries({"1": ("a@example.com", "")})["1"]
        assert entry.struck_fingerprint == oauth.credential_fingerprint(text)


class TestConsumeGate:
    def test_success_persists_and_marks_the_lineage_ours(self, rig):
        old = rig.backup(1, "a@example.com")
        with patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=RefreshOutcome(creds("1-new"), None)):
            out = rig.sw.consume_backup_grant("1", "a@example.com", old)
        assert out.error is None and "rt-1-new" in rig.backup(1, "a@example.com")
        assert out.consumed_fp == oauth.credential_fingerprint(old)

    def test_the_world_already_moved_posts_nothing(self, rig):
        stale_snapshot = creds("1-old")
        with patch("claude_swap.oauth.try_refresh_oauth_credentials") as post:
            out = rig.sw.consume_backup_grant("1", "a@example.com", stale_snapshot)
        assert post.call_count == 0 and out.credentials == rig.backup(1, "a@example.com")

    def test_failures_come_back_as_outcomes(self, rig):
        old = rig.backup(1, "a@example.com")
        with patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=RefreshOutcome(None, "invalid_grant")):
            assert rig.sw.consume_backup_grant("1", "a@example.com", old).error == "invalid_grant"
        assert rig.sw.consume_backup_grant("9", "z@example.com", old).error == "transient"  # slot gone: nothing spent
        gate = rig.sw._consume_lock("1")
        gate.acquire()
        try:
            gate.timeout = 0
            from claude_swap.locking import FileLock

            holder = FileLock(rig.sw.credentials_dir / ".consume-1.lock", timeout=0.2)
            with patch.object(rig.sw, "_consume_lock", return_value=holder):
                assert rig.sw.consume_backup_grant("1", "a@example.com", old).error == "consume-busy"
        finally:
            gate.release()

    def test_cas_conflict_stashes_ours_and_adopts_the_newer_lineage(self, rig):
        old = rig.backup(1, "a@example.com")

        def post(text, **kw):
            rig.sw._store._write_account_credentials("1", "a@example.com", creds("1-other-lineage"))
            return RefreshOutcome(creds("1-ours"), None)

        with patch("claude_swap.oauth.try_refresh_oauth_credentials", side_effect=post):
            out = rig.sw.consume_backup_grant("1", "a@example.com", old)
        assert "rt-1-other-lineage" in out.credentials and out.error is None and out.stashed
        assert rig.stash_reasons() == ["consume-gate-cas-conflict"]

    def test_slot_removed_mid_post_stashes_instead_of_resurrecting(self, rig):
        old = rig.backup(1, "a@example.com")

        def post(text, **kw):
            rig.sw._store._delete_account_credentials("1", "a@example.com")
            return RefreshOutcome(creds("1-ours"), None)

        with patch("claude_swap.oauth.try_refresh_oauth_credentials", side_effect=post):
            out = rig.sw.consume_backup_grant("1", "a@example.com", old)
        assert rig.backup(1, "a@example.com") == "" and rig.stash_reasons() == ["consume-gate-slot-removed"]
        assert out.credentials and out.stashed

    def test_persist_failure_stashes_and_is_demoted_to_transient(self, rig):
        old = rig.backup(1, "a@example.com")
        with patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=RefreshOutcome(creds("1-new"), None)), \
                patch.object(rig.sw, "_write_account_credentials", side_effect=OSError("disk")):
            out = rig.sw.consume_backup_grant("1", "a@example.com", old)
        assert out.error == "transient" and out.stashed and "rt-1-new" in out.credentials
        assert rig.stash_reasons() == ["consume-gate-persist-failed"]

    def test_a_stashed_successor_is_adopted_on_the_next_pass(self, rig):
        old = rig.backup(1, "a@example.com")
        with patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=RefreshOutcome(creds("1-new"), None)), \
                patch.object(rig.sw, "_write_account_credentials", side_effect=OSError("disk")):
            rig.sw.consume_backup_grant("1", "a@example.com", old)
        with patch("claude_swap.oauth.try_refresh_oauth_credentials") as post:
            out = rig.sw.consume_backup_grant("1", "a@example.com", old)
        assert out.error is None and "rt-1-new" in out.credentials and "rt-1-new" in rig.backup(1, "a@example.com")
        assert post.call_count == 0  # the spent grant is never posted again; the stashed successor is the result
        assert rig.stash_reasons() == []

    def test_unreadable_stash_defers(self, rig):
        old = rig.backup(1, "a@example.com")
        rig.sw.credentials_dir.mkdir(exist_ok=True)
        (rig.sw.credentials_dir / ".unclaimed-manifest.json").write_text("{broken", encoding="utf-8")
        (rig.sw.credentials_dir / ".unclaimed-x.enc").write_text("junk", encoding="utf-8")
        with patch("claude_swap.oauth.try_refresh_oauth_credentials") as post:
            assert rig.sw.consume_backup_grant("1", "a@example.com", old).error == "stash-unreadable"
        assert post.call_count == 0

    def test_backfill_fills_only_an_empty_uuid_of_the_expected_identity(self, rig):
        rig.seed(3, "c@example.com", uuid="")
        assert not rig.sw.backfill_account_uuid("3", "u-3", "other@example.com")
        assert rig.sw.backfill_account_uuid("3", "u-3", "c@example.com", "")
        assert not rig.sw.backfill_account_uuid("3", "u-changed")
        assert rig.roster()["accounts"]["3"]["uuid"] == "u-3"


class TestFollowLogins:
    HOUR = 3_600_000

    def rigged(self, rig, expires):
        rig.sw._store._write_account_credentials("1", "a@example.com", creds("b", expires=expires - 1000))
        rig.make_live("a@example.com", text=json.dumps({"claudeAiOauth": {"accessToken": "at-d", "refreshToken": "rt-d", "expiresAt": expires}}))
        rig.set_active(1)
        profile = rig.sw._session_dir("1", "a@example.com")
        profile.mkdir(parents=True)
        (profile / ".claude.json").write_text(account_config("a@example.com"), encoding="utf-8")
        mine = profile / ".credentials.json"
        mine.write_text(json.dumps({"claudeAiOauth": {"accessToken": "at-p", "refreshToken": "rt-p", "expiresAt": expires + 60_000}}), encoding="utf-8")
        return profile, mine

    def rt(self, path):
        return json.loads(path.read_text())["claudeAiOauth"]["refreshToken"]

    def test_alone_without_a_live_window_and_on_macos(self, rig):
        self.rigged(rig, int(time.time() * 1000) + 5 * self.HOUR)
        assert rig.sw.follow_logins() == {"status": "alone"}
        from claude_swap.models import Platform

        rig.sw.platform = Platform.MACOS
        assert not rig.sw.follows_logins() and rig.sw.follow_logins() == {"status": "alone"}

    def test_the_newest_login_wins_in_both_copies_and_the_backup(self, rig):
        profile, mine = self.rigged(rig, int(time.time() * 1000) + 5 * self.HOUR)
        with patch.object(rig.sw, "_live_session_pids", return_value=[4242]):
            assert rig.sw.follow_logins() == {"status": "synced"}
        assert self.rt(rig.live_file) == "rt-p" and "rt-p" in rig.backup(1, "a@example.com")

    def test_expiring_login_is_refreshed_once_for_both_windows(self, rig):
        now = int(time.time() * 1000)
        profile, mine = self.rigged(rig, now + 10 * 60_000)
        fresh = json.dumps({"claudeAiOauth": {"accessToken": "at-f", "refreshToken": "rt-f", "expiresAt": now + 8 * self.HOUR}})
        with patch.object(rig.sw, "_live_session_pids", return_value=[4242]), \
                patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=RefreshOutcome(fresh, None)) as post:
            assert rig.sw.follow_logins() == {"status": "refreshed"}
        assert post.call_count == 1 and self.rt(rig.live_file) == "rt-f" and self.rt(mine) == "rt-f"
        assert "rt-f" in rig.backup(1, "a@example.com") and not session.is_session_stale(profile)

    def test_a_timed_out_write_is_healed_by_the_next_tick_without_a_second_grant(self, rig):
        now = int(time.time() * 1000)
        profile, mine = self.rigged(rig, now + 10 * 60_000)
        fresh = json.dumps({"claudeAiOauth": {"accessToken": "at-f", "refreshToken": "rt-f", "expiresAt": now + 8 * self.HOUR}})
        real = rig.sw._follow_sync
        calls = []

        def second_times_out(*a, **k):
            calls.append(1)
            if len(calls) == 2:
                raise ClaudeCodeLockTimeout("held")
            return real(*a, **k)

        with patch.object(rig.sw, "_live_session_pids", return_value=[4242]), \
                patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=RefreshOutcome(fresh, None)) as post:
            with patch.object(rig.sw, "_follow_sync", side_effect=second_times_out):
                assert rig.sw.follow_logins() == {"status": "busy"}
            assert session.is_session_stale(profile) and self.rt(mine) == "rt-p"
            assert rig.sw.follow_logins()["status"] == "synced"
        assert post.call_count == 1 and self.rt(mine) == "rt-f" and self.rt(rig.live_file) == "rt-f"
        assert not session.is_session_stale(profile)

    def test_a_switch_during_the_grant_leaves_the_new_default_login_alone(self, rig):
        now = int(time.time() * 1000)
        profile, mine = self.rigged(rig, now + 10 * 60_000)
        fresh = json.dumps({"claudeAiOauth": {"accessToken": "at-f", "refreshToken": "rt-f", "expiresAt": now + 8 * self.HOUR}})

        def switch_lands(num, email, newest):
            rig.sw.switch_to("2", json_output=True)
            return RefreshOutcome(fresh, None)

        with patch.object(rig.sw, "_live_session_pids", side_effect=lambda n, e: [4242] if n == "1" else []), \
                patch.object(rig.sw, "consume_backup_grant", side_effect=switch_lands):
            assert rig.sw.follow_logins() == {"status": "alone"}
        assert rig.roster()["activeAccountNumber"] == 2 and self.rt(rig.live_file) != "rt-f"

    def test_a_failed_refresh_is_reported(self, rig):
        self.rigged(rig, int(time.time() * 1000) + 10 * 60_000)
        with patch.object(rig.sw, "_live_session_pids", return_value=[4242]), \
                patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=RefreshOutcome(None, "invalid_grant")):
            assert rig.sw.follow_logins() == {"status": "refresh-failed", "error": "invalid_grant"}
