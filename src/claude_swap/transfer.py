"""Export, import and usage import: a JSON archive of accounts (plaintext tokens, user-handled).

Everything except `-` stdout JSON goes to stderr so a pipe stays clean.
"""

from __future__ import annotations

import json
import math
import os
import re
import sys
import tempfile
from importlib import metadata
from pathlib import Path

from claude_swap.credentials import looks_like_api_key
from claude_swap.exceptions import TransferError
from claude_swap.fsutil import replace_with_retry
from claude_swap.locking import FileLock
from claude_swap.models import Platform, get_timestamp, normalize_alias

FORMAT_VERSION = 1
_EMAIL = re.compile(r"^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$")  # also keeps path separators out of file names


def _say(message: str) -> None:
    print(message, file=sys.stderr)


# ---------------------------------------------------------------- shapes

def _parse_payload(text: str, label: str) -> dict:
    try:
        data = json.loads(text)
    except (TypeError, ValueError):
        raise TransferError(f"{label} is not valid JSON") from None
    if not isinstance(data, dict):
        raise TransferError(f"{label} is not a JSON object")
    return data


def _slim_config(config: dict, label: str = "config") -> dict:
    """Only `oauthAccount`: the rest carries the source machine's identity and settings."""
    if not isinstance(config.get("oauthAccount"), dict):
        raise TransferError(f"{label} has no oauthAccount")
    return {"oauthAccount": config["oauthAccount"]}


def _slim_credentials(credentials: dict) -> dict:
    """Only `claudeAiOauth` (siblings are MCP/plugin OAuth or device-bound); other shapes pass through."""
    return {"claudeAiOauth": credentials["claudeAiOauth"]} if "claudeAiOauth" in credentials else credentials


def _read_source(source: str, what: str) -> str:
    if source == "-":
        return sys.stdin.read()
    path = Path(source).expanduser()
    try:
        return path.read_text(encoding="utf-8")
    except FileNotFoundError:
        raise TransferError(f"{what} not found: {path}") from None
    except (OSError, ValueError) as exc:
        raise TransferError(f"cannot read {what} {path}: {exc}") from None


def _identity(record: dict) -> tuple[str, str]:
    return record.get("email", ""), record.get("organizationUuid") or ""


# ---------------------------------------------------------------- export

