"""macos_keychain (fake subprocess), claude_locks and process_detection."""

import json
import os
import shlex
import subprocess
import sys
import time
from pathlib import Path
from types import SimpleNamespace

import pytest

from claude_swap import claude_locks as cl
from claude_swap import macos_keychain as kc
from claude_swap import process_detection as pd
from claude_swap.exceptions import ClaudeCodeLockTimeout


# ---------------------------------------------------------------- macos_keychain

@pytest.fixture
def security(monkeypatch):
    """Real wrapper functions over a recorded fake `subprocess.run`."""
    monkeypatch.undo()  # drop the autouse in-memory Keychain: these tests drive the real wrapper
    calls, reply = [], {"value": SimpleNamespace(returncode=0, stdout="", stderr="")}

    def run(argv, **kwargs):
        calls.append((argv, kwargs))
        outcome = reply["value"]
        if isinstance(outcome, BaseException):
            raise outcome
        return outcome

    monkeypatch.setattr(kc.subprocess, "run", run)
    return SimpleNamespace(calls=calls, reply=reply)


def answer(security, rc=0, out="", err=""):
    security.reply["value"] = SimpleNamespace(returncode=rc, stdout=out, stderr=err)


@pytest.mark.no_keychain_fake
def test_get_password_cases(security):
    answer(security, 0, "secret\n\n")
    assert kc.get_password("svc", "acct") == "secret\n"  # exactly one newline stripped
    argv, kwargs = security.calls[-1]
    assert argv == [kc._SECURITY, "find-generic-password", "-a", "acct", "-w", "-s", "svc"]
    assert kwargs["timeout"] == 5 and kc._SECURITY == "/usr/bin/security"
    answer(security, 44)
    assert kc.get_password("svc", "acct") is None
    answer(security, 1, err=" boom \n")
    with pytest.raises(kc.KeychainError, match="rc 1.*boom"):
        kc.get_password("svc", "acct")
    security.reply["value"] = subprocess.TimeoutExpired("security", 5)
    with pytest.raises(kc.KeychainError):
        kc.get_password("svc", "acct")


@pytest.mark.no_keychain_fake
def test_set_password_uses_stdin_with_hex_and_quoting(security):
    kc.set_password('my "svc"', "ac\\ct", "p@ss word")
    argv, kwargs = security.calls[-1]
    assert argv == [kc._SECURITY, "-i"]
    tokens = shlex.split(kwargs["input"])
    assert tokens[:2] == ["add-generic-password", "-U"]
    assert tokens[tokens.index("-s") + 1] == 'my "svc"' and tokens[tokens.index("-a") + 1] == "ac\\ct"
    assert bytes.fromhex(tokens[tokens.index("-X") + 1]).decode() == "p@ss word"
    assert "p@ss" not in " ".join(argv)


@pytest.mark.no_keychain_fake
def test_set_password_falls_back_to_argv_above_the_limit(security):
    kc.set_password("svc", "acct", "x" * kc.SECURITY_STDIN_LINE_LIMIT)
    argv, kwargs = security.calls[-1]
    assert argv[:2] == [kc._SECURITY, "add-generic-password"] and "input" not in kwargs
    assert argv[argv.index("-X") + 1] == ("x" * kc.SECURITY_STDIN_LINE_LIMIT).encode().hex()


@pytest.mark.no_keychain_fake
def test_set_and_delete_failures(security):
    answer(security, 1, err="denied")
    with pytest.raises(kc.KeychainError):
        kc.set_password("s", "a", "v")
    with pytest.raises(kc.KeychainError):
        kc.delete_password("s", "a")
    for rc in (0, 44):
        answer(security, rc)
        kc.delete_password("s", "a")
    security.reply["value"] = subprocess.TimeoutExpired("security", 5)
    with pytest.raises(kc.KeychainError):
        kc.set_password("s", "a", "v")


