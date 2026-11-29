"""session.py: names, markers, credential reads, Remote Control restore, profile bootstrap and sharing."""

from __future__ import annotations

import hashlib
import json
import os
import stat
import subprocess
import sys
import time
import unicodedata
from pathlib import Path

import pytest

from ._session_rig import ALICE, BOB, FakeSwitcher, config, creds, fake_claude_status  # isort: skip
from claude_swap import macos_keychain, session
from claude_swap.exceptions import AccountNotFoundError, CredentialReadError, SessionError
from claude_swap.models import Platform


@pytest.fixture
def sw(tmp_path, monkeypatch):
    switcher = FakeSwitcher(tmp_path)
    switcher.add(1, ALICE, "a")
    switcher.add(2, BOB, "b")
    monkeypatch.setattr(session.subprocess, "run", fake_claude_status())
    monkeypatch.setattr(session.shutil, "which", lambda name, *a, **k: "claude")
    return switcher


def manager(sw):
    return session.SessionManager(sw)


# ---------------------------------------------------------------- names and markers

def test_slug_and_profile_path():
    assert session.slugify_email("Alice+tag@Example.com") == "Alice_tag_Example.com"
    assert session.slugify_email("jos\u00e9@x.com") == "jos_@x.com".replace("@", "_")
    assert session.session_dir_for(Path("/b"), "2", "a@x.io") == Path("/b") / "sessions" / "2-a_x.io"


def test_keychain_service_name_hashes_the_exact_nfc_string():
    expected = "Claude Code-credentials-" + hashlib.sha256(b"/tmp/p/").hexdigest()[:8]
    assert session.keychain_service_name("/tmp/p/") == expected  # trailing slash kept
    assert session.keychain_service_name("/tmp/p") != expected
    assert session.keychain_service_name("/t/\u00e9") == session.keychain_service_name(unicodedata.normalize("NFD", "/t/\u00e9"))


def test_stale_marker_sits_beside_the_profile_and_the_legacy_child_still_counts(tmp_path):
    profile = tmp_path / "sessions" / "1-a"
    profile.mkdir(parents=True)
    assert not session.is_session_stale(profile)
    assert session.mark_session_stale(profile)
    assert session.stale_marker_for(profile) == tmp_path / "sessions" / ".1-a.cswap-stale-credentials"
    assert session.is_session_stale(profile) and not (profile / ".cswap-stale-credentials").exists()
    assert session.clear_session_stale(profile) and not session.is_session_stale(profile)
    (profile / ".cswap-stale-credentials").touch()
    assert session.is_session_stale(profile)
    assert session.clear_session_stale(profile) and not session.is_session_stale(profile)


def test_identity_and_drift(tmp_path):
    assert session.read_session_identity(tmp_path / "missing") is None
    (tmp_path / ".claude.json").write_bytes(b"\xff\xfe")
    assert session.read_session_identity(tmp_path) is None and not session.session_identity_drifted(tmp_path, *ALICE)
    (tmp_path / ".claude.json").write_text(config(*ALICE))
    assert session.read_session_identity(tmp_path) == ALICE
    assert not session.session_identity_drifted(tmp_path, ALICE[0], "")  # an empty org is lenient
    assert session.session_identity_drifted(tmp_path, BOB[0], "org-b")
    assert session.session_identity_drifted(tmp_path, ALICE[0], "org-z")


# ---------------------------------------------------------------- credential reads (macOS Keychain aware)

@pytest.fixture
def mac(monkeypatch, block_real_keychain):
    monkeypatch.setattr(sys, "platform", "darwin")
    monkeypatch.setenv("USER", "tester")
    return block_real_keychain


def test_keychain_item_shadows_the_plaintext_file_and_absence_falls_back(tmp_path, mac):
    profile = tmp_path / "p"
    profile.mkdir()
    (profile / ".credentials.json").write_text("from-file")
    assert session.read_config_dir_credentials(str(profile)) == "from-file"
    mac.data[(session.keychain_service_name(str(profile)), "tester")] = "from-keychain"
    assert session.read_config_dir_credentials(str(profile)) == "from-keychain"
    assert session.read_session_credentials(profile) == "from-keychain"
    assert session.read_config_dir_credentials(str(profile), keychain_service="Claude Code-credentials") == "from-file"
    assert session.read_config_dir_credentials(str(tmp_path / "gone")) is None


