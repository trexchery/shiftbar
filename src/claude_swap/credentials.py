"""Credential storage: the live Claude login, per-slot sealed backups, and the unclaimed stash.

`CredentialStore` reads everything it needs from a host object (`platform`, `credentials_dir`,
`_logger`, optional `lock_file`) at call time and never calls a host method. State here is
process-local and in memory only.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import secrets
import time
import unicodedata
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable, NamedTuple

from claude_swap import dpapi, macos_keychain
from claude_swap.exceptions import CredentialError, CredentialReadError, CredentialWriteError
from claude_swap.fsutil import atomic_write_text, read_text_with_retry
from claude_swap.locking import FileLock
from claude_swap.models import Platform, get_timestamp
from claude_swap.paths import get_credentials_path, get_default_claude_config_home, get_global_config_path

SECURITY_SERVICE = "claude-swap"
CLAUDE_CODE_KEYCHAIN_SERVICE = "Claude Code-credentials"
CLAUDE_CODE_MANAGED_KEYCHAIN_SERVICE = "Claude Code"
KEYCHAIN_RECHECK_COOLDOWN_S = 60.0
SHARED_CREDENTIAL_KEYS = frozenset(
    {"mcpOAuth", "mcpOAuthClientConfig", "mcpXaaIdp", "mcpXaaIdpConfig", "pluginSecrets"})
ACCOUNT_CREDENTIAL_KEYS = frozenset({"claudeAiOauth", "trustedDeviceToken"})

_OAUTH_PREFIXES = ("sk-ant-oat", "sk-ant-ort")
_STASH_ID = re.compile(r"^[A-Za-z0-9_-]+$")


class ActiveCredentials(NamedTuple):
    value: str | None
    keychain_unavailable: bool
    degraded: bool = False


# ------------------------------------------------------------------ pure helpers

def looks_like_api_key(credentials: str | None) -> bool:
    text = credentials.strip() if isinstance(credentials, str) else ""
    return text.startswith("sk-ant-") and not text.startswith(_OAUTH_PREFIXES)


def approved_form(api_key: str) -> str:
    return api_key.strip()[-20:]


def _json_object(text) -> dict | None:
    try:
        data = json.loads(text)
    except (TypeError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def shared_credential_fields(credentials: str | None) -> dict | None:
    data = _json_object(credentials)
    if data is None:
        return None
    return {k: v for k, v in data.items() if k in SHARED_CREDENTIAL_KEYS}


def merge_shared_credential_fields(target_credentials: str, shared_fields: dict | None) -> str:
    """Carry the machine-shared keys of the live credential onto a slot's credential."""
    data = _json_object(target_credentials)
    if data is None or "claudeAiOauth" not in data or shared_fields is None:
        return target_credentials
    merged = {k: v for k, v in data.items() if k not in SHARED_CREDENTIAL_KEYS}
    merged.update(shared_fields)
    return json.dumps(merged)


def keychain_service_for_config_dir(raw_config_dir: str) -> str:
    """`Claude Code-credentials-<h>`: h = first 8 hex of sha256 of the NFC-normalised raw string."""
    digest = hashlib.sha256(unicodedata.normalize("NFC", raw_config_dir).encode("utf-8")).hexdigest()
    return f"{CLAUDE_CODE_KEYCHAIN_SERVICE}-{digest[:8]}"


def _real(path) -> str:
    return os.path.normcase(os.path.realpath(path))


def _unlink(path: Path) -> None:
    try:
        path.unlink()
    except FileNotFoundError:
        pass


# ------------------------------------------------------------------ the store

