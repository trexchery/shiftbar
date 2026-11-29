"""Small shared helpers: timestamps, alias rules, platform detection."""

from __future__ import annotations

import re
import sys
from datetime import datetime, timezone
from enum import Enum


def get_timestamp() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


_ALIAS_CHARS = re.compile(r"^[a-z0-9_.-]+$")


def normalize_alias(name: str) -> str:
    alias = (name or "").strip().lower()
    if not alias:
        raise ValueError("Alias cannot be empty")
    if alias.isdigit():
        raise ValueError("Alias cannot be all digits (numbers are reserved for account slots)")
    if alias.startswith("-"):
        raise ValueError("Alias cannot start with '-'")
    if not _ALIAS_CHARS.match(alias):
        raise ValueError("Alias may only contain letters, digits, '_', '.' and '-'")
    return alias


class Platform(Enum):
    MACOS = "macos"
    WINDOWS = "windows"
    OTHER = "other"  # only so tests can run on a Linux host
    LINUX = "other"  # alias of OTHER

    @classmethod
    def detect(cls) -> "Platform":
        if sys.platform == "darwin":
            return cls.MACOS
        if sys.platform == "win32":
            return cls.WINDOWS
        return cls.OTHER