def test_strict_keychain_retries_once_then_raises_but_lenient_falls_back(tmp_path, mac, monkeypatch):
    calls = []

    def locked(service, account):
        calls.append(service)
        raise macos_keychain.KeychainError("locked")

    monkeypatch.setattr(macos_keychain, "get_password", locked)
    monkeypatch.setattr(session.time, "sleep", lambda s: None)
    (tmp_path / ".credentials.json").write_text("stale-seed")
    with pytest.raises(CredentialReadError):
        session.read_config_dir_credentials(str(tmp_path), strict_keychain=True)
    assert len(calls) == 2
    assert session.read_config_dir_credentials(str(tmp_path)) == "stale-seed"
    assert session._may_have_credential_material(tmp_path)
    (tmp_path / ".credentials.json").unlink()
    assert session._may_have_credential_material(tmp_path)  # unreadable leans present


def test_no_material_only_when_everything_is_positively_empty(tmp_path, mac):
    assert not session._may_have_credential_material(tmp_path)
    (tmp_path / ".credentials.json").write_text("  ")
    assert not session._may_have_credential_material(tmp_path)


def test_delete_macos_keychain_entry(tmp_path, mac, monkeypatch):
    mac.data[(session.keychain_service_name(str(tmp_path)), "tester")] = "x"
    session.delete_macos_keychain_entry(tmp_path)
    assert not mac.data
    monkeypatch.setattr(sys, "platform", "win32")
    mac.data[("k", "a")] = "x"
    session.delete_macos_keychain_entry(tmp_path)  # no-op off macOS
    assert mac.data


# ---------------------------------------------------------------- restore Remote Control

def write_transcript(root: Path, cwd: Path, lines: list, name="s.jsonl", age=0):
    folder = root / "projects" / session.project_dir_name(cwd)
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / name
    path.write_text("\n".join(lines) + "\n")
    os.utime(path, (time.time() - age,) * 2)
    return path


BRIDGE = json.dumps({"type": "bridge-session", "id": "x"})


def test_project_dir_name_replaces_every_non_alphanumeric(tmp_path):
    name = session.project_dir_name(tmp_path / "a b.c_d")
    assert name.endswith("a-b-c-d") and set(name) <= set("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-")
    assert len(name) == len(os.path.abspath(tmp_path / "a b.c_d"))


def test_remote_control_is_restored_from_the_newest_transcript_of_this_folder(tmp_path):
    cwd, root = tmp_path / "proj", tmp_path / "profile"
    write_transcript(root, cwd, ["not json", BRIDGE])
    assert session.last_session_used_remote_control(root, cwd)
    other = tmp_path / "elsewhere"
    assert session.last_session_used_remote_control(root, other)  # falls back to the newest anywhere
    write_transcript(root, cwd, ['{"type": "user"}'], name="newer.jsonl")
    assert not session.last_session_used_remote_control(root, cwd)


def test_remote_control_flag_rules(tmp_path, monkeypatch):
    cwd, root = tmp_path / "proj", tmp_path / "profile"
    cwd.mkdir()
    monkeypatch.chdir(cwd)
    write_transcript(root, cwd, [BRIDGE])
    assert session.with_restored_rc(["--resume", "1"], root, True) == ["--resume", "1", "--remote-control"]
    assert session.with_restored_rc(["--resume", "1"], root, False) == ["--resume", "1"]
    for present in (["--remote-control"], ["--rc"], ["--rc=x"], ["--remote-control=y"]):
        assert session.with_restored_rc(present, root, True) == present
    root.mkdir(exist_ok=True)
    (root / "settings.json").write_text('{"remoteControlAtStartup": true}')
    assert session.with_restored_rc([], root, True) == []  # claude starts it itself
    (root / "settings.json").write_text("{broken")
    assert session.with_restored_rc([], root, True) == ["--remote-control"]


def test_only_the_head_and_tail_of_a_huge_transcript_are_read(tmp_path):
    cwd, root = tmp_path / "proj", tmp_path / "profile"
    window = session._SCAN_WINDOW
    path = write_transcript(root, cwd, [])
    with open(path, "wb") as f:
        f.write(b"x" * (3 * window))
        f.write(b"\n" + BRIDGE.encode() + b"\n" + b"y" * 10)
    assert session.last_session_used_remote_control(root, cwd)  # inside the tail
    with open(path, "wb") as f:
        f.write(b"x" * window + b"\n")
        f.write(BRIDGE.encode() + b"\n")  # beyond the head window
        f.write(b"y" * (3 * window))
    assert not session.last_session_used_remote_control(root, cwd)


