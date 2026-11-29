"""File helpers that survive Windows antivirus/indexer contention and write atomically."""

from __future__ import annotations

import os
import sys
import tempfile
import time
from pathlib import Path

# access denied, sharing violation, lock violation: another process briefly holds the file
_TRANSIENT_WINERRORS = frozenset({5, 32, 33})
_MAX_DELAY = 0.25


def _with_retry(op, attempts: int, initial_delay: float):
    if attempts < 1:
        raise ValueError("attempts must be >= 1")
    delay = initial_delay
    for attempt in range(attempts):
        try:
            return op()
        except OSError as error:
            transient = sys.platform == "win32" and getattr(error, "winerror", None) in _TRANSIENT_WINERRORS
            if not transient or attempt == attempts - 1:
                raise
            time.sleep(delay)
            delay = min(delay * 2, _MAX_DELAY)


def read_text_with_retry(path, *, attempts: int = 10, initial_delay: float = 0.002) -> str:
    return _with_retry(lambda: Path(path).read_text(encoding="utf-8"), attempts, initial_delay)


def replace_with_retry(src, dst, *, attempts: int = 10, initial_delay: float = 0.002) -> None:
    _with_retry(lambda: os.replace(src, dst), attempts, initial_delay)


def atomic_write_text(path, text: str, *, prefix: str = "", private_dir: bool = False) -> None:
    """Write `text` to `path` through a temp file in the same directory, then rename over it.

    A symlinked target is written through (the link stays). On POSIX the file ends up 0600 and,
    with `private_dir`, the (unresolved) parent directory 0700.
    """
    path = Path(path)
    posix = sys.platform != "win32"
    parent = path.parent
    parent.mkdir(parents=True, exist_ok=True)
    if private_dir and posix:
        os.chmod(parent, 0o700)
    target = Path(os.path.realpath(path)) if path.is_symlink() else path
    target.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=target.parent, prefix=prefix, suffix=".tmp")
    try:
        with os.fdopen(fd, "wb") as handle:
            handle.write(text.encode("utf-8"))
        replace_with_retry(tmp, target)
    except BaseException:
        try:
            os.unlink(tmp)
        except OSError:
            pass
        raise
    if posix:
        os.chmod(target, 0o600)