def test_account_name_falls_back(monkeypatch):
    monkeypatch.setenv("USER", "someone")
    assert kc.keychain_account_name() == "someone"
    monkeypatch.setenv("USER", "")
    monkeypatch.setitem(sys.modules, "pwd", SimpleNamespace(getpwuid=lambda uid: SimpleNamespace(pw_name="osuser")))
    monkeypatch.setattr(os, "geteuid", lambda: 1, raising=False)
    assert kc.keychain_account_name() == "osuser"
    monkeypatch.setitem(sys.modules, "pwd", None)  # import fails
    assert kc.keychain_account_name() == "claude-code-user"


# ---------------------------------------------------------------- claude_locks

@pytest.fixture
def quick(monkeypatch):
    monkeypatch.setattr(cl, "DEFAULT_TIMEOUT_S", 0.5)
    monkeypatch.setattr(cl.random, "uniform", lambda a, b: 0.01)


def test_lock_dir_locations(temp_home, monkeypatch, tmp_path):
    assert cl.credentials_lock_dir() == temp_home / ".claude.lock"
    assert cl.oauth_refresh_lock_dir() == temp_home / ".claude" / ".oauth_refresh.lock"
    assert cl.config_lock_dir() == temp_home / ".claude.json.lock"
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(tmp_path / "prof"))
    assert cl.credentials_lock_dir() == tmp_path / "prof.lock"
    assert cl.config_lock_dir() == tmp_path / "prof" / ".claude.json.lock"


def test_proper_lockfile_acquire_release_and_missing_parent(tmp_path):
    lock = tmp_path / "a" / "b.lock"
    with cl.proper_lockfile(lock):
        assert lock.is_dir()
    assert not lock.exists()


def test_contention_times_out(tmp_path, quick):
    lock = tmp_path / "x.lock"
    with cl.proper_lockfile(lock):
        with pytest.raises(ClaudeCodeLockTimeout, match="refreshing"):
            with cl.proper_lockfile(lock, timeout=0.2):
                pass


def test_stale_lock_is_taken_over(tmp_path, quick):
    lock = tmp_path / "x.lock"
    lock.mkdir()
    old = time.time() - 120
    os.utime(lock, (old, old))
    with cl.proper_lockfile(lock, staleness=60):
        assert time.time() - lock.stat().st_mtime < 5
    with pytest.raises(ClaudeCodeLockTimeout):  # fresh dir is respected
        lock.mkdir()
        with cl.proper_lockfile(lock, timeout=0.1, staleness=60):
            pass


def test_release_tolerates_stolen_lock_and_toucher_refreshes(tmp_path, monkeypatch):
    monkeypatch.setattr(cl, "TOUCH_INTERVAL_S", 0.05)
    lock = tmp_path / "x.lock"
    with cl.proper_lockfile(lock):
        old = time.time() - 100
        os.utime(lock, (old, old))
        deadline = time.time() + 5
        while time.time() - lock.stat().st_mtime > 10 and time.time() < deadline:
            time.sleep(0.05)
        assert time.time() - lock.stat().st_mtime < 10
        lock.rmdir()  # stolen
    assert not lock.exists()


def test_credentials_lock_takes_both_and_releases_in_reverse(temp_home, quick):
    primary, legacy = cl.oauth_refresh_lock_dir(), cl.credentials_lock_dir()
    with cl.claude_credentials_lock():
        assert primary.is_dir() and legacy.is_dir()
    assert not primary.exists() and not legacy.exists()


def test_credentials_lock_contention_rules(temp_home, quick):
    primary, legacy = cl.oauth_refresh_lock_dir(), cl.credentials_lock_dir()
    primary.mkdir()
    with pytest.raises(ClaudeCodeLockTimeout):
        with cl.claude_credentials_lock(timeout=0.1):
            pass
    assert not legacy.exists()  # never touched
    primary.rmdir()
    legacy.mkdir()
    with pytest.raises(ClaudeCodeLockTimeout):
        with cl.claude_credentials_lock(timeout=0.1):
            pass
    assert not primary.exists()  # released