# ---------------------------------------------------------------- bootstrap

def test_first_run_seeds_the_backup_byte_for_byte(sw, temp_home):
    profile, num, email = manager(sw).setup_session("1", share=True)
    assert (num, email) == ("1", ALICE[0])
    assert profile == session.session_dir_for(sw.backup_dir, "1", ALICE[0])
    assert (profile / ".credentials.json").read_bytes() == sw.backups[("1", ALICE[0])].encode()
    cfg = json.loads((profile / ".claude.json").read_text())
    assert cfg["oauthAccount"]["emailAddress"] == ALICE[0] and cfg["hasCompletedOnboarding"] is True and cfg["theme"] == "dark"
    assert sw.consume_calls == [("1", ALICE[0])]
    if sys.platform != "win32":
        assert stat.S_IMODE((profile / ".credentials.json").stat().st_mode) == 0o600
        assert stat.S_IMODE(profile.stat().st_mode) == 0o700


def test_reseed_keeps_the_profiles_own_config_keys(sw, temp_home):
    profile = manager(sw).setup_session("1", share=False)[0]
    cfg = json.loads((profile / ".claude.json").read_text())
    cfg.update(theme="light", projects={"/w": {"hasTrustDialogAccepted": True}})
    (profile / ".claude.json").write_text(json.dumps(cfg))
    (profile / ".credentials.json").unlink()  # e.g. sealed
    manager(sw).setup_session("1", share=False)
    again = json.loads((profile / ".claude.json").read_text())
    assert again["theme"] == "light" and again["projects"] == {"/w": {"hasTrustDialogAccepted": True}}
    assert (profile / ".credentials.json").exists()


def test_a_valid_profile_is_reused_without_lock_refresh_or_writes(sw, temp_home, monkeypatch):
    profile = manager(sw).setup_session("1", share=False)[0]
    before = (profile / ".credentials.json").stat().st_mtime_ns
    sw.consume_calls.clear()

    class NoLock:
        def __init__(self, *a, **k):
            raise AssertionError("the hot path takes no lock")

    monkeypatch.setattr(session, "FileLock", NoLock)
    manager(sw).setup_session("1", share=False)
    assert sw.consume_calls == [] and (profile / ".credentials.json").stat().st_mtime_ns == before


def test_api_key_and_unknown_accounts_are_refused(sw, temp_home):
    sw.accounts["2"]["kind"] = "api_key"
    with pytest.raises(SessionError, match="API-key"):
        manager(sw).setup_session("2", share=True)
    with pytest.raises(AccountNotFoundError):
        manager(sw).setup_session("9", share=True)


def test_stale_profile_is_reseeded_only_while_quiescent(sw, temp_home, monkeypatch):
    profile = manager(sw).setup_session("1", share=False)[0]
    sw.backups[("1", ALICE[0])] = creds("a-new")
    session.mark_session_stale(profile)
    monkeypatch.setattr(session, "profile_is_quiescent", lambda p: False)  # a claude is live in it
    assert "a-new" not in (profile / ".credentials.json").read_text()
    manager(sw).setup_session("1", share=False)
    assert session.is_session_stale(profile) and "a-new" not in (profile / ".credentials.json").read_text()
    monkeypatch.undo()
    monkeypatch.setattr(session.subprocess, "run", fake_claude_status())
    monkeypatch.setattr(session.shutil, "which", lambda name, *a, **k: "claude")
    manager(sw).setup_session("1", share=False)
    assert not session.is_session_stale(profile) and "a-new" in (profile / ".credentials.json").read_text()


def test_a_live_profile_is_never_reseeded_or_deleted(sw, temp_home, monkeypatch):
    profile = manager(sw).setup_session("1", share=False)[0]
    (profile / ".credentials.json").unlink()  # probe now says invalid
    monkeypatch.setattr(session, "profile_is_quiescent", lambda p: False)
    with pytest.raises(SessionError, match="running Claude Code session"):
        manager(sw).setup_session("1", share=False)
    assert profile.exists() and not (profile / ".credentials.json").exists()