class CredentialStore:
    def __init__(self, host):
        self._host = host
        self._failed = False  # a Keychain operation failed and no success has superseded it
        self._reprobe_at: float | None = None  # monotonic deadline for trying the Keychain again
        self._pinned = False  # file mode for the rest of the process
        self._last_active_credentials_backend: str | None = None

    # -- host view
    @property
    def _is_mac(self) -> bool:
        return self._host.platform == Platform.MACOS

    @property
    def _dir(self) -> Path:
        return Path(self._host.credentials_dir)

    @property
    def _log(self):
        return self._host._logger

    # -- Keychain capability
    def _use_keychain(self) -> bool:
        if not self._is_mac or self._pinned:
            return False
        if self._reprobe_at is None:
            return True
        if time.monotonic() >= self._reprobe_at:
            self._failed, self._reprobe_at = False, None  # lapse: probe again
            return True
        return False

    @property
    def _keychain_unreadable(self) -> bool:
        self._use_keychain()  # lets the re-probe lapse
        return self._failed

    def _kc(self, operation: str, *args):
        try:
            result = getattr(macos_keychain, operation)(*args)
        except macos_keychain.KEYCHAIN_ERRORS as error:
            self._failed = True
            self._reprobe_at = time.monotonic() + KEYCHAIN_RECHECK_COOLDOWN_S
            self._log.warning("Keychain %s failed: %s", operation, error)
            raise
        if self._reprobe_at is None or time.monotonic() >= self._reprobe_at:
            self._failed, self._reprobe_at = False, None  # inside the cooldown a stray success changes nothing
        return result

    def _pin_file_mode(self, old_item_deleted: bool) -> None:
        """After a fallback write: never trust the Keychain again this process (a stale item may remain)."""
        self._pinned = True
        if old_item_deleted:
            self._failed, self._reprobe_at = False, None
        else:
            self._failed = True

    # ------------------------------------------------------------ active credential: read

    def _active_services(self) -> list[str]:
        env = os.environ
        if "CLAUDE_SECURESTORAGE_CONFIG_DIR" in env:
            override = env["CLAUDE_SECURESTORAGE_CONFIG_DIR"]
            return [keychain_service_for_config_dir(override) if override else CLAUDE_CODE_KEYCHAIN_SERVICE]
        raw = env.get("CLAUDE_CONFIG_DIR")
        if not raw:
            return [CLAUDE_CODE_KEYCHAIN_SERVICE]
        services = [keychain_service_for_config_dir(raw)]
        if _real(raw) == _real(get_default_claude_config_home()):
            services.append(CLAUDE_CODE_KEYCHAIN_SERVICE)
        return services

    @staticmethod
    def _is_default_profile() -> bool:
        raw = os.environ.get("CLAUDE_CONFIG_DIR")
        return not raw or _real(raw) == _real(get_default_claude_config_home())

    def _read_active_keychain(self) -> str:
        """First non-empty OAuth item; two attempts per item; a failure ends the walk (raises)."""
        account = macos_keychain.keychain_account_name()
        for service in self._active_services():
            for attempt in range(2):
                try:
                    value = self._kc("get_password", service, account)
                except macos_keychain.KEYCHAIN_ERRORS:
                    if attempt:
                        raise
                    time.sleep(0.3)
                    continue
                if value and value.strip():
                    return value
                break
        return ""

    def _read_global_config_key(self, key: str) -> str:
        data = _json_object(self._try_read(get_global_config_path()))
        value = data.get(key) if data else None
        return value if isinstance(value, str) else ""

    @staticmethod
    def _try_read(path: Path) -> str | None:
        try:
            return read_text_with_retry(path)
        except (OSError, ValueError):
            return None

    def _read_active_credentials(self) -> ActiveCredentials:
        """Keychain (macOS), then `.credentials.json`, then the managed API key. Never mutates."""
        if self._use_keychain():
            try:
                value = self._read_active_keychain()
            except macos_keychain.KEYCHAIN_ERRORS:
                pass
            else:
                if value:
                    return ActiveCredentials(value, False, False)
        try:
            text = read_text_with_retry(get_credentials_path())
        except FileNotFoundError:
            text = ""
        except (OSError, ValueError):
            degraded = self._keychain_unreadable
            return ActiveCredentials(None, degraded, degraded)
        if text.strip():
            return ActiveCredentials(text, False, self._keychain_unreadable)
        if self._is_default_profile():
            key = ""
            if self._use_keychain():
                try:
                    key = self._kc("get_password", CLAUDE_CODE_MANAGED_KEYCHAIN_SERVICE,
                                   macos_keychain.keychain_account_name()) or ""
                except macos_keychain.KEYCHAIN_ERRORS:
                    key = ""
            key = key.strip() or self._read_global_config_key("primaryApiKey").strip()
            if key:
                return ActiveCredentials(key, False, self._keychain_unreadable)
        degraded = self._keychain_unreadable
        return ActiveCredentials("", degraded, degraded)

    def _read_credentials(self) -> str | None:
        return self._read_active_credentials().value

    # ------------------------------------------------------------ active credential: write

    def _write_credentials(self, credentials: str) -> None:
        if looks_like_api_key(credentials):
            self._write_managed_credentials(credentials.strip())
        else:
            self._write_oauth_credentials(credentials)

    def _write_file(self, path: Path, text: str) -> None:
        try:
            atomic_write_text(path, text)
        except OSError as error:
            raise CredentialWriteError(f"Could not write {path}: {error}") from error

    def _write_oauth_credentials(self, credentials: str) -> None:
        path = get_credentials_path()
        account = macos_keychain.keychain_account_name()
        if self._use_keychain():
            try:
                self._kc("set_password", self._active_services()[0], account, credentials)
            except macos_keychain.KEYCHAIN_ERRORS:
                pass
            else:
                if path.exists():  # bump its mtime so running sessions reload; never create one
                    self._write_file(path, credentials)
                self._last_active_credentials_backend = "keychain"
                self._clear_managed_key()
                return
        self._write_file(path, credentials)
        self._last_active_credentials_backend = "file"
        if self._is_mac:  # Claude reads the Keychain first: a stale item would shadow the file
            self._pin_file_mode(self._delete_active_keychain_items())
        self._clear_managed_key()

    def _delete_active_keychain_items(self) -> bool:
        """Best effort; True when every active item is confirmed gone."""
        account = macos_keychain.keychain_account_name()
        confirmed = True
        for service in self._active_services():
            try:
                self._kc("delete_password", service, account)
            except macos_keychain.KEYCHAIN_ERRORS:
                confirmed = False
        return confirmed

    def _write_managed_credentials(self, api_key: str) -> None:
        in_keychain = False
        if self._use_keychain() and self._is_default_profile():
            try:
                self._kc("set_password", CLAUDE_CODE_MANAGED_KEYCHAIN_SERVICE,
                         macos_keychain.keychain_account_name(), api_key)
                in_keychain = True
            except macos_keychain.KEYCHAIN_ERRORS:
                pass

        def update(config: dict) -> None:
            responses = config.get("customApiKeyResponses")
            if not isinstance(responses, dict):
                responses = {}
            approved = responses.get("approved")
            approved = list(approved) if isinstance(approved, list) else []
            if approved_form(api_key) not in approved:
                approved.append(approved_form(api_key))
            responses["approved"] = approved
            responses.setdefault("rejected", [])
            config["customApiKeyResponses"] = responses
            if in_keychain:
                config.pop("primaryApiKey", None)
            else:
                config["primaryApiKey"] = api_key

        self._update_global_config(update)
        self._last_active_credentials_backend = "keychain" if in_keychain else "file"
        if self._is_mac and not in_keychain and self._is_default_profile():
            self._pin_file_mode(False)  # unverified residual
        self._clear_oauth_credential()

    def _clear_oauth_credential(self) -> None:
        """Remove the OAuth login (Keychain item and file) so only one auth axis stays active."""
        if self._use_keychain():
            account = macos_keychain.keychain_account_name()
            try:
                for service in self._active_services():
                    self._kc("delete_password", service, account)
            except macos_keychain.KEYCHAIN_ERRORS as error:
                raise CredentialWriteError(f"Could not remove the OAuth Keychain item: {error}") from error
        path = get_credentials_path()
        try:
            _unlink(path)
        except OSError as error:
            raise CredentialWriteError(f"Could not remove {path}: {error}") from error

    def _clear_managed_key(self) -> None:
        """Drop the managed API key (Keychain item and `primaryApiKey`); never raises."""
        if self._use_keychain() and self._is_default_profile():
            try:
                self._kc("delete_password", CLAUDE_CODE_MANAGED_KEYCHAIN_SERVICE,
                         macos_keychain.keychain_account_name())
            except macos_keychain.KEYCHAIN_ERRORS:
                pass
        try:
            self._update_global_config(lambda config: config.pop("primaryApiKey", None), only_if="primaryApiKey")
        except CredentialWriteError as error:
            self._log.warning("Could not clear primaryApiKey: %s", error)

    def _update_global_config(self, mutate: Callable[[dict], object], only_if: str | None = None) -> None:
        """Key-scoped read-modify-write of the global config. Refuses to overwrite what it cannot parse."""
        path = get_global_config_path()
        try:
            text = read_text_with_retry(path)
        except FileNotFoundError:
            if only_if:
                return
            config: dict = {}
        except (OSError, ValueError) as error:
            raise CredentialWriteError(f"Cannot read {path}: {error}") from error
        else:
            parsed = _json_object(text)
            if parsed is None:
                raise CredentialWriteError(f"{path} is not a valid JSON object; refusing to overwrite it")
            config = parsed
        if only_if and only_if not in config:
            return
        mutate(config)
        self._write_file(path, json.dumps(config, indent=2))

    # ------------------------------------------------------------ slot backups

    def _backup_enc_path(self, num, email: str) -> Path:
        return self._dir / f".creds-{num}-{email}.enc"

    def _prev_backup_path(self, num, email: str) -> Path:
        return self._dir / f".creds-{num}-{email}.enc.prev"

    @staticmethod
    def _backup_username(num, email: str) -> str:
        return f"account-{num}-{email}"

    def _kc_read_backup(self, username: str) -> str | None:
        return self._kc("get_password", SECURITY_SERVICE, username)

    def _kc_write_backup(self, username: str, value: str) -> None:
        self._kc("set_password", SECURITY_SERVICE, username, value)

    def _kc_delete_backup(self, username: str) -> None:
        self._kc("delete_password", SECURITY_SERVICE, username)

    def _write_sealed(self, path: Path, text: str) -> None:
        try:
            atomic_write_text(path, dpapi.seal(text), private_dir=True)
        except OSError as error:
            raise CredentialWriteError(f"Could not write {path.name}: {error}") from error

    @staticmethod
    def _read_sealed(path: Path) -> tuple[str, bool]:
        """(text, failed). Absent, empty or undecodable files give ("", False); OS errors give ("", True)."""
        try:
            os.stat(path)  # raises, unlike Path.exists() on newer Pythons
            raw = read_text_with_retry(path)
        except FileNotFoundError:
            return "", False
        except OSError:
            return "", True
        except ValueError:
            return "", False
        try:
            return dpapi.unseal(raw), False
        except Exception:
            return "", False

    def _read_either(self, enc_path: Path, username: str) -> tuple[str, bool]:
        """`.enc` wins on every platform; on macOS a missing or corrupt one falls through to the Keychain."""
        value, failed = self._read_sealed(enc_path)
        if value:
            return value, False
        if self._use_keychain():
            try:
                item = self._kc_read_backup(username)
            except macos_keychain.KEYCHAIN_ERRORS:
                failed = True
            else:
                if item:
                    return item, False
        return "", failed

    def _read_account_credentials_ex(self, num, email: str) -> tuple[str, bool]:
        return self._read_either(self._backup_enc_path(num, email), self._backup_username(num, email))

    def _read_account_credentials(self, num, email: str, failed: list | None = None) -> str:
        value, unreadable = self._read_account_credentials_ex(num, email)
        if unreadable and failed is not None:
            failed.append((str(num), email))
        return value

    def _read_previous_backup(self, num, email: str) -> str:
        return self._read_either(self._prev_backup_path(num, email), self._backup_username(num, email) + ".prev")[0]

    def _retain_previous(self, num, email: str, new_value: str) -> None:
        """Keep the one previous generation. Best effort: never blocks the write."""
        try:
            current, unreadable = self._read_account_credentials_ex(num, email)
            if unreadable or not current or current == new_value:
                return
            prev = self._prev_backup_path(num, email)
            if self._use_keychain():
                try:
                    self._kc_write_backup(self._backup_username(num, email) + ".prev", current)
                    _unlink(prev)  # a stale file would shadow the Keychain copy
                    return
                except macos_keychain.KEYCHAIN_ERRORS:
                    pass
            self._write_sealed(prev, current)
        except (OSError, CredentialError, *macos_keychain.KEYCHAIN_ERRORS) as error:
            self._log.debug("Could not retain previous backup for slot %s: %s", num, error)

    def _write_account_credentials(self, num, email: str, creds: str) -> None:
        enc = self._backup_enc_path(num, email)
        username = self._backup_username(num, email)
        self._retain_previous(num, email, creds)
        if self._use_keychain():
            try:
                self._kc_write_backup(username, creds)
            except macos_keychain.KEYCHAIN_ERRORS:
                pass
            else:
                try:  # an old file would shadow the Keychain item on read
                    _unlink(enc)
                except OSError:
                    self._write_sealed(enc, creds)
                return
        self._write_sealed(enc, creds)
        if self._is_mac:
            try:
                self._kc_delete_backup(username)
            except macos_keychain.KEYCHAIN_ERRORS:
                pass

    def _delete_account_credentials(self, num, email: str) -> None:
        """Best effort: every file and Keychain copy, current and previous, also under the legacy None slot."""
        for slot in (num, "None"):
            for path in (self._backup_enc_path(slot, email), self._prev_backup_path(slot, email)):
                try:
                    _unlink(path)
                except OSError:
                    pass
            if self._use_keychain():
                for suffix in ("", ".prev"):
                    try:
                        self._kc_delete_backup(self._backup_username(slot, email) + suffix)
                    except macos_keychain.KEYCHAIN_ERRORS:
                        pass

    def delete_account_credentials_strict(self, num, email: str) -> None:
        """Best-effort sweep, then delete the served copies with errors propagating; fail closed."""
        self._delete_account_credentials(num, email)
        try:
            _unlink(self._backup_enc_path(num, email))
            if self._is_mac:
                self._kc_delete_backup(self._backup_username(num, email))
        except (OSError, *macos_keychain.KEYCHAIN_ERRORS) as error:
            raise CredentialError(f"Could not delete the backup for slot {num}: {error}") from error
        value, unreadable = self._read_account_credentials_ex(num, email)
        if value or unreadable:
            raise CredentialError(f"Backup for slot {num} could not be confirmed deleted")

    def delete_previous_backup(self, num, email: str) -> None:
        try:
            _unlink(self._prev_backup_path(num, email))
        except OSError:
            pass
        if self._use_keychain():
            try:
                self._kc_delete_backup(self._backup_username(num, email) + ".prev")
            except macos_keychain.KEYCHAIN_ERRORS:
                pass

    # ------------------------------------------------------------ unclaimed stash

    def _stash_entry_path(self, entry_id: str) -> Path:
        if not _STASH_ID.match(entry_id):
            raise CredentialError(f"Invalid unclaimed credential id: {entry_id!r}")
        return self._dir / f".unclaimed-{entry_id}.enc"

    @property
    def _manifest_path(self) -> Path:
        return self._dir / ".unclaimed-manifest.json"

    def _write_unclaimed_credential(self, credentials: str, context: dict) -> str:
        """Safety copy of live bytes before they are overwritten; any failure raises (no copy, no overwrite)."""
        stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S")
        digest = hashlib.sha256(credentials.encode("utf-8")).hexdigest()[:12]
        entry_id = f"{stamp}-{digest}-{secrets.token_hex(3)}"
        self._write_sealed(self._stash_entry_path(entry_id), credentials)  # bytes first, row second
        row = {"createdAt": get_timestamp(), **context}
        self._mutate_stash_manifest(lambda entries: entries.__setitem__(entry_id, row))
        return entry_id

    def _read_stash_manifest_ex(self) -> tuple[dict, str]:
        """(entries, verdict) with verdict "ok" (absent counts), "unreadable" or "corrupt"."""
        try:
            text = read_text_with_retry(self._manifest_path)
        except FileNotFoundError:
            return {}, "ok"
        except UnicodeDecodeError:
            return {}, "corrupt"
        except OSError:
            return {}, "unreadable"
        data = _json_object(text)
        entries = data.get("entries") if data else None
        if not isinstance(entries, dict):
            return {}, "corrupt"
        return entries, "ok"

    def _mutate_stash_manifest(self, mutate: Callable[[dict], object]) -> None:
        with FileLock(self._dir / ".unclaimed-manifest.lock"):
            entries, verdict = self._read_stash_manifest_ex()
            if verdict == "unreadable":
                raise CredentialReadError("The unclaimed-credential manifest cannot be read")
            if verdict == "corrupt":
                aside = self._manifest_path.with_name(f".unclaimed-manifest.json.corrupt-{int(time.time())}")
                try:
                    os.replace(self._manifest_path, aside)
                except OSError as error:
                    raise CredentialWriteError(f"Could not set aside the corrupt manifest: {error}") from error
            mutate(entries)
            try:
                atomic_write_text(self._manifest_path,
                                  json.dumps({"schemaVersion": 1, "entries": entries}, indent=2),
                                  private_dir=True)
            except OSError as error:
                raise CredentialWriteError(f"Could not write the unclaimed manifest: {error}") from error

    def _unclaimed_files(self) -> list[Path]:
        """Entry files on disk; raises OSError when the directory cannot be listed."""
        try:
            names = os.listdir(self._dir)
        except FileNotFoundError:
            return []
        return [self._dir / n for n in names if n.startswith(".unclaimed-") and n.endswith(".enc")]

    def has_unclaimed_files(self) -> bool:
        """True when any entry file exists; an unknowable answer counts as True."""
        try:
            return bool(self._unclaimed_files())
        except OSError:
            return True

    def _list_unclaimed_credentials(self) -> dict[str, dict]:
        entries, _ = self._read_stash_manifest_ex()
        listing = {k: dict(v) for k, v in entries.items() if isinstance(v, dict)}
        try:
            files = self._unclaimed_files()
        except OSError:
            files = []
        for path in files:  # entry files lacking a row are still recoverable
            entry_id = path.name[len(".unclaimed-"):-len(".enc")]
            listing.setdefault(entry_id, {"createdAt": None})
        return listing

    def _read_unclaimed_credential(self, entry_id: str) -> tuple[str, bool]:
        return self._read_sealed(self._stash_entry_path(entry_id))

    def _remove_unclaimed_credential(self, entry_id: str) -> None:
        _unlink(self._stash_entry_path(entry_id))
        self._mutate_stash_manifest(lambda entries: entries.pop(entry_id, None))
