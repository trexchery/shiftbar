"""Starting at login: the menu bar app's own launchd entry."""

from __future__ import annotations

import os
import plistlib
import posixpath
from pathlib import Path


def plist_path(label: str, home: Path | None = None) -> Path:
    return Path(home or Path.home()) / "Library" / "LaunchAgents" / f"{label}.plist"


def log_paths(label: str, home: Path | None = None) -> tuple[Path, Path]:
    logs = Path(home or Path.home()) / "Library" / "Logs"
    return logs / f"{label}.log", logs / f"{label}.err"


def service_target(label: str) -> str:
    return f"gui/{os.getuid()}/{label}"


def build_plist(program: list[str], label: str, home: Path | None = None) -> bytes:
    """Runs `<program> menubar` at login; restarts it only after a crash."""
    home = Path(home or Path.home())
    dirs = [posixpath.dirname(program[0]) or None, (home / ".local" / "bin").as_posix(), "/opt/homebrew/bin", "/usr/local/bin",
            "/usr/bin", "/bin", "/usr/sbin", "/sbin"]
    out_log, err_log = log_paths(label, home)
    return plistlib.dumps({
        "Label": label,
        "ProgramArguments": [*program, "menubar"],
        "RunAtLoad": True,
        "KeepAlive": {"SuccessfulExit": False},
        "ProcessType": "Interactive",
        "EnvironmentVariables": {"PATH": ":".join(dict.fromkeys(d for d in dirs if d))},
        "StandardOutPath": str(out_log),
        "StandardErrorPath": str(err_log),
    })
