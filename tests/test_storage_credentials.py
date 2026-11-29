"""CredentialStore: synthetic credentials, in-memory Keychain, temp homes."""

import base64
import json
import logging
import sys
from concurrent.futures import ThreadPoolExecutor
from types import SimpleNamespace

import pytest

from claude_swap import credentials as C
from claude_swap import dpapi, macos_keychain as kc
from claude_swap.exceptions import CredentialError, CredentialReadError, CredentialWriteError
from claude_swap.models import Platform
from claude_swap.paths import get_credentials_path, get_global_config_path

OAUTH = json.dumps({"claudeAiOauth": {"accessToken": "sk-ant-oat01-SYN", "refreshToken": "sk-ant-ort01-SYN"}})
OAUTH2 = json.dumps({"claudeAiOauth": {"accessToken": "sk-ant-oat01-TWO", "refreshToken": "sk-ant-ort01-TWO"}})
API_KEY = "sk-ant-api03-SYNTHETICKEY0123456789"
OTHER = "other"


@pytest.fixture(autouse=True)
def user(monkeypatch):
    monkeypatch.setenv("USER", "tester")


def make_store(tmp_path, platform=Platform.WINDOWS):
    host = SimpleNamespace(platform=platform, credentials_dir=tmp_path / "store" / "credentials",
                           _logger=logging.getLogger("claude-swap-test"), lock_file=tmp_path / "store" / ".lock")
    return host, C.CredentialStore(host)


@pytest.fixture
def win(tmp_path):
    return make_store(tmp_path)[1]


@pytest.fixture
def mac(tmp_path):
    return make_store(tmp_path, Platform.MACOS)[1]


def break_keychain(monkeypatch, *names):
    def boom(*a, **k):
        raise kc.KeychainError("synthetic failure")

    for name in names or ("get_password", "set_password", "delete_password"):
        monkeypatch.setattr(kc, name, boom)


# ---------------------------------------------------------------- pure helpers

def test_looks_like_api_key():
    assert C.looks_like_api_key("  " + API_KEY + "\n")
    for text in ("sk-ant-oat01-x", "sk-ant-ort01-x", OAUTH, "{", "", None, "plain", "sk-other-1"):
        assert not C.looks_like_api_key(text)
    assert C.approved_form("  " + "k" * 30 + "\n") == "k" * 20


def test_shared_fields_extract_and_merge():
    live = json.dumps({"claudeAiOauth": {"a": 1}, "mcpOAuth": {"s": 1}, "pluginSecrets": {"p": 2}, "x": 9})
    shared = C.shared_credential_fields(live)
    assert shared == {"mcpOAuth": {"s": 1}, "pluginSecrets": {"p": 2}}
    assert C.shared_credential_fields(API_KEY) is None and C.shared_credential_fields("[1]") is None
    target = json.dumps({"claudeAiOauth": {"b": 2}, "mcpOAuth": {"old": 1}, "mcpXaaIdp": {"gone": 1},
                         "trustedDeviceToken": "t", "unknown": 5})
    merged = json.loads(C.merge_shared_credential_fields(target, shared))
    assert merged == {"claudeAiOauth": {"b": 2}, "trustedDeviceToken": "t", "unknown": 5,
                      "mcpOAuth": {"s": 1}, "pluginSecrets": {"p": 2}}
    assert C.merge_shared_credential_fields(target, {})  # absence follows the live side
    assert "mcpOAuth" not in json.loads(C.merge_shared_credential_fields(target, {}))
    for passthrough in (API_KEY, "not json", json.dumps({"other": 1})):
        assert C.merge_shared_credential_fields(passthrough, shared) == passthrough


def test_hashed_service_name():
    service = C.keychain_service_for_config_dir("/some/dir")
    assert service.startswith("Claude Code-credentials-") and len(service) == len("Claude Code-credentials-") + 8


# ---------------------------------------------------------------- backups (file mode)

