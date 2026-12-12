"""The switch family: targeted, rotation, strategies, classification of the departing login, rollback. Synthetic data."""

from __future__ import annotations

import json
import time
from unittest.mock import patch

import pytest

from claude_swap import oauth
from claude_swap.exceptions import ClaudeCodeLockTimeout, ConfigError, CredentialReadError, SwitchError
from claude_swap.usage_store import UsageEntry
from tests._switcher_rig import Rig, account_config, creds


@pytest.fixture
def rig(temp_home):
    r = Rig(temp_home)
    r.seed(1, "a@example.com")
    r.seed(2, "b@example.com")
    r.seed(3, "c@example.com")
    return r


def entries(**by_slot):
    """Decision-grade usage per slot: pct of the 5h window (None = unknown)."""
    out = {}
    for slot, pct in by_slot.items():
        n = slot.lstrip("s")
        out[n] = UsageEntry() if pct is None else UsageEntry(
            last_good={"five_hour": {"pct": pct}}, fetched_at=time.time(), age_s=1.0)
    return out


class TestTargeted:
    def test_normal_switch_backs_up_the_outgoing_login_and_writes_everything(self, rig):
        live = rig.make_live("a@example.com", text=creds("a-rot", mcpOAuth={"srv": {"t": "live-mcp"}}),
                             userID="machine", projects={"p": 1})
        rig.set_active(1)
        before = rig.sw.sequence_file.stat().st_mtime_ns
        payload = rig.sw.switch_to("2", json_output=True)
        assert payload["switched"] and payload["reason"] == "switched" and payload["from"]["number"] == 1
        assert payload["to"] == {"number": 2, "email": "b@example.com"} and payload["warnings"] == []
        assert rig.roster()["activeAccountNumber"] == 2 and rig.sw.sequence_file.stat().st_mtime_ns != before
        written = json.loads(rig.live_text())
        assert written["claudeAiOauth"]["refreshToken"] == "rt-2"
        assert written.get("mcpOAuth") == {"srv": {"t": "live-mcp"}}  # machine-shared keys come from the live login
        config = json.loads(rig.claude_json.read_text())
        assert config["oauthAccount"]["emailAddress"] == "b@example.com" and config["userID"] == "machine"
        assert config["projects"] == {"p": 1}
        assert rig.backup(1, "a@example.com") == live  # the departing login was saved (same family, rotated token)

    def test_a_switch_pre_approves_every_move_between_roster_logins(self, temp_home):
        # Claude Code 2.1.34x stops every running session (background agents too) with "This session belongs to another
        # account" when the login changes to a pair missing from approvedAccountMoves.
        rig = Rig(temp_home)
        for n, email in enumerate(["a@example.com", "b@example.com", "c@example.com"], 1):
            rig.seed(n, email, org="org-1")
        rig.seed(4, "personal@example.com")  # no organization: its key shape is unknown, so it is left out
        rig.make_live("a@example.com", org="org-1", text=creds("1"), approvedAccountMoves={"login:x:o>login:y:o": False})
        rig.set_active(1)
        assert rig.sw.switch_to("2", json_output=True)["switched"]
        moves = json.loads(rig.claude_json.read_text())["approvedAccountMoves"]
        logins = [f"login:uuid-{e}@example.com:org-1" for e in "abc"]
        assert {k for k, v in moves.items() if v} == {f"{x}>{y}" for x in logins for y in logins if x != y}
        assert moves["login:x:o>login:y:o"] is False  # only adds: an answer the user gave is kept

    def test_the_switch_is_logged_for_the_menu(self, rig, tmp_path):
        rig.make_live("a@example.com", text=creds("1"))
        rig.sw.switch_to("2", json_output=True)
        for handler in rig.sw._logger.handlers:
            handler.flush()
        log = (rig.sw.backup_dir / "claude-swap.log").read_text(encoding="utf-8")
        assert "Switched from account 1 (a@example.com) to 2 (b@example.com)" in log

    def test_self_switch_is_a_noop_unless_forced(self, rig):
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        payload = rig.sw.switch_to("1", json_output=True)
        assert payload["reason"] == "already-active" and payload["from"] == payload["to"] and not payload["switched"]
        rig.live_file.write_text(creds("newer-live"), encoding="utf-8")
        payload = rig.sw.switch_to("1", json_output=True)  # diverged but the owner cannot be resolved: still a no-op
        assert payload["reason"] == "already-active" and "newer-live" in rig.live_text()

    def test_force_rewrites_the_live_login_and_stashes_the_displaced_one(self, rig):
        rig.make_live("a@example.com", text=creds("live-newer"))
        payload = rig.sw.switch_to("1", json_output=True, force=True)
        assert payload["reason"] == "activated" and payload["message"].startswith("Activated Account-1")
        assert json.loads(rig.live_text())["claudeAiOauth"]["refreshToken"] == "rt-1"
        assert rig.stash_reasons() == ["displaced-live-login"]

    def test_failed_stash_aborts_unless_forced(self, rig):
        rig.make_live("zed@example.com", text=creds("other"))  # unmanaged identity -> direct activation
        with patch.object(rig.sw, "_stash", side_effect=OSError("disk")):
            with pytest.raises(SwitchError, match="preserve"):
                rig.sw.switch_to("2", json_output=True)
            assert "rt-other" in rig.live_text()
            payload = rig.sw.switch_to("2", json_output=True, force=True)
        assert payload["warnings"] and json.loads(rig.live_text())["claudeAiOauth"]["refreshToken"] == "rt-2"

    def test_fresh_machine_and_unmanaged_login_activate_directly(self, rig):
        payload = rig.sw.switch_to("3", json_output=True)
        assert payload["from"] is None and payload["to"]["number"] == 3 and payload["switched"]
        assert rig.live_email() == "c@example.com"
        rig.make_live("stranger@example.com", text=creds("stranger"))
        payload = rig.sw.switch_to("1", json_output=True)
        assert payload["from"] == {"number": None, "email": "stranger@example.com"}
        assert rig.stash_reasons() == ["displaced-live-login"]

    def test_target_without_backup_or_with_unreadable_one(self, rig):
        rig.make_live("a@example.com", text=creds("1"))
        rig.sw._store._delete_account_credentials("2", "b@example.com")
        with pytest.raises(SwitchError, match="no stored credentials"):
            rig.sw.switch_to("2", json_output=True)
        rig.sw._store._write_account_credentials("2", "b@example.com", creds("2"))
        with patch.object(rig.sw, "_read_account_credentials_ex", return_value=("", True)), \
                pytest.raises(SwitchError, match="do not re-add"):
            rig.sw.switch_to("2", json_output=True)

    def test_empty_live_read_never_overwrites_the_backup(self, rig):
        rig.make_live("a@example.com", text=creds("1"))
        rig.live_file.write_text("   ", encoding="utf-8")
        with pytest.raises(CredentialReadError, match="empty"):
            rig.sw.switch_to("2", json_output=True)
        assert "rt-1" in rig.backup(1, "a@example.com") and rig.roster()["activeAccountNumber"] is None

    def test_a_held_claude_lock_means_nothing_changed(self, rig):
        rig.make_live("a@example.com", text=creds("1"))
        with patch("claude_swap.claude_locks._acquire", side_effect=ClaudeCodeLockTimeout("held")), \
                pytest.raises(ClaudeCodeLockTimeout):
            rig.sw.switch_to("2", json_output=True)
        assert rig.live_email() == "a@example.com"


