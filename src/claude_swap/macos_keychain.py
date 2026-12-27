"""macOS Keychain generic passwords through `/usr/bin/security`.

Import is safe on every OS; the binary is only spawned at call time. Always call through the module
(`macos_keychain.get_password(...)`) so tests can monkeypatch it.
"""

from __future__ import annotations

import os
import subprocess

from claude_swap.exceptions import ClaudeSwitchError

_SECURITY = "/usr/bin/security"  # pinned: never resolved through PATH
_TIMEOUT_S = 5
_NOT_FOUND_RC = 44
# security -i reads one line at a time and truncates long ones silently
SECURITY_STDIN_LINE_LIMIT = 4096 - 64


class KeychainError(ClaudeSwitchError):
    pass


KEYCHAIN_ERRORS = (KeychainError, subprocess.TimeoutExpired, OSError)


def _run(argv: list[str], **kwargs) -> subprocess.CompletedProcess:
    try:
        return subprocess.run(argv, capture_output=True, text=True, timeout=_TIMEOUT_S, **kwargs)
    except subprocess.TimeoutExpired as error:
        raise KeychainError(f"security {argv[1]} timed out") from error


def _fail(action: str, result) -> KeychainError:
    return KeychainError(f"security {action} failed (rc {result.returncode}): {(result.stderr or '').strip()}")


def _quote(value: str) -> str:
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"') + '"'


def keychain_account_name() -> str:
    name = os.environ.get("USER")
    if name:
        return name
    try:
        import pwd

        return pwd.getpwuid(os.geteuid()).pw_name
    except (ImportError, KeyError, OSError, AttributeError):
        return "claude-code-user"


def get_password(service: str, account: str) -> str | None:
    result = _run([_SECURITY, "find-generic-password", "-a", account, "-w", "-s", service])
    if result.returncode == 0:
        out = result.stdout or ""
        return out[:-1] if out.endswith("\n") else out
    if result.returncode == _NOT_FOUND_RC:
        return None
    raise _fail("find-generic-password", result)


def set_password(service: str, account: str, password: str) -> None:
    """Create or update. The secret goes over stdin (`security -i`), so it is not in argv; only one too long for a line of it (a login
    with several MCP servers in it) goes as an argument, which other programs of this account can see for an instant."""
    hex_value = password.encode("utf-8").hex()
    command = f"add-generic-password -U -a {_quote(account)} -s {_quote(service)} -X {hex_value}\n"
    if len(command.encode("utf-8")) <= SECURITY_STDIN_LINE_LIMIT:
        result = _run([_SECURITY, "-i"], input=command)
    else:
        result = _run([_SECURITY, "add-generic-password", "-U", "-a", account, "-s", service, "-X", hex_value])
    if result.returncode != 0:
        raise _fail("add-generic-password", result)


def delete_password(service: str, account: str) -> None:
    result = _run([_SECURITY, "delete-generic-password", "-a", account, "-s", service])
    if result.returncode not in (0, _NOT_FOUND_RC):
        raise _fail("delete-generic-password", result)