def test_backup_round_trip_sealed(win):
    win._write_account_credentials("1", "a@example.com", OAUTH)
    path = win._backup_enc_path("1", "a@example.com")
    assert path.name == ".creds-1-a@example.com.enc"
    raw = path.read_text()
    assert "SYN" not in raw and (raw.startswith(dpapi.PREFIX) if sys.platform == "win32" else True)
    assert win._read_account_credentials("1", "a@example.com") == OAUTH
    assert win._read_account_credentials("2", "a@example.com") == ""
    assert win._read_account_credentials_ex("2", "a@example.com") == ("", False)


def test_legacy_base64_readable_and_junk_rejected(win):
    win._write_account_credentials("1", "a@example.com", "seed")
    path = win._backup_enc_path("1", "a@example.com")
    path.write_text(base64.b64encode(OAUTH.encode()).decode())
    assert win._read_account_credentials("1", "a@example.com") == OAUTH
    path.write_text("!!!!")
    assert win._read_account_credentials_ex("1", "a@example.com") == ("", False)  # corrupt is not a failure


def test_unreadable_enc_is_reported(win):
    win._backup_enc_path("1", "a@example.com").mkdir(parents=True)  # a directory cannot be read as a file
    failed = []
    assert win._read_account_credentials("1", "a@example.com", failed) == ""
    assert failed and win._read_account_credentials_ex("1", "a@example.com") == ("", True)


def test_previous_generation_retained_once_per_change(win):
    win._write_account_credentials("1", "a@example.com", OAUTH)
    assert win._read_previous_backup("1", "a@example.com") == ""
    win._write_account_credentials("1", "a@example.com", OAUTH)  # unchanged: no .prev
    assert win._read_previous_backup("1", "a@example.com") == ""
    win._write_account_credentials("1", "a@example.com", OAUTH2)
    assert win._read_previous_backup("1", "a@example.com") == OAUTH
    win._backup_enc_path("1", "a@example.com").write_text("!!!!")  # unreadable current: keep the old prev
    win._write_account_credentials("1", "a@example.com", OAUTH)
    assert win._read_previous_backup("1", "a@example.com") == OAUTH
    win.delete_previous_backup("1", "a@example.com")
    assert win._read_previous_backup("1", "a@example.com") == ""


def test_delete_sweeps_files_and_legacy_alias(win):
    for slot in ("1", "None"):
        win._write_account_credentials(slot, "a@example.com", OAUTH)
        win._write_account_credentials(slot, "a@example.com", OAUTH2)
    win._delete_account_credentials("1", "a@example.com")
    assert not any(win._dir.glob(".creds-*"))


def test_strict_delete_fails_closed(win, monkeypatch):
    win._write_account_credentials("1", "a@example.com", OAUTH)
    win.delete_account_credentials_strict("1", "a@example.com")
    assert win._read_account_credentials_ex("1", "a@example.com") == ("", False)
    win.delete_account_credentials_strict("1", "a@example.com")  # already gone is fine
    win._write_account_credentials("1", "a@example.com", OAUTH)
    monkeypatch.setattr(C, "_unlink", lambda p: (_ for _ in ()).throw(PermissionError("locked")))
    with pytest.raises(CredentialError):
        win.delete_account_credentials_strict("1", "a@example.com")


# ---------------------------------------------------------------- backups (macOS Keychain)

def test_keychain_backup_removes_enc_and_enc_wins_on_read(mac, block_real_keychain):
    mac._write_sealed(mac._backup_enc_path("1", "a@example.com"), "stale-file")
    mac._write_account_credentials("1", "a@example.com", OAUTH)
    assert block_real_keychain.data[("claude-swap", "account-1-a@example.com")] == OAUTH
    assert not mac._backup_enc_path("1", "a@example.com").exists()
    assert mac._read_account_credentials("1", "a@example.com") == OAUTH
    mac._write_sealed(mac._backup_enc_path("1", "a@example.com"), OAUTH2)  # fallback file shadows the item
    assert mac._read_account_credentials("1", "a@example.com") == OAUTH2


def test_corrupt_enc_falls_through_to_keychain(mac, block_real_keychain):
    block_real_keychain.data[("claude-swap", "account-1-a@example.com")] = OAUTH
    path = mac._backup_enc_path("1", "a@example.com")
    path.parent.mkdir(parents=True)
    path.write_text("!!!!")
    assert mac._read_account_credentials_ex("1", "a@example.com") == (OAUTH, False)