def _write_private(path: Path, text: str) -> None:
    """Atomic write, never world-readable even for a moment (mkstemp creates 0600)."""
    if path.is_dir():
        raise TransferError(f"{path} is a directory")
    fd, tmp = tempfile.mkstemp(dir=path.parent, prefix=f".{path.name}.", suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as out:
            out.write(text)
        replace_with_retry(tmp, path)
    except BaseException:
        Path(tmp).unlink(missing_ok=True)
        raise
    if sys.platform != "win32":
        os.chmod(path, 0o600)


def _export_entry(switcher, num: str, record: dict, live: bool, full: bool) -> dict:
    """One archive entry. Raises LookupError for missing data (skippable) and TransferError for hard errors."""
    email = record["email"]
    if live:  # the active account's live login is fresher than its backup
        text = switcher._read_credentials()
        try:
            config_text = Path(switcher._get_claude_config_path()).read_text(encoding="utf-8")
        except OSError:
            config_text = ""
        if not text or not config_text:
            raise TransferError(f"Account-{num} ({email}) is active but its live login or config is missing")
    else:
        text = switcher._read_account_credentials(num, email)
        config_text = switcher._read_account_config(num, email)
        if not text or not config_text:
            raise LookupError("no stored credentials or config")
    config = _parse_payload(config_text, "stored config")
    entry = {
        "number": int(num), "email": email, "uuid": record.get("uuid", ""),
        "organizationUuid": record.get("organizationUuid", "") or "",
        "organizationName": record.get("organizationName", "") or "", "added": record.get("added", ""),
    }
    if looks_like_api_key(text):
        entry["credentials"], entry["kind"] = text.strip(), "api_key"
    else:
        creds = _parse_payload(text, "stored credentials")
        entry["credentials"] = creds if full else _slim_credentials(creds)
    entry["config"] = config if full else _slim_config(config, "stored config")
    if record.get("alias"):
        entry["alias"] = record["alias"]
    return entry


def export_accounts(switcher, destination: str, account: str | None = None, full: bool = False) -> int:
    """Write the archive to a path (0600) or stdout (`-`); returns the number of accounts."""
    data = switcher._get_sequence_data_migrated() or {}
    accounts = data.get("accounts") or {}
    named = account is not None
    nums = [str(switcher.resolve_account(account)[0])] if named else sorted(accounts, key=int)
    current = switcher._get_current_account()
    entries = []
    for num in nums:
        record = accounts.get(num)
        if record is None:
            raise TransferError(f"Account-{num} is not managed")
        live = current is not None and _identity(record) == (current[0], current[1] or "")
        try:
            entries.append(_export_entry(switcher, num, record, live, full))
        except LookupError as exc:
            if named:
                raise TransferError(f"Account-{num} ({record['email']}): {exc}") from None
            _say(f"Skipping Account-{num} ({record['email']}): {exc}")
    if not entries:
        raise TransferError("no accounts could be exported")
    active = data.get("activeAccountNumber")
    try:
        version = metadata.version("claude-swap")
    except metadata.PackageNotFoundError:
        version = "unknown"
    platform = switcher.platform
    envelope = {
        "version": FORMAT_VERSION,
        "exportedAt": get_timestamp(),
        "exportedFrom": platform.value if platform in (Platform.MACOS, Platform.WINDOWS) else "unknown",
        "swapVersion": version,
        "encrypted": False,
        "activeAccountNumber": int(active) if active is not None and any(e["number"] == int(active) for e in entries) else None,
        "accounts": entries,
    }
    text = json.dumps(envelope, indent=2) + "\n"
    _say("Warning: the export holds plain-text tokens. Keep it private and delete it after importing.")
    if destination == "-":
        sys.stdout.write(text)
    else:
        path = Path(destination).expanduser()
        _write_private(path, text)
        _say(f"Exported {len(entries)} account(s) to {path}")
    return len(entries)


# ---------------------------------------------------------------- import

def _opt_str(value, what: str, where: str) -> str:
    if value is None:
        return ""
    if not isinstance(value, str):
        raise TransferError(f"{where}: {what} must be a string")
    return value


def _validate_entry(raw, index: int) -> dict:
    where = f"account #{index + 1}"
    if not isinstance(raw, dict):
        raise TransferError(f"{where} is not an object")
    email = raw.get("email")
    if not isinstance(email, str) or not _EMAIL.match(email):
        raise TransferError(f"{where}: invalid email")
    number = raw.get("number")
    if not isinstance(number, int) or isinstance(number, bool) or number < 1:
        raise TransferError(f"{where} ({email}): number must be a positive integer")
    where = f"{where} ({email})"
    entry = {
        "number": number, "email": email,
        "uuid": _opt_str(raw.get("uuid"), "uuid", where),
        "organizationUuid": _opt_str(raw.get("organizationUuid"), "organizationUuid", where),
        "organizationName": _opt_str(raw.get("organizationName"), "organizationName", where),
        "added": _opt_str(raw.get("added"), "added", where) or get_timestamp(),
    }
    alias = _opt_str(raw.get("alias"), "alias", where)
    if alias:
        try:
            entry["alias"] = normalize_alias(alias)
        except ValueError as exc:
            raise TransferError(f"{where}: invalid alias ({exc})") from None
    if not isinstance(raw.get("config"), dict):
        raise TransferError(f"{where}: config must be an object")
    entry["config"] = json.dumps(raw["config"], indent=2)
    creds = raw.get("credentials")
    if isinstance(creds, str):
        if not looks_like_api_key(creds):
            raise TransferError(f"{where}: credentials are not an API key or an OAuth object")
        entry["credentials"], entry["kind"] = creds.strip(), "api_key"
    elif isinstance(creds, dict):
        entry["credentials"] = json.dumps(creds)
    else:
        raise TransferError(f"{where}: credentials must be an OAuth object or an API key")
    return entry


def _validate_envelope(doc: dict) -> list[dict]:
    if doc.get("version") != FORMAT_VERSION:
        raise TransferError(f"unsupported export version: {doc.get('version')!r} (expected {FORMAT_VERSION})")
    if doc.get("encrypted") is True:
        raise TransferError("the export is encrypted; decrypt it first (there is no built-in encryption)")
    raw = doc.get("accounts")
    if not isinstance(raw, list) or not raw:
        raise TransferError("the export has no accounts")
    entries = [_validate_entry(item, i) for i, item in enumerate(raw)]
    seen, aliases = set(), set()
    for entry in entries:
        ident = _identity(entry)
        if ident in seen:
            raise TransferError(f"duplicate account in the export: {entry['email']}")
        seen.add(ident)
        if entry.get("alias"):
            if entry["alias"] in aliases:
                raise TransferError(f"duplicate alias in the export: {entry['alias']}")
            aliases.add(entry["alias"])
    return entries


def _find_slot(data: dict, entry: dict) -> str | None:
    for num, record in (data.get("accounts") or {}).items():
        if _identity(record) == _identity(entry):
            return num
    return None


def _token_dead(switcher, num: str) -> bool:
    try:
        return bool(switcher._slot_token_dead(num))
    except Exception:  # noqa: BLE001 - cannot condemn what cannot be read
        return False


def import_accounts(switcher, source: str, force: bool = False, text: str | None = None) -> dict:
    """Validate the whole archive, then write it. `text` supplies the document (enroll); `source` is then ignored."""
    document = text if text is not None else _read_source(source, "export file")
    envelope = _parse_payload(document, "export file")
    entries = _validate_envelope(envelope)
    active_number = envelope.get("activeAccountNumber")

    switcher._setup_directories()
    switcher._init_sequence_file()
    counts = {"imported": 0, "overwritten": 0, "skipped": 0, "replaced": 0}
    active_slot, written = None, []
    for entry in entries:
        with FileLock(switcher.lock_file):
            data = switcher._get_sequence_data_migrated() or {}
            slot = _find_slot(data, entry)
            replaced = False
            if slot is not None and not force:
                if not _token_dead(switcher, slot):
                    _say(f"Skipped {entry['email']} (already exists, use --force)")
                    counts["skipped"] += 1
                    if entry["number"] == active_number:
                        active_slot = slot
                    continue
                replaced = True
            if slot is None:
                taken = data.get("accounts") or {}
                slot = str(entry["number"]) if str(entry["number"]) not in taken else str(max((int(n) for n in taken), default=0) + 1)
            was_dead = slot in (data.get("accounts") or {}) and _token_dead(switcher, slot)
            existing = (data.get("accounts") or {}).get(slot)
            self_alias = _resolve_alias(data, entry, slot)
            if existing is not None:
                live_pids = _live_pids(switcher, slot, entry["email"])
                if live_pids:
                    _say(f"Warning: Account-{slot} has a running session-mode claude (PID {', '.join(map(str, live_pids))}); "
                         "its profile keeps the pre-import login until restarted through `cswap run`.")
            switcher._write_account_credentials(slot, entry["email"], entry["credentials"])
            switcher._write_account_config(slot, entry["email"], entry["config"])
            ident = (entry["email"], entry["organizationUuid"])
            try:
                switcher._usage_store.clear_dead_token([slot], {slot: ident})
            except Exception:  # noqa: BLE001 - the strike heals on the next fingerprint mismatch anyway
                pass
            record = dict(existing or {})
            record.update({k: entry[k] for k in ("email", "uuid", "organizationUuid", "organizationName", "added")})
            record.pop("kind", None)
            if entry.get("kind"):
                record["kind"] = entry["kind"]
            if self_alias:
                record["alias"] = self_alias
            data.setdefault("accounts", {})[slot] = record
            data["sequence"] = sorted({int(n) for n in data["accounts"]})
            data["lastUpdated"] = get_timestamp()
            switcher._write_json(switcher.sequence_file, data)
        if was_dead:
            _say(f"Cleared the dead-token strike for Account-{slot}.")
        if replaced:
            counts["replaced"] += 1
            _say(f"Replaced {entry['email']} (its stored login was dead)")
        elif existing is not None:
            counts["overwritten"] += 1
            _say(f"Overwrote {entry['email']} (Account-{slot})")
        else:
            counts["imported"] += 1
            _say(f"Imported {entry['email']} as Account-{slot}")
        written.append((slot, ident))
        if entry["number"] == active_number:
            active_slot = slot

    with FileLock(switcher.lock_file):
        data = switcher._get_sequence_data_migrated() or {}
        if active_slot is not None and data.get("activeAccountNumber") is None:
            data["activeAccountNumber"] = int(active_slot)
            data["lastUpdated"] = get_timestamp()
            switcher._write_json(switcher.sequence_file, data)
    summary = f"Done: {counts['imported']} imported, {counts['overwritten']} overwritten, {counts['skipped']} skipped"
    _say(summary + (f", {counts['replaced']} replaced (dead token)" if counts["replaced"] else ""))
    current = switcher._get_current_account()
    for slot, ident in written:
        if current is not None and (current[0], current[1] or "") == ident:
            _say(f"Note: Account-{slot} is the live login; run `cswap --switch-to {slot} --force` to activate the imported "
                 "credentials (a plain switch would back the stale live login over them).")
    return counts


def _resolve_alias(data: dict, entry: dict, slot: str) -> str | None:
    """The entry's alias, unless another local account already holds it."""
    alias = entry.get("alias")
    if not alias:
        return None
    for num, record in (data.get("accounts") or {}).items():
        if num != slot and record.get("alias") == alias:
            _say(f"Warning: alias '{alias}' belongs to Account-{num}; importing {entry['email']} without it.")
            return None
    return alias


def _live_pids(switcher, slot: str, email: str) -> list[int]:
    try:
        return list(switcher._live_session_pids(slot, email))
    except Exception:  # noqa: BLE001
        return []


# ---------------------------------------------------------------- usage import

def _usage_row(row, index: int) -> tuple[str, str]:
    if not isinstance(row, dict):
        raise TransferError(f"usage row #{index + 1} is not an object")
    email = row.get("email")
    if not isinstance(email, str) or not email:
        raise TransferError(f"usage row #{index + 1} has no email")
    org = row.get("organizationUuid")
    if org is not None and not isinstance(org, str):
        raise TransferError(f"usage row #{index + 1} ({email}): organizationUuid must be a string")
    return email, org or ""


def import_usage(switcher, source: str, hold_s: float | None = None) -> dict:
    """Adopt usage readings another machine took (`cswap list --json` rows); the newer reading wins."""
    from claude_swap import json_output

    doc = _parse_payload(_read_source(source, "usage file"), "usage document")
    if doc.get("schemaVersion") != json_output.SCHEMA_VERSION:
        raise TransferError(f"unsupported usage document schemaVersion: {doc.get('schemaVersion')!r} "
                            f"(expected {json_output.SCHEMA_VERSION})")
    rows = doc.get("accounts")
    if not isinstance(rows, list):
        raise TransferError("usage document has no accounts list")
    local = {_identity(r): num for num, r in ((switcher._get_sequence_data_migrated() or {}).get("accounts") or {}).items()}
    readings, identities, names, skipped = {}, {}, {}, 0
    for i, row in enumerate(rows):
        email, org = _usage_row(row, i)
        if row.get("usageStatus") != "ok":
            skipped += 1
            continue
        age = row.get("usageAgeSeconds")
        if isinstance(age, bool) or not isinstance(age, (int, float)) or not math.isfinite(age) or age < 0:
            raise TransferError(f"usage row #{i + 1} ({email}): usageAgeSeconds must be a number of seconds")
        try:
            usage = json_output.usage_from_json(row.get("usage"))
        except ValueError as exc:
            raise TransferError(f"usage row #{i + 1} ({email}): {exc}") from None
        slot = local.get((email, org))
        if slot is None:
            skipped += 1
            continue
        if slot in readings:
            raise TransferError(f"two usage rows match Account-{slot} ({email})")
        readings[slot], identities[slot], names[slot] = (usage, age), (email, org), email
    adopted = switcher._usage_store.adopt(readings, identities, hold_s=hold_s)
    for slot in sorted(readings, key=int):
        if slot in adopted:
            _say(f"Adopted usage for {names[slot]} -> slot {slot}")
        else:
            _say(f"Kept slot {slot}'s own reading for {names[slot]}: it is newer")
    note = ""
    if hold_s is not None:
        note = "; holds lifted" if hold_s == 0 else f"; fetching held for up to {hold_s:g}s"
    _say(f"Done: {len(adopted)} adopted, {len(readings) - len(adopted)} kept, {skipped} skipped{note}")
    return {"adopted": len(adopted), "kept": len(readings) - len(adopted), "skipped": skipped}
