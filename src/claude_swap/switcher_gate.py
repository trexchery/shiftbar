"""Credential-safety machinery of the switcher (spec 4): the identity oracle, the consume gate, the stash,
session-profile adoption, the active-login refresh and `follow_logins`.

`GateMixin` is mixed into `ClaudeAccountSwitcher`; it only uses members documented there.
"""

from __future__ import annotations

import contextlib
import json
import os
from pathlib import Path

from claude_swap import claude_locks, json_output, oauth, session
from claude_swap.exceptions import ClaudeCodeLockTimeout, CredentialReadError, LockError
from claude_swap.fsutil import atomic_write_text
from claude_swap.locking import FileLock
from claude_swap.models import Platform
from claude_swap.paths import get_default_claude_config_home

FOLLOW_REFRESH_MS = 20 * 60 * 1000
ACTIVE_REFRESH_TIMEOUT_S = 6.0
_PERMANENT = oauth._PERMANENT_REFRESH_ERRORS
_DEMOTED_REASONS = frozenset({"persist-failed", "persist-lock-failed", "unpersisted", "store-unreadable"})


# ---- credential text helpers (shared with the other switcher modules) ----------------------

def oauth_dict(text) -> dict:
    return oauth.extract_oauth_data(text) or {}


def expires_at(text) -> float | None:
    value = oauth_dict(text).get("expiresAt")
    return float(value) if isinstance(value, (int, float)) and not isinstance(value, bool) else None


def has_refresh(text) -> bool:
    return bool(oauth_dict(text).get("refreshToken"))


def is_complete(text) -> bool:
    data = oauth_dict(text)
    return bool(data.get("accessToken") and data.get("refreshToken"))


def is_expired(text) -> bool:
    return oauth.is_oauth_token_expired(expires_at(text))


def is_wiped(text) -> bool:
    """A login Claude Code emptied after `invalid_grant`: an OAuth blob with neither token."""
    try:
        data = json.loads(text)
    except (TypeError, ValueError):
        return False
    block = data.get("claudeAiOauth") if isinstance(data, dict) else None
    return isinstance(block, dict) and not block.get("accessToken") and not block.get("refreshToken")


def fp(text) -> str | None:
    return oauth.credential_fingerprint(text)


def org_compatible(a, b) -> bool:
    return not (a and b and a != b)


