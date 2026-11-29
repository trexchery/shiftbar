"""Roster, identifiers, aliases, add / add-token / remove / enable / swap / move / purge. Synthetic data only."""

from __future__ import annotations

import json
from unittest.mock import patch

import pytest

from claude_swap import oauth
from claude_swap.exceptions import (
    AccountNotFoundError,
    ConfigError,
    SessionError,
    SwitchError,
    ValidationError,
)
from tests._switcher_rig import Rig, account_config, creds


@pytest.fixture
def rig(temp_home):
    return Rig(temp_home)


class TestRoster:
    def test_absent_roster_reads_as_none_and_torn_one_raises(self, temp_home):
        rig = Rig(temp_home)
        rig.sw.sequence_file.unlink()
        assert rig.sw._get_sequence_data() is None
        rig.sw.sequence_file.write_text("{not json", encoding="utf-8")
        with pytest.raises(ConfigError):
            rig.sw._get_sequence_data()
        assert rig.sw.sequence_file.read_text(encoding="utf-8") == "{not json"  # never rewritten as empty

    def test_write_is_atomic_stamps_and_sorts(self, rig):
        rig.seed(3, "c@example.com")
        rig.seed(1, "a@example.com")
        data = rig.roster()
        assert data["sequence"] == [1, 3]
        assert data["lastUpdated"].endswith("Z")
        assert not [p for p in rig.sw.backup_dir.iterdir() if p.name.endswith(".tmp")]

    def test_new_slot_is_max_plus_one_even_with_gaps(self, rig):
        assert rig.sw._get_next_account_number() == "1"
        rig.seed(2, "b@example.com")
        rig.seed(5, "e@example.com")
        assert rig.sw._get_next_account_number() == "6"


class TestResolution:
    def test_number_then_alias_then_email(self, rig):
        rig.seed(1, "a@example.com", alias="work")
        rig.seed(2, "b@example.com")
        assert rig.sw.resolve_account("2") == ("2", "b@example.com", "")
        assert rig.sw.resolve_account("WORK")[0] == "1"
        assert rig.sw.resolve_account("b@example.com")[0] == "2"
        with pytest.raises(AccountNotFoundError):
            rig.sw.resolve_account("9")
        with pytest.raises(AccountNotFoundError):
            rig.sw.resolve_account("nobody@example.com")

    def test_same_email_in_two_orgs_is_ambiguous(self, rig):
        rig.seed(1, "a@example.com", org="org-1", organizationName="Acme")
        rig.seed(2, "a@example.com", org="org-2")
        with pytest.raises(ConfigError, match="ambiguous"):
            rig.sw.resolve_account("a@example.com")

    def test_alias_rules(self, rig):
        rig.seed(1, "a@example.com")
        rig.seed(2, "b@example.com")
        assert rig.sw.set_alias("1", " Work ") == ("1", "work")
        assert rig.sw.set_alias("1", "work") == ("1", "work")  # the owner may re-set it
        with pytest.raises(ConfigError, match="already used"):
            rig.sw.set_alias("2", "work")
        for bad in ("", "123", "-x", "a b"):
            with pytest.raises(ValidationError):
                rig.sw.set_alias("2", bad)
        assert rig.sw.list_aliases() == [("1", "work", "a@example.com")]
        rig.sw.unset_alias("2")  # idempotent
        rig.sw.unset_alias("1")
        assert rig.sw.list_aliases() == []

    def test_mutations_refuse_inside_a_session_shell(self, rig, monkeypatch):
        rig.seed(1, "a@example.com")
        monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(rig.sw.backup_dir / "sessions" / "1-a_example.com"))
        for call in (lambda: rig.sw.set_alias("1", "x"), lambda: rig.sw.remove_account("1", assume_yes=True),
                     lambda: rig.sw.switch_to("1", json_output=True), lambda: rig.sw.purge()):
            with pytest.raises(SwitchError, match="session"):
                call()


