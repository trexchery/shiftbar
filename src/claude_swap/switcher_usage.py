"""Usage collection and the read side of the switcher: `list`, `status`, snapshots (spec 3.10, 3.11, 4.8, 5.4, 5.5)."""

from __future__ import annotations

import time
from concurrent.futures import ThreadPoolExecutor

from claude_swap import json_output as jo
from claude_swap import (
    oauth,
    poll_policy,
    printer,
    process_detection,
    session,
    settings,
)
from claude_swap.credentials import looks_like_api_key
from claude_swap.models import AccountSnapshot, AccountsSnapshot
from claude_swap.pace import compute_pace
from claude_swap.switcher_gate import fp, is_expired
from claude_swap.usage_store import (
    AUTH_DEAD_STRIKES,
    SERVE_TTL_S,
    FetchRecord,
    UsageEntry,
    with_sentinel,
)

_NOTES = {
    jo.USAGE_TOKEN_EXPIRED: "token expired — refresh deferred this pass; retries automatically",
    jo.USAGE_FOREIGN_CREDENTIAL: "live credential belongs to another account — a switch repairs it",
    jo.USAGE_API_KEY: "API key (no quota)",
    jo.USAGE_KEYCHAIN_UNAVAILABLE: "keychain unavailable — locked or in use; try again",
    jo.USAGE_RELOGIN_REQUIRED: "re-login needed — refresh token dead; log in with Claude Code, then run: cswap add",
    jo.USAGE_NO_CREDENTIALS: "no credentials",
}
_ERROR_NOTES = {
    "store-unmirrored": "CLAUDE_SECURESTORAGE_CONFIG_DIR is set; the login cannot be refreshed here",
    "invalid_client": "the OAuth client was refused",
    "consume-busy": "another refresh is in flight",
    "stash-unreadable": "the unclaimed-credential stash is unreadable",
}


def _age_text(seconds: float) -> str:
    if seconds < 90:
        return "just now"
    if seconds < 5400:
        return f"{int(seconds // 60)}m ago"
    if seconds < 172800:
        return f"{int(seconds // 3600)}h ago"
    return f"{int(seconds // 86400)}d ago"


def _record_of(outcome: oauth.UsageOutcome) -> FetchRecord:
    return FetchRecord(usage=outcome.usage, error=outcome.error, retry_after_s=outcome.retry_after_s,
                       struck_fp=outcome.struck_fp)