def test_keychain_read_error_is_a_failure_but_a_miss_is_not(mac, monkeypatch):
    assert mac._read_account_credentials_ex("1", "a@example.com") == ("", False)
    break_keychain(monkeypatch, "get_password")
    assert mac._read_account_credentials_ex("1", "a@example.com") == ("", True)


def test_keychain_write_failure_falls_back_to_file_for_the_process(mac, monkeypatch, block_real_keychain):
    block_real_keychain.data[("claude-swap", "account-1-a@example.com")] = "old"
    break_keychain(monkeypatch, "set_password")
    mac._write_account_credentials("1", "a@example.com", OAUTH)
    assert mac._backup_enc_path("1", "a@example.com").exists()
    assert ("claude-swap", "account-1-a@example.com") not in block_real_keychain.data  # residue deleted
    assert mac._read_account_credentials("1", "a@example.com") == OAUTH
    assert mac._keychain_unreadable and not mac._use_keychain()


def test_keychain_reprobe_after_cooldown(mac, monkeypatch):
    break_keychain(monkeypatch, "get_password")
    mac._read_account_credentials_ex("1", "a@example.com")
    assert not mac._use_keychain()
    real = C.time.monotonic
    monkeypatch.setattr(C.time, "monotonic", lambda: real() + C.KEYCHAIN_RECHECK_COOLDOWN_S + 1)
    assert mac._use_keychain() and not mac._keychain_unreadable


def test_keychain_prev_and_strict_delete(mac, block_real_keychain):
    mac._write_account_credentials("1", "a@example.com", OAUTH)
    mac._write_account_credentials("1", "a@example.com", OAUTH2)
    assert block_real_keychain.data[("claude-swap", "account-1-a@example.com.prev")] == OAUTH
    assert mac._read_previous_backup("1", "a@example.com") == OAUTH
    mac.delete_account_credentials_strict("1", "a@example.com")
    assert not block_real_keychain.data


# ---------------------------------------------------------------- unclaimed stash

def test_stash_write_list_read_remove(win):
    first = win._write_unclaimed_credential(OAUTH, {"reason": "test"})
    second = win._write_unclaimed_credential(OAUTH, {})
    assert first != second  # unique even for identical bytes
    listing = win._list_unclaimed_credentials()
    assert set(listing) == {first, second} and listing[first]["reason"] == "test"
    assert listing[first]["createdAt"].endswith("Z")
    assert win._read_unclaimed_credential(first) == (OAUTH, False)
    assert win._read_unclaimed_credential("missing") == ("", False)
    win._remove_unclaimed_credential(first)
    assert set(win._list_unclaimed_credentials()) == {second}
    win._remove_unclaimed_credential(first)  # idempotent


def test_stash_orphan_entry_files_are_listed(win):
    win._write_sealed(win._dir / ".unclaimed-orphan.enc", OAUTH)
    assert win._list_unclaimed_credentials() == {"orphan": {"createdAt": None}}
    assert win.has_unclaimed_files()


def test_stash_manifest_verdicts(win):
    assert win._read_stash_manifest_ex() == ({}, "ok")
    win._dir.mkdir(parents=True)
    win._manifest_path.write_text("{broken")
    assert win._read_stash_manifest_ex()[1] == "corrupt"
    win._manifest_path.write_bytes(b"\xff\xfe")
    assert win._read_stash_manifest_ex()[1] == "corrupt"
    win._manifest_path.write_text('{"entries": []}')
    assert win._read_stash_manifest_ex()[1] == "corrupt"
    win._manifest_path.unlink()
    win._manifest_path.mkdir()  # exists but cannot be read
    assert win._read_stash_manifest_ex()[1] == "unreadable"
    with pytest.raises(CredentialReadError):
        win._write_unclaimed_credential(OAUTH, {})


def test_corrupt_manifest_is_set_aside_then_replaced(win):
    win._dir.mkdir(parents=True)
    win._manifest_path.write_text("{broken")
    entry = win._write_unclaimed_credential(OAUTH, {})
    assert list(win._dir.glob(".unclaimed-manifest.json.corrupt-*"))
    assert set(json.loads(win._manifest_path.read_text())["entries"]) == {entry}