class TestAddToken:
    def test_setup_token_and_api_key(self, rig):
        rig.sw.add_account_from_token("sk-ant-oat01-SYNTH")
        rig.sw.add_account_from_token("sk-ant-api03-SYNTH")
        data = rig.roster()
        assert data["accounts"]["1"]["email"] == "setup-token-1@token.local"
        assert data["accounts"]["2"]["email"] == "api-key-2@token.local" and data["accounts"]["2"]["kind"] == "api_key"
        assert data["activeAccountNumber"] is None  # tokens never become the recorded active one
        assert json.loads(rig.backup(1, "setup-token-1@token.local"))["claudeAiOauth"]["accessToken"] == "sk-ant-oat01-SYNTH"
        assert rig.backup(2, "api-key-2@token.local") == "sk-ant-api03-SYNTH"
        assert rig.sw._account_kind("2") == "api_key"

    def test_validation(self, rig):
        with pytest.raises(ValidationError, match="empty"):
            rig.sw.add_account_from_token("   ")
        with pytest.raises(ValidationError, match="email"):
            rig.sw.add_account_from_token("sk-ant-oat01-X", email="nope")
        rig.sw.add_account_from_token("sk-ant-oat01-X", email="t@example.com")
        with pytest.raises(ValidationError, match="already exists as an OAuth"):
            rig.sw.add_account_from_token("sk-ant-api03-Y", email="t@example.com")

    def test_existing_email_is_refreshed_in_place(self, rig):
        rig.sw.add_account_from_token("sk-ant-oat01-ONE", email="t@example.com")
        rig.sw.add_account_from_token("sk-ant-oat01-TWO", email="t@example.com")
        assert list(rig.roster()["accounts"]) == ["1"]
        assert json.loads(rig.backup(1, "t@example.com"))["claudeAiOauth"]["accessToken"] == "sk-ant-oat01-TWO"

    def test_occupied_slot_asks_first(self, rig, monkeypatch):
        rig.seed(1, "a@example.com")
        monkeypatch.setattr("builtins.input", lambda _: "n")
        rig.sw.add_account_from_token("sk-ant-oat01-X", email="t@example.com", slot=1)
        assert rig.roster()["accounts"]["1"]["email"] == "a@example.com"
        rig.sw._mappings.set(rig.home, "a@example.com", "")
        rig.sw.add_account_from_token("sk-ant-oat01-X", email="t@example.com", slot=1, assume_yes=True)
        assert rig.roster()["accounts"]["1"]["email"] == "t@example.com"
        assert rig.sw._mappings.load() == {}  # the displaced identity's mappings go with it


class TestAdd:
    def test_adds_the_live_login_then_refreshes_in_place(self, rig):
        rig.make_live("me@example.com", text=creds("me"))
        rig.sw.add_account(alias="Main")
        data = rig.roster()
        assert data["accounts"]["1"]["email"] == "me@example.com" and data["accounts"]["1"]["alias"] == "main"
        assert data["activeAccountNumber"] == 1
        rig.live_file.write_text(creds("me2"), encoding="utf-8")
        rig.sw.add_account()
        assert list(rig.roster()["accounts"]) == ["1"] and rig.roster()["accounts"]["1"]["alias"] == "main"
        assert "rt-me2" in rig.backup(1, "me@example.com")

    def test_refuses_without_login_and_for_a_raw_api_key(self, rig):
        with pytest.raises(ConfigError, match="No active Claude account"):
            rig.sw.add_account()
        rig.make_live("me@example.com", text="sk-ant-api03-RAW")
        with pytest.raises(ValidationError, match="add-token"):
            rig.sw.add_account()

    def test_refuses_a_credential_the_oracle_says_is_another_accounts(self, rig, monkeypatch):
        rig.make_live("me@example.com", text=creds("me"))
        monkeypatch.setattr(oauth, "fetch_oauth_profile",
                            lambda token: {"uuid": "someone-else", "email": "other@example.com", "organizationUuid": ""})
        with pytest.raises(ConfigError, match="does not belong"):
            rig.sw.add_account()
        assert rig.roster()["accounts"] == {}

    def test_unverifiable_credential_only_notices(self, rig, capsys):
        rig.make_live("me@example.com", text=creds("me"))
        rig.sw.add_account()  # the default test oracle answers None
        assert "could not verify" in capsys.readouterr().out
        assert rig.roster()["accounts"]["1"]["email"] == "me@example.com"

    def test_same_identity_in_another_slot_is_migrated(self, rig):
        rig.seed(2, "me@example.com", alias="keep")
        rig.make_live("me@example.com", text=creds("me"))
        rig.sw.add_account(slot=4, assume_yes=True)
        data = rig.roster()
        assert list(data["accounts"]) == ["4"] and data["accounts"]["4"]["alias"] == "keep"
        assert rig.backup(2, "me@example.com") == ""