class UsageMixin:
    # ---------------------------------------------------------------- poll inputs

    def set_poll_policy_inputs(self, threshold: float, models) -> None:
        self._poll_pinned = (float(threshold), tuple(models or ()))

    def clear_poll_policy_inputs(self) -> None:
        self._poll_pinned = None

    def _poll_inputs(self) -> tuple[float, tuple]:
        if self._poll_pinned is not None:
            return self._poll_pinned
        path = settings.settings_path(self.backup_dir)
        try:
            stamp = path.stat().st_mtime_ns
        except OSError:
            stamp = None
        if self._poll_cache is None or self._poll_cache[0] != stamp:
            loaded = settings.load_settings(self.backup_dir)
            self._poll_cache = (stamp, (loaded.threshold, settings.parse_model_names(loaded.model)))
        return self._poll_cache[1]

    # ---------------------------------------------------------------- infos

    def _build_accounts_info(self, data: dict | None = None) -> list[tuple]:
        """(num, email, org_name, org_uuid, is_active, creds, alias) per slot, in rotation order."""
        data = data if data is not None else (self._get_sequence_data() or {})
        accounts = data.get("accounts") or {}
        current = self._get_current_account()
        live_slot = self._find_account_slot(data, current[0], current[1]) if current else None
        unreadable, infos = set(), []
        for number in data.get("sequence") or sorted(int(n) for n in accounts):
            slot = str(number)
            record = accounts.get(slot)
            if record is None:
                continue
            email = record["email"]
            if slot == live_slot:
                active = self._read_active()
                self._tls.active = active
                creds = active.value or ""
                if active.keychain_unavailable or active.value is None:
                    unreadable.add(slot)
            else:
                failed: list = []
                creds = self._read_account_credentials(slot, email, failed) or ""
                if failed:
                    unreadable.add(slot)
            infos.append((int(slot), email, record.get("organizationName") or "", record.get("organizationUuid") or "",
                          slot == live_slot, creds, record.get("alias") or ""))
        self._tls.unreadable = unreadable
        return infos

    # ---------------------------------------------------------------- collection

    def usage_entries_by_account(self, fetch=None, *, scheduled: bool = False) -> dict[str, UsageEntry]:
        return self._collect_usage_entries(self._build_accounts_info(), fetch, scheduled)

    def usage_by_account(self) -> dict:
        return {slot: entry.decision_value() for slot, entry in self.usage_entries_by_account().items()}

    def _collect_usage_entries(self, infos, fetch=None, scheduled: bool = False) -> dict[str, UsageEntry]:
        store = self._usage_store
        models = self._poll_inputs()[1]
        ident = {str(i[0]): (i[1], i[3]) for i in infos}
        unreadable = getattr(self._tls, "unreadable", set())
        entries = store.entries(ident, models)
        now = store.clock()
        sentinels: dict[str, str] = {}
        candidates, stored_fps = [], {}
        for info in infos:
            slot, email, creds = str(info[0]), info[1], info[5]
            entry = entries[slot]
            sources = [creds]
            if info[4]:
                sources.append(self._read_account_credentials(slot, email) or "")
            stored_fps[slot] = [fp(c) for c in sources if c]
            if self._account_kind(slot) == "api_key" or looks_like_api_key(creds):
                sentinels[slot] = jo.USAGE_API_KEY
            elif not oauth.extract_access_token(creds):
                sentinels[slot] = jo.USAGE_KEYCHAIN_UNAVAILABLE if slot in unreadable else jo.USAGE_NO_CREDENTIALS
            elif entry.auth_dead_strikes >= AUTH_DEAD_STRIKES:
                if entry.token_dead(stored_fp=stored_fps[slot]):
                    sentinels[slot] = jo.USAGE_RELOGIN_REQUIRED
                else:  # the struck lineage is gone from every store: heal
                    store.clear_dead_token([slot], ident)
                    entries[slot] = store.entries({slot: ident[slot]}, models)[slot]
                    candidates.append(slot)
            else:
                candidates.append(slot)

        force = bool(self.force_usage_refresh)
        if fetch is None:
            won = store.reserve(candidates, ident, respect_plans=not force, repair_overslept=scheduled, ttl_wins=force)
        else:
            wanted = [s for s in candidates if s in fetch]
            won = store.reserve(wanted, ident, respect_plans=False, repair_overslept=scheduled)
        by_slot = {str(i[0]): i for i in infos}
        for slot in candidates:
            info = by_slot[slot]
            if info[4] and slot not in won and is_expired(info[5]) and not entries[slot].held(now):
                sentinels[slot] = jo.USAGE_TOKEN_EXPIRED

        if won:
            outcomes = self._fetch_batch(won, by_slot, entries)
            threshold = self._poll_inputs()[0]
            plans = {}
            for slot, record in outcomes.items():
                if record.usage is not None and record.error is None and record.sentinel is None:
                    e = entries[slot]
                    plans[slot] = poll_policy.plan_after_fetch(
                        e.poll_interval_s, e.last_good, record.usage, by_slot[slot][4], threshold, models,
                        e.recent_429(now), store.clock())
                elif record.sentinel is not None:
                    sentinels[slot] = record.sentinel
            store.record(outcomes, ident, claims=won, plans=plans)
            fresh = store.entries(ident, models)
            for slot in outcomes:
                if slot not in sentinels and fresh[slot].auth_dead_strikes >= AUTH_DEAD_STRIKES \
                        and fresh[slot].token_dead(stored_fp=stored_fps[slot]):
                    sentinels[slot] = jo.USAGE_RELOGIN_REQUIRED
            entries = fresh
        return {slot: with_sentinel(e, sentinels.get(slot)) for slot, e in entries.items()}

    def _fetch_batch(self, won: dict, by_slot: dict, entries: dict) -> dict[str, FetchRecord]:
        offsets, total = [], 0.0
        for _ in won:
            offsets.append(total)
            total = min(total + poll_policy.usage_gap(), poll_policy.USAGE_SPREAD_MAX_S)
        parent_active = getattr(self._tls, "active", None)
        parent_unreadable = getattr(self._tls, "unreadable", set())

        def work(slot: str, delay: float) -> FetchRecord:
            self._tls.active, self._tls.unreadable = parent_active, parent_unreadable
            if delay:
                time.sleep(delay)
            try:
                return self._fetch_account(by_slot[slot], entries[slot])
            except Exception as exc:  # noqa: BLE001 - never raises
                return FetchRecord(error=type(exc).__name__)

        with ThreadPoolExecutor(max_workers=len(won)) as pool:
            futures = {slot: pool.submit(work, slot, offset) for slot, offset in zip(won, offsets)}
            return {slot: future.result() for slot, future in futures.items()}

    # ---------------------------------------------------------------- one account

    def _fetch_account(self, info, entry: UsageEntry) -> FetchRecord:
        slot, email, org, active, creds = str(info[0]), info[1], info[3], info[4], info[5]
        if active:
            return self._fetch_active(slot, email, org, creds)
        return self._fetch_idle(slot, email, org, creds, entry)

    def _fetch_active(self, slot: str, email: str, org: str, creds: str) -> FetchRecord:
        if not oauth.extract_access_token(creds):
            return FetchRecord(sentinel=jo.USAGE_NO_CREDENTIALS)
        degraded = bool(getattr(getattr(self._tls, "active", None), "degraded", False))
        used = creds
        if not is_expired(creds):
            outcome = oauth.try_fetch_usage_for_account(slot, email, creds, True)
            if outcome.error != "http-401":
                return self._finish_active(outcome, slot, email, org, used, degraded)
        if degraded:  # never spend a grant read from a degraded store
            return FetchRecord(sentinel=jo.USAGE_TOKEN_EXPIRED)
        used, error, sentinel, struck = self._refresh_active(slot, email, org, creds)
        if sentinel:
            return FetchRecord(sentinel=sentinel)
        if error or not used:
            return FetchRecord(error=error or "refresh-failed", struck_fp=struck)
        return self._finish_active(oauth.try_fetch_usage_for_account(slot, email, used, True), slot, email, org, used, degraded)

    def _finish_active(self, outcome, slot, email, org, used, degraded) -> FetchRecord:
        if outcome.usage is not None and not outcome.error:
            if not degraded:
                self._resync_rotated_backup(slot, email, org, used)
            if self._recall(slot, email, used) is False:
                return FetchRecord(sentinel=jo.USAGE_FOREIGN_CREDENTIAL)
        return _record_of(outcome)

    def _fetch_idle(self, slot: str, email: str, org: str, creds: str, entry: UsageEntry) -> FetchRecord:
        profile = self._session_dir(slot, email)
        if profile.is_dir():
            live = bool(self._live_session_pids(slot, email)) or self._unreadable_records(slot, email)
            if not live:
                adopted = self._adopt_session_credential(slot, email, org)
                if adopted:
                    creds = self._read_account_credentials(slot, email) or creds
                live = adopted is None
            if live:
                record = self._fetch_readonly(slot, email, org, profile, entry)
                if record is not None:
                    return record
        return _record_of(oauth.try_fetch_usage_for_account(slot, email, creds, False, refresh_via=self.consume_backup_grant))

    def _fetch_readonly(self, slot, email, org, profile, entry: UsageEntry) -> FetchRecord | None:
        """A live window owns the profile's credential: only read, never refresh. None = ignore the profile."""
        mine = session.read_session_credentials(profile)
        if not mine or session.session_identity_drifted(profile, email, org):
            return None
        if is_expired(mine):
            return FetchRecord(sentinel=jo.USAGE_TOKEN_EXPIRED)
        at_fp = oauth.access_token_fingerprint(mine)
        if entry.rejected_fingerprint and entry.rejected_fingerprint == at_fp:
            return FetchRecord(sentinel=jo.USAGE_TOKEN_EXPIRED)
        outcome = oauth.try_fetch_usage_for_account(slot, email, mine, True)
        if outcome.error == "http-401":
            return FetchRecord(sentinel=jo.USAGE_TOKEN_EXPIRED, rejected_fp=at_fp)
        return _record_of(outcome)

    def _slot_token_dead(self, num) -> bool:
        """The quarantine verdict the collectors use; unreadable stores cannot condemn."""
        slot = str(num)
        data = self._get_sequence_data() or {}
        record = (data.get("accounts") or {}).get(slot)
        if record is None:
            return False
        email = record["email"]
        ident = {slot: (email, record.get("organizationUuid") or "")}
        entry = self._usage_store.entries(ident)[slot]
        if entry.auth_dead_strikes < AUTH_DEAD_STRIKES:
            return False
        sources, failed = [], []
        backup = self._read_account_credentials(slot, email, failed)
        if failed:
            return False
        sources.append(backup)
        current = self._get_current_account()
        if current and self._find_account_slot(data, current[0], current[1]) == slot:
            live = self._read_active()
            if live.value is None or live.keychain_unavailable:
                return False
            sources.append(live.value)
        return entry.token_dead(stored_fp=[fp(c) for c in sources if c])

    def usage_fetch_stamps(self) -> dict:
        data = self._get_sequence_data() or {}
        ident = {n: (r["email"], r.get("organizationUuid") or "") for n, r in (data.get("accounts") or {}).items()}
        return {n: e.fetched_at for n, e in self._usage_store.entries(ident).items()}

    def accounts_snapshot(self, fetch=None) -> AccountsSnapshot:
        data = self._get_sequence_data() or {}
        entries = self.usage_entries_by_account(fetch)
        accounts, active = [], None
        for number in data.get("sequence") or []:
            slot, record = str(number), (data.get("accounts") or {}).get(str(number))
            if record is None:
                continue
            current = self._get_current_account()
            is_active = bool(current) and self._find_account_slot(data, current[0], current[1]) == slot
            active = slot if is_active else active
            accounts.append(AccountSnapshot(
                slot, record["email"], record.get("organizationName") or "", record.get("organizationUuid") or "",
                is_active, self._account_kind(slot), self._is_switchable(slot, record), entries.get(slot, UsageEntry()),
                record.get("alias") or "", bool(record.get("disabled"))))
        return AccountsSnapshot(active, tuple(accounts), time.time())

    # ---------------------------------------------------------------- list / status

    @staticmethod
    def _row_for(info, entry: UsageEntry, record: dict, now: float) -> dict:
        n, email, org_name, org_uuid, active, creds, alias = info
        return jo.account_row(
            n, email, org_name, org_uuid, active, entry.decision_value(), usage_fetched_at=entry.fetched_at,
            usage_age_s=entry.age_s, last_good_usage=entry.last_good, last_error=entry.last_error,
            backoff_until=entry.backoff_until, alias=alias, disabled=bool(record.get("disabled")),
            login_expires_at=oauth.login_expires_at_iso(creds), now=now)

    def _diagnostics(self, infos) -> list[str]:
        warnings, seen_fp, seen_id = [], {}, {}
        for info in infos:
            number, creds = info[0], info[5]
            if creds and fp(creds) in seen_fp:
                warnings.append(f"Account-{seen_fp[fp(creds)]} and Account-{number} hold the same credential.")
            elif creds:
                seen_fp[fp(creds)] = number
            uuid = ((self._get_sequence_data() or {}).get("accounts") or {}).get(str(number), {}).get("uuid")
            if uuid:
                key = (uuid, info[3])
                if key in seen_id:
                    warnings.append(f"Account-{seen_id[key]} and Account-{number} record the same account.")
                seen_id.setdefault(key, number)
        return warnings

    def list_accounts(self, show_token_status: bool = False, json_output: bool = False, fetch=None):
        data = self._get_sequence_data()
        if not data or not data.get("accounts"):
            if json_output:
                return jo.list_payload(None, [])
            print("No accounts are managed yet.")
            self._first_run_prompt()
            return None
        infos = self._build_accounts_info(data)
        entries = self.usage_entries_by_account(fetch)
        now = time.time()
        warnings = self._diagnostics(infos)
        if json_output:
            current = self._get_current_account()
            live = self._find_account_slot(data, current[0], current[1]) if current else None
            rows = [self._row_for(i, entries.get(str(i[0]), UsageEntry()), data["accounts"][str(i[0])], now) for i in infos]
            try:
                unclaimed = list(self.list_unclaimed_credentials())
            except Exception:  # noqa: BLE001
                unclaimed = []
            return jo.list_payload(int(live) if live else None, rows, duplicate_warnings=warnings, unclaimed=unclaimed)
        print(printer.bolded("Accounts:"))
        for info in infos:
            record = data["accounts"][str(info[0])]
            entry = entries.get(str(info[0]), UsageEntry())
            n, email, org_name, _, active, creds, alias = info
            label = f"{alias} ({email})" if alias else email
            flags = (" (active)" if active else "") + (" (disabled)" if record.get("disabled") else "")
            print(f"  {n}: {label} [{org_name or 'personal'}]{printer.accent(flags) if flags else ''}")
            for line in self._usage_lines(entry, now):
                print("      " + line)
            if show_token_status and not (looks_like_api_key(creds) or self._account_kind(str(n)) == "api_key"):
                for line in self._token_status_lines(str(n), email, info[3], active, creds):
                    print("      " + line)
        for warning in warnings:
            printer.warning("Warning: " + warning)
        self._print_running_instances()
        return None

    def _usage_lines(self, entry: UsageEntry, now: float) -> list[str]:
        if entry.sentinel:
            lines = [printer.dimmed(_NOTES.get(entry.sentinel, entry.sentinel))]
            if entry.last_good is not None and entry.sentinel != jo.USAGE_API_KEY:
                pct = self._binding(entry.last_good)
                if pct is not None:
                    age = f" · {_age_text(entry.age_s)}" if entry.age_s is not None else ""
                    lines.append(printer.dimmed(f"last seen {pct:.0f}% used{age}"))
            return lines
        usage = entry.decision_value()
        if not isinstance(usage, dict):
            note = _ERROR_NOTES.get(entry.last_error, entry.last_error) if entry.last_error else "no reading yet"
            return [printer.dimmed(f"usage unavailable ({note})")]
        rows = []
        if isinstance(usage.get("spend"), dict):
            rows.append(("$$", usage["spend"], False, False))
        for label, key in (("5h", "five_hour"), ("7d", "seven_day")):
            if isinstance(usage.get(key), dict):
                rows.append((label, usage[key], key == "seven_day", False))
        rows += [(str(s.get("name")), s, True, True) for s in usage.get("scoped") or [] if isinstance(s, dict)]
        out = []
        for index, (label, window, weekly, scoped) in enumerate(rows):
            reset = jo._reset_fields(window, now)
            text = f"{label:<6}{window.get('pct', 0):>5.0f}%"
            if reset.get("clock"):
                text += f"   resets {reset['clock']}  in {reset.get('countdown', '?')}"
            if weekly and (pace := compute_pace(window, entry.fetched_at)) and pace.ahead:
                text += " (ahead of pace)"
            if scoped and (window.get("pct") or 0) >= 100:
                text += " (!)"
            out.append(f"{'└' if index == len(rows) - 1 else '├'} {text}")
        if entry.age_s is not None and entry.age_s > SERVE_TTL_S and out:
            out[-1] += f" · {_age_text(entry.age_s)}"
        return out

    @staticmethod
    def _binding(usage) -> float | None:
        return poll_policy.binding_pct(usage, ("all",))

    def _token_status_lines(self, slot, email, org, active, creds) -> list[str]:
        lines = []
        if active:
            lines.append(f"• active profile: {oauth.build_token_status(creds) or 'no oauth login'}")
        else:
            profile = self._session_dir(slot, email)
            mine = session.read_session_credentials(profile) if profile.is_dir() else None
            if mine:
                if session.session_identity_drifted(profile, email, org):
                    lines.append("• session profile: ignored (different account)")
                else:
                    lines.append(f"• session profile: {oauth.build_token_status(mine) or 'no oauth login'}")
        backup = self._read_account_credentials(slot, email) or ""
        lines.append(f"• stored backup: {oauth.build_token_status(backup) or 'none'}")
        return lines

    def _print_running_instances(self) -> None:
        try:
            sessions, ides = process_detection.get_running_instances()
        except Exception:  # noqa: BLE001
            return
        groups: dict[tuple, int] = {}
        for item in sessions:
            key = (printer.entrypoint_label(item.entrypoint), printer.abbreviate_path(item.cwd) if item.cwd else "")
            groups[key] = groups.get(key, 0) + 1
        for ide in ides:
            key = (printer.ide_short_name(ide.ide_name), ", ".join(printer.abbreviate_path(f) for f in ide.workspace_folders))
            groups[key] = groups.get(key, 0) + 1
        if groups:
            print("\n" + printer.bolded("Running instances:"))
            for (label, folder), count in groups.items():
                print(f"  {label}  {folder}" + (f"  x{count}" if count > 1 else ""))

    def status(self, json_output: bool = False):
        current = self._get_current_account()
        data = self._get_sequence_data()
        if current is None:
            if json_output:
                return jo.status_payload(None)
            print("Status: No active Claude account")
            return None
        slot = self._find_account_slot(data, current[0], current[1]) if data else None
        if slot is None:
            if json_output:
                return jo.status_payload({"email": current[0], "managed": False})
            print(f"Status: {current[0]} (not managed)")
            return None
        info = [i for i in self._build_accounts_info(data) if str(i[0]) == slot]
        entry = self._collect_usage_entries(info).get(slot, UsageEntry())
        n, email, org_name, org_uuid, _, _, alias = info[0]
        total = len(data.get("accounts") or {})
        if json_output:
            row = jo.status_active(
                n, email, org_name, org_uuid, entry.decision_value(), usage_fetched_at=entry.fetched_at,
                usage_age_s=entry.age_s, last_good_usage=entry.last_good, last_error=entry.last_error,
                backoff_until=entry.backoff_until, alias=alias)
            return jo.status_payload(row, total)
        print(f"Status: Account-{n} ({email} [{org_name or 'personal'}])")
        print(f"  Total managed accounts: {total}")
        for line in self._usage_lines(entry, time.time()):
            print("  " + line)
        return None