def test_concurrent_mutators_lose_no_rows(win):
    with ThreadPoolExecutor(6) as pool:
        ids = list(pool.map(lambda i: win._write_unclaimed_credential(f"cred-{i}", {"i": i}), range(12)))
    assert set(win._list_unclaimed_credentials()) == set(ids)


def test_stash_rejects_path_like_ids(win):
    with pytest.raises(CredentialError):
        win._read_unclaimed_credential("../x")


# ---------------------------------------------------------------- active credential: read

def test_read_order_file_then_managed_key(win, temp_home):
    assert win._read_active_credentials() == C.ActiveCredentials("", False, False)
    get_global_config_path().write_text(json.dumps({"primaryApiKey": API_KEY}))
    assert win._read_active_credentials() == C.ActiveCredentials(API_KEY, False, False)
    get_credentials_path().write_text(OAUTH)
    assert win._read_credentials() == OAUTH  # file beats the managed key


def test_unreadable_credentials_file_gives_none(win):
    get_credentials_path().mkdir()
    assert win._read_active_credentials().value is None


def test_keychain_first_then_file(mac, block_real_keychain):
    get_credentials_path().write_text(OAUTH2)
    assert mac._read_active_credentials().value == OAUTH2
    block_real_keychain.data[(C.CLAUDE_CODE_KEYCHAIN_SERVICE, "tester")] = OAUTH
    assert mac._read_active_credentials() == C.ActiveCredentials(OAUTH, False, False)


def test_keychain_error_retries_once_then_flags(mac, monkeypatch):
    monkeypatch.setattr(C.time, "sleep", lambda s: None)
    calls = []
    answers = [kc.KeychainError("flaky"), OAUTH]

    def flaky(service, account):
        calls.append(service)
        value = answers.pop(0)
        if isinstance(value, Exception):
            raise value
        return value

    monkeypatch.setattr(kc, "get_password", flaky)
    assert mac._read_active_credentials() == C.ActiveCredentials(OAUTH, False, False)
    assert len(calls) == 2
    break_keychain(monkeypatch, "get_password")
    mac2 = make_store(mac._dir.parent.parent, Platform.MACOS)[1]
    assert mac2._read_active_credentials() == C.ActiveCredentials("", True, True)  # nothing else supplied
    get_credentials_path().write_text(OAUTH2)
    assert mac2._read_active_credentials() == C.ActiveCredentials(OAUTH2, False, True)  # degraded fallback


def test_custom_profile_uses_hashed_service_and_no_plain_fallback(mac, monkeypatch, tmp_path, block_real_keychain):
    profile = tmp_path / "prof"
    profile.mkdir()
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(profile))
    block_real_keychain.data[(C.CLAUDE_CODE_KEYCHAIN_SERVICE, "tester")] = OAUTH
    assert mac._read_active_credentials().value == ""  # the plain item belongs to the default profile
    block_real_keychain.data[(C.keychain_service_for_config_dir(str(profile)), "tester")] = OAUTH2
    assert mac._read_active_credentials().value == OAUTH2


def test_explicit_default_dir_falls_back_to_plain_service(mac, monkeypatch, temp_home, block_real_keychain):
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(temp_home / ".claude"))
    block_real_keychain.data[(C.CLAUDE_CODE_KEYCHAIN_SERVICE, "tester")] = OAUTH
    assert mac._read_active_credentials().value == OAUTH


def test_secure_storage_override_has_no_fallback(mac, monkeypatch, block_real_keychain):
    block_real_keychain.data[(C.CLAUDE_CODE_KEYCHAIN_SERVICE, "tester")] = OAUTH
    monkeypatch.setenv("CLAUDE_SECURESTORAGE_CONFIG_DIR", "/elsewhere")
    assert mac._read_active_credentials().value == ""
    monkeypatch.setenv("CLAUDE_SECURESTORAGE_CONFIG_DIR", "")  # defined but empty: plain service
    assert mac._read_active_credentials().value == OAUTH


