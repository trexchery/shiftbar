"""Claude Code's own advisory locks (npm `proper-lockfile` protocol: the lock is a directory).

Claude may remove or recreate these directories at any time; their existence never proves a live
Claude Code.
"""

from __future__ import annotations

import contextlib
import logging
import os
import random
import threading
import time
from pathlib import Path

from claude_swap.exceptions import ClaudeCodeLockTimeout
from claude_swap.paths import get_claude_config_home, get_global_config_path

CREDENTIALS_STALENESS_S = 60.0  # never steal from a live Claude
CONFIG_STALENESS_S = 10.0
TOUCH_INTERVAL_S = 3.0  # Claude itself touches every 5 s
DEFAULT_TIMEOUT_S = 9.0  # per lock; read at call time

_log = logging.getLogger("claude-swap")


def _legacy_lock_dir(config_home: Path) -> Path:
    return config_home.parent / (config_home.name + ".lock")


def credentials_lock_dir() -> Path:
    return _legacy_lock_dir(get_claude_config_home())


def oauth_refresh_lock_dir() -> Path:
    return get_claude_config_home() / ".oauth_refresh.lock"


def config_lock_dir() -> Path:
    path = get_global_config_path()
    return path.with_name(path.name + ".lock")


def _acquire(lock_dir: Path, timeout: float | None, staleness: float) -> None:
    budget = DEFAULT_TIMEOUT_S if timeout is None else timeout
    deadline = time.monotonic() + budget
    lock_dir.parent.mkdir(parents=True, exist_ok=True)
    while True:
        try:
            os.mkdir(lock_dir)
            return
        except (FileExistsError, PermissionError):
            pass
        if time.monotonic() >= deadline:
            raise ClaudeCodeLockTimeout(
                f"Timed out waiting for {lock_dir}: Claude Code appears to be refreshing credentials. "
                "Retry shortly."
            )
        try:
            age = time.time() - lock_dir.stat().st_mtime
        except FileNotFoundError:
            continue  # vanished: retry at once
        except OSError:
            age = 0.0
        if age > staleness:
            try:
                os.rmdir(lock_dir)  # dead holder
            except FileNotFoundError:
                pass
            except OSError:
                time.sleep(0.05)
            continue
        time.sleep(random.uniform(0.25, 0.5))


def _touch_until(lock_dir: Path, stop: threading.Event) -> None:
    while not stop.wait(TOUCH_INTERVAL_S):
        try:
            os.utime(lock_dir)
        except FileNotFoundError:
            return
        except OSError:
            continue


@contextlib.contextmanager
def proper_lockfile(lock_dir: Path, *, timeout: float | None = None, staleness: float = 10.0):
    lock_dir = Path(lock_dir)
    _acquire(lock_dir, timeout, staleness)
    stop = threading.Event()
    toucher = threading.Thread(target=_touch_until, args=(lock_dir, stop), daemon=True)
    toucher.start()
    try:
        yield lock_dir
    finally:
        stop.set()
        toucher.join(1.0)
        try:
            os.rmdir(lock_dir)
        except FileNotFoundError:
            _log.warning("Lock %s vanished while held", lock_dir)
        except OSError as error:
            _log.warning("Could not release lock %s: %s", lock_dir, error)


@contextlib.contextmanager
def claude_credentials_lock(*, timeout: float | None = None, config_home: Path | None = None):
    """Take Claude's two credential locks in its order (refresh lock, then legacy sibling)."""
    home = Path(config_home) if config_home is not None else get_claude_config_home()
    with contextlib.ExitStack() as stack:
        stack.enter_context(
            proper_lockfile(home / ".oauth_refresh.lock", timeout=timeout, staleness=CREDENTIALS_STALENESS_S))
        stack.enter_context(
            proper_lockfile(_legacy_lock_dir(home), timeout=timeout, staleness=CREDENTIALS_STALENESS_S))
        yield


@contextlib.contextmanager
def claude_config_lock(*, timeout: float | None = None):
    with proper_lockfile(config_lock_dir(), timeout=timeout, staleness=CONFIG_STALENESS_S):
        yield
