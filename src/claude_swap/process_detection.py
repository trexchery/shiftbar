"""Finding live Claude Code sessions and IDE bridges.

Principle: "cannot tell" always counts as live. An unknown must never turn a running session into
"nobody here".
"""

from __future__ import annotations

import calendar
import json
import os
import re
import subprocess
import sys
from dataclasses import dataclass, field
from pathlib import Path

from claude_swap.paths import get_claude_config_home

PID_REUSE_SLACK_S = 120
_FILETIME_EPOCH_OFFSET = 116_444_736_000_000_000  # 100 ns ticks between 1601 and 1970
_TICKS_PER_S = 10_000_000
_KEY_SLACK_S = 2
_STILL_ACTIVE = 259
_MAX_PID = 2**31 - 1


@dataclass
class ClaudeSession:
    pid: int
    session_id: str
    cwd: str
    started_at: int  # ms since epoch
    kind: str
    entrypoint: str
    status: str | None = None


@dataclass
class IdeInstance:
    port: int
    pid: int
    ide_name: str
    workspace_folders: list[str] = field(default_factory=list)


# ---------------------------------------------------------------- liveness

def _kernel32():
    import ctypes
    from ctypes import wintypes

    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.OpenProcess.restype = wintypes.HANDLE
    k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    k32.CloseHandle.argtypes = [wintypes.HANDLE]
    k32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
    k32.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    return ctypes, wintypes, k32


def _is_pid_alive_windows(pid: int) -> bool:
    try:
        ctypes, wintypes, k32 = _kernel32()
        handle = k32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
        if not handle:
            return ctypes.get_last_error() == 5  # access denied: it exists
        try:
            code = wintypes.DWORD()
            if not k32.GetExitCodeProcess(handle, ctypes.byref(code)):
                return True
            # a handle held elsewhere keeps an exited process openable; its exit code gives it away
            return code.value == _STILL_ACTIVE
        finally:
            k32.CloseHandle(handle)
    except Exception:
        return False


def is_pid_alive(pid: int) -> bool:
    if not isinstance(pid, int) or pid <= 1:
        return False
    if sys.platform == "win32":
        return _is_pid_alive_windows(pid)
    try:
        os.kill(pid, 0)
    except PermissionError:
        return True
    except (OSError, OverflowError):
        return False
    return True


def process_created(pid: int) -> int | None:
    """Windows: creation time as an integer FILETIME. None when unknowable or off Windows."""
    if sys.platform != "win32":
        return None
    try:
        ctypes, wintypes, k32 = _kernel32()
        handle = k32.OpenProcess(0x1000, False, pid)
        if not handle:
            return None
        try:
            times = [wintypes.FILETIME() for _ in range(4)]
            if not k32.GetProcessTimes(handle, *(ctypes.byref(t) for t in times)):
                return None
            return (times[0].dwHighDateTime << 32) | times[0].dwLowDateTime
        finally:
            k32.CloseHandle(handle)
    except Exception:
        return None


# ---------------------------------------------------------------- ps (macOS)

_MONTHS = {m: i for i, m in enumerate(
    ("Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"), 1)}
_LSTART = re.compile(r"^[A-Za-z]{3}\s+([A-Za-z]{3})\s+(\d{1,2})\s+(\d{2}):(\d{2}):(\d{2})\s+(\d{4})$")


def _parse_lstart(text: str) -> float | None:
    """`Wed Sep  2 20:35:59 2026` (UTC) to epoch seconds."""
    match = _LSTART.match(text.strip())
    if not match or match.group(1) not in _MONTHS:
        return None
    month, day, hour, minute, second, year = match.groups()
    try:
        return float(calendar.timegm((int(year), _MONTHS[month], int(day), int(hour), int(minute), int(second))))
    except (ValueError, OverflowError):
        return None


def _ps(columns: str, pid: int) -> str | None:
    if sys.platform == "win32":
        return None
    env = {**os.environ, "LC_ALL": "C", "TZ": "UTC"}
    try:
        result = subprocess.run(["ps", "-o", columns, "-p", str(pid)], capture_output=True, text=True,
                                timeout=5, env=env)
    except (OSError, subprocess.SubprocessError):
        return None
    out = (result.stdout or "").strip()
    return out if result.returncode == 0 and out else None


def process_started_at(pid: int) -> float | None:
    text = _ps("lstart=", pid)
    return _parse_lstart(text) if text else None


def process_is_claude(pid: int) -> bool:
    text = _ps("comm=,args=", pid)
    return True if text is None else "claude" in text.lower()