class TestClassification:
    """What happens to the departing live credential when it differs from the slot's backup."""

    def setup_live(self, rig, text):
        rig.make_live("a@example.com", text=text)
        rig.set_active(1)

    def test_own_rotated_when_the_oracle_resolves_to_the_slot(self, rig, monkeypatch):
        rig.sw._write_json(rig.sw.sequence_file, {**rig.roster(), "accounts": {**rig.roster()["accounts"],
                           "1": {**rig.roster()["accounts"]["1"], "uuid": ""}}})
        self.setup_live(rig, creds("a-new"))
        monkeypatch.setattr(oauth, "fetch_oauth_profile",
                            lambda t: {"uuid": "uuid-a", "email": "a@example.com", "organizationUuid": ""})
        rig.sw.switch_to("2", json_output=True)
        assert "rt-a-new" in rig.backup(1, "a@example.com")
        assert rig.roster()["accounts"]["1"]["uuid"] == "uuid-a"  # filled from the resolved identity

    def test_foreign_login_is_stashed_and_never_written_into_the_slot(self, rig, monkeypatch):
        self.setup_live(rig, creds("whose"))
        monkeypatch.setattr(oauth, "fetch_oauth_profile",
                            lambda t: {"uuid": "uuid-c@example.com", "email": "c@example.com", "organizationUuid": ""})
        payload = rig.sw.switch_to("2", json_output=True)
        assert "rt-1" in rig.backup(1, "a@example.com") and "whose" not in rig.backup(1, "a@example.com")
        assert rig.stash_reasons() == ["foreign"] and payload["warnings"]

    def test_alien_login_is_stashed(self, rig, monkeypatch):
        self.setup_live(rig, creds("stranger"))
        monkeypatch.setattr(oauth, "fetch_oauth_profile",
                            lambda t: {"uuid": "u-x", "email": "x@example.com", "organizationUuid": "org-x"})
        rig.sw.switch_to("2", json_output=True)
        assert rig.stash_reasons() == ["alien"] and "rt-1" in rig.backup(1, "a@example.com")

    def test_unresolved_fails_open_like_a_routine_rotation(self, rig):
        self.setup_live(rig, creds("rotated"))
        rig.sw.switch_to("2", json_output=True)
        assert "rt-rotated" in rig.backup(1, "a@example.com") and rig.stash_reasons() == []

    def test_wiped_login_keeps_the_backup_and_warns(self, rig):
        self.setup_live(rig, json.dumps({"claudeAiOauth": {"accessToken": "", "refreshToken": ""}}))
        payload = rig.sw.switch_to("2", json_output=True)
        assert "rt-1" in rig.backup(1, "a@example.com") and any("wiped" in w for w in payload["warnings"])

    def test_own_bytes_refresh_only_the_config_backup(self, rig):
        self.setup_live(rig, rig.backup(1, "a@example.com"))
        rig.claude_json.write_text(account_config("a@example.com", userID="fresh-copy"), encoding="utf-8")
        rig.sw.switch_to("2", json_output=True)
        assert "fresh-copy" in rig.sw._read_account_config("1", "a@example.com")