def test_credentials_lock_uses_staleness_60_and_profile_pair(temp_home, tmp_path, quick):
    profile = tmp_path / "prof"
    (profile / ".oauth_refresh.lock").mkdir(parents=True)
    old = time.time() - 30  # older than the config staleness (10 s), younger than 60 s
    os.utime(profile / ".oauth_refresh.lock", (old, old))
    with pytest.raises(ClaudeCodeLockTimeout):
        with cl.claude_credentials_lock(timeout=0.1, config_home=profile):
            pass
    old = time.time() - 90
    os.utime(profile / ".oauth_refresh.lock", (old, old))
    with cl.claude_credentials_lock(timeout=0.5, config_home=profile):
        assert (tmp_path / "prof.lock").is_dir()
    assert not cl.credentials_lock_dir().exists()


def test_config_lock_is_stale_after_10s(temp_home, quick):
    lock = cl.config_lock_dir()
    lock.mkdir()
    old = time.time() - 30
    os.utime(lock, (old, old))
    with cl.claude_config_lock(timeout=0.5):
        assert lock.is_dir()


# ---------------------------------------------------------------- process_detection

def test_is_pid_alive_basics():
    assert pd.is_pid_alive(os.getpid())
    for bad in (0, 1, -5):
        assert pd.is_pid_alive(bad) is False
    child = subprocess.Popen([sys.executable, "-c", "pass"])
    child.wait()
    assert pd.is_pid_alive(child.pid) is False  # exited, even though we still hold its handle


def test_is_pid_alive_posix_permission_counts_as_alive(monkeypatch):
    monkeypatch.setattr(pd, "sys", SimpleNamespace(platform="linux"))
    monkeypatch.setattr(pd.os, "kill", lambda pid, sig: (_ for _ in ()).throw(PermissionError()))
    assert pd.is_pid_alive(4242) is True
    monkeypatch.setattr(pd.os, "kill", lambda pid, sig: (_ for _ in ()).throw(ProcessLookupError()))
    assert pd.is_pid_alive(4242) is False


def test_lstart_parsing():
    assert pd._parse_lstart("Wed Sep  2 20:35:59 2026") == 1788381359.0
    for junk in ("", "garbage", "Wed Foo  2 20:35:59 2026", "Wed Sep 2 25:99 2026"):
        assert pd._parse_lstart(junk) is None


def test_pid_matches_record_rules(monkeypatch):
    assert pd.pid_matches_record(4242, None) and pd.pid_matches_record(4242, "")
    stamp = "Wed Sep  2 20:35:59 2026"
    recorded = pd._parse_lstart(stamp)
    monkeypatch.setattr(pd, "process_started_at", lambda pid: recorded + 30)
    assert pd.pid_matches_record(4242, stamp)  # inside the slack
    monkeypatch.setattr(pd, "process_started_at", lambda pid: recorded + 10_000)
    monkeypatch.setattr(pd, "process_is_claude", lambda pid: False)
    assert not pd.pid_matches_record(4242, stamp)  # recycled
    monkeypatch.setattr(pd, "process_is_claude", lambda pid: True)
    assert pd.pid_matches_record(4242, stamp)
    monkeypatch.setattr(pd, "process_started_at", lambda pid: None)
    assert pd.pid_matches_record(4242, stamp) and pd.pid_matches_record(4242, "not a date")


def test_filetime_stamp_within_two_seconds(monkeypatch):
    monkeypatch.setattr(pd, "sys", SimpleNamespace(platform="win32"))
    monkeypatch.setattr(pd, "process_created", lambda pid: 134_000_000_000_000_000)
    assert pd.pid_matches_record(1234, "134000000010000000")  # 1 s apart
    assert not pd.pid_matches_record(1234, "134000000050000000")  # 5 s apart
    monkeypatch.setattr(pd, "process_created", lambda pid: None)
    assert pd.pid_matches_record(1234, "134000000050000000")  # unknowable passes


@pytest.fixture
def sessions_dir(temp_home):
    directory = temp_home / ".claude" / "sessions"
    directory.mkdir()
    return directory