def test_failed_validation_cleans_up_only_the_profile(sw, temp_home, monkeypatch):
    def invalid(cmd, env=None, **kwargs):
        return subprocess.CompletedProcess(cmd, 1, stdout="", stderr="not logged in")

    monkeypatch.setattr(session.subprocess, "run", invalid)
    with pytest.raises(SessionError, match="failed validation.*--slot 1"):
        manager(sw).setup_session("1", share=False)
    profile = session.session_dir_for(sw.backup_dir, "1", ALICE[0])
    assert not profile.exists() and not session.is_session_stale(profile)


def test_probe_verdicts(sw, temp_home, monkeypatch):
    profile = manager(sw).setup_session("1", share=False)[0]

    def status(**fields):
        body = {"loggedIn": True, "authMethod": "claude.ai", "email": ALICE[0], "orgId": "org-a", **fields}
        monkeypatch.setattr(session.subprocess, "run", lambda cmd, **kw: subprocess.CompletedProcess(cmd, 0, stdout=json.dumps(body)))
        return session._session_validity(profile, *ALICE)

    assert status() == "valid"
    assert status(email="x@example.com") == "invalid"
    assert status(orgId="org-z") == "invalid"
    assert status(orgId=None) == "valid"  # lenient when either side has no org
    assert status(authMethod="api_key") == "invalid"
    assert status(loggedIn="true") == "invalid"

    def raising(exc):
        def run(*a, **k):
            raise exc

        monkeypatch.setattr(session.subprocess, "run", run)
        return session._session_validity(profile, *ALICE), session._session_verdict(profile, *ALICE)

    assert raising(subprocess.TimeoutExpired("claude", 10)) == ("unknown", "valid")  # material present, no drift
    (profile / ".credentials.json").unlink()
    assert raising(subprocess.TimeoutExpired("claude", 10)) == ("unknown", "unknown")
    assert raising(FileNotFoundError()) == ("unreachable", "unreachable")
    monkeypatch.setattr(session.subprocess, "run", lambda cmd, **kw: subprocess.CompletedProcess(cmd, 0, stdout="[1]"))
    assert session._session_validity(profile, *ALICE) == "unknown"
    assert session._session_validity(profile / "nope", *ALICE) == "invalid"


def test_probe_drops_auth_overrides_and_points_at_the_profile(sw, temp_home, monkeypatch):
    seen = {}

    def spy(cmd, env=None, **kw):
        seen.update(cmd=cmd, env=env, **kw)
        return subprocess.CompletedProcess(cmd, 1, stdout="")

    monkeypatch.setattr(session.subprocess, "run", spy)
    monkeypatch.setenv("ANTHROPIC_API_KEY", "synthetic")
    monkeypatch.setattr(session.shutil, "which", lambda name, *a, **k: r"C:\bin\claude.cmd")
    (temp_home / "p").mkdir()
    session._session_validity(temp_home / "p", *ALICE)
    assert seen["cmd"] == [r"C:\bin\claude.cmd", "auth", "status", "--json"] and seen["timeout"] == 10
    assert "ANTHROPIC_API_KEY" not in seen["env"] and seen["env"]["CLAUDE_CONFIG_DIR"] == str(temp_home / "p")


def test_refresh_before_seeding(sw, temp_home):
    from claude_swap.oauth import RefreshOutcome

    sw.consume_result = RefreshOutcome(None, "transient")
    manager(sw).setup_session("1", share=False)  # warns and continues
    assert sw.consume_calls
    sw.consume_calls.clear()
    sw.backups[("2", BOB[0])] = json.dumps({"claudeAiOauth": {"accessToken": "setup-token-only"}})
    manager(sw).setup_session("2", share=False)
    assert sw.consume_calls == []  # no refresh token: nothing to rotate
    session.invalidate_profile(session.session_dir_for(sw.backup_dir, "1", ALICE[0]))
    for stashed, text in ((True, "stashed"), (False, "neither stored nor stashed")):
        sw.consume_result = RefreshOutcome(creds("spent"), "consume-gate-unpersisted", stashed=stashed)
        with pytest.raises(SessionError, match=text):
            manager(sw).setup_session("1", share=False)
    assert not (session.session_dir_for(sw.backup_dir, "1", ALICE[0]) / ".credentials.json").exists()  # nothing seeded


