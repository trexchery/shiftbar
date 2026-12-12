"""`ClaudeAccountSwitcher`: the account roster, the live login and everything that moves between them.

Layout: this module holds state, identity, account management and the switch itself. The credential-safety
machinery (consume gate, refresh, follow_logins) lives in `switcher_gate`, usage collection and `list`/`status`
in `switcher_usage`; both are mixed into the class.
"""

from __future__ import annotations

import contextlib
import getpass
import json
import os
import re
import shutil
import sys
import threading
import time
from pathlib import Path

from claude_swap import claude_locks, oauth, poll_policy, printer, session
from claude_swap import json_output as jo
from claude_swap.credentials import (
    CLAUDE_CODE_KEYCHAIN_SERVICE,
    CredentialStore,
    keychain_service_for_config_dir,
    looks_like_api_key,
    merge_shared_credential_fields,
    shared_credential_fields,
)
from claude_swap.exceptions import (
    AccountNotFoundError,
    ConfigError,
    CredentialReadError,
    SessionError,
    SwitchError,
    ValidationError,
)
from claude_swap.fsutil import atomic_write_text, read_text_with_retry
from claude_swap.locking import FileLock
from claude_swap.logging_config import setup_logging
from claude_swap.mappings import MappingStore
from claude_swap.models import Platform, get_timestamp, normalize_alias
from claude_swap.paths import (
    get_backup_root,
    get_default_claude_config_home,
    get_global_config_path,
)
from claude_swap.settings import load_settings, parse_model_names
from claude_swap.switcher_gate import (
    FOLLOW_REFRESH_MS,
    GateMixin,
    fp,
    is_expired,
    is_wiped,
    org_compatible,
)
from claude_swap.switcher_usage import UsageMixin
from claude_swap.usage_store import UsageStore

EMAIL_RE = re.compile(r"^[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$")
RE_ADD_HINT = "Re-add with: cswap --add-account --slot {n}"
_YES = ("y", "yes")


def _tag(record: dict) -> str:
    return record.get("organizationName") or "personal"


def _ref(number, email: str) -> dict:
    return jo.account_ref(None if number is None else int(number), email)