def test_managed_key_in_keychain_only_for_default_profile(mac, monkeypatch, tmp_path, block_real_keychain):
    block_real_keychain.data[(C.CLAUDE_CODE_MANAGED_KEYCHAIN_SERVICE, "tester")] = API_KEY
    assert mac._read_active_credentials().value == API_KEY
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(tmp_path / "prof"))
    assert mac._read_active_credentials().value == ""


# ---------------------------------------------------------------- active credential: write

def test_oauth_write_file_mode_clears_managed_key(win):
    config = get_global_config_path()
    config.write_text(json.dumps({"primaryApiKey": API_KEY, "projects": {"p": 1},
                                  "customApiKeyResponses": {"approved": ["x"], "rejected": []}}))
    win._write_credentials(OAUTH)
    assert get_credentials_path().read_text() == OAUTH and win._last_active_credentials_backend == "file"
    kept = json.loads(config.read_text())
    assert "primaryApiKey" not in kept and kept["projects"] == {"p": 1}
    assert kept["customApiKeyResponses"]["approved"] == ["x"]


def test_api_key_write_records_approval_once_and_clears_oauth(win):
    get_credentials_path().write_text(OAUTH)
    win._write_credentials(API_KEY + "\n")
    win._write_credentials(API_KEY)
    config = json.loads(get_global_config_path().read_text())
    assert config["primaryApiKey"] == API_KEY
    assert config["customApiKeyResponses"] == {"approved": [API_KEY[-20:]], "rejected": []}
    assert not get_credentials_path().exists()


def test_mac_oauth_write_goes_to_keychain_and_bumps_existing_file(mac, block_real_keychain):
    mac._write_credentials(OAUTH)
    assert block_real_keychain.data[(C.CLAUDE_CODE_KEYCHAIN_SERVICE, "tester")] == OAUTH
    assert not get_credentials_path().exists() and mac._last_active_credentials_backend == "keychain"
    get_credentials_path().write_text("old")
    mac._write_credentials(OAUTH2)
    assert get_credentials_path().read_text() == OAUTH2


def test_mac_oauth_keychain_failure_falls_back_to_file_and_pins(mac, monkeypatch, block_real_keychain):
    block_real_keychain.data[(C.CLAUDE_CODE_KEYCHAIN_SERVICE, "tester")] = "stale"
    break_keychain(monkeypatch, "set_password")
    mac._write_credentials(OAUTH)
    assert get_credentials_path().read_text() == OAUTH and mac._last_active_credentials_backend == "file"
    assert not block_real_keychain.data  # residue removed so it cannot shadow the file
    assert mac._pinned and not mac._keychain_unreadable  # delete confirmed: clean pin
    assert mac._read_active_credentials() == C.ActiveCredentials(OAUTH, False, False)


def test_mac_failed_delete_leaves_the_store_degraded(mac, monkeypatch):
    break_keychain(monkeypatch)
    mac._write_credentials(OAUTH)
    assert mac._pinned and mac._keychain_unreadable
    assert mac._read_active_credentials().degraded


def test_mac_api_key_write_uses_keychain_item(mac, block_real_keychain):
    block_real_keychain.data[(C.CLAUDE_CODE_KEYCHAIN_SERVICE, "tester")] = OAUTH
    get_credentials_path().write_text(OAUTH)
    get_global_config_path().write_text(json.dumps({"primaryApiKey": "old"}))
    mac._write_credentials(API_KEY)
    assert block_real_keychain.data == {(C.CLAUDE_CODE_MANAGED_KEYCHAIN_SERVICE, "tester"): API_KEY}
    config = json.loads(get_global_config_path().read_text())
    assert "primaryApiKey" not in config and config["customApiKeyResponses"]["approved"] == [API_KEY[-20:]]
    assert not get_credentials_path().exists()


def test_torn_global_config_is_never_overwritten(win):
    config = get_global_config_path()
    config.write_text('{"projects": {"torn"')
    with pytest.raises(CredentialWriteError):
        win._write_credentials(API_KEY)
    assert config.read_text() == '{"projects": {"torn"'
    win._clear_managed_key()  # never raises
    assert config.read_text() == '{"projects": {"torn"'
    win._write_credentials(OAUTH)  # the OAuth axis still works; the torn file is left alone
    assert config.read_text() == '{"projects": {"torn"' and get_credentials_path().read_text() == OAUTH
