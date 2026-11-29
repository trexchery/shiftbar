"""Folder -> account mappings (`<store>/mappings.json`), keyed by (email, organizationUuid), never by slot."""

from __future__ import annotations

import json
import os
from pathlib import Path

from claude_swap.fsutil import atomic_write_text, read_text_with_retry
from claude_swap.models import get_timestamp

SCHEMA_VERSION = 1


def normalize_path(p) -> str:
    return os.path.normcase(str(Path(p).expanduser().resolve()))


def _same_org(a, b) -> bool:
    return (a or "") == (b or "")


class MappingStore:
    def __init__(self, backup_dir):
        self.path = Path(backup_dir) / "mappings.json"

    def load(self) -> dict[str, dict]:
        try:
            data = json.loads(read_text_with_retry(self.path))
        except (OSError, ValueError):
            return {}
        entries = data.get("mappings") if isinstance(data, dict) else None
        return entries if isinstance(entries, dict) else {}

    all = load

    def _save(self, entries: dict) -> None:
        text = json.dumps({"schemaVersion": SCHEMA_VERSION, "mappings": entries}, indent=2)
        atomic_write_text(self.path, text, prefix=".mappings-", private_dir=True)

    def get(self, path) -> dict | None:
        return self.load().get(normalize_path(path))

    def set(self, path, email: str, org_uuid: str = "") -> None:
        entries = self.load()
        entries[normalize_path(path)] = {
            "email": email,
            "organizationUuid": org_uuid or "",
            "added": get_timestamp(),
        }
        self._save(entries)

    def remove(self, path) -> bool:
        entries = self.load()
        if entries.pop(normalize_path(path), None) is None:
            return False
        self._save(entries)
        return True

    def prune_account(self, email: str, org_uuid: str = "") -> int:
        entries = self.load()
        doomed = [
            key for key, entry in entries.items()
            if isinstance(entry, dict) and entry.get("email") == email
            and _same_org(entry.get("organizationUuid"), org_uuid)
        ]
        for key in doomed:
            del entries[key]
        if doomed:
            self._save(entries)
        return len(doomed)

    def resolve(self, cwd) -> tuple[str, dict] | None:
        target = Path(normalize_path(cwd))
        best: tuple[str, dict] | None = None
        for key, entry in self.load().items():
            if not key or not isinstance(entry, dict):
                continue
            candidate = Path(key)
            if candidate != target and candidate not in target.parents:
                continue
            if best is None or len(key) > len(best[0]):
                best = (key, entry)
        return best
