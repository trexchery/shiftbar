"""Release check against GitHub releases of trexchery/shiftbar. It only reports: nothing is downloaded or replaced."""

from __future__ import annotations

import json
import re
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

from claude_swap import __version__
from claude_swap.exceptions import ClaudeSwitchError
from claude_swap.fsutil import atomic_write_text, read_text_with_retry

RELEASES_API = "https://api.github.com/repos/trexchery/shiftbar/releases/latest"
RELEASES_URL = "https://github.com/trexchery/shiftbar/releases/latest"
CACHE_TTL_S = 24 * 3600
TIMEOUT_S = 2.0

_VERSION = re.compile(r"^v?(\d+(?:\.\d+)*)(?:[-._]?(alpha|a|beta|b|preview|pre|rc|c)\.?(\d*))?$", re.IGNORECASE)
_RANK = {"a": 0, "alpha": 0, "b": 1, "beta": 1, "preview": 2, "pre": 2, "rc": 2, "c": 2}
_FINAL = 3


class UpdateCheckError(ClaudeSwitchError):
    pass


def parse_version(text: str) -> tuple | None:
    """Sortable key: (release without trailing zeros, stage, stage number); None when it is not a version."""
    match = _VERSION.match((text or "").strip())
    if not match:
        return None
    release = [int(part) for part in match.group(1).split(".")]
    while len(release) > 1 and release[-1] == 0:
        release.pop()
    stage = match.group(2)
    if stage is None:
        return tuple(release), _FINAL, 0
    return tuple(release), _RANK[stage.lower()], int(match.group(3) or 0)


def is_newer(latest: str, current: str) -> bool:
    new, old = parse_version(latest), parse_version(current)
    if new is None or old is None:
        return False
    if old[1] == _FINAL and new[1] != _FINAL:
        return False  # someone on a final release is never told about a pre-release
    return new > old


def notice_text(latest: str, current: str = __version__) -> str:
    return (f"A newer version of Shiftbar is available ({latest}). You are using {current}. "
            f"Download it from {RELEASES_URL}")


def fetch_latest(timeout: float = TIMEOUT_S, opener=urllib.request.urlopen) -> str:
    """The latest release tag with its leading `v` removed; UpdateCheckError on any failure."""
    request = urllib.request.Request(RELEASES_API, headers={"Accept": "application/vnd.github+json",
                                                            "User-Agent": "shiftbar-update-check"})
    try:
        with opener(request, timeout=timeout) as response:
            tag = json.loads(response.read().decode("utf-8")).get("tag_name")
    except (OSError, ValueError, AttributeError, urllib.error.URLError) as exc:
        raise UpdateCheckError(f"could not check for updates: {exc}") from None
    if not isinstance(tag, str) or parse_version(tag) is None:
        raise UpdateCheckError("could not check for updates: the release has no usable version tag")
    return tag.lstrip("vV")


def _cache_path(backup_root) -> Path:
    return Path(backup_root) / "cache" / "update_check.json"


def _cached_latest(backup_root, fetch, now: float) -> str | None:
    """The cached answer while it is fresh (a failed lookup is cached too, as None); otherwise ask and cache."""
    path = _cache_path(backup_root)
    try:
        cached = json.loads(read_text_with_retry(path))
        if now - float(cached["checkedAt"]) < CACHE_TTL_S:
            latest = cached.get("latest")
            return latest if isinstance(latest, str) else None
    except (OSError, ValueError, KeyError, TypeError):
        pass
    try:
        latest = fetch()
    except Exception:  # noqa: BLE001 - a lookup failure must never surface
        latest = None
    try:
        atomic_write_text(path, json.dumps({"checkedAt": now, "latest": latest}), private_dir=True)
    except OSError:
        pass
    return latest


def maybe_notify(backup_root, *, current: str = __version__, fetch=fetch_latest, now=time.time, stream=None) -> None:
    """After a successful interactive command: one muted line on stderr when a newer release exists. Never raises."""
    stream = stream or sys.stderr
    try:
        if not (sys.stdout.isatty() and stream.isatty()):
            return  # the tray's captured calls and scripts never trigger a lookup
        latest = _cached_latest(backup_root, fetch, now())
        if latest and is_newer(latest, current):
            from claude_swap import printer

            print("\n" + printer.muted(notice_text(latest, current)), file=stream)
    except Exception:  # noqa: BLE001
        pass


def run_upgrade(*, current: str = __version__, fetch=fetch_latest, out=None) -> int:
    """`cswap upgrade`: look up the latest release (no cache) and say what to do. Raises UpdateCheckError on failure."""
    out = out or sys.stdout
    latest = fetch()
    if is_newer(latest, current):
        print(notice_text(latest, current), file=out)
    else:
        print(f"Shiftbar {current} is up to date.", file=out)
    return 0
