"""paths, fsutil, locking, models, mappings, logging: synthetic data in temp dirs only."""

import logging
import os
import stat
import subprocess
import sys
import textwrap
from pathlib import Path
from types import SimpleNamespace

import pytest

from claude_swap import fsutil, logging_config, paths
from claude_swap.exceptions import ClaudeCodeLockTimeout, ClaudeSwitchError, LockError
from claude_swap.locking import FileLock
from claude_swap.mappings import SCHEMA_VERSION, MappingStore, normalize_path
from claude_swap.models import Platform, get_timestamp, normalize_alias


# ---------------------------------------------------------------- paths

def test_config_home_default_override_and_empty(temp_home, monkeypatch, tmp_path):
    assert paths.get_claude_config_home() == temp_home / ".claude"
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(tmp_path / "alt"))
    assert paths.get_claude_config_home() == tmp_path / "alt"
    assert paths.get_default_claude_config_home() == temp_home / ".claude"
    assert paths.get_credentials_path() == tmp_path / "alt" / ".credentials.json"
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", "")
    assert paths.get_claude_config_home() == temp_home / ".claude"


def test_global_config_default_and_env(temp_home, monkeypatch, tmp_path):
    assert paths.get_global_config_path() == temp_home / ".claude.json"
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(tmp_path / "alt"))
    assert paths.get_global_config_path() == tmp_path / "alt" / ".claude.json"
    assert paths.get_default_global_config_path() == temp_home / ".claude.json"


def test_pick_global_config_rules(tmp_path):
    legacy, modern = tmp_path / ".config.json", tmp_path / ".claude.json"
    assert paths._pick_global_config(legacy, modern) == modern  # unstattable
    legacy.write_text("{}")
    assert paths._pick_global_config(legacy, modern) == legacy  # non-empty wins
    legacy.write_text("")
    assert paths._pick_global_config(legacy, modern) == legacy  # empty, writable, modern absent
    modern.write_text("{}")
    assert paths._pick_global_config(legacy, modern) == modern  # modern exists now
    os.chmod(legacy, stat.S_IREAD)
    modern.unlink()
    assert paths._pick_global_config(legacy, modern) == modern  # read-only empty loses
    os.chmod(legacy, stat.S_IWRITE | stat.S_IREAD)
    legacy.unlink()
    legacy.mkdir()
    assert paths._pick_global_config(legacy, modern) == modern  # a directory loses


def test_backup_root(temp_home):
    assert paths.get_backup_root() == temp_home / ".claude-swap-backup"
    assert not paths.get_backup_root().exists()


# ---------------------------------------------------------------- fsutil

def _contention(code):
    error = PermissionError("busy")
    error.winerror = code
    return error


@pytest.fixture
def windows(monkeypatch):
    monkeypatch.setattr(fsutil, "sys", SimpleNamespace(platform="win32"))
    sleeps = []
    monkeypatch.setattr(fsutil.time, "sleep", sleeps.append)
    return sleeps


@pytest.mark.parametrize("code", [5, 32, 33])
def test_replace_retries_windows_contention(windows, monkeypatch, code):
    calls = []

    def replace(src, dst):
        calls.append(1)
        if len(calls) < 3:
            raise _contention(code)

    monkeypatch.setattr(fsutil.os, "replace", replace)
    fsutil.replace_with_retry("a", "b")
    assert len(calls) == 3
    assert windows == [0.002, 0.004]


def test_retry_budget_exhaustion_reraises_and_delay_is_capped(windows, monkeypatch):
    def replace(src, dst):
        raise _contention(32)

    monkeypatch.setattr(fsutil.os, "replace", replace)
    with pytest.raises(PermissionError):
        fsutil.replace_with_retry("a", "b", attempts=12)
    assert max(windows) == 0.25 and len(windows) == 11


def test_other_errors_and_posix_do_not_retry(windows, monkeypatch):
    calls = []

    def replace(src, dst):
        calls.append(1)
        raise FileNotFoundError("gone")

    monkeypatch.setattr(fsutil.os, "replace", replace)
    with pytest.raises(FileNotFoundError):
        fsutil.replace_with_retry("a", "b")
    monkeypatch.setattr(fsutil, "sys", SimpleNamespace(platform="darwin"))
    monkeypatch.setattr(fsutil.os, "replace", lambda s, d: calls.append(2) or (_ for _ in ()).throw(_contention(32)))
    with pytest.raises(PermissionError):
        fsutil.replace_with_retry("a", "b")
    assert calls == [1, 2]


def test_read_helper_retries_and_validates_attempts(windows, tmp_path, monkeypatch):
    target = tmp_path / "f.txt"
    target.write_text("héllo", encoding="utf-8")
    real = Path.read_text
    seen = []

    def flaky(self, *a, **k):
        seen.append(1)
        if len(seen) == 1:
            raise _contention(33)
        return real(self, *a, **k)

    monkeypatch.setattr(Path, "read_text", flaky)
    assert fsutil.read_text_with_retry(target) == "héllo"
    for helper in (fsutil.read_text_with_retry, fsutil.replace_with_retry):
        with pytest.raises(ValueError):
            helper(target, attempts=0) if helper is fsutil.read_text_with_retry else helper(target, target, attempts=0)


