"""Shared fixtures: every test runs against a throwaway home, an in-memory Keychain and no network.

Nothing here touches the real stores (~/.claude*, ~/.claude-swap-backup, Keychain, %LOCALAPPDATA%\\Shiftbar).
"""

from __future__ import annotations

import os
import sys
from pathlib import Path

import pytest

# ---------------------------------------------------------------- guard against touching the real profile

_REAL_HOME = Path.home()
_GUARDED_DIRS = [_REAL_HOME / name for name in (".claude", ".claude-swap-backup", ".codex", ".grok", ".gemini")]
if os.environ.get("LOCALAPPDATA"):
    _GUARDED_DIRS.append(Path(os.environ["LOCALAPPDATA"]) / "Shiftbar")
_GUARDED_HOME_FILE_PREFIXES = (".claude.json", ".claude.lock")


def _norm(path) -> str:
    return os.path.normcase(os.path.abspath(path))


_GUARDED = [_norm(p) for p in _GUARDED_DIRS]
_REAL_HOME_NORM = _norm(_REAL_HOME)
_guard_active = False


def _is_real_store(path) -> bool:
    if isinstance(path, int) or path is None:
        return False
    try:
        target = _norm(os.fsdecode(path))
    except (TypeError, ValueError):
        return False
    for root in _GUARDED:
        if target == root or target.startswith(root + os.sep):
            return True
    if os.path.dirname(target) == _REAL_HOME_NORM:
        return os.path.basename(target).startswith(_GUARDED_HOME_FILE_PREFIXES)
    return False


_WRITE_FLAGS = os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND
_PATH_EVENTS = {"os.mkdir": (0,), "os.remove": (0,), "os.rmdir": (0,), "os.rename": (0, 1),
                "shutil.copyfile": (0, 1), "shutil.move": (0, 1), "shutil.rmtree": (0,)}


def _audit(event, args):
    if not _guard_active:
        return
    if event == "open":
        path, _mode, flags = args
        if isinstance(flags, int) and flags & _WRITE_FLAGS and _is_real_store(path):
            raise RuntimeError(f"test tried to write the real store: {path!r}")
    elif event in _PATH_EVENTS:
        for index in _PATH_EVENTS[event]:
            if index < len(args) and _is_real_store(args[index]):
                raise RuntimeError(f"test tried to change the real store ({event}): {args[index]!r}")


sys.addaudithook(_audit)


@pytest.fixture(autouse=True)
def _guard_real_stores():
    global _guard_active
    _guard_active = True
    try:
        yield
    finally:
        _guard_active = False


# ---------------------------------------------------------------- isolated home

def _redirect_home(monkeypatch, home: Path) -> Path:
    """HOME, USERPROFILE and Path.home() point at `home`, which gets a `.claude` folder."""
    (home / ".claude").mkdir(parents=True, exist_ok=True)
    for name in ("CLAUDE_CONFIG_DIR", "CLAUDE_SECURESTORAGE_CONFIG_DIR"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("HOME", str(home))
    monkeypatch.setenv("USERPROFILE", str(home))
    if sys.platform == "win32":
        monkeypatch.setenv("LOCALAPPDATA", str(home / "AppData" / "Local"))
        monkeypatch.setenv("APPDATA", str(home / "AppData" / "Roaming"))
    monkeypatch.setattr(Path, "home", classmethod(lambda cls: home))
    return home


@pytest.fixture(autouse=True)
def _isolated_home(tmp_path_factory, monkeypatch) -> Path:
    """Every test starts with a throwaway home (not under tmp_path, so tests may assert on their own tree)."""
    return _redirect_home(monkeypatch, tmp_path_factory.mktemp("isolated-home"))


@pytest.fixture
def temp_home(tmp_path, monkeypatch, _isolated_home) -> Path:
    """The home for tests that build their own tree: `<tmp>/home`, already containing `.claude`."""
    return _redirect_home(monkeypatch, tmp_path / "home")