class GateMixin:
    # ---------------------------------------------------------------- identity oracle and memo

    def _warn_once(self, key, message: str) -> None:
        if key not in self._warned:
            self._warned.add(key)
            self._logger.warning(message)

    def _verdict_key(self, num, email: str, creds: str):
        record = ((self._get_sequence_data() or {}).get("accounts") or {}).get(str(num)) or {}
        return (str(num), email, record.get("email", ""), record.get("organizationUuid") or "",
                record.get("uuid") or "", fp(creds))

    def _remember(self, num, email: str, creds: str, ours: bool) -> None:
        try:
            self._verdicts[self._verdict_key(num, email, creds)] = ours
        except Exception:  # noqa: BLE001 - the memo is an optimisation
            pass

    def _recall(self, num, email: str, creds: str) -> bool | None:
        try:
            return self._verdicts.get(self._verdict_key(num, email, creds))
        except Exception:  # noqa: BLE001
            return None

    @staticmethod
    def _probe_identity(creds: str) -> dict | None:
        """Whose token is this? One profile call; every failure is None (advisory)."""
        token = oauth.extract_access_token(creds)
        return oauth.fetch_oauth_profile(token) if token else None

    @staticmethod
    def _oracle_matches(record: dict, resolved: dict) -> bool | None:
        """True: same account. False: provably another one. None: unverifiable."""
        uuid, email, org = record.get("uuid") or "", record.get("email", ""), record.get("organizationUuid") or ""
        r_uuid, r_email, r_org = resolved.get("uuid"), resolved.get("email"), resolved.get("organizationUuid")
        if uuid:
            return uuid == r_uuid and org_compatible(org, r_org)
        if not r_email or r_org is None:
            return None
        return (r_email, r_org) == (email, org)

    # ---------------------------------------------------------------- stash

    def _stash(self, creds: str, reason: str, num=None, **extra) -> str:
        context = {"reason": reason, "configSlot": None if num is None else str(num), "fingerprint": fp(creds), **extra}
        return self._store._write_unclaimed_credential(creds, context)

    def _stash_quietly(self, creds: str, reason: str, num, **extra) -> bool:
        try:
            self._stash(creds, reason, num, **extra)
            return True
        except Exception as exc:  # noqa: BLE001
            self._logger.error("Could not stash the refreshed login of slot %s (%s): %s", num, reason, type(exc).__name__)
            return False

    def _adopt_stash(self, num: str, email: str, stored: str) -> str:
        """Adopt a stashed successor of the stored grant (call under the store lock). Raises CredentialReadError."""
        store = self._store
        entries, verdict = store._read_stash_manifest_ex()
        if verdict == "unreadable" or (verdict == "corrupt" and store.has_unclaimed_files()):
            raise CredentialReadError("The unclaimed-credential stash cannot be read")
        for _ in range(8):  # a successor can itself have been stashed
            current, moved = fp(stored), False
            for entry_id, row in list(entries.items()):
                if not isinstance(row, dict) or str(row.get("configSlot")) != num:
                    continue
                if row.get("consumedFp") == current:
                    value, unreadable = store._read_unclaimed_credential(entry_id)
                    if unreadable:
                        raise CredentialReadError("A stashed credential cannot be read")
                    if value:
                        self._write_account_credentials(num, email, value)
                        stored, moved = value, True
                elif row.get("reason") != "consume-gate-cas-conflict":
                    continue
                self._retire_stash(entry_id)
                entries.pop(entry_id, None)
                if moved:
                    break
            if not moved:
                break
        return stored

    def _retire_stash(self, entry_id: str) -> None:
        try:
            self._store._remove_unclaimed_credential(entry_id)
        except Exception as exc:  # noqa: BLE001
            self._logger.warning("Could not retire stash entry %s: %s", entry_id, type(exc).__name__)

    # ---------------------------------------------------------------- the consume gate

    def persist_backup_credentials(self, num, email: str, creds: str) -> None:
        with self._lock():
            self._write_account_credentials(num, email, creds)

    def backfill_account_uuid(self, num, uuid: str, expected_email=None, expected_org=None) -> bool:
        """Fill an EMPTY uuid, only while the slot still has the expected identity."""
        with self._lock():
            data = self._get_sequence_data() or {}
            record = (data.get("accounts") or {}).get(str(num))
            if not record or record.get("uuid") or not uuid:
                return False
            if expected_email is not None and record.get("email") != expected_email:
                return False
            if expected_org is not None and (record.get("organizationUuid") or "") != (expected_org or ""):
                return False
            record["uuid"] = uuid
            self._write_json(self.sequence_file, data)
            return True

    def _consume_lock(self, num) -> FileLock:
        return FileLock(Path(self.credentials_dir) / f".consume-{num}.lock")

    def consume_backup_grant(self, num, email: str, snapshot: str) -> oauth.RefreshOutcome:
        """The one serialized way an INACTIVE slot's refresh token is spent. Never raises; the caller holds no store lock."""
        num = str(num)
        if "CLAUDE_SECURESTORAGE_CONFIG_DIR" in os.environ:
            return oauth.RefreshOutcome(None, "store-unmirrored")
        gate = self._consume_lock(num)
        try:
            held = gate.acquire()
        except OSError:
            held = False
        if not held:
            return oauth.RefreshOutcome(None, "consume-busy")
        try:
            return self._consume_held(num, email, snapshot)
        finally:
            gate.release()

    def _consume_held(self, num: str, email: str, snapshot: str) -> oauth.RefreshOutcome:
        try:
            with self._lock():
                stored, unreadable = self._read_account_credentials_ex(num, email)
                if unreadable or not stored:
                    return oauth.RefreshOutcome(None, "transient")
                stored = self._adopt_stash(num, email, stored)
                profile = self._session_dir(num, email)
                mine = session.read_session_credentials(profile) if profile.is_dir() else None
                if (mine and is_complete(mine) and fp(mine) != fp(stored) and (expires_at(mine) or 0) > (expires_at(stored) or 0)
                        and not session.is_session_stale(profile) and session.profile_is_quiescent(profile)
                        and not session.live_run_markers(profile)
                        and not session.session_identity_drifted(profile, *self._slot_identity(num))):
                    self._store._write_account_credentials(num, email, mine)  # both copies now match
                    stored = mine
                consumed_fp = fp(stored)
        except CredentialReadError:
            return oauth.RefreshOutcome(None, "stash-unreadable")
        except Exception as exc:  # noqa: BLE001 - nothing has been spent yet
            self._logger.warning("consume gate for slot %s deferred: %s", num, type(exc).__name__)
            return oauth.RefreshOutcome(None, "transient")
        if (oauth.extract_access_token(stored) != oauth.extract_access_token(snapshot)
                and oauth.extract_access_token(stored) and not is_expired(stored)):
            return oauth.RefreshOutcome(stored, None, consumed_fp=consumed_fp)  # the world already moved
        outcome = oauth.try_refresh_oauth_credentials(stored)  # outside every lock
        if outcome.error or not outcome.credentials:
            return oauth.RefreshOutcome(None, outcome.error or "transient", consumed_fp=consumed_fp)
        return self._persist_successor(num, email, outcome, consumed_fp)

    def _slot_identity(self, num) -> tuple[str, str]:
        record = ((self._get_sequence_data() or {}).get("accounts") or {}).get(str(num)) or {}
        return record.get("email", ""), record.get("organizationUuid") or ""

    def _persist_successor(self, num: str, email: str, outcome: oauth.RefreshOutcome, consumed_fp) -> oauth.RefreshOutcome:
        new = outcome.credentials
        result, reason = new, None
        stashed_reason = None
        try:
            with self._lock():
                current, unreadable = self._read_account_credentials_ex(num, email)
                if unreadable:
                    stashed_reason = "store-unreadable"
                elif not current:
                    stashed_reason = "slot-removed"
                elif fp(current) != consumed_fp:
                    stashed_reason, result = "cas-conflict", current  # a newer lineage got there first
                else:
                    self._write_account_credentials(num, email, new)
                    self._remember(num, email, new, True)
                if stashed_reason:
                    reason = stashed_reason
                    stashed = self._stash_quietly(new, f"consume-gate-{reason}", num, consumedFp=consumed_fp)
        except LockError:
            reason = "persist-lock-failed"
            stashed = self._stash_quietly(new, "consume-gate-persist-lock-failed", num, consumedFp=consumed_fp)
        except Exception:  # noqa: BLE001
            reason = "persist-failed"
            stashed = self._stash_quietly(new, "consume-gate-persist-failed", num, consumedFp=consumed_fp)
        if reason is None:
            return oauth.RefreshOutcome(new, None, outcome.token_account, consumed_fp)
        if not stashed:
            reason = "unpersisted"
        if reason in _DEMOTED_REASONS:
            return oauth.RefreshOutcome(new, "transient", outcome.token_account, consumed_fp, stashed)
        return oauth.RefreshOutcome(result, None, outcome.token_account, consumed_fp, stashed)

    # ---------------------------------------------------------------- session-profile adoption

    def _adopt_session_credential(self, num, email: str, org: str, live: bool = False):
        """True: the profile's newer generation now sits in the backup. False: not ahead. None: undecidable."""
        profile = self._session_dir(num, email)
        if not profile.is_dir():
            return False
        with self._lock():
            mine = session.read_session_credentials(profile)
            if not mine or not oauth.extract_oauth_data(mine):
                return False
            backup, unreadable = self._read_account_credentials_ex(num, email)
            if unreadable:
                return None
            if fp(mine) == fp(backup) or (expires_at(mine) or 0) <= (expires_at(backup) or 0):
                return False
            if session.is_session_stale(profile) or session.session_identity_drifted(profile, email, org):
                return False
            if not live and (not session.profile_is_quiescent(profile) or session.live_run_markers(profile)):
                return None
            if session.read_session_identity(profile) is None:
                return None
            self._store._write_account_credentials(num, email, mine)  # pure write: both copies match now
            return True

    # ---------------------------------------------------------------- rotated-backup resync

    def _resync_rotated_backup(self, num: str, email: str, org: str, live: str) -> None:
        """The live login rotated: when it is provably this account's, copy it into the backup. Best effort."""
        try:
            if not is_complete(live) or is_expired(live):
                return
            backup, unreadable = self._read_account_credentials_ex(num, email)
            if unreadable or (backup and fp(backup) == fp(live)):
                return
            record = ((self._get_sequence_data() or {}).get("accounts") or {}).get(num) or {}
            verdict = self._recall(num, email, live)
            if verdict is None:
                resolved = self._probe_identity(live)
                match = self._oracle_matches(record, resolved) if resolved else None
                if match is None:
                    return
                verdict = match
                self._remember(num, email, live, verdict)
                if verdict and not record.get("uuid"):
                    self.backfill_account_uuid(num, resolved["uuid"], email, org)
            if not verdict:
                self._warn_once((num, email, "foreign-live"), f"The live credential is not Account-{num}'s; its backup was left alone.")
                return
            with contextlib.ExitStack() as locks:
                locks.enter_context(self._lock())
                locks.enter_context(claude_locks.claude_credentials_lock())
                if self._get_current_account() != (email, org or ""):
                    return
                now = self._store._read_credentials() or ""
                if fp(now) != fp(live) or not is_complete(now):
                    return
                self._write_account_credentials(num, email, now)
        except Exception as exc:  # noqa: BLE001
            self._logger.debug("resync of slot %s skipped: %s", num, type(exc).__name__)

    # ---------------------------------------------------------------- refresh of the active login

    def _refresh_active(self, num: str, email: str, org: str, seen: str):
        """Recover the active login whose access token expired.

        Returns (credentials to read usage with | None, error kind | None, sentinel | None, struck fingerprint | None).
        Never raises; every doubt defers."""
        defer = (None, None, json_output.USAGE_TOKEN_EXPIRED, None)
        if "CLAUDE_SECURESTORAGE_CONFIG_DIR" in os.environ:
            return (None, "store-unmirrored", None, None)
        try:
            return self._refresh_active_locked(num, email, org, seen, defer)
        except (LockError, ClaudeCodeLockTimeout):
            return defer
        except Exception as exc:  # noqa: BLE001
            self._logger.warning("active refresh of slot %s deferred: %s", num, type(exc).__name__)
            return defer

    def _refresh_active_locked(self, num: str, email: str, org: str, seen: str, defer):
        gate = self._consume_lock(num)
        gate.timeout = 0
        if not gate.acquire():
            return (None, "consume-busy", None, None)
        try:
            with contextlib.ExitStack() as locks:
                locks.enter_context(self._lock())
                locks.enter_context(claude_locks.claude_credentials_lock())
                return self._refresh_active_under_locks(num, email, org, seen, defer)
        finally:
            gate.release()

    def _refresh_active_under_locks(self, num: str, email: str, org: str, seen: str, defer):
        active = self._store._read_active_credentials()
        if active.degraded or active.value is None:
            return defer
        live = active.value
        if self._get_current_account() != (email, org or "") or self._slot_identity(num) != (email, org or ""):
            return defer
        backup, unreadable = self._read_account_credentials_ex(num, email)
        if unreadable:
            return defer
        attributable = lambda text: bool(text) and (fp(text) == fp(backup) or self._recall(num, email, text) is True)
        if live and is_complete(live) and not is_expired(live):  # a live Claude already rotated: consume nothing
            if self._recall(num, email, live) is False:
                return (None, None, json_output.USAGE_FOREIGN_CREDENTIAL, None)
            if attributable(live) and fp(live) != fp(backup):
                self._write_account_credentials(num, email, live)
            return (live, None, None, None)
        if live and self._recall(num, email, live) is False:
            return (None, None, json_output.USAGE_FOREIGN_CREDENTIAL, None)

        if not live:
            source = backup
        elif attributable(live):
            source = live if has_refresh(live) else backup
        elif live == seen:  # unchanged since the collector looked, yet not the backup's lineage
            live_exp, backup_exp = expires_at(live) or 0, expires_at(backup) or 0
            if backup_exp > live_exp:
                source = backup
            elif live_exp > backup_exp and self._recall(num, email, live) is True:
                source = live
            else:
                self._warn_once((num, email, "unattributable"), f"Account-{num}: the live login is not attributable; refresh deferred.")
                return defer
        else:
            return defer  # another actor is mutating the login
        if not source or not has_refresh(source):
            return defer

        if is_complete(source) and not is_expired(source):  # a previous refresh persisted it; only the live write failed
            return self._write_live(num, email, source, defer, write_backup=False)
        outcome = oauth.try_refresh_oauth_credentials(source, timeout_s=ACTIVE_REFRESH_TIMEOUT_S)
        if outcome.error or not outcome.credentials:
            if outcome.error in _PERMANENT:
                again = (self._store._read_credentials() or "") if source is live else self._read_account_credentials_ex(num, email)[0]
                if again != source:
                    return (None, "refresh-failed", None, None)
                return (None, outcome.error, None, fp(source))
            return (None, outcome.error if outcome.error in oauth._DETERMINISTIC_REFRESH_ERRORS else "refresh-failed", None, None)
        self._remember(num, email, outcome.credentials, True)
        return self._write_live(num, email, outcome.credentials, defer, write_backup=True)

    def _write_live(self, num, email, creds, defer, *, write_backup: bool):
        if write_backup:
            self._write_account_credentials(num, email, creds)
        try:
            with claude_locks.claude_config_lock():
                self._store._write_credentials(creds)
        except Exception as exc:  # noqa: BLE001 - the backup keeps the successor
            self._logger.warning("live write after refresh failed for slot %s: %s", num, type(exc).__name__)
            return defer
        return (creds, None, None, None)

    # ---------------------------------------------------------------- follow_logins

    def follows_logins(self) -> bool:
        return self.platform != Platform.MACOS

    def follow_logins(self) -> dict:
        """Keep the default login and a live `cswap run` window on the same account identical."""
        if not self.follows_logins():
            return {"status": "alone"}
        try:
            return self._follow_logins()
        except (ClaudeCodeLockTimeout, LockError):
            return {"status": "busy"}

    def _live_slot(self, data):
        current = self._get_current_account()
        if current is None:
            return None
        slot = self._find_account_slot(data, current[0], current[1])
        return None if slot is None else (slot, data["accounts"][slot], current)

    def _follow_logins(self) -> dict:
        with self._lock():
            data = self._get_sequence_data() or {}
            found = self._live_slot(data)
            if found is None:
                return {"status": "alone"}
            slot, record, (email, org) = found
            profile = self._session_dir(slot, email)
            if not profile.is_dir() or not self._live_session_pids(slot, email) or session.session_identity_drifted(profile, email, org):
                return {"status": "alone"}
            backup = self._read_account_credentials_ex(slot, email)[0]
            was_stale = session.is_session_stale(profile)
            newest = self._follow_sync(profile, fresh=backup if is_complete(backup) else None)
            if newest is None:
                return {"status": "alone"}
            if was_stale:
                session.clear_session_stale(profile)
            if fp(newest) != fp(backup) and (expires_at(newest) or 0) > (expires_at(backup) or 0):
                self._store._write_account_credentials(slot, email, newest)  # profile and default already match it
            expiry = expires_at(newest)
            if expiry is None or expiry - oauth._now_ms() > self.FOLLOW_REFRESH_MS:
                return {"status": "synced"}
        outcome = self.consume_backup_grant(slot, email, newest)  # one refresher for both windows, no lock held
        if outcome.error or not outcome.credentials:
            return {"status": "refresh-failed", "error": outcome.error or "empty"}
        with self._lock():
            found = self._live_slot(self._get_sequence_data() or {})
            if found is None or found[0] != slot:
                return {"status": "alone"}  # a switch landed: the new generation stays in that backup
            session.mark_session_stale(profile)  # stays if the write below times out; the next tick heals it
            self._follow_sync(profile, fresh=outcome.credentials, fresh_only=True)
            session.clear_session_stale(profile)
        return {"status": "refreshed"}

    def _follow_sync(self, session_dir, fresh=None, fresh_only=False):
        """Make the default login and the profile's login carry the newest generation (their `claudeAiOauth` only).

        `fresh` is a candidate from elsewhere (the backup, a refresh result); `fresh_only` writes just that.
        Returns the winning credential text, or None when nothing usable exists."""
        profile = Path(session_dir)
        copies = [get_default_claude_config_home() / ".credentials.json", profile / ".credentials.json"]
        with claude_locks.claude_credentials_lock(timeout=3.0, config_home=get_default_claude_config_home()), \
                claude_locks.claude_credentials_lock(timeout=3.0, config_home=profile):
            loaded = []
            for path in copies:
                try:
                    text = path.read_text(encoding="utf-8")
                    data = json.loads(text)
                except (OSError, ValueError):
                    continue
                if isinstance(data, dict) and isinstance(data.get("claudeAiOauth"), dict):
                    loaded.append((path, text, data))
            candidates = [(None, fresh)] if fresh_only else [(p, t) for p, t, _ in loaded] + [(None, fresh)]
            usable = [(p, t) for p, t in candidates if t and has_refresh(t)]
            if not usable:
                return None
            best = max(usable, key=lambda item: expires_at(item[1]) or 0)[1]
            block = oauth_dict(best)
            for path, text, data in loaded:
                mine = oauth_dict(text)
                if mine == block or (has_refresh(text) and (expires_at(text) or 0) >= (expires_at(best) or 0)):
                    continue
                data["claudeAiOauth"] = block
                atomic_write_text(path, json.dumps(data))
            return best