class TestRemoveEnable:
    def test_remove_deletes_everything_but_keeps_the_login(self, rig, monkeypatch):
        rig.seed(1, "a@example.com")
        rig.seed(2, "b@example.com")
        rig.make_live("a@example.com", text=creds("live"))
        rig.sw._mappings.set(rig.home, "b@example.com", "")
        monkeypatch.setattr("builtins.input", lambda _: "y")
        rig.sw.remove_account("b@example.com")
        assert list(rig.roster()["accounts"]) == ["1"]
        assert rig.backup(2, "b@example.com") == "" and not rig.sw._config_path("2", "b@example.com").exists()
        assert rig.sw._mappings.load() == {}
        assert rig.live_text() == creds("live")

    def test_remove_cancels_unless_confirmed_and_refuses_with_live_session(self, rig, monkeypatch):
        rig.seed(1, "a@example.com")
        monkeypatch.setattr("builtins.input", lambda _: "n")
        rig.sw.remove_account("1")
        assert "1" in rig.roster()["accounts"]
        with patch.object(rig.sw, "_live_session_pids", return_value=[4242]), pytest.raises(SessionError, match="4242"):
            rig.sw.remove_account("1", assume_yes=True)

    def test_unreadable_session_records_refuse_too(self, rig):
        rig.seed(1, "a@example.com")
        with patch.object(rig.sw, "_unreadable_records", return_value=2), pytest.raises(SessionError, match="could not be read"):
            rig.sw.remove_account("1", assume_yes=True)

    def test_disable_enable_idempotent_and_out_of_rotation(self, rig, capsys):
        rig.seed(1, "a@example.com")
        rig.seed(2, "b@example.com")
        assert rig.sw.switchable_account_numbers() == ["1", "2"]
        rig.sw.set_account_disabled("2", True)
        assert rig.roster()["accounts"]["2"]["disabled"] is True
        assert rig.sw.switchable_account_numbers() == ["1"]
        stamp = rig.sw.sequence_file.stat().st_mtime_ns
        rig.sw.set_account_disabled("2", True)
        assert "already disabled" in capsys.readouterr().out
        assert rig.sw.sequence_file.stat().st_mtime_ns == stamp
        rig.sw.set_account_disabled("2", False)
        assert "disabled" not in rig.roster()["accounts"]["2"] and rig.sw.switchable_account_numbers() == ["1", "2"]


