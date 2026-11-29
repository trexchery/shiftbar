"""Terminal theme: resolve `ui.theme` (dark | light | auto); for `auto` on a POSIX terminal, ask for its background."""

from __future__ import annotations

import os
import re
import sys
import time

_PROBE_TIMEOUT_S = 1.0
_PROBE_MAX_BYTES = 256
_OSC11_QUERY = "\x1b]11;?\x1b\\"
_DEVICE_ATTRIBUTES_QUERY = "\x1b[c"  # answered after the colour reply, so it marks the end of the exchange
_DEVICE_ATTRIBUTES_REPLY = re.compile(rb"\x1b\[\?[0-9;]*c")
_RGB = re.compile(r"rgb:([0-9a-fA-F]{1,4})/([0-9a-fA-F]{1,4})/([0-9a-fA-F]{1,4})")
_HASH = re.compile(r"#([0-9a-fA-F]{6})\b")

_probed = False
_result: str | None = None


def classify_reply(reply: bytes | str) -> str | None:
    """"light" or "dark" from a terminal's background-colour reply; None when it holds no colour."""
    text = reply.decode("latin-1") if isinstance(reply, bytes) else reply
    match = _RGB.search(text)
    if match:
        channels = [int(part, 16) / (16 ** len(part) - 1) for part in match.groups()]
    else:
        match = _HASH.search(text)
        if not match:
            return None
        digits = match.group(1)
        channels = [int(digits[i:i + 2], 16) / 255 for i in (0, 2, 4)]
    luminance = 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2]
    return "light" if luminance > 0.5 else "dark"


def _probe_allowed() -> bool:
    env = os.environ
    if sys.platform == "win32" or env.get("TERM", "dumb") in ("dumb", "linux") or env.get("TMUX") or env.get("STY"):
        return False
    try:
        return sys.stdin.isatty() and sys.stdout.isatty()
    except (AttributeError, ValueError):
        return False


def detect_terminal_theme() -> str | None:
    """Ask the terminal once per process; None (unknown) whenever asking is not safe or gets no answer."""
    global _probed, _result
    if _probed:
        return _result
    _probed = True
    if not _probe_allowed():
        return None
    try:
        import select
        import termios
        import tty

        fd = sys.stdin.fileno()
        saved = termios.tcgetattr(fd)
    except Exception:  # noqa: BLE001 - no usable terminal
        return None
    try:
        tty.setcbreak(fd)  # non-canonical, no echo
        sys.stdout.write(_OSC11_QUERY + _DEVICE_ATTRIBUTES_QUERY)
        sys.stdout.flush()
        reply, deadline = b"", time.monotonic() + _PROBE_TIMEOUT_S
        while len(reply) < _PROBE_MAX_BYTES and not _DEVICE_ATTRIBUTES_REPLY.search(reply):
            wait = deadline - time.monotonic()
            if wait <= 0 or not select.select([fd], [], [], wait)[0]:
                break
            chunk = os.read(fd, _PROBE_MAX_BYTES - len(reply))
            if not chunk:
                break
            reply += chunk
        _result = classify_reply(reply)
    except Exception:  # noqa: BLE001
        _result = None
    finally:
        try:
            termios.tcsetattr(fd, termios.TCSADRAIN, saved)
        except Exception:  # noqa: BLE001
            pass
    return _result


def drain_stdin() -> None:
    """Discard late terminal replies right before the TUI takes the terminal (best effort, POSIX only)."""
    if sys.platform == "win32":
        return
    try:
        import select
        import termios

        fd = sys.stdin.fileno()
        while select.select([fd], [], [], 0.05)[0]:
            if not os.read(fd, 256):
                break
        termios.tcflush(fd, termios.TCIFLUSH)
    except Exception:  # noqa: BLE001
        pass


def resolve_theme(setting: str, detect=detect_terminal_theme) -> str:
    if setting in ("dark", "light"):
        return setting
    return detect() or "dark"


def cli_should_probe(argv: list[str], *, colors_enabled: bool) -> bool:
    """Only interactive coloured output is worth a terminal query: never for `run`, `--json` or piped use."""
    return bool(colors_enabled) and not (argv and argv[0] == "run") and "--json" not in argv


def cli_theme(setting: str, *, detect=detect_terminal_theme, colors: bool) -> str:
    """`auto` with colours off is `dark` without asking the terminal anything."""
    if setting == "auto" and not colors:
        return "dark"
    return resolve_theme(setting, detect)
