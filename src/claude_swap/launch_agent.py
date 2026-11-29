"""macOS LaunchAgent helper: start the menu bar at login (`cswap menubar --install-service`).

The path/plist helpers are pure and work on any host; the launchctl-backed functions refuse off macOS.
"""

from __future__ import annotations

import os
import plistlib
import posixpath
import shutil
import subprocess
import sys
import time
from pathlib import Path

from claude_swap.exceptions import ClaudeSwitchError

LABEL = "com.cswap.menubar"
_BOOTOUT_WAIT_S = 5.0


def plist_path(label: str = LABEL, home: Path | None = None) -> Path:
    return Path(home or Path.home()) / "Library" / "LaunchAgents" / f"{label}.plist"


def log_paths(label: str = LABEL, home: Path | None = None) -> tuple[Path, Path]:
    logs = Path(home or Path.home()) / "Library" / "Logs"
    return logs / f"{label}.log", logs / f"{label}.err"


def _uid(uid: int | None) -> int:
    return os.getuid() if uid is None else uid


def domain_target(uid: int | None = None) -> str:
    return f"gui/{_uid(uid)}"


def service_target(label: str = LABEL, uid: int | None = None) -> str:
    return f"{domain_target(uid)}/{label}"


def build_plist(program: list[str] | None = None, label: str = LABEL, home: Path | None = None) -> bytes:
    """The LaunchAgent plist: run `<program> menubar` at login, restart only after a crash."""
    argv = list(program) if program is not None else resolve_program()
    home = Path(home or Path.home())
    own_dir = posixpath.dirname(argv[0]) or None
    dirs = [own_dir, (home / ".local" / "bin").as_posix(), "/opt/homebrew/bin", "/usr/local/bin",
            "/usr/bin", "/bin", "/usr/sbin", "/sbin"]
    out_log, err_log = log_paths(label, home)
    return plistlib.dumps({
        "Label": label,
        "ProgramArguments": [*argv, "menubar"],
        "RunAtLoad": True,
        "KeepAlive": {"SuccessfulExit": False},
        "ProcessType": "Interactive",
        "EnvironmentVariables": {"PATH": ":".join(dict.fromkeys(d for d in dirs if d))},
        "StandardOutPath": str(out_log),
        "StandardErrorPath": str(err_log),
    })


def resolve_program() -> list[str]:
    """argv launchd should run. Symlink names are kept (not resolved) so upgrades that rebuild the venv keep working."""
    first = Path(sys.argv[0]) if sys.argv and sys.argv[0] else None
    if first is not None and first.name == "cswap" and first.exists():
        return [os.path.abspath(first)]
    found = shutil.which("cswap")
    if found:
        return [os.path.abspath(found)]
    return [sys.executable, "-m", "claude_swap"]


def _require_macos() -> None:
    if sys.platform != "darwin":
        raise ClaudeSwitchError("The menu bar service is only available on macOS.")


def _launchctl(*args: str) -> subprocess.CompletedProcess:
    try:
        return subprocess.run(["launchctl", *args], capture_output=True, text=True, check=False)
    except FileNotFoundError:
        raise ClaudeSwitchError("launchctl not found; is this macOS?") from None


def _detail(result: subprocess.CompletedProcess) -> str:
    return ((result.stderr or "").strip() or (result.stdout or "").strip() or "no detail")


def is_loaded(label: str = LABEL, uid: int | None = None) -> bool:
    _require_macos()
    return _launchctl("print", service_target(label, uid)).returncode == 0


def status(label: str = LABEL, uid: int | None = None, home: Path | None = None) -> dict:
    """installed / loaded, plus the job's own top-level `state` and `pid` (nested blocks are ignored)."""
    _require_macos()
    plist = plist_path(label, home)
    result = _launchctl("print", service_target(label, uid))
    loaded, state, pid = result.returncode == 0, None, None
    if loaded:
        for line in (result.stdout or "").splitlines():
            if not line.startswith("\t") or line.startswith("\t\t"):
                continue
            key, _, value = line.strip().partition(" = ")
            if key == "state" and value:
                state = value.strip()
            elif key == "pid" and value.strip().isdigit():
                pid = int(value)
    return {"label": label, "installed": plist.exists(), "loaded": loaded, "state": state, "pid": pid,
            "plist": str(plist)}


def install(label: str = LABEL, home: Path | None = None, program: list[str] | None = None,
            uid: int | None = None) -> dict:
    """Write the plist and (re)load it. Safe to repeat, e.g. after an upgrade."""
    _require_macos()
    argv = list(program) if program is not None else resolve_program()
    plist, (out_log, err_log) = plist_path(label, home), log_paths(label, home)
    plist.parent.mkdir(parents=True, exist_ok=True)
    out_log.parent.mkdir(parents=True, exist_ok=True)
    plist.write_bytes(build_plist(argv, label, home))
    target, timed_out = service_target(label, uid), False
    if is_loaded(label, uid):
        _launchctl("bootout", target)
        deadline = time.monotonic() + _BOOTOUT_WAIT_S
        while is_loaded(label, uid):
            if time.monotonic() >= deadline:
                timed_out = True
                break
            time.sleep(0.1)
    result = _launchctl("bootstrap", domain_target(uid), str(plist))
    if result.returncode != 0:
        note = " (the previous instance was still shutting down)" if timed_out else ""
        raise ClaudeSwitchError(f"launchctl bootstrap failed (exit {result.returncode}): {_detail(result)}{note}")
    return {"label": label, "plist": str(plist), "program": [*argv, "menubar"],
            "stdout_log": str(out_log), "stderr_log": str(err_log)}


def uninstall(label: str = LABEL, home: Path | None = None, uid: int | None = None) -> dict:
    """Unload and delete; every partial state ends as 'gone' without error."""
    _require_macos()
    was_loaded = is_loaded(label, uid)
    if was_loaded:
        result = _launchctl("bootout", service_target(label, uid))
        if result.returncode != 0 and is_loaded(label, uid):
            raise ClaudeSwitchError(f"launchctl bootout failed (exit {result.returncode}): {_detail(result)}")
    plist = plist_path(label, home)
    removed = plist.exists()
    plist.unlink(missing_ok=True)
    return {"label": label, "was_loaded": was_loaded, "removed_plist": removed}


# Names the CLI binds to.
install_service, uninstall_service, service_status = install, uninstall, status