def test_atomic_write_text_through_symlink(tmp_path):
    real = tmp_path / "real" / "data.json"
    real.parent.mkdir()
    real.write_text("old")
    link = tmp_path / "link.json"
    try:
        link.symlink_to(real)
    except OSError:
        pytest.skip("symlinks unavailable")
    fsutil.atomic_write_text(link, "new", prefix=".x-")
    assert link.is_symlink() and real.read_text() == "new"
    assert not [p for p in real.parent.iterdir() if p.suffix == ".tmp"]


# ---------------------------------------------------------------- locking

def test_filelock_basic_cycle(tmp_path):
    path = tmp_path / "deep" / "x.lock"
    first, second = FileLock(path, timeout=0.2), FileLock(path, timeout=0.2)
    assert first.acquire() and path.exists()
    assert second.acquire() is False  # not re-entrant across objects
    first.release()
    first.release()  # harmless
    assert second.acquire() is True
    second.release()


def test_filelock_context_manager_raises_lock_error(tmp_path):
    path = tmp_path / "x.lock"
    with FileLock(path, timeout=0) as held:
        assert held.lock_path == path
        with pytest.raises(LockError, match="another instance"):
            with FileLock(path, timeout=0.1):
                pass
    with FileLock(path, timeout=0):
        pass


def test_filelock_blocks_other_process_and_frees_on_exit(tmp_path):
    path = tmp_path / "x.lock"
    script = textwrap.dedent(f"""
        import sys, time
        sys.path.insert(0, {str(Path(paths.__file__).parent.parent)!r})
        from claude_swap.locking import FileLock
        lock = FileLock({str(path)!r}, timeout=0)
        assert lock.acquire()
        print("held", flush=True)
        time.sleep(30)
    """)
    child = subprocess.Popen([sys.executable, "-c", script], stdout=subprocess.PIPE, text=True)
    try:
        assert child.stdout.readline().strip() == "held"
        assert FileLock(path, timeout=0).acquire() is False
    finally:
        child.kill()
        child.wait()
    freed = FileLock(path, timeout=5)
    assert freed.acquire()
    freed.release()


# ---------------------------------------------------------------- models

def test_timestamp_shape():
    assert len(get_timestamp()) == 20 and get_timestamp().endswith("Z")


def test_alias_rules():
    assert normalize_alias("  Work.Main_1 ") == "work.main_1"
    for bad in ("", "  ", "123", "-x", "a b", "é", "a/b"):
        with pytest.raises(ValueError):
            normalize_alias(bad)


def test_platform_detect(monkeypatch):
    for value, expected in (("darwin", Platform.MACOS), ("win32", Platform.WINDOWS), ("linux", Platform.OTHER)):
        monkeypatch.setattr(sys, "platform", value)
        assert Platform.detect() is expected


def test_exception_hierarchy():
    assert issubclass(ClaudeCodeLockTimeout, LockError) and issubclass(LockError, ClaudeSwitchError)


# ---------------------------------------------------------------- mappings

def test_mapping_round_trip_resolve_and_prune(tmp_path):
    store = MappingStore(tmp_path / "store")
    project = tmp_path / "proj"
    (project / "sub" / "deep").mkdir(parents=True)
    (tmp_path / "proj-other").mkdir()
    assert store.load() == {} and store.get(project) is None
    store.set(project, "a@example.com", "")
    store.set(project / "sub", "b@example.com", "org-1")
    assert store.get(project)["email"] == "a@example.com"
    assert store.resolve(project / "sub" / "deep")[1]["email"] == "b@example.com"  # longest ancestor
    assert store.resolve(project)[1]["email"] == "a@example.com"
    assert store.resolve(tmp_path / "proj-other") is None  # sibling sharing a string prefix
    store.set(project, "c@example.com", "")  # overwrite
    assert store.get(project)["email"] == "c@example.com"
    assert store.prune_account("b@example.com", "org-1") == 1
    assert store.prune_account("c@example.com", None) == 1  # empty and None orgs compare equal
    assert store.remove(project) is False
    assert store.load() == {}


def test_mapping_file_shape_and_tolerance(tmp_path):
    store = MappingStore(tmp_path)
    store.set(tmp_path / "p", "a@example.com", "")
    import json
    data = json.loads(store.path.read_text())
    assert data["schemaVersion"] == SCHEMA_VERSION == 1
    entry = data["mappings"][normalize_path(tmp_path / "p")]
    assert entry["organizationUuid"] == "" and entry["added"].endswith("Z")
    for junk in ("not json", "[]", '{"mappings": []}'):
        store.path.write_text(junk)
        assert store.load() == {}


def test_normalize_path_expands_home_and_folds_case(temp_home):
    expected = os.path.normcase(str((temp_home / "x").resolve()))
    assert normalize_path("~/x") == expected


# ---------------------------------------------------------------- logging

def test_logging_is_lazy_and_not_duplicated(tmp_path):
    log_dir = tmp_path / "store"
    logger = logging_config.setup_logging(log_dir)
    logger = logging_config.setup_logging(log_dir)
    assert len(logger.handlers) == 1 and not log_dir.exists()
    handler = logger.handlers[0]
    assert (handler.maxBytes, handler.backupCount) == (1024 * 1024, 3)
    logger.info("hello")
    assert "INFO - hello" in (log_dir / "claude-swap.log").read_text()
    debug = logging_config.setup_logging(log_dir, debug=True)
    assert debug.level == logging.DEBUG and len(debug.handlers) == 2
    logging_config.setup_logging(log_dir)
    for h in list(logger.handlers):
        logger.removeHandler(h)
        h.close()
