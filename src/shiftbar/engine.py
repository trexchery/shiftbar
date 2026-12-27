"""The Mac app's way to the engine: `cswap`, the same program as on Windows. Nothing here reads or keeps a login."""

from __future__ import annotations

import hashlib
import json
import os
import subprocess
import sys
from pathlib import Path

BACKUP_DIR = ".claude-swap-backup"
TIMEOUT = 120
# Newest first, as the backend reads them (DockSettings.Env): a pre-rename PATCH_GOBLINS_/HANDOFF_ variable still works.
ENV_PREFIXES = ("SHIFTBAR_", "PATCH_GOBLINS_", "HANDOFF_")


class ShiftbarError(Exception):
    """What went wrong, in words for the person."""


def env_value(name: str) -> str | None:
    for prefix in ENV_PREFIXES:
        if value := os.environ.get(prefix + name):
            return value
    return None


def resources() -> Path:
    if os.environ.get("RESOURCEPATH"):
        return Path(os.environ["RESOURCEPATH"])
    if getattr(sys, "frozen", False):
        return Path(sys.executable).parent.parent / "Resources"
    return Path(__file__).resolve().parents[2]


def backup_dir() -> Path:
    return Path.home() / BACKUP_DIR


def engine_command() -> list[str]:
    """`cswap` as the backend starts it too: an override with its own arguments, else the one in the app, else a developer's build."""
    if override := env_value("ENGINE"):
        return [override, *json.loads(env_value("ENGINE_ARGS") or "[]")]
    root = resources()
    built = root / "dock" / "Cswap.Cli" / "bin"
    for candidate in (Path(sys.executable).parent / "cswap", root / "engine" / "cswap", root / "build" / "macos" / "engine" / "cswap",
                      built / "Release" / "net8.0" / "cswap", built / "Debug" / "net8.0" / "cswap"):
        if candidate.is_file() and os.access(candidate, os.X_OK):
            return [str(candidate)]
    raise ShiftbarError("Shiftbar's engine is missing. Install the complete .app or run macos/build-macos.sh.")


def call(*args: str, said: str | None = None, timeout: float = TIMEOUT, env: dict | None = None) -> str:
    """Runs `cswap` and returns what it printed; its own last words when it could not. `said` goes to its input: a token is never an argument."""
    try:
        done = subprocess.run([*engine_command(), *args], input=said or "", capture_output=True, text=True, encoding="utf-8",
                              errors="replace", timeout=timeout, check=False, env={**(env or os.environ), "NO_COLOR": "1"})
    except subprocess.TimeoutExpired:
        raise ShiftbarError("The engine did not answer in time.") from None
    if "--json" in args:  # a failure is told in the same JSON
        try:
            error = json.loads(done.stdout).get("error")
        except (ValueError, AttributeError):
            error = None
        if isinstance(error, dict):
            raise ShiftbarError(str(error.get("message") or error.get("type") or "That did not work."))
    if done.returncode:
        raise ShiftbarError(((done.stderr.strip() or done.stdout.strip()).splitlines() or ["That did not work."])[-1].removeprefix("Error: "))
    return done.stdout


def ask(*args: str, **how) -> dict:
    """The same, for commands that answer in JSON."""
    try:
        answer = json.loads(call(*args, "--json", **how))
    except ValueError:
        raise ShiftbarError("The engine gave no answer.") from None
    return answer if isinstance(answer, dict) else {}


def folder_has_account(folder: str) -> bool:
    """Whether the folder, or one above it, is assigned to an account. The engine owns the file; this only looks."""
    try:
        entries = json.loads((backup_dir() / "mappings.json").read_text(encoding="utf-8")).get("mappings")
    except (OSError, ValueError, AttributeError):
        return False
    here = Path(folder).expanduser().resolve()
    return isinstance(entries, dict) and any(key and Path(key) in (here, *here.parents) for key in entries)


def forget_login(folder: str) -> None:
    """Deletes the Keychain item that `claude` made for a throwaway profile; its name comes from the folder's path."""
    if sys.platform == "darwin":
        service = "Claude Code-credentials-" + hashlib.sha256(str(folder).encode("utf-8")).hexdigest()[:8]
        subprocess.run(["/usr/bin/security", "delete-generic-password", "-s", service], capture_output=True, check=False, timeout=30)