class TestSwapMove:
    def test_swap_exchanges_records_material_and_active(self, rig):
        rig.seed(1, "a@example.com", alias="first")
        rig.seed(2, "b@example.com")
        rig.set_active(1)
        assert rig.sw.swap_accounts("1", "2") == (1, 2)
        data = rig.roster()
        assert data["accounts"]["1"]["email"] == "b@example.com" and data["accounts"]["2"]["alias"] == "first"
        assert data["activeAccountNumber"] == 2
        assert "rt-2" in rig.backup(1, "b@example.com") and "rt-1" in rig.backup(2, "a@example.com")
        assert rig.backup(1, "a@example.com") == ""
        assert json.loads(rig.sw._read_account_config("1", "b@example.com"))["oauthAccount"]["emailAddress"] == "b@example.com"

    def test_same_email_swap_in_two_orgs(self, rig):
        rig.seed(1, "a@example.com", org="o1", tag="x1")
        rig.seed(2, "a@example.com", org="o2", tag="x2")
        rig.sw.swap_accounts("1", "2")
        assert "rt-x2" in rig.backup(1, "a@example.com") and "rt-x1" in rig.backup(2, "a@example.com")
        assert rig.roster()["accounts"]["1"]["organizationUuid"] == "o2"

    def test_failed_swap_restores_both_slots(self, rig):
        rig.seed(1, "a@example.com")
        rig.seed(2, "b@example.com")
        with patch.object(rig.sw, "_write_roster", side_effect=OSError("disk")), pytest.raises(OSError):
            rig.sw.swap_accounts("1", "2")
        assert "rt-1" in rig.backup(1, "a@example.com") and "rt-2" in rig.backup(2, "b@example.com")
        assert rig.backup(1, "b@example.com") == ""

    def test_swap_refusals(self, rig):
        rig.seed(1, "a@example.com")
        rig.seed(2, "b@example.com")
        with pytest.raises(ValidationError, match="itself"):
            rig.sw.swap_accounts("1", "a@example.com")
        with patch.object(rig.sw, "_live_session_pids", side_effect=lambda n, e: [7] if n == "2" else []), \
                pytest.raises(SessionError):
            rig.sw.swap_accounts("1", "2")
        assert rig.roster()["accounts"]["1"]["email"] == "a@example.com"

    def test_move_to_empty_occupied_same_and_invalid(self, rig):
        rig.seed(1, "a@example.com")
        rig.seed(2, "b@example.com")
        rig.set_active(1)
        assert rig.sw.move_account("1", "05") == (1, 5, False)
        data = rig.roster()
        assert list(data["accounts"]) == ["2", "5"] and data["activeAccountNumber"] == 5
        assert "rt-1" in rig.backup(5, "a@example.com") and rig.backup(1, "a@example.com") == ""
        assert rig.sw.move_account("5", "5") == (5, 5, False)
        assert rig.sw.move_account("5", "2") == (5, 2, True)
        assert rig.roster()["accounts"]["2"]["email"] == "a@example.com"
        for bad in ("0", "x", "100"):
            with pytest.raises(ValidationError):
                rig.sw.move_account("2", bad)


class TestPurge:
    def test_purge_needs_a_yes_and_spares_the_live_login(self, rig, monkeypatch):
        rig.seed(1, "a@example.com")
        rig.make_live("a@example.com", text=creds("live"))
        monkeypatch.setattr("builtins.input", lambda _: "n")
        rig.sw.purge()
        assert rig.sw.backup_dir.exists()
        monkeypatch.setattr("builtins.input", lambda _: "y")
        rig.sw.purge()
        assert not rig.sw.backup_dir.exists()
        assert rig.live_text() == creds("live")

    def test_purge_refuses_while_a_session_runs(self, rig):
        rig.seed(1, "a@example.com")
        profile = rig.sw._session_dir("1", "a@example.com")
        (profile / ".cswap-runs").mkdir(parents=True)
        import os
        (profile / ".cswap-runs" / str(os.getpid())).write_text("", encoding="ascii")
        with pytest.raises(SessionError, match="Live session"):
            rig.sw.purge()


class TestMappingsAndMisc:
    def test_slot_for_directory(self, rig, tmp_path):
        rig.seed(1, "a@example.com", org="o1")
        rig.sw._mappings.set(tmp_path, "a@example.com", "o1")
        assert rig.sw.slot_for_directory(tmp_path / "sub") == ("1", "a@example.com")
        assert rig.sw.slot_for_directory(tmp_path.parent) == (None, None)
        rig.sw._mappings.set(tmp_path, "gone@example.com", "")
        assert rig.sw.slot_for_directory(tmp_path) == (None, "gone@example.com")

    def test_identity_accessors(self, rig):
        rig.seed(1, "a@example.com", org="o1", kind="api_key")
        assert rig.sw.account_identity("1") == {"email": "a@example.com", "organizationUuid": "o1", "uuid": "uuid-a@example.com"}
        assert rig.sw.account_kind_for("1") == "api_key" and rig.sw.account_email("9") == ""
        rig.make_live("a@example.com", "o1")
        assert rig.sw.has_live_login() and rig.sw.current_account_number() == "1"
        assert account_config("x@example.com")  # helper smoke