def record(pid, **over):
    base = {"pid": pid, "sessionId": "s-1", "cwd": "C:/w", "startedAt": 1_700_000_000_000,
            "kind": "interactive", "entrypoint": "cli"}
    return json.dumps({**base, **over})


def test_scan_missing_dir_and_non_directory(temp_home):
    assert pd.scan_sessions() == ([], 0)
    (temp_home / ".claude" / "sessions").write_text("x")
    with pytest.raises(OSError):
        pd.scan_sessions()


def test_scan_lists_live_skips_dead_and_counts_bad_records(sessions_dir):
    (sessions_dir / f"{os.getpid()}.json").write_text(record(os.getpid(), status="busy"))
    dead = subprocess.Popen([sys.executable, "-c", "pass"])
    dead.wait()
    (sessions_dir / f"{dead.pid}.json").write_text(record(dead.pid))
    bad = {
        "100.json": "{nope", "101.json": "[]", "102.json": record(102, sessionId=5),
        "103.json": record(2**40), "104.json": "[" * 100_000, "105.json": b"\xff\xfe\x00bad",
    }
    for name, body in bad.items():
        (sessions_dir / name).write_bytes(body if isinstance(body, bytes) else body.encode())
    sessions, unreadable = pd.scan_sessions()
    assert [s.pid for s in sessions] == [os.getpid()] and unreadable == len(bad)
    assert sessions[0].status == "busy" and sessions[0].session_id == "s-1"
    assert pd.list_sessions() == sessions


def test_unstamped_vs_mismatched_record(sessions_dir, monkeypatch):
    (sessions_dir / f"{os.getpid()}.json").write_text(record(os.getpid(), procStart="Wed Sep  2 20:35:59 2026"))
    monkeypatch.setattr(pd, "process_started_at", lambda pid: pd._parse_lstart("Wed Sep  2 20:35:59 2026") + 99999)
    monkeypatch.setattr(pd, "process_is_claude", lambda pid: False)
    assert pd.scan_sessions() == ([], 0)


def test_keyed_session_without_record(sessions_dir):
    key = sessions_dir / f"{os.getpid()}.abc123.key"
    key.write_text("")
    future = time.time() + 600  # key written after the process started
    os.utime(key, (future, future))
    (found,), unreadable = pd.scan_sessions()
    assert (found.pid, found.session_id, found.cwd, found.started_at) == (os.getpid(), "", "", 0)
    assert (found.kind, found.entrypoint, unreadable) == ("interactive", "cli", 0)
    past = time.time() - 86_400  # process started long after this key: not the same claude
    os.utime(key, (past, past))
    if pd._started_epoch(os.getpid()) is not None:
        assert pd.scan_sessions() == ([], 0)
    (sessions_dir / f"{os.getpid()}.json").write_text(record(os.getpid()))
    assert len(pd.scan_sessions()[0]) == 1  # record present: the key adds nothing


def test_ide_lockfiles_only_live(temp_home):
    ide = temp_home / ".claude" / "ide"
    ide.mkdir()
    (ide / "5001.lock").write_text(json.dumps({"pid": os.getpid(), "workspaceFolders": ["C:/w"]}))
    (ide / "5002.lock").write_text(json.dumps({"pid": 2**30, "ideName": "Dead"}))
    (ide / "5003.lock").write_text("{broken")
    (ide / "notes.txt").write_text("")
    (instance,) = pd.list_ide_instances()
    assert (instance.port, instance.pid, instance.ide_name, instance.workspace_folders) == \
        (5001, os.getpid(), "Unknown IDE", ["C:/w"])
    sessions, ides = pd.get_running_instances()
    assert sessions == [] and len(ides) == 1


@pytest.mark.skipif(sys.platform != "win32", reason="FILETIME")
def test_process_created_is_filetime_on_windows():
    created = pd.process_created(os.getpid())
    assert isinstance(created, int) and created > 130_000_000_000_000_000