def test_no_refresh_under_a_peer_or_live_claude(sw, temp_home, monkeypatch):
    profile = session.session_dir_for(sw.backup_dir, "1", ALICE[0])
    monkeypatch.setattr(session, "profile_is_quiescent", lambda p: False)
    monkeypatch.setattr(session.SessionManager, "_seed", lambda self, *a: None)
    monkeypatch.setattr(session, "_session_verdict", lambda *a: "valid")
    sw.backups[("1", ALICE[0])] = creds("z")
    profile.mkdir(parents=True)
    session.SessionManager(sw)._refresh_before_lock("1", ALICE[0], profile)
    assert sw.consume_calls == []


def test_missing_stored_login_is_reported_with_the_remedy(sw, temp_home):
    del sw.backups[("1", ALICE[0])]
    with pytest.raises(SessionError, match="no stored credentials.*--slot 1"):
        manager(sw).setup_session("1", share=False)
    sw.backups[("1", ALICE[0])] = creds("a")
    del sw.configs[("1", ALICE[0])]
    with pytest.raises(SessionError, match="no stored config backup"):
        manager(sw).setup_session("1", share=False)


# ---------------------------------------------------------------- sharing (copy mode: the Windows path works everywhere)

@pytest.fixture
def win(sw):
    sw.platform = Platform.WINDOWS
    return sw


def test_customizations_are_mirrored_pruned_and_never_overwrite_user_files(win, temp_home):
    default = temp_home / ".claude"
    (default / "settings.json").write_text('{"a": 1}')
    (default / "skills").mkdir()
    (default / "skills" / "s.md").write_text("skill")
    profile = manager(win).setup_session("1", share=True)[0]
    assert (profile / "settings.json").read_text() == '{"a": 1}' and (profile / "skills" / "s.md").read_text() == "skill"
    manifest = json.loads((profile / ".cswap-shared.json").read_text())
    assert manifest == {"items": ["settings.json", "skills"], "mode": "copy"}

    (default / "settings.json").write_text('{"a": 2}')
    manager(win).setup_session("1", share=True)
    assert (profile / "settings.json").read_text() == '{"a": 2}'

    (default / "skills" / "s.md").unlink()
    (default / "skills").rmdir()
    manager(win).setup_session("1", share=True)  # source vanished: our copy goes
    assert not (profile / "skills").exists()

    (profile / "keybindings.json").write_text("mine")
    (default / "keybindings.json").write_text("theirs")
    manager(win).setup_session("1", share=True)
    assert (profile / "keybindings.json").read_text() == "mine"
    manager(win).setup_session("1", share=False)  # --no-share removes only what the manifest lists
    assert not (profile / "settings.json").exists() and (profile / "keybindings.json").read_text() == "mine"
    assert not (profile / ".cswap-shared.json").exists()


def test_history_is_never_shared_on_windows(win, temp_home):
    (temp_home / ".claude" / "history.jsonl").write_text("x\n")
    profile = manager(win).setup_session("1", share=True, share_history=True)[0]
    assert not (profile / "history.jsonl").exists()


@pytest.mark.skipif(sys.platform == "win32", reason="symlinks need privileges on Windows")
def test_history_is_linked_and_merged_on_posix(sw, temp_home, monkeypatch):
    sw.platform = Platform.MACOS
    monkeypatch.setattr(sys, "platform", "linux")  # keep the macOS Keychain branches out of this test
    default = temp_home / ".claude"
    (default / "history.jsonl").write_text("one\ntwo\n")
    profile = manager(sw).setup_session("1", share=True)[0]
    (profile / "history.jsonl").write_text("two\nmine\n")  # the profile grew its own history
    (profile / "projects").mkdir()
    (profile / "projects" / "p.jsonl").write_text("own")
    manager(sw).setup_session("1", share=True, share_history=True)
    assert (profile / "history.jsonl").is_symlink() and (profile / "projects").is_symlink()
    assert (default / "history.jsonl").read_text() == "one\ntwo\nmine\n" and (default / "projects" / "p.jsonl").read_text() == "own"
    manager(sw).setup_session("1", share=True, share_history=False)
    assert not (profile / "history.jsonl").exists()