def pid_matches_record(pid: int, proc_start) -> bool:
    """Does `pid` still belong to the claude that stamped the record with `proc_start`?"""
    stamp = "" if proc_start is None else str(proc_start).strip()
    if not stamp:
        return True
    if stamp.isdigit():
        if sys.platform != "win32":
            return True
        created = process_created(pid)
        return created is None or abs(created - int(stamp)) <= _KEY_SLACK_S * _TICKS_PER_S
    recorded = _parse_lstart(stamp)
    actual = process_started_at(pid)
    if recorded is None or actual is None:
        return True
    if actual - recorded <= PID_REUSE_SLACK_S:
        return True
    return process_is_claude(pid)  # started much later: a recycled pid unless it is claude anyway


def _started_epoch(pid: int) -> float | None:
    if sys.platform == "win32":
        created = process_created(pid)
        return None if created is None else (created - _FILETIME_EPOCH_OFFSET) / _TICKS_PER_S
    return process_started_at(pid)


# ---------------------------------------------------------------- sessions

_RECORD_NAME = re.compile(r"^(\d+)\.json$")
_KEY_NAME = re.compile(r"^(\d+)\.[^.]+\.key$")


def _parse_record(path: Path) -> tuple[ClaudeSession, object]:
    """Returns (session, procStart). Raises on anything malformed."""
    data = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError("record is not an object")
    pid = data["pid"]
    if isinstance(pid, bool) or not isinstance(pid, int) or not 0 < pid <= _MAX_PID:
        raise ValueError("bad pid")
    started = data["startedAt"]
    if isinstance(started, bool) or not isinstance(started, (int, float)):
        raise ValueError("bad startedAt")
    text = {k: data.get(k, d) for k, d in (("sessionId", None), ("cwd", None), ("kind", "interactive"),
                                           ("entrypoint", "cli"))}
    if not all(isinstance(v, str) for v in text.values()):
        raise ValueError("bad field type")
    status = data.get("status")
    if status is not None and not isinstance(status, str):
        raise ValueError("bad status")
    session = ClaudeSession(pid, text["sessionId"], text["cwd"], int(started), text["kind"],
                            text["entrypoint"], status)
    return session, data.get("procStart")


def _keyed_session_live(pid: int, key_path: Path) -> bool:
    if not is_pid_alive(pid):
        return False
    try:
        key_mtime = key_path.stat().st_mtime
    except OSError:
        return True
    started = _started_epoch(pid)
    return started is None or started <= key_mtime + _KEY_SLACK_S


def scan_sessions(claude_dir: Path | None = None) -> tuple[list[ClaudeSession], int]:
    """Live sessions plus the number of records that could not be read.

    Callers guarding a destructive step must treat a non-zero count as "a session might be live".
    """
    directory = (Path(claude_dir) if claude_dir else get_claude_config_home()) / "sessions"
    try:
        names = os.listdir(directory)  # raises on unreadable or non-directory paths
    except FileNotFoundError:
        return [], 0
    records = {int(m.group(1)) for n in names if (m := _RECORD_NAME.match(n))}
    sessions: list[ClaudeSession] = []
    unreadable = 0
    keyed: dict[int, Path] = {}
    for name in sorted(names):
        if _RECORD_NAME.match(name):
            try:
                session, proc_start = _parse_record(directory / name)
            except Exception:  # any failure to read or parse counts
                unreadable += 1
                continue
            if is_pid_alive(session.pid) and pid_matches_record(session.pid, proc_start):
                sessions.append(session)
        elif (m := _KEY_NAME.match(name)) and int(m.group(1)) not in records:
            keyed.setdefault(int(m.group(1)), directory / name)
    for pid, key_path in keyed.items():
        if 0 < pid <= _MAX_PID and _keyed_session_live(pid, key_path):
            sessions.append(ClaudeSession(pid, "", "", 0, "interactive", "cli"))
    return sessions, unreadable


def list_sessions(claude_dir: Path | None = None) -> list[ClaudeSession]:
    """Scan-only view. Never use it to guard a destructive step: it hides unreadable records."""
    return scan_sessions(claude_dir)[0]


def list_ide_instances(claude_dir: Path | None = None) -> list[IdeInstance]:
    directory = (Path(claude_dir) if claude_dir else get_claude_config_home()) / "ide"
    found: list[IdeInstance] = []
    try:
        names = sorted(os.listdir(directory))
    except OSError:
        return found
    for name in names:
        stem, dot, ext = name.rpartition(".")
        if ext != "lock" or not stem.isdigit():
            continue
        try:
            data = json.loads((directory / name).read_text(encoding="utf-8"))
            pid = data["pid"]
            if isinstance(pid, bool) or not isinstance(pid, int) or not is_pid_alive(pid):
                continue
            folders = data.get("workspaceFolders") or []
            found.append(IdeInstance(int(stem), pid, str(data.get("ideName") or "Unknown IDE"),
                                     [str(f) for f in folders]))
        except Exception:
            continue
    return found


def get_running_instances(claude_dir: Path | None = None) -> tuple[list[ClaudeSession], list[IdeInstance]]:
    return list_sessions(claude_dir), list_ide_instances(claude_dir)
