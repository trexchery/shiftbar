"""Console output: colour policy, styled strings, line printers and a few display helpers."""

from __future__ import annotations

import contextlib
import os
import sys
import time
from pathlib import Path

_RESET = "\x1b[0m"
_BOLD = "\x1b[1m"
_DIM = "\x1b[2m"
_PALETTES = {
    "dark": {"accent": "\x1b[38;5;173m", "muted": "\x1b[38;5;250m", "red": "\x1b[31m", "yellow": "\x1b[33m"},
    "light": {  # #954c2a, #635d55, #ad3128, #795911
        "accent": "\x1b[38;2;149;76;42m", "muted": "\x1b[38;2;99;93;85m",
        "red": "\x1b[38;2;173;49;40m", "yellow": "\x1b[38;2;121;89;17m",
    },
}

_theme = "dark"
_enabled: bool | None = None


def set_theme(name: str) -> None:
    global _theme
    _theme = name if name in _PALETTES else "dark"


def _enable_windows_vt() -> bool:
    try:
        import ctypes

        kernel = ctypes.windll.kernel32
        handle = kernel.GetStdHandle(-11)
        mode = ctypes.c_uint32()
        if not kernel.GetConsoleMode(handle, ctypes.byref(mode)):
            return False
        return bool(kernel.SetConsoleMode(handle, mode.value | 0x0004))
    except Exception:  # noqa: BLE001
        return False


def _detect_colors() -> bool:
    env = os.environ
    if "NO_COLOR" in env:
        return False
    if "FORCE_COLOR" in env:
        return True
    try:
        if not sys.stdout.isatty():
            return False
    except (AttributeError, ValueError):
        return False
    if sys.platform == "win32":
        return _enable_windows_vt()
    return env.get("TERM") != "dumb"


def colors_enabled() -> bool:
    global _enabled
    if _enabled is None:
        _enabled = _detect_colors()
    return _enabled


@contextlib.contextmanager
def force_color():
    """Codes on for the duration (the TUI captures CLI output into a buffer); the cache is restored."""
    global _enabled
    saved, _enabled = _enabled, True
    try:
        yield
    finally:
        _enabled = saved


def force_utf8_output() -> None:
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except (AttributeError, ValueError, OSError):
            pass


def _style(codes: str, text: str) -> str:
    return f"{codes}{text}{_RESET}" if colors_enabled() else text


def accent(text: str) -> str:
    return _style(_PALETTES[_theme]["accent"], text)


def muted(text: str) -> str:
    return _style(_PALETTES[_theme]["muted"], text)


def dimmed(text: str) -> str:
    return _style(_DIM, text)


def bolded(text: str) -> str:
    return _style(_BOLD, text)


def bold_accent(text: str) -> str:
    return _style(_BOLD + _PALETTES[_theme]["accent"], text)


def yellowed(text: str) -> str:
    return _style(_PALETTES[_theme]["yellow"], text)


def reddened(text: str) -> str:
    return _style(_PALETTES[_theme]["red"], text)


def error(message: str) -> None:
    print(reddened(message), file=sys.stderr)


def warning(message: str, *, file=None) -> None:
    print(yellowed(message), file=file)


# ---- display helpers ----------------------------------------------------------------------

_ENTRYPOINTS = {
    "cli": "CLI", "claude-vscode": "VS Code", "claude-desktop": "Desktop", "sdk-cli": "SDK", "sdk-ts": "SDK",
    "sdk-py": "SDK", "mcp": "MCP", "local-agent": "Agent", "remote": "Remote",
}


def entrypoint_label(entry: str) -> str:
    return _ENTRYPOINTS.get(entry, entry)


def ide_short_name(name: str) -> str:
    return "VS Code" if name == "Visual Studio Code" else name


def abbreviate_path(path: str) -> str:
    home = str(Path.home())
    if path == home:
        return "~"
    for sep in ("/", "\\"):
        if path.startswith(home + sep):
            return "~" + path[len(home):]
    return path


def format_age(started_at_ms: float) -> str:
    seconds = max(0, time.time() - started_at_ms / 1000)
    if seconds < 60:
        return "just now"
    if seconds < 3600:
        return f"{int(seconds // 60)}m ago"
    if seconds < 86400:
        return f"{int(seconds // 3600)}h ago"
    return f"{int(seconds // 86400)}d ago"