class TestRollbackAndConfig:
    def test_failure_after_the_credential_write_restores_everything(self, rig):
        live = rig.make_live("a@example.com", text=creds("1"))
        rig.set_active(1)
        config_before = rig.claude_json.read_text()
        with patch.object(rig.sw, "_write_roster", side_effect=OSError("disk full")), \
                pytest.raises(SwitchError, match="rolled back"):
            rig.sw.switch_to("2", json_output=True)
        assert rig.live_text() == live and rig.claude_json.read_text() == config_before

    def test_a_failed_rollback_says_so(self, rig):
        rig.make_live("a@example.com", text=creds("1"))
        with patch.object(rig.sw, "_write_roster", side_effect=OSError("disk full")), \
                patch.object(rig.sw, "_restore_live", side_effect=OSError("still broken")), \
                pytest.raises(SwitchError, match="Manual recovery"):
            rig.sw.switch_to("2", json_output=True)

    def test_torn_config_is_copied_aside_once_and_replaced(self, rig):
        rig.make_live("c@example.com", text=creds("c"))
        rig.claude_json.write_text("{ torn", encoding="utf-8")
        payload = rig.sw.switch_to("2", json_output=True)
        copies = [p for p in rig.home.iterdir() if ".unreadable-" in p.name]
        assert len(copies) == 1 and ":" not in copies[0].name and copies[0].read_text() == "{ torn"
        assert any("could not be parsed" in w for w in payload["warnings"]) and rig.live_email() == "b@example.com"
        rig.claude_json.write_text("{ torn again", encoding="utf-8")
        rig.live_file.write_text(creds("x"), encoding="utf-8")
        rig.sw.switch_to("1", json_output=True)
        assert len([p for p in rig.home.iterdir() if ".unreadable-" in p.name]) == 2  # nothing overwritten

    def test_readable_empty_object_is_spliced_not_salvaged(self, rig):
        rig.make_live("c@example.com", text=creds("c"))
        rig.claude_json.write_text("{}", encoding="utf-8")
        rig.sw.switch_to("2", json_output=True)
        assert not [p for p in rig.home.iterdir() if ".unreadable-" in p.name]
        assert rig.live_email() == "b@example.com"