def test_mcp_servers_mirror_with_a_one_time_stash(win, temp_home):
    default_config = temp_home / ".claude.json"
    default_config.write_text(json.dumps({"mcpServers": {"a": {"command": "x"}}, "other": 1}))
    profile = manager(win).setup_session("1", share=True)[0]
    cfg = json.loads((profile / ".claude.json").read_text())
    assert cfg["mcpServers"] == {"a": {"command": "x"}} and "other" not in cfg and cfg["oauthAccount"]
    assert (profile / session.MCP_MARKER).exists() and not (profile / session.MCP_STASH).exists()

    default_config.write_text(json.dumps({"mcpServers": {"a": {"command": "y"}, "b": {}}}))
    manager(win).setup_session("1", share=True)
    assert json.loads((profile / ".claude.json").read_text())["mcpServers"] == {"a": {"command": "y"}, "b": {}}
    default_config.write_text(json.dumps({"theme": "dark"}))  # readable file without the key: the mirror empties
    manager(win).setup_session("1", share=True)
    assert "mcpServers" not in json.loads((profile / ".claude.json").read_text())
    default_config.write_text("{corrupt")  # unreadable source: leave the profile alone
    default_config.write_text(json.dumps({"mcpServers": {"keep": {}}}))
    manager(win).setup_session("1", share=True)
    default_config.write_text("{corrupt")
    manager(win).setup_session("1", share=True)
    assert json.loads((profile / ".claude.json").read_text())["mcpServers"] == {"keep": {}}


def test_first_mcp_adoption_stashes_session_local_servers_once(win, temp_home):
    (temp_home / ".claude.json").write_text(json.dumps({"mcpServers": {"shared": {}}}))
    profile = session.session_dir_for(win.backup_dir, "1", ALICE[0])
    manager(win).setup_session("1", share=False)
    cfg = json.loads((profile / ".claude.json").read_text())
    cfg["mcpServers"] = {"local": {"command": "mine"}, "shared": {}}
    (profile / ".claude.json").write_text(json.dumps(cfg))
    manager(win).setup_session("1", share=False)  # never adopted: left alone
    assert "local" in json.loads((profile / ".claude.json").read_text())["mcpServers"]
    manager(win).setup_session("1", share=True)
    stash = json.loads((profile / session.MCP_STASH).read_text())
    assert stash == {"schemaVersion": 1, "mcpServers": {"local": {"command": "mine"}}}
    assert json.loads((profile / ".claude.json").read_text())["mcpServers"] == {"shared": {}}
    manager(win).setup_session("1", share=False)  # after adoption --no-share removes the key
    assert "mcpServers" not in json.loads((profile / ".claude.json").read_text())


def test_an_invalid_stash_blocks_the_mcp_reset(win, temp_home):
    (temp_home / ".claude.json").write_text(json.dumps({"mcpServers": {"shared": {}}}))
    profile = manager(win).setup_session("1", share=False)[0]
    cfg = json.loads((profile / ".claude.json").read_text())
    cfg["mcpServers"] = {"local": {}}
    (profile / ".claude.json").write_text(json.dumps(cfg))
    (profile / session.MCP_STASH).mkdir()  # a squatter
    manager(win).setup_session("1", share=True)
    assert json.loads((profile / ".claude.json").read_text())["mcpServers"] == {"local": {}}
    assert not (profile / session.MCP_MARKER).exists()


def test_folder_trust_carries_over_from_the_default_profile_or_a_sibling(win, temp_home, monkeypatch, tmp_path):
    work = tmp_path / "work" / "sub"
    work.mkdir(parents=True)
    monkeypatch.chdir(work)
    parent = os.path.abspath(work.parent).replace("\\", "/")
    (temp_home / ".claude.json").write_text(json.dumps({"projects": {parent: {"hasTrustDialogAccepted": True}}}))
    profile = manager(win).setup_session("1", share=True)[0]
    key = os.path.abspath(work).replace("\\", "/")
    assert json.loads((profile / ".claude.json").read_text())["projects"][key]["hasTrustDialogAccepted"] is True

    (temp_home / ".claude.json").write_text("{}")
    other = manager(win).setup_session("2", share=True)[0]  # trusted by the sibling profile now
    assert json.loads((other / ".claude.json").read_text())["projects"][key]["hasTrustDialogAccepted"] is True
    unrelated = tmp_path / "unrelated"
    unrelated.mkdir()
    monkeypatch.chdir(unrelated)
    manager(win).setup_session("1", share=True)
    assert str(unrelated).replace("\\", "/") not in json.loads((profile / ".claude.json").read_text())["projects"]