class ClaudeAccountSwitcher(UsageMixin, GateMixin):
    FOLLOW_REFRESH_MS = FOLLOW_REFRESH_MS

    def __init__(self, debug: bool = False):
        self.home = Path.home()
        self.platform = Platform.detect()
        self.backup_dir = get_backup_root()
        self.sequence_file = self.backup_dir / "sequence.json"
        self.configs_dir = self.backup_dir / "configs"
        self.credentials_dir = self.backup_dir / "credentials"
        self.lock_file = self.backup_dir / ".lock"
        self._logger = setup_logging(self.backup_dir, debug)
        self._usage_store = UsageStore(self.backup_dir / "cache")
        self._store = CredentialStore(self)
        self._mappings = MappingStore(self.backup_dir)
        self.force_usage_refresh = False
        self._tls = threading.local()  # per-thread: the active credential read and the slots read as unreadable
        self._verdicts: dict = {}
        self._warned: set = set()
        self._poll_pinned = None
        self._poll_cache = None

    # ================================================================ files, roster, locks

    def _lock(self) -> FileLock:
        return FileLock(self.lock_file)

    def _setup_directories(self) -> None:
        for directory in (self.backup_dir, self.configs_dir, self.credentials_dir):
            directory.mkdir(parents=True, exist_ok=True)
            if os.name != "nt":
                os.chmod(directory, 0o700)

    def _init_sequence_file(self) -> None:
        if not self.sequence_file.exists():
            self._write_json(self.sequence_file, {"activeAccountNumber": None, "lastUpdated": get_timestamp(),
                                                  "sequence": [], "accounts": {}})

    def _write_json(self, path, data) -> None:
        """Atomic, validated JSON write (the rename is the commit point of every multi-step operation)."""
        if Path(path) == self.sequence_file and isinstance(data, dict):
            data["lastUpdated"] = get_timestamp()
        text = json.dumps(data, indent=2)
        try:
            json.loads(text)
        except ValueError:
            raise ConfigError("Generated invalid JSON") from None
        atomic_write_text(path, text, prefix=".write-")

    def _write_roster(self, data: dict) -> None:
        data["sequence"] = sorted(int(n) for n in data.get("accounts", {}))
        self._write_json(self.sequence_file, data)

    def _get_sequence_data(self) -> dict | None:
        """The roster; None when absent. A present-but-unreadable roster is an error, never an empty one."""
        try:
            text = read_text_with_retry(self.sequence_file)
        except FileNotFoundError:
            return None
        except (OSError, ValueError) as exc:
            raise ConfigError(f"Cannot read {self.sequence_file.name}: {exc}") from exc
        try:
            data = json.loads(text)
        except ValueError:
            raise ConfigError(f"{self.sequence_file.name} is not valid JSON; fix or restore it (it is never treated as empty)") from None
        if not isinstance(data, dict) or not isinstance(data.get("accounts", {}), dict):
            raise ConfigError(f"{self.sequence_file.name} does not hold a roster object")
        data.setdefault("accounts", {})
        data.setdefault("sequence", [])
        data.setdefault("activeAccountNumber", None)
        return data

    _get_sequence_data_migrated = _get_sequence_data  # tolerant reads replaced the on-disk migration

    def _require_roster(self) -> dict:
        data = self._get_sequence_data()
        if data is None:
            raise ConfigError("No accounts are managed yet")
        return data

    @staticmethod
    def _find_account_slot(data: dict, email: str, org: str) -> str | None:
        for slot, record in (data.get("accounts") or {}).items():
            if record.get("email") == email and (record.get("organizationUuid") or "") == (org or ""):
                return slot
        return None

    def _get_next_account_number(self, data: dict | None = None) -> str:
        data = data if data is not None else (self._get_sequence_data() or {})
        return str(max((int(n) for n in data.get("accounts", {})), default=0) + 1)

    @staticmethod
    def _prompt(text: str) -> str | None:
        try:
            return input(text).strip()
        except (EOFError, KeyboardInterrupt):
            return None

    # ================================================================ live login

    def _get_claude_config_path(self) -> Path:
        return get_global_config_path()

    def _read_config_json(self, path=None, strict: bool = False) -> dict | None:
        path = path or self._get_claude_config_path()
        try:
            text = read_text_with_retry(path)
        except FileNotFoundError:
            return None
        except (OSError, ValueError) as exc:
            if strict:
                raise ConfigError(f"Cannot read {Path(path).name}: {exc}") from exc
            return None
        try:
            data = json.loads(text)
        except ValueError:
            data = None
        if not isinstance(data, dict):
            if strict:
                raise ConfigError(f"{Path(path).name} is not a JSON object")
            return None
        return data

    def _live_account(self) -> dict | None:
        account = (self._read_config_json() or {}).get("oauthAccount")
        return account if isinstance(account, dict) and account.get("emailAddress") else None

    def _get_current_account(self) -> tuple[str, str] | None:
        account = self._live_account()
        return None if account is None else (account["emailAddress"], account.get("organizationUuid") or "")

    def has_live_login(self) -> bool:
        return self._live_account() is not None

    def current_account_number(self) -> str | None:
        current = self._get_current_account()
        data = self._get_sequence_data() if current else None
        return self._find_account_slot(data, *current) if data else None

    def _read_active(self):
        return self._store._read_active_credentials()

    def _read_credentials(self) -> str | None:
        return self._store._read_credentials()

    # ================================================================ per-slot material

    def _config_path(self, num, email: str) -> Path:
        return self.configs_dir / f".claude-config-{num}-{email}.json"

    def _read_account_credentials(self, num, email: str, failed: list | None = None) -> str:
        return self._store._read_account_credentials(num, email, failed)

    def _read_account_credentials_ex(self, num, email: str) -> tuple[str, bool]:
        return self._store._read_account_credentials_ex(num, email)

    def _write_account_credentials(self, num, email: str, creds: str) -> None:
        """Write a backup and make any session profile of the slot re-bootstrap (caller holds the store lock)."""
        self._store._write_account_credentials(num, email, creds)
        self._invalidate_session_credentials(num, email)

    def _read_account_config(self, num, email: str) -> str:
        try:
            return self._config_path(num, email).read_text(encoding="utf-8")
        except (OSError, ValueError):
            return ""

    def _write_account_config(self, num, email: str, text: str) -> None:
        atomic_write_text(self._config_path(num, email), text, private_dir=True)

    def _delete_account_config(self, num, email: str) -> None:
        try:
            self._config_path(num, email).unlink(missing_ok=True)
        except OSError:
            pass

    read_account_credentials = _read_account_credentials
    write_account_credentials = _write_account_credentials
    read_account_config = _read_account_config

    def _read_target_credentials(self, num: str, email: str) -> str:
        value, unreadable = self._read_account_credentials_ex(num, email)
        if value:
            return value
        if unreadable:
            raise SwitchError(f"Account-{num}'s backup is in the macOS Keychain but it is unreadable right now "
                              "(locked or no GUI session). Retry from a GUI terminal; do not re-add.")
        raise SwitchError(f"Account-{num} has no stored credentials. " + RE_ADD_HINT.format(n=num))

    def _read_target_config(self, num: str, email: str) -> dict:
        text = self._read_account_config(num, email)
        if not text:
            raise SwitchError(f"Account-{num} has no stored config backup. " + RE_ADD_HINT.format(n=num))
        try:
            config = json.loads(text)
        except ValueError as exc:
            raise SwitchError(f"Invalid backup config: {exc}") from exc
        if not isinstance(config, dict) or not isinstance(config.get("oauthAccount"), dict):
            raise SwitchError("Invalid oauthAccount in backup")
        return config

    # ================================================================ sessions

    def _session_dir(self, num, email: str) -> Path:
        return session.session_dir_for(self.backup_dir, str(num), email)

    def _scan_profile(self, num, email: str) -> tuple[list[int], int]:
        profile = self._session_dir(num, email)
        try:
            live, unreadable = session.scan_live_sessions(profile)
            return [s.pid for s in live] + session.live_run_marker_pids(profile), unreadable
        except OSError:
            return [], 1  # not knowing is not "nobody here"

    def _live_session_pids(self, num, email: str) -> list[int]:
        return list(dict.fromkeys(self._scan_profile(num, email)[0]))

    def live_session_pids_for(self, num, email: str) -> list[int]:
        return self._live_session_pids(num, email)

    def _unreadable_records(self, num, email: str) -> int:
        return self._scan_profile(num, email)[1]

    def _guard_no_session(self, num, email: str, action: str) -> None:
        pids, unreadable = self._live_session_pids(num, email), self._unreadable_records(num, email)
        if pids:
            raise SessionError(f"Cannot {action} Account-{num} ({email}): a session-mode Claude is running on it "
                               f"(PID {', '.join(map(str, pids))}). Exit it first.")
        if unreadable:
            raise SessionError(f"Cannot {action} Account-{num} ({email}): {unreadable} session record(s) could not be "
                               "read, so a running session cannot be ruled out.")

    def _invalidate_session_credentials(self, num, email: str) -> None:
        profile = self._session_dir(num, email)
        if not profile.is_dir():
            return
        try:
            in_use = bool(self._live_session_pids(num, email)) or bool(self._unreadable_records(num, email))
        except Exception:  # noqa: BLE001
            in_use = True
        if in_use:
            session.mark_session_stale(profile)  # it re-bootstraps once it exits
        else:
            session.invalidate_profile(profile)

    def _refuse_session_shell(self) -> None:
        raw = os.environ.get("CLAUDE_CONFIG_DIR")
        if not raw:
            return
        sessions = os.path.normcase(os.path.realpath(self.backup_dir / "sessions"))
        here = os.path.normcase(os.path.realpath(raw))
        if here == sessions or here.startswith(sessions + os.sep):
            raise SwitchError("This shell runs inside a `cswap run` session (CLAUDE_CONFIG_DIR points at a session "
                              "profile). Unset CLAUDE_CONFIG_DIR and run the command again.")

    def _remove_slot_files(self, num: str, record: dict) -> None:
        """The one chokepoint that deletes a slot's material; refuses under a live session."""
        email = record["email"]
        self._guard_no_session(num, email, "remove")
        self._store._delete_account_credentials(num, email)
        self._delete_account_config(num, email)
        profile = self._session_dir(num, email)
        session.delete_macos_keychain_entry(profile)
        shutil.rmtree(profile, ignore_errors=True)
        session.clear_session_stale(profile)

    # ================================================================ identifiers, aliases, accessors

    @staticmethod
    def _alias_slot(data: dict, alias: str) -> str | None:
        wanted = alias.strip().lower()
        for slot, record in (data.get("accounts") or {}).items():
            if (record.get("alias") or "").lower() == wanted:
                return slot
        return None

    def _resolve_account_identifier(self, identifier, data: dict | None = None) -> str:
        data = data if data is not None else self._require_roster()
        accounts = data.get("accounts") or {}
        ident = str(identifier).strip()
        if ident.isdigit():
            slot = str(int(ident))
            if slot not in accounts:
                raise AccountNotFoundError(f"Account-{slot} does not exist")
            return slot
        slot = self._alias_slot(data, ident)
        if slot is not None:
            return slot
        matches = [s for s, r in accounts.items() if r.get("email") == ident]
        if len(matches) > 1:
            listing = ", ".join(f"{s} [{_tag(accounts[s])}]" for s in matches)
            raise ConfigError(f"Email '{ident}' is ambiguous — matches accounts: {listing}. "
                              "Use account number instead (e.g., cswap --switch-to 1).")
        if not matches:
            raise AccountNotFoundError(f"No account found with identifier: {identifier}")
        return matches[0]

    def resolve_account(self, identifier) -> tuple[str, str, str]:
        data = self._require_roster()
        slot = self._resolve_account_identifier(identifier, data)
        record = data["accounts"][slot]
        return slot, record["email"], record.get("organizationUuid") or ""

    def _resolve_interactive(self, identifier, data: dict, verb: str, interactive: bool = True) -> str | None:
        """Resolve for remove / switch: stricter syntax check, and an ambiguous email may be chosen from a list."""
        ident = str(identifier).strip()
        if not ident.isdigit() and self._alias_slot(data, ident) is None and not EMAIL_RE.match(ident):
            raise ValidationError(f"Invalid account identifier: {identifier}")
        try:
            return self._resolve_account_identifier(ident, data)
        except ConfigError:
            accounts = data["accounts"]
            matches = [s for s, r in accounts.items() if r.get("email") == ident]
            if not interactive or len(matches) < 2:
                raise
            for slot in matches:
                print(f"  {slot}: {ident} [{_tag(accounts[slot])}]")
            answer = self._prompt(f"Enter account number to {verb}: ")
            if answer in matches:
                return answer
            print("Cancelled")
            return None

    def _validate_email(self, email: str) -> bool:
        return bool(EMAIL_RE.match(email or ""))

    def _record(self, num) -> dict:
        record = ((self._get_sequence_data() or {}).get("accounts") or {}).get(str(num))
        if record is None:
            raise AccountNotFoundError(f"Account-{num} does not exist")
        return record

    def account_email(self, num) -> str:
        try:
            return self._record(num)["email"]
        except AccountNotFoundError:
            return ""

    def _account_kind(self, num) -> str:
        record = ((self._get_sequence_data() or {}).get("accounts") or {}).get(str(num)) or {}
        return "api_key" if record.get("kind") == "api_key" else "oauth"

    account_kind_for = _account_kind

    def account_identity(self, num) -> dict:
        record = self._record(num)
        return {"email": record["email"], "organizationUuid": record.get("organizationUuid") or "",
                "uuid": record.get("uuid") or ""}

    def _is_switchable(self, num: str, record: dict) -> bool:
        value, unreadable = self._read_account_credentials_ex(num, record["email"])
        return (bool(value) or unreadable) and bool(self._read_account_config(num, record["email"]))

    def switchable_account_numbers(self) -> list[str]:
        data = self._get_sequence_data() or {}
        accounts = data.get("accounts") or {}
        return [str(n) for n in data.get("sequence") or []
                if str(n) in accounts and not accounts[str(n)].get("disabled") and self._is_switchable(str(n), accounts[str(n)])]

    def is_account_disabled(self, num) -> bool:
        return bool(self._record(num).get("disabled"))

    def disabled_account_numbers(self) -> list[str]:
        accounts = (self._get_sequence_data() or {}).get("accounts") or {}
        return [s for s, r in accounts.items() if r.get("disabled")]

    def list_unclaimed_credentials(self) -> dict:
        return self._store._list_unclaimed_credentials()

    # ---- aliases

    def _check_alias_free(self, data: dict, alias: str, exclude: str | None, error=ConfigError) -> None:
        owner = self._alias_slot(data, alias)
        if owner is not None and owner != exclude:
            raise error(f"Alias '{alias}' is already used by account {owner}")

    def set_alias(self, identifier, alias: str) -> tuple[str, str]:
        self._refuse_session_shell()
        try:
            alias = normalize_alias(alias)
        except ValueError as exc:
            raise ValidationError(str(exc)) from exc
        with self._lock():
            data = self._require_roster()
            slot = self._resolve_account_identifier(identifier, data)
            self._check_alias_free(data, alias, slot)
            data["accounts"][slot]["alias"] = alias
            self._write_roster(data)
        return slot, alias

    def unset_alias(self, identifier) -> str:
        self._refuse_session_shell()
        with self._lock():
            data = self._require_roster()
            slot = self._resolve_account_identifier(identifier, data)
            if data["accounts"][slot].pop("alias", None) is not None:
                self._write_roster(data)
        return slot

    def list_aliases(self) -> list[tuple[str, str, str]]:
        accounts = (self._get_sequence_data() or {}).get("accounts") or {}
        return [(s, r["alias"], r["email"]) for s, r in sorted(accounts.items(), key=lambda kv: int(kv[0])) if r.get("alias")]

    # ---- directory mappings

    def slot_for_directory(self, directory) -> tuple[str | None, str | None]:
        hit = self._mappings.resolve(directory)
        if hit is None:
            return None, None
        email, org = hit[1].get("email"), hit[1].get("organizationUuid") or ""
        slot = self._find_account_slot(self._get_sequence_data() or {}, email, org)
        return (slot, email) if slot is not None else (None, email)

    def map_directory(self, path, identifier) -> None:
        slot, email, org = self.resolve_account(identifier)
        if not Path(path).expanduser().exists():
            printer.warning(f"Warning: {path} does not exist (mapping it anyway).")
        previous = self._mappings.get(path)
        self._mappings.set(path, email, org)
        was = f" (was {previous['email']})" if previous else ""
        print(f"{printer.accent('Mapped')} {path} → Account-{slot} ({email}){was}")

    def unmap_directory(self, path) -> bool:
        removed = self._mappings.remove(path)
        print(f"Unmapped {path}" if removed else f"No mapping for {path}")
        return removed

    def list_mappings(self) -> None:
        entries = self._mappings.load()
        data = self._get_sequence_data() or {}
        if not entries:
            print(printer.dimmed("No directory mappings"))
            return
        print(printer.bolded("Directory mappings:"))
        for path, entry in sorted(entries.items()):
            slot = self._find_account_slot(data, entry.get("email"), entry.get("organizationUuid") or "")
            target = f"{slot}: {entry.get('email')} [{_tag(data['accounts'][slot])}]" if slot else "(account removed)"
            print(f"  {path} → {target}")

    # ================================================================ add / add-token / remove / enable

    def _capture_live_credential(self) -> str:
        """The credential of the login `add` registers (spec 3.1.a)."""
        env = os.environ
        if "CLAUDE_SECURESTORAGE_CONFIG_DIR" in env:
            where = env["CLAUDE_SECURESTORAGE_CONFIG_DIR"]
            if where:
                return session.read_config_dir_credentials(
                    where, strict_keychain=True, keychain_service=keychain_service_for_config_dir(where)) or ""
            return session.read_config_dir_credentials(
                str(get_default_claude_config_home()), strict_keychain=True,
                keychain_service=CLAUDE_CODE_KEYCHAIN_SERVICE) or ""
        raw = env.get("CLAUDE_CONFIG_DIR")
        if not raw or os.path.realpath(raw) == os.path.realpath(get_default_claude_config_home()):
            active = self._store._read_active_credentials()
            if active.degraded:
                raise CredentialReadError("The macOS Keychain is unreadable right now, so the login cannot be read "
                                          "reliably (a file fallback may hold a spent generation). Retry from a GUI terminal.")
            if active.value is None:
                raise CredentialReadError("Failed to read credentials for current account")
            return active.value
        text = session.read_config_dir_credentials(raw, strict_keychain=True)
        if text is None:
            text = (self._read_config_json(get_global_config_path()) or {}).get("primaryApiKey")
        if text is None:
            raise CredentialReadError("Failed to read credentials for current account")
        return text

    def _verify_ownership(self, creds: str, email: str, uuid: str, org: str) -> None:
        """Ask the profile endpoint whose token this is (no lock held). Disagreement refuses; doubt only notices."""
        token = oauth.extract_access_token(creds)
        resolved = None if not token or is_expired(creds) else oauth.fetch_oauth_profile(token)
        if resolved is None:
            printer.warning(f"Notice: could not verify that the stored credential belongs to {email}. Registering anyway.")
            return
        problem = None
        if uuid:
            if resolved["uuid"] != uuid:
                problem = "a different account"
        elif resolved.get("email") and resolved["email"].lower() != email.lower():
            problem = resolved["email"]
        if problem is None and resolved.get("organizationUuid") is not None and resolved["organizationUuid"] != org:
            problem = "a different organization"
        if problem:
            raise ConfigError(f"The stored credential does not belong to {email} (it resolves to {problem}). "
                              f"Log in as {email} in Claude Code, then run cswap add again.")

    def add_account(self, slot: int | None = None, assume_yes: bool = False, alias: str | None = None) -> None:
        """Register the CURRENT default login."""
        self._refuse_session_shell()
        self._setup_directories()
        self._init_sequence_file()
        if alias is not None:
            try:
                alias = normalize_alias(alias)
            except ValueError as exc:
                raise ValidationError(str(exc)) from exc
        account = self._live_account()
        if account is None:
            raise ConfigError("No active Claude account found. Please log in first.")
        email, uuid = account["emailAddress"], account.get("accountUuid") or ""
        org, org_name = account.get("organizationUuid") or "", account.get("organizationName") or ""
        if slot is not None and int(slot) < 1:
            raise ConfigError("Slot number must be >= 1")
        creds = self._capture_live_credential()
        if looks_like_api_key(creds):
            raise ValidationError("The live login is a raw API key; register it with: cswap add-token <key>")
        if not creds.strip():
            raise CredentialReadError("No credentials found for current account")
        self._verify_ownership(creds, email, uuid, org)
        config_path = self._get_claude_config_path()
        try:
            config_text = config_path.read_text(encoding="utf-8")
        except FileNotFoundError:
            raise ConfigError("Claude config file not found") from None
        except PermissionError:
            raise ConfigError("Permission denied reading Claude config") from None

        with self._lock():
            data = self._require_roster()
            if self._get_current_account() != (email, org):
                raise ConfigError(f"The active account changed while {email} was being verified; nothing was saved. Retry.")
            try:
                if fp(self._capture_live_credential()) != fp(creds):
                    raise ConfigError(f"The credential for {email} rotated while it was being verified; nothing was saved. Retry.")
            except (CredentialReadError, OSError):
                pass  # an unreadable re-read proceeds
            record = {"email": email, "uuid": uuid, "organizationUuid": org, "organizationName": org_name,
                      "added": get_timestamp()}
            self._install_account(data, record, creds, config_text, slot=slot, alias=alias, assume_yes=assume_yes,
                                  set_active=True, refresh_note="Updated credentials for")

    def add_account_from_token(self, token: str, email: str | None = None, slot: int | None = None,
                               assume_yes: bool = False) -> None:
        self._refuse_session_shell()
        self._setup_directories()
        self._init_sequence_file()
        if token == "-":
            token = sys.stdin.readline()
        elif not token:
            token = getpass.getpass("Token: ")
        token = (token or "").strip()
        if not token:
            raise ValidationError("Token cannot be empty")
        is_key = looks_like_api_key(token)
        if email is not None and not EMAIL_RE.match(email):
            raise ValidationError(f"Invalid email format: {email}")
        if slot is not None and int(slot) < 1:
            raise ConfigError("Slot number must be >= 1")
        with self._lock():
            data = self._require_roster()
            number = str(slot) if slot is not None else self._get_next_account_number(data)
            email = email or (f"api-key-{number}@token.local" if is_key else f"setup-token-{number}@token.local")
            existing = self._find_account_slot(data, email, "")
            if existing is not None and (data["accounts"][existing].get("kind") == "api_key") != is_key:
                other = "an API-key" if not is_key else "an OAuth"
                this = "API-key" if is_key else "OAuth"
                raise ValidationError(f"'{email}' already exists as {other} account (slot {existing}); cannot add it "
                                      f"as an {this} account. Pass a distinct --email.")
            creds = token if is_key else json.dumps({"claudeAiOauth": {"accessToken": token, "scopes": ["user:inference"]}})
            config_text = json.dumps({"oauthAccount": {"emailAddress": email, "accountUuid": "",
                                                       "organizationUuid": None, "organizationName": None}})
            record = {"email": email, "uuid": "", "organizationUuid": "", "organizationName": "", "added": get_timestamp()}
            if is_key:
                record["kind"] = "api_key"
            word = "API key" if is_key else "token"
            self._install_account(data, record, creds, config_text, slot=slot, alias=None, assume_yes=assume_yes,
                                  set_active=False, refresh_note=f"Updated {word} for", added_note=f" (from {word})")

    def _install_account(self, data: dict, record: dict, creds: str, config_text: str, *, slot, alias, assume_yes: bool,
                         set_active: bool, refresh_note: str, added_note: str = "") -> None:
        """Place an account in the roster (caller holds the store lock): refresh in place, migrate or overwrite."""
        accounts = data["accounts"]
        email, org = record["email"], record["organizationUuid"]
        same = self._find_account_slot(data, email, org)
        if same is not None and (slot is None or str(slot) == same):
            if alias is not None:
                self._check_alias_free(data, alias, same, ValidationError)
            existing = accounts[same]
            self._write_account_credentials(same, email, creds)
            self._write_account_config(same, email, config_text)
            self._clear_strike(same, email, org)
            for key in ("uuid", "organizationName"):
                if record.get(key) and not existing.get(key):
                    existing[key] = record[key]
            if alias:
                existing["alias"] = alias
            if set_active:
                data["activeAccountNumber"] = int(same)
            self._write_roster(data)
            print(f"{printer.accent(refresh_note)} Account {same} ({email} [{_tag(existing)}]).")
            return
        target = str(slot) if slot is not None else self._get_next_account_number(data)
        displaced = accounts.get(target) if target != same else None
        carried = (accounts[same].get("alias") if same is not None else None)
        if alias is not None:
            self._check_alias_free(data, alias, same, ValidationError)
        if same is not None:
            self._guard_no_session(same, email, "migrate")
        if displaced is not None:
            self._guard_no_session(target, displaced["email"], "overwrite")
            printer.warning(f"Slot {target} already occupied")
            print(f"  {target}: {displaced['email']} [{_tag(displaced)}]")
            if not assume_yes and (self._prompt(f"Overwrite slot {target}? [y/N] ") or "").lower() not in _YES:
                print("Cancelled")
                return
            self._remove_slot_files(target, displaced)
            del accounts[target]
            self._write_roster(data)
            self._mappings.prune_account(displaced["email"], displaced.get("organizationUuid") or "")
        if same is not None:
            self._remove_slot_files(same, accounts[same])
            del accounts[same]
            self._write_roster(data)
        self._write_account_credentials(target, email, creds)
        self._write_account_config(target, email, config_text)
        self._clear_strike(target, email, org)
        final_alias = alias or carried
        if final_alias:
            record["alias"] = final_alias
        accounts[target] = record
        if set_active:
            data["activeAccountNumber"] = int(target)
        self._write_roster(data)
        if same is not None:
            print(f"Moved from slot {same} → {target}")
        print(f"{printer.accent('Added')} Account {target}: {email} [{_tag(record)}]{added_note}")

    def _clear_strike(self, num: str, email: str, org: str) -> None:
        try:
            self._usage_store.clear_dead_token([num], {num: (email, org or "")})
        except Exception:  # noqa: BLE001 - heals on the next fingerprint mismatch
            pass

    def remove_account(self, identifier, assume_yes: bool = False) -> None:
        self._refuse_session_shell()
        data = self._require_roster()
        num = self._resolve_interactive(identifier, data, "remove")
        if num is None:
            return
        record = data["accounts"][num]
        email, org = record["email"], record.get("organizationUuid") or ""
        self._guard_no_session(num, email, "remove")
        if str(data.get("activeAccountNumber")) == num:
            printer.warning(f"Warning: Account-{num} is the recorded active account; its live login stays logged in.")
        if not assume_yes and (self._prompt(f"Are you sure you want to permanently remove Account-{num} ({email})? [y/N] ")
                               or "").lower() != "y":
            print("Cancelled")
            return
        with self._lock():
            data = self._require_roster()
            if num not in data["accounts"]:
                raise AccountNotFoundError(f"Account-{num} does not exist")
            self._remove_slot_files(num, data["accounts"][num])
            del data["accounts"][num]
            self._write_roster(data)
        print(f"{printer.accent('Removed')} Account-{num} ({email})")
        pruned = self._mappings.prune_account(email, org)
        if pruned:
            print(f"Removed {pruned} directory mapping(s) for this account")

    def set_account_disabled(self, identifier, disabled: bool) -> None:
        with self._lock():
            data = self._require_roster()
            num = self._resolve_account_identifier(identifier, data)
            record = data["accounts"][num]
            label = f"Account-{num} ({record['email']})"
            word = "disabled" if disabled else "enabled"
            if bool(record.get("disabled")) == disabled:
                print(f"{label} is already {word}.")
                return
            if disabled:
                record["disabled"] = True
            else:
                record.pop("disabled", None)
            self._write_roster(data)
        print(f"{printer.accent(word.capitalize())} {label}.")
        if disabled:
            if str(data.get("activeAccountNumber")) == num:
                print(printer.dimmed("It stays live until you switch away."))
            if all(r.get("disabled") for r in data["accounts"].values()):
                printer.warning("Warning: no account remains in rotation. Re-enable one with: cswap enable <num|email>")
        else:
            print("It is back in the rotation.")

    # ================================================================ switching: shared pieces

    @staticmethod
    def _compose(target_creds: str, live_creds: str | None) -> str:
        return merge_shared_credential_fields(target_creds, shared_credential_fields(live_creds))

    def _snapshot_config(self, path: Path) -> tuple[str | None, str]:
        """(text, "ok" | "absent" | "torn") of the live global config."""
        try:
            text = read_text_with_retry(path)
        except FileNotFoundError:
            return None, "absent"
        except UnicodeDecodeError:
            return None, "torn"
        except OSError as exc:
            raise ConfigError(f"Cannot read {path.name}: {exc}") from exc
        try:
            return text, "ok" if isinstance(json.loads(text), dict) else "torn"
        except ValueError:
            return text, "torn"

    def _salvage_copy(self, path: Path) -> Path:
        stem, n = f"{path.name}.unreadable-{int(time.time())}", 0
        while True:
            copy = path.with_name(stem if n == 0 else f"{stem}.{n}")
            try:
                fd = os.open(copy, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
            except FileExistsError:
                n += 1
                continue
            except OSError as exc:
                raise SwitchError(f"{path} could not be parsed and the salvage copy failed ({exc}); "
                                  "aborting rather than destroying it") from exc
            try:
                with os.fdopen(fd, "wb") as out:
                    out.write(path.read_bytes())
            except OSError as exc:
                copy.unlink(missing_ok=True)
                raise SwitchError(f"{path} could not be parsed and the salvage copy failed ({exc}); "
                                  "aborting rather than destroying it") from exc
            return copy

    @staticmethod
    def _approve_account_moves(config: dict, accounts: dict | None) -> None:
        """Pre-approve every move between the roster's logins in Claude Code's `approvedAccountMoves`.

        Claude Code 2.1.34x ties a running session to the login it started on. When the signed-in login changes and
        that pair ("login:<uuid>:<org>>login:<uuid>:<org>") is not approved, every API call of the session, its
        background agents included, fails with "This session belongs to another account" until the user answers a
        prompt in that window. Approving all pairs keeps running sessions working through a switch. Only adds keys.
        """
        logins = sorted({f"login:{a['uuid']}:{a['organizationUuid']}" for a in (accounts or {}).values()
                         if isinstance(a, dict) and a.get("uuid") and a.get("organizationUuid")})
        if len(logins) < 2:
            return
        moves = config.get("approvedAccountMoves")
        if not isinstance(moves, dict):
            moves = config["approvedAccountMoves"] = {}
        for a in logins:
            for b in logins:
                if a != b:
                    moves.setdefault(f"{a}>{b}", True)

    def _write_live_config(self, path: Path, text: str | None, state: str, target_config: dict, say,
                           accounts: dict | None = None) -> None:
        if state == "ok":
            config = json.loads(text)
            config["oauthAccount"] = target_config["oauthAccount"]
        else:
            if state == "torn":
                copy = self._salvage_copy(path)
                say(f"Warning: {path.name} could not be parsed — a copy was kept at {copy.name}")
            config = dict(target_config)
        self._approve_account_moves(config, accounts)
        with_lock_free = json.dumps(config, indent=2)
        atomic_write_text(path, with_lock_free)

    def _restore_live(self, creds: str | None, path: Path, text: str | None, state: str) -> None:
        if creds:
            self._store._write_credentials(creds)
        else:
            self._store._clear_oauth_credential()
        if state == "ok":
            atomic_write_text(path, text)
        elif state == "absent":
            path.unlink(missing_ok=True)

    def _already_active(self, num: str, record: dict, strategy: str, json_output: bool):
        email = record["email"]
        message = f"Already on Account-{num} ({email})"
        if json_output:
            ref = _ref(num, email)
            return jo.switch_payload(ref, ref, strategy, "already-active", message)
        print(f"{printer.accent('Already on')} Account-{num} ({email})")
        print(printer.dimmed(f"To rewrite the live login from the stored backup (e.g. after --import), run: "
                             f"cswap --switch-to {num} --force"))
        return None

    def _prefetch_owner(self, data: dict):
        """(resolved identity, live bytes) of a live credential that differs from its slot's backup, else None."""
        current = self._get_current_account()
        slot = self._find_account_slot(data, *current) if current else None
        if slot is None:
            return None
        email = data["accounts"][slot]["email"]
        live = self._read_credentials() or ""
        backup = self._read_account_credentials(slot, email) or ""
        if not live or live == backup or fp(live) == fp(backup) or not oauth.extract_access_token(live):
            return None
        resolved = self._probe_identity(live)
        return (resolved, live) if resolved else None

    def _self_switch_check(self, data: dict, num: str):
        """For a target that already holds the live login: "noop", or a prefetch (maybe None) for a full switch."""
        email = data["accounts"][num]["email"]
        live = self._read_credentials() or ""
        backup = self._read_account_credentials(num, email) or ""
        if not live or live == backup or fp(live) == fp(backup):
            return "noop"
        prefetch = self._prefetch_owner(data)
        return prefetch if prefetch else "noop"  # unresolved: never activate a possibly older backup over it

    # ================================================================ switching: entry points

    def switch_to(self, identifier, json_output: bool = False, force: bool = False, exclusive: bool = False):
        self._refuse_session_shell()
        data = self._require_roster()
        num = self._resolve_interactive(identifier, data, "switch to", interactive=not json_output)
        if num is None:
            return None
        record = data["accounts"][num]
        prefetch = None
        if not force:
            current = self._get_current_account()
            if current and self._find_account_slot(data, *current) == num:
                verdict = self._self_switch_check(data, num)
                if verdict == "noop":
                    return self._already_active(num, record, "direct", json_output)
                prefetch = verdict
        result = self._perform_switch(num, emit_output=not json_output, force_activate=force, exclusive=exclusive,
                                      prefetch=prefetch)
        return self._payload(result, "direct", json_output, forced=force)

    @staticmethod
    def _payload(result: dict, strategy: str, json_output: bool, forced: bool = False, extra=()):
        if not json_output:
            return None
        to = result["to"]
        label = f"Account-{to['number']} ({to['email']})"
        if result["from"] == to:
            reason, message = ("activated", f"Activated {label} from stored backup") if forced else \
                ("already-active", f"Already on {label}")
        else:
            reason, message = "switched", f"Switched to {label}"
        return jo.switch_payload(result["from"], to, strategy, reason, message, [*extra, *result["warnings"]])

    def _noop(self, json_output: bool, strategy: str, ref, reason: str, message: str, warnings, hint: str = ""):
        if json_output:
            return jo.switch_payload(ref, ref, strategy, reason, message, warnings)
        print(message)
        if hint:
            print(printer.dimmed(hint))
        return None

    def switch(self, strategy: str | None = None, json_output: bool = False, models=(), model_source=None):
        """Bare rotation (strategy None), `best` or `next-available`."""
        self._refuse_session_shell()
        if strategy not in (None, "best", "next-available"):
            raise ValidationError(f"Unknown strategy: {strategy}")
        data = self._require_roster()
        label = strategy or "rotation"
        models = tuple(models or ())
        if strategy and not models:
            models = parse_model_names(load_settings(self.backup_dir).model)
            model_source = model_source or "autoswitch.model"
        if not strategy:
            models = ()
        warnings: list[str] = []

        def note(text: str, human_text: str | None = None) -> None:
            warnings.append(text) if json_output else print(human_text or text)

        if models and not json_output:
            print(printer.dimmed(f"Using configured model limits: {', '.join(models)} (from {model_source or '--model'})"))
        accounts = data["accounts"]
        sequence = [str(n) for n in data.get("sequence") or []]
        current = self._get_current_account()
        if current is None:
            return self._switch_fresh(data, label, json_output, note, warnings)
        live = self._find_account_slot(data, *current)
        if live is None:
            if json_output:
                ref = _ref(None, current[0])
                return jo.switch_payload(ref, ref, label, "unmanaged-account",
                                         "Active account is not managed; run cswap --add-account", warnings)
            printer.warning(f"Notice: Active account '{current[0]}' was not managed.")
            self.add_account()
            print("Run the switch again to move to another account.")
            return None
        live_ref = _ref(live, current[0])
        if len(sequence) < 2:
            return self._noop(json_output, label, live_ref, "only-one-account",
                              "Only one account is managed. Add more accounts to switch between.", warnings)
        entries = self.usage_entries_by_account() if strategy else {}
        headroom = {s: self._headroom(entries.get(s), models) for s in sequence}
        usable = [s for s in sequence if s != live and not accounts[s].get("disabled") and self._is_switchable(s, accounts[s])]

        target = None
        if strategy == "best" and usable:
            if models and all(isinstance(e.decision_value(), dict) for e in entries.values()):
                names = {str(w.get("name")).casefold() for e in entries.values() for w in (e.decision_value().get("scoped") or [])}
                bad = [m for m in models if m != "all" and m.casefold() not in names]
                if bad:
                    note(f"model(s) {', '.join(bad)} match no account's usage windows (typo?)")
            stay = lambda reason, msg: self._noop(json_output, label, live_ref, reason, msg, warnings)
            if headroom[live] is None:
                return stay("usage-unavailable", f"Current account usage is unavailable — staying on Account-{live}.")
            known = {s: headroom[s] for s in usable if headroom[s] is not None}
            if not known:
                return stay("usage-unavailable", f"No other account has usage data to compare — staying on Account-{live}.")
            best = None
            for s in usable:
                if s in known and known[s] > (known[best] if best else headroom[live]):
                    best = s
            if best is None:
                if len(known) < len(usable):
                    return stay("usage-unavailable", "No account with known usage has more remaining quota; some usage is "
                                f"unavailable — staying on Account-{live}.")
                if headroom[live] <= 0:
                    return stay("candidates-exhausted", f"All accounts are at their usage limits — staying on Account-{live}.")
                return stay("already-best", f"Already on the account with the most remaining quota (Account-{live}).")
            target = best
        else:
            anchor = live if strategy == "next-available" else str(data.get("activeAccountNumber"))
            start = sequence.index(anchor) if anchor in sequence else -1
            order = [sequence[(start + 1 + k) % len(sequence)] for k in range(len(sequence) - (1 if start >= 0 else 0))]
            exhausted = 0
            for s in order:
                if accounts[s].get("disabled"):
                    note(f"Skipped Account-{s} (disabled)", f"Skipping Account-{s} (disabled)")
                elif not self._is_switchable(s, accounts[s]):
                    text = f"Account-{s} (no stored credentials/config, re-add with cswap --add-account --slot {s})"
                    note(f"Skipped {text}", f"Skipping {text}")
                elif strategy == "next-available" and (headroom[s] is not None and headroom[s] <= 0):
                    exhausted += 1
                    binding = self._binding_windows(entries.get(s), models)
                    note(f"Skipped Account-{s} (at {binding} limit)", f"Skipping Account-{s} (at {binding} limit)")
                else:
                    target = s
                    break
            if target is None:
                if exhausted:
                    return self._noop(json_output, label, live_ref, "candidates-exhausted",
                                      f"All other accounts are at their usage limits — staying on Account-{live}.", warnings)
                return self._noop(json_output, label, live_ref, "no-valid-target",
                                  "No other accounts have valid stored credentials/config.", warnings,
                                  "Re-add a slot with: cswap --add-account --slot <number>")
        prefetch = None
        if target == live:
            verdict = self._self_switch_check(data, live)
            if verdict == "noop":
                return self._noop(json_output, label, live_ref, "already-active",
                                  f"Already on Account-{live} ({current[0]})", warnings)
            prefetch = verdict
        result = self._perform_switch(target, emit_output=not json_output, prefetch=prefetch)
        return self._payload(result, label, json_output, extra=warnings)

    @staticmethod
    def _headroom(entry, models) -> float | None:
        usage = entry.decision_value() if entry is not None else None
        return poll_policy.account_headroom(usage, models) if isinstance(usage, dict) else None

    @staticmethod
    def _binding_windows(entry, models) -> str:
        usage = entry.decision_value() if entry is not None else None
        full = [label for label, window in poll_policy.relevant_windows(usage, models) if window["pct"] >= 100]
        return "/".join(full) if set(full) - {"5h", "7d"} else "5h/7d"

    def _switch_fresh(self, data: dict, label: str, json_output: bool, note, warnings: list):
        """No live login (fresh machine, after import): activate the recorded slot, walking past unusable ones."""
        accounts = data["accounts"]
        sequence = [str(n) for n in data.get("sequence") or []]
        recorded = str(data.get("activeAccountNumber"))
        start = sequence.index(recorded) if recorded in sequence else 0
        order = sequence[start:] + sequence[:start]
        disabled_only = False
        for s in order:
            if accounts[s].get("disabled"):
                disabled_only = True
                note(f"Skipped Account-{s} (disabled)", f"Skipping Account-{s} (disabled)")
            elif not self._is_switchable(s, accounts[s]):
                text = f"Account-{s} (no stored credentials/config, re-add with cswap --add-account --slot {s})"
                note(f"Skipped {text}", f"Skipping {text}")
            else:
                result = self._perform_switch(s, emit_output=not json_output)
                return self._payload(result, label, json_output, extra=warnings)
        if disabled_only:
            raise ConfigError("No accounts remain in rotation. Re-enable one with: cswap enable <num|email>")
        raise ConfigError("No managed accounts have valid stored credentials/config. "
                          "Re-add a slot with: cswap --add-account --slot <number>")

    # ================================================================ the switch itself

    def _perform_switch(self, target: str, emit_output: bool = True, force_activate: bool = False,
                        exclusive: bool = False, prefetch=None) -> dict:
        """Activate `target`. Returns {"from": ref|None, "to": ref, "warnings": [...]}."""
        self._refuse_session_shell()
        target = str(target)
        warnings: list[str] = []

        def say(text: str) -> None:
            self._logger.warning(text)
            printer.warning(text) if emit_output else warnings.append(text)

        data = self._require_roster()
        record = data["accounts"][target]
        # ---- phase A: no locks, network allowed
        self._prepare_target_session(target, record, exclusive, say)
        if prefetch is None and not force_activate:
            prefetch = self._prefetch_owner(data)
        # ---- phase B: store lock, Claude Code's credential locks, config lock
        with contextlib.ExitStack() as locks:
            locks.enter_context(self._lock())
            locks.enter_context(claude_locks.claude_credentials_lock())
            locks.enter_context(claude_locks.claude_config_lock())
            data = self._require_roster()
            if target not in data["accounts"]:
                raise AccountNotFoundError(f"Account-{target} does not exist")
            current = self._get_current_account()
            live = self._find_account_slot(data, *current) if current else None
            if force_activate or live is None:
                from_ref = None if current is None else _ref(live if force_activate else None, current[0])
                self._activate_direct(data, target, current, say, force_activate, emit_output)
            else:
                from_ref = _ref(live, current[0])
                self._switch_normal(data, target, current, live, prefetch, say)
        to_ref = _ref(target, record["email"])
        if from_ref != to_ref:
            self._logger.info("Switched from account %s to %s",
                              "none" if from_ref is None or from_ref["number"] is None else f"{from_ref['number']} ({from_ref['email']})",
                              f"{target} ({record['email']})")
        self._pull_plan_to_floor(target, record)
        if emit_output:
            if from_ref != to_ref:
                print(f"{printer.accent('Switched to')} Account-{target} ({record['email']})")
            try:
                self.list_accounts()
            except Exception:  # noqa: BLE001 - never fails the switch
                print(printer.dimmed("(usage display unavailable — run `cswap --list` to retry)"))
            keychain = self.platform == Platform.MACOS and self._store._last_active_credentials_backend == "keychain"
            print("\n" + ("Restart Claude Code to apply immediately — otherwise the session can take up to ~30 seconds "
                          "to pick up the new account." if keychain
                          else "New account is active on your next message — no restart needed.") + "\n")
        return {"from": from_ref, "to": to_ref, "warnings": warnings}

    def _pull_plan_to_floor(self, target: str, record: dict) -> None:
        try:
            ident = {target: (record["email"], record.get("organizationUuid") or "")}
            entry = self._usage_store.entries(ident)[target]
            floor = self._usage_store.clock() + poll_policy.MIN_INTERVAL
            if entry.fetched_at is not None and (entry.next_poll_at is None or entry.next_poll_at > floor):
                self._usage_store.set_poll_plan({target: (floor, float(poll_policy.MIN_INTERVAL))}, ident)
        except Exception:  # noqa: BLE001
            pass

    def _prepare_target_session(self, target: str, record: dict, exclusive: bool, say) -> None:
        """Phase A: a session profile that holds the target's newer login must not be lost or stranded."""
        email, org = record["email"], record.get("organizationUuid") or ""
        pids, unreadable = self._live_session_pids(target, email), self._unreadable_records(target, email)
        live = bool(pids) or bool(unreadable)
        adopted = self._adopt_session_credential(target, email, org, live=self.follows_logins())
        label = f"Account-{target} ({email})"
        if live:
            if adopted is None:
                raise SwitchError(f"{label}: its session profile's credential has rotated past the stored backup and "
                                  "cannot be adopted while the session runs; the backup is a consumed generation. "
                                  "Exit that session and retry.")
            where = f"PID {', '.join(map(str, pids))}" if pids else "unreadable session records"
            if exclusive:
                raise SwitchError(f"{label} is in use by a session profile ({where}); not switching the default "
                                  "login onto a second copy of its credential.")
            say(f"Warning: {label} is also running in a session profile ({where}); two live copies of one login "
                "can strand one of them.")
        elif adopted is None:
            raise SwitchError(f"{label}: its session profile may hold a newer login but its identity file is unreadable "
                              "or a claude just started. Retry in a moment.")

    def _activate_direct(self, data: dict, target: str, current, say, force: bool, emit_output: bool) -> None:
        """Write the target's stored login over whatever is live (no backup of it, only a safety stash)."""
        record = data["accounts"][target]
        email = record["email"]
        target_creds = self._read_target_credentials(target, email)
        target_config = self._read_target_config(target, email)
        active = self._read_active()
        if active.value is None:
            raise CredentialReadError("Cannot snapshot live credentials before activation")
        live_creds = active.value
        path = self._get_claude_config_path()
        text, state = self._snapshot_config(path)
        if live_creds and live_creds != target_creds:
            try:
                self._stash(live_creds, "displaced-live-login", None, liveOauthAccount=(self._live_account() or {}).get("emailAddress"))
            except Exception as exc:
                if not force:
                    raise SwitchError("Could not preserve the live credential before activation "
                                      f"({type(exc).__name__}); nothing was changed.") from exc
                say("Warning: could not stash the live credential before the forced activation.")
        previous_active = data.get("activeAccountNumber")
        written = False
        try:
            self._store._write_credentials(self._compose(target_creds, live_creds))
            written = True
            self._write_live_config(path, text, state, target_config, say, data.get("accounts"))
            data["activeAccountNumber"] = int(target)
            self._write_roster(data)
        except BaseException:
            if written:
                try:
                    self._restore_live(live_creds or None, path, text, state)
                except Exception as undo:  # noqa: BLE001
                    self._logger.error("rollback after failed activation also failed: %s", type(undo).__name__)
            data["activeAccountNumber"] = previous_active
            raise
        if emit_output:
            print(f"{printer.accent('Activated')} Account-{target} ({email})")

    # ---- classification of the departing live login

    def _classify_live(self, slot: str, accounts: dict, live: str, backup: str, resolved: dict | None) -> str:
        record = accounts[slot]
        if live == backup:
            return "own-bytes"
        if backup and fp(live) == fp(backup):
            return "own-family"
        if is_wiped(live):
            return "wiped"
        if looks_like_api_key(live) and record.get("kind") != "api_key":
            return "alien"
        if resolved is None:
            return "known-foreign" if self._recall(slot, record["email"], live) is False else "unresolved"
        r_uuid, r_email, r_org = resolved.get("uuid"), resolved.get("email"), resolved.get("organizationUuid")
        owner = next((n for n, r in accounts.items() if r.get("uuid") and r["uuid"] == r_uuid
                      and org_compatible(r.get("organizationUuid") or "", r_org)), None)
        if owner is None and r_email:
            for n, r in accounts.items():
                if r["email"] == r_email and (r.get("organizationUuid") or "") == (r_org or "") \
                        and not (r.get("uuid") and r_uuid and r["uuid"] != r_uuid):
                    owner = n
                    break
        if owner == slot:
            return "own-rotated"
        if owner is not None:
            if accounts[owner].get("uuid") and accounts[owner]["uuid"] == r_uuid:
                other = self._read_account_credentials(owner, accounts[owner]["email"]) or ""
                return "foreign-synced" if other and fp(other) == fp(live) else "foreign"
            return "alien"
        return "alien" if r_email and r_org is not None else "unresolved"

    def _back_up_outgoing(self, kind: str, slot: str, record: dict, live: str, config_text: str, resolved, say) -> None:
        email = record["email"]
        label = f"Account-{slot}"
        if kind in ("own-family", "own-rotated", "unresolved"):
            self._write_account_credentials(slot, email, live)
            self._write_account_config(slot, email, config_text)
            if kind == "own-rotated":
                self._remember(slot, email, live, True)
        elif kind in ("own-bytes", "wiped"):
            self._write_account_config(slot, email, config_text)
            if kind == "wiped":
                say(f"Warning: The live credential's tokens were wiped (Claude Code reacted to a rejected refresh); "
                    f"{label}'s stored backup was kept. Log in again and run: cswap add --slot {slot}")
        elif kind == "foreign-synced":
            say(f"Warning: The live login belongs to another managed account that already stores it; {label}'s backup was left alone.")
        else:  # foreign, alien, known-foreign: keep a safety copy, never write it into the slot
            try:
                self._stash(live, kind, slot, liveOauthAccount=(self._live_account() or {}).get("emailAddress"),
                            resolvedIdentity=({k: resolved.get(k) for k in ("email", "organizationUuid")} if resolved else None))
            except Exception as exc:
                raise SwitchError(f"Could not preserve the live credential ({kind}); nothing was changed: "
                                  f"{type(exc).__name__}") from exc
            if resolved:
                self._remember(slot, email, live, False)
            say(f"Warning: The live login is not {label}'s ({kind}); it was kept in the unclaimed stash and {label}'s "
                f"backup was left alone. To keep it, log in as that account and run: cswap add [--slot N]")

    def _switch_normal(self, data: dict, target: str, current, live_slot: str, prefetch, say) -> None:
        accounts = data["accounts"]
        record, live_record = accounts[target], accounts[live_slot]
        email, live_email = record["email"], live_record["email"]
        active = self._read_active()
        if active.value is None:
            raise CredentialReadError("Failed to read current credentials")
        live_creds = active.value
        if not live_creds.strip():
            raise CredentialReadError("Current account credential is empty (Keychain unreadable?); "
                                      "refusing to overwrite its backup")
        path = self._get_claude_config_path()
        text, state = self._snapshot_config(path)
        if text is None and state == "absent":
            raise ConfigError("Claude config file not found")
        target_creds = self._read_target_credentials(target, email)
        target_config = self._read_target_config(target, email)
        backup = self._read_account_credentials(live_slot, live_email) or ""
        resolved = prefetch[0] if prefetch and prefetch[1] == live_creds else None
        kind = self._classify_live(live_slot, accounts, live_creds, backup, resolved)
        self._back_up_outgoing(kind, live_slot, live_record, live_creds, text or "", resolved, say)

        previous_active, done = data.get("activeAccountNumber"), []
        try:
            self._store._write_credentials(self._compose(target_creds, live_creds))
            done.append("credentials")
            self._write_live_config(path, text, state, target_config, say, data.get("accounts"))
            done.append("config")
            data["activeAccountNumber"] = int(target)
            if kind == "own-rotated" and resolved and not live_record.get("uuid") and resolved.get("uuid"):
                live_record["uuid"] = resolved["uuid"]
            self._write_roster(data)
        except BaseException as exc:
            if not done:
                raise
            try:
                data["activeAccountNumber"] = previous_active
                self._restore_live(live_creds, path, text, state)
            except Exception as undo:
                raise SwitchError(f"Switch failed and rollback also failed: {exc}. Manual recovery may be needed.") from undo
            if not isinstance(exc, Exception):
                raise
            raise SwitchError(f"Switch failed and was rolled back: {exc}") from exc

    # ================================================================ swap / move

    def _put_material(self, slot: str, email: str, creds: str, config: str) -> None:
        if creds:
            self._store._write_account_credentials(slot, email, creds)
        else:
            self._store.delete_account_credentials_strict(slot, email)
        if config:
            self._write_account_config(slot, email, config)
        else:
            self._delete_account_config(slot, email)

    def _read_material(self, slot: str, email: str) -> tuple[str, str]:
        value, unreadable = self._read_account_credentials_ex(slot, email)
        if unreadable:
            raise ConfigError(f"Account-{slot}'s stored credential could not be read (keychain unavailable?); "
                              "nothing was changed. Retry once it is readable again.")
        return value, self._read_account_config(slot, email)

    def _move_profile(self, old: Path, new: Path) -> None:
        try:
            if old.exists() and not new.exists():
                os.replace(old, new)
        except OSError as exc:
            self._logger.warning("session profile move failed (only history is lost): %s", type(exc).__name__)

    def _exchange_profiles(self, a: str, ea: str, b: str, eb: str) -> None:
        pa, pb = self._session_dir(a, ea), self._session_dir(b, eb)
        parked = pa.with_name(pa.name + ".swap-tmp")
        try:
            if pa.exists():
                os.replace(pa, parked)
            self._move_profile(pb, self._session_dir(a, eb))
            if parked.exists():
                self._move_profile(parked, self._session_dir(b, ea))
        except OSError as exc:
            self._logger.warning("session profile exchange failed: %s", type(exc).__name__)

    def _swap_locked(self, data: dict, a: str, b: str) -> None:
        accounts = data["accounts"]
        ra, rb = accounts[a], accounts[b]
        ea, eb = ra["email"], rb["email"]
        for num, rec in ((a, ra), (b, rb)):
            self._guard_no_session(num, rec["email"], "swap")
        mat_a, mat_b = self._read_material(a, ea), self._read_material(b, eb)
        previous_active = data.get("activeAccountNumber")
        try:
            self._put_material(a, eb, *mat_b)  # slot a now holds account B
            self._put_material(b, ea, *mat_a)
            self._exchange_profiles(a, ea, b, eb)
            accounts[a], accounts[b] = rb, ra
            if str(previous_active) == a:
                data["activeAccountNumber"] = int(b)
            elif str(previous_active) == b:
                data["activeAccountNumber"] = int(a)
            self._write_roster(data)  # commit
        except BaseException:
            accounts[a], accounts[b] = ra, rb
            data["activeAccountNumber"] = previous_active
            try:
                self._put_material(a, ea, *mat_a)
                self._put_material(b, eb, *mat_b)
                if ea != eb:
                    for slot, email in ((a, eb), (b, ea)):
                        self._store._delete_account_credentials(slot, email)
                        self._delete_account_config(slot, email)
            except Exception as undo:  # noqa: BLE001
                self._logger.error("swap rollback incomplete: %s", type(undo).__name__)
            raise
        for slot, email, other in ((a, ea, eb), (b, eb, ea)):  # after the commit: best effort
            try:
                if email != other:
                    self._store._delete_account_credentials(slot, email)
                    self._delete_account_config(slot, email)
                self._store.delete_previous_backup(slot, other)
            except Exception as exc:  # noqa: BLE001
                self._logger.warning("swap cleanup skipped: %s", type(exc).__name__)

    def swap_accounts(self, first, second) -> tuple[int, int]:
        self._refuse_session_shell()
        with self._lock():
            data = self._require_roster()
            a, b = (self._resolve_account_identifier(x, data) for x in (first, second))
            if a == b:
                raise ValidationError("Cannot swap an account with itself")
            self._swap_locked(data, a, b)
        low, high = sorted((int(a), int(b)))
        print(f"{printer.accent('Swapped')} Account {first} and Account {second}:")
        for n in (low, high):
            print(f"  {n}: {self.account_email(n)}")
        return int(a), int(b)

    def move_account(self, account, target: str) -> tuple[int, int, bool]:
        self._refuse_session_shell()
        text = str(target).strip()
        if not text.isdigit() or int(text) < 1:
            raise ValidationError(f"Target slot must be a positive slot number, got: '{target}' "
                                  "(use `swap` to trade two accounts by identifier)")
        slot = str(int(text))
        with self._lock():
            data = self._require_roster()
            source = self._resolve_account_identifier(account, data)
            limit = max(99, max((int(n) for n in data["accounts"]), default=0))
            if int(slot) > limit:
                raise ValidationError(f"Target slot {slot} is out of range (1-{limit}): pick a smaller number")
            if source == slot:
                print(f"Already in slot {slot}: {data['accounts'][slot]['email']}")
                return int(source), int(slot), False
            if slot in data["accounts"]:
                self._swap_locked(data, source, slot)
                swapped = True
            else:
                self._relocate(data, source, slot)
                swapped = False
        email = self.account_email(slot)
        if swapped:
            print(f"{printer.accent('Swapped')} Account {source} and Account {slot}:")
            for n in sorted((int(source), int(slot))):
                print(f"  {n}: {self.account_email(n)}")
        else:
            print(f"{printer.accent('Moved')} {email} to slot {slot}")
        return int(source), int(slot), swapped

    def _relocate(self, data: dict, source: str, slot: str) -> None:
        accounts = data["accounts"]
        record = accounts[source]
        email = record["email"]
        self._guard_no_session(source, email, "move")
        creds, config = self._read_material(source, email)
        previous_active = data.get("activeAccountNumber")
        moved_profile = False
        try:
            self._put_material(slot, email, creds, config)
            old, new = self._session_dir(source, email), self._session_dir(slot, email)
            if old.exists() and not new.exists():
                self._move_profile(old, new)
                moved_profile = new.exists()
            accounts[slot] = accounts.pop(source)
            if str(previous_active) == source:
                data["activeAccountNumber"] = int(slot)
            self._write_roster(data)  # commit
        except BaseException:
            accounts[source] = accounts.pop(slot, record)
            data["activeAccountNumber"] = previous_active
            self._store._delete_account_credentials(slot, email)
            self._delete_account_config(slot, email)
            if moved_profile:
                self._move_profile(self._session_dir(slot, email), self._session_dir(source, email))
            raise
        try:
            self._store._delete_account_credentials(source, email)
            self._delete_account_config(source, email)
            self._store.delete_previous_backup(slot, email)
        except Exception as exc:  # noqa: BLE001
            self._logger.warning("move cleanup skipped: %s", type(exc).__name__)

    # ================================================================ purge, unclaimed, first run

    def purge(self) -> None:
        self._refuse_session_shell()
        sessions_dir = self.backup_dir / "sessions"
        profiles = sorted(p for p in sessions_dir.iterdir() if p.is_dir()) if sessions_dir.is_dir() else []
        live, unreadable = [], 0
        for profile in profiles:
            try:
                found, bad = session.scan_live_sessions(profile)
            except OSError:
                found, bad = [], 1
            live += [s.pid for s in found] + session.live_run_marker_pids(profile)
            unreadable += bad
        if live:
            raise SessionError(f"Live session-mode Claude instance(s) found: PID {', '.join(map(str, live))}. "
                               "Exit them first, then retry --purge.")
        if unreadable:
            raise SessionError(f"{unreadable} session record(s) could not be read, so a live instance cannot be ruled "
                               "out. Exit every session-mode Claude, then retry --purge.")
        data = self._get_sequence_data() or {}
        accounts = data.get("accounts") or {}
        print(f"This removes {self.backup_dir}:")
        print(f"  {len(accounts)} stored account(s), their credentials, config copies, {len(profiles)} session profile(s), "
              "mappings, settings and the usage cache.")
        print(printer.dimmed("Note: This does NOT affect your current Claude Code login."))
        if (self._prompt("Are you sure you want to purge all data? [y/N] ") or "").lower() != "y":
            print("Cancelled")
            return
        for num, record in accounts.items():
            self._store._delete_account_credentials(num, record["email"])
        for profile in profiles:
            session.delete_macos_keychain_entry(profile)  # the service name derives from the path
        for handler in list(self._logger.handlers):
            handler.close()
            self._logger.removeHandler(handler)
        if self.backup_dir.exists():
            shutil.rmtree(self.backup_dir)
        print("Removed:")
        print(f"  {self.backup_dir}")
        print("Purge complete.")

    def unclaimed(self, purge_id: str | None = None) -> bool:
        """List the stash, or delete one entry. False when the id is unknown."""
        listing = self.list_unclaimed_credentials()
        if purge_id is not None:
            if purge_id not in listing:
                print(f"Error: no unclaimed entry {purge_id}", file=sys.stderr)
                return False
            self._store._remove_unclaimed_credential(purge_id)
            print(f"Purged {purge_id}")
            return True
        if not listing:
            print(printer.dimmed("No unclaimed credential entries"))
        for entry_id, meta in sorted(listing.items()):
            print(f"{entry_id}  slot {meta.get('configSlot') or '?'}  {meta.get('reason') or 'orphaned (no manifest row)'}")
        return True

    def _first_run_prompt(self) -> None:
        current = self._get_current_account()
        if current is None:
            return
        answer = self._prompt(f"No managed accounts found. Add current account ({current[0]}) to managed list? [Y/n] ")
        if answer is not None and answer.lower() not in ("n", "no"):
            self.add_account()