class TestRotationAndStrategies:
    def test_rotation_walks_in_order_skipping_disabled_and_broken(self, rig):
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        rig.set_active(1)
        rig.sw.set_account_disabled("2", True)
        payload = rig.sw.switch(json_output=True)
        assert payload["to"]["number"] == 3 and "Skipped Account-2 (disabled)" in payload["warnings"]
        rig.sw._store._delete_account_credentials("1", "a@example.com")
        payload = rig.sw.switch(json_output=True)  # anchor is now 3; wraps; 1 has no credentials, 2 is disabled
        assert payload["reason"] == "no-valid-target" and payload["from"] == payload["to"]

    def test_rotation_wraps_and_single_or_unmanaged_are_noops(self, rig):
        rig.make_live("c@example.com", text=rig.backup(3, "c@example.com"))
        rig.set_active(3)
        assert rig.sw.switch(json_output=True)["to"]["number"] == 1
        rig.make_live("stranger@example.com")
        payload = rig.sw.switch(json_output=True)
        assert payload["reason"] == "unmanaged-account" and payload["to"]["number"] is None
        assert rig.live_email() == "stranger@example.com"

    def test_only_one_account(self, temp_home):
        r = Rig(temp_home)
        r.seed(1, "a@example.com")
        r.make_live("a@example.com", text=r.backup(1, "a@example.com"))
        assert r.sw.switch(json_output=True)["reason"] == "only-one-account"

    def test_fresh_machine_walks_past_unusable_slots(self, rig):
        rig.set_active(1)
        rig.sw.set_account_disabled("1", True)
        payload = rig.sw.switch(json_output=True)
        assert payload["from"] is None and payload["to"]["number"] == 2 and "Skipped Account-1 (disabled)" in payload["warnings"]

    def test_fresh_machine_errors_distinguish_disabled_from_broken(self, rig):
        for n in "123":
            rig.sw.set_account_disabled(n, True)
        with pytest.raises(ConfigError, match="No accounts remain in rotation"):
            rig.sw.switch(json_output=True)
        for n in "123":
            rig.sw.set_account_disabled(n, False)
            rig.sw._store._delete_account_credentials(n, f"{'abc'[int(n) - 1]}@example.com")
        with pytest.raises(ConfigError, match="valid stored credentials"):
            rig.sw.switch(json_output=True)

    def best(self, rig, **usage):
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        rig.set_active(1)
        with patch.object(rig.sw, "usage_entries_by_account", return_value=entries(**usage)):
            return rig.sw.switch("best", json_output=True)

    def test_best_moves_only_to_strictly_more_headroom(self, rig):
        payload = self.best(rig, s1=60, s2=10, s3=30)
        assert payload["to"]["number"] == 2 and payload["strategy"] == "best"

    def test_best_stays_when_current_or_comparison_is_unknown_or_best(self, rig):
        assert self.best(rig, s1=None, s2=10, s3=10)["reason"] == "usage-unavailable"
        assert self.best(rig, s1=50, s2=None, s3=None)["reason"] == "usage-unavailable"
        assert self.best(rig, s1=50, s2=None, s3=60)["reason"] == "usage-unavailable"
        assert self.best(rig, s1=10, s2=50, s3=60)["reason"] == "already-best"
        assert self.best(rig, s1=100, s2=100, s3=100)["reason"] == "candidates-exhausted"

    def test_next_available_skips_accounts_at_their_limit(self, rig):
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        rig.set_active(1)
        with patch.object(rig.sw, "usage_entries_by_account", return_value=entries(s1=10, s2=100, s3=None)):
            payload = rig.sw.switch("next-available", json_output=True)
        assert payload["to"]["number"] == 3 and any("Account-2 (at 5h/7d limit)" in w for w in payload["warnings"])
        rig.set_active(1)
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        with patch.object(rig.sw, "usage_entries_by_account", return_value=entries(s1=10, s2=100, s3=100)):
            assert rig.sw.switch("next-available", json_output=True)["reason"] == "candidates-exhausted"

    def test_best_models_fold_scoped_windows(self, rig):
        rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
        rig.set_active(1)

        def usage(five, scoped):
            return UsageEntry(last_good={"five_hour": {"pct": five}, "scoped": [{"name": "Fable", "pct": scoped}]},
                              fetched_at=time.time(), age_s=1.0)

        fake = {"1": usage(10, 90), "2": usage(40, 20), "3": usage(50, 20)}
        with patch.object(rig.sw, "usage_entries_by_account", return_value=fake):
            assert rig.sw.switch("best", json_output=True, models=("Fable",))["to"]["number"] == 2
            rig.make_live("a@example.com", text=rig.backup(1, "a@example.com"))
            rig.set_active(1)
            payload = rig.sw.switch("best", json_output=True, models=("Typo",))
        assert payload["reason"] == "already-best" and any("typo" in w for w in payload["warnings"])


class TestSessionsAroundASwitch:
    def test_a_live_session_on_the_target_warns_or_refuses(self, rig):
        rig.make_live("a@example.com", text=creds("1"))
        with patch.object(rig.sw, "_live_session_pids", side_effect=lambda n, e: [4242] if n == "2" else []):
            payload = rig.sw.switch_to("2", json_output=True)
            assert any("4242" in w for w in payload["warnings"])
            rig.make_live("a@example.com", text=creds("1"))
            with pytest.raises(SwitchError, match="in use by a session profile"):
                rig.sw.switch_to("2", json_output=True, exclusive=True)

    def test_a_newer_idle_profile_login_is_adopted_into_the_backup_first(self, rig):
        rig.make_live("a@example.com", text=creds("1"))
        profile = rig.sw._session_dir("2", "b@example.com")
        profile.mkdir(parents=True)
        (profile / ".credentials.json").write_text(creds("2-newer", expires=4102444800000 + 5000), encoding="utf-8")
        (profile / ".claude.json").write_text(account_config("b@example.com"), encoding="utf-8")
        payload = rig.sw.switch_to("2", json_output=True)
        assert payload["to"]["number"] == 2
        assert json.loads(rig.live_text())["claudeAiOauth"]["refreshToken"] == "rt-2-newer"
        assert "rt-2-newer" in rig.backup(2, "b@example.com")
