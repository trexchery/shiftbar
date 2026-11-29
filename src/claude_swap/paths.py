"""Filesystem locations. Everything is resolved at call time so tests can redirect HOME."""

from __future__ import annotations

import os
import stat
from pathlib import Path

BACKUP_DIRNAME = ".claude-swap-backup"


def get_default_claude_config_home() -> Path:
    return Path.home() / ".claude"


def get_claude_config_home() -> Path:
    override = os.environ.get("CLAUDE_CONFIG_DIR")
    return Path(override) if override else get_default_claude_config_home()


def _pick_global_config(legacy: Path, modern: Path) -> Path:
    """Claude Code's choice between `<dir>/.config.json` and `<base>/.claude.json`."""
    try:
        info = os.stat(legacy)  # follows symlinks
        if stat.S_ISREG(info.st_mode):
            if info.st_size > 0:
                return legacy
            if info.st_mode & 0o222 and not os.path.exists(modern):
                return legacy
    except OSError:
        pass
    return modern


def get_default_global_config_path() -> Path:
    home = Path.home()
    return _pick_global_config(home / ".claude" / ".config.json", home / ".claude.json")


def get_global_config_path() -> Path:
    override = os.environ.get("CLAUDE_CONFIG_DIR")
    if not override:
        return get_default_global_config_path()
    return _pick_global_config(Path(override) / ".config.json", Path(override) / ".claude.json")


def get_credentials_path() -> Path:
    return get_claude_config_home() / ".credentials.json"


def get_backup_root() -> Path:
    return Path.home() / BACKUP_DIRNAME
