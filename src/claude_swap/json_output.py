"""The ``--json`` contract (schema version 1): payload builders shared by every command.

Field names are camelCase and the contract is additive: keys that are empty, false or unknown are
omitted where the spec says so. The tray (dock/Shiftbar/Models.cs) reads these documents.
"""

from __future__ import annotations

import json
import math
import time
from datetime import datetime, timezone

from claude_swap.pace import compute_pace, projected_exhaustion_ts, will_last_to_reset
from claude_swap.poll_policy import parse_reset_ts

SCHEMA_VERSION = 1

USAGE_NO_CREDENTIALS = "no credentials"
USAGE_TOKEN_EXPIRED = "token expired"
USAGE_API_KEY = "api key"
USAGE_KEYCHAIN_UNAVAILABLE = "keychain unavailable"
USAGE_RELOGIN_REQUIRED = "re-login needed"
USAGE_FOREIGN_CREDENTIAL = "foreign credential"

_STATUS_BY_SENTINEL = {
    USAGE_TOKEN_EXPIRED: "token_expired",
    USAGE_API_KEY: "api_key",
    USAGE_KEYCHAIN_UNAVAILABLE: "keychain_unavailable",
    USAGE_RELOGIN_REQUIRED: "relogin_required",
    USAGE_FOREIGN_CREDENTIAL: "foreign_credential",
}
_MONTHS = ("Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec")


def dumps(payload: dict, *, compact: bool = False) -> str:
    """The document as printed: indented (2) by default, one line when compact."""
    return json.dumps(payload, separators=(",", ":")) if compact else json.dumps(payload, indent=2)


def error_envelope(exc: BaseException) -> dict:
    return {"schemaVersion": SCHEMA_VERSION, "error": {"type": type(exc).__name__, "message": str(exc)}}


def account_ref(number: int | None, email: str) -> dict:
    return {"number": number, "email": email}


def iso_z(ts: float) -> str:
    """Epoch seconds to ``YYYY-MM-DDTHH:MM:SSZ`` (UTC, seconds floored)."""
    return datetime.fromtimestamp(ts, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


# ---- usage object --------------------------------------------------------------------------


def _countdown(reset: float, now: float) -> str:
    minutes = max(0, int((reset - now) // 60))
    days, rest = divmod(minutes, 1440)
    hours, mins = divmod(rest, 60)
    if days:
        return f"{days}d {hours}h"
    return f"{hours}h {mins}m" if hours else f"{mins}m"


def _clock(reset: float, now: float) -> str:
    at, today = datetime.fromtimestamp(reset), datetime.fromtimestamp(now)
    if at.date() == today.date():
        return at.strftime("%H:%M")
    return f"{_MONTHS[at.month - 1]} {at.day} {at.strftime('%H:%M')}"


def _reset_fields(src: dict, now: float) -> dict:
    """resetsAt (raw), plus countdown/clock recomputed from it, else the fetch-time strings."""
    out = {}
    if src.get("resets_at"):
        out["resetsAt"] = src["resets_at"]
    reset = parse_reset_ts(src.get("resets_at"))
    if reset is not None:
        out["countdown"], out["clock"] = _countdown(reset, now), _clock(reset, now)
    else:
        for key in ("countdown", "clock"):
            if isinstance(src.get(key), str):
                out[key] = src[key]
    return out


def _pace_fields(src: dict, fetched_at: float | None) -> dict:
    pace = compute_pace(src, fetched_at)
    if pace is None:
        return {}
    out = {"expectedPct": round(pace.expected, 1), "aheadOfPace": pace.ahead}
    eta = projected_exhaustion_ts(pace, fetched_at)
    if eta is not None:
        out["projectedExhaustionAt"] = iso_z(eta)
    lasts = will_last_to_reset(pace)
    if lasts is not None:
        out["willLastToReset"] = lasts
    return out


def usage_to_json(usage: dict, fetched_at: float | None = None, *, now: float | None = None) -> dict:
    """Internal usage dict to the JSON usage object. Pace fields need ``fetched_at`` (weekly windows only)."""
    now = time.time() if now is None else now
    out: dict = {}
    if not isinstance(usage, dict):
        return out

    def window(src, weekly: bool = False) -> dict:
        w = {"pct": src.get("pct", 0.0), **_reset_fields(src, now)}
        return {**w, **_pace_fields(src, fetched_at)} if weekly else w

    if isinstance(usage.get("five_hour"), dict):
        out["fiveHour"] = window(usage["five_hour"])
    if isinstance(usage.get("seven_day"), dict):
        out["sevenDay"] = window(usage["seven_day"], weekly=True)
    spend = usage.get("spend")
    if isinstance(spend, dict) and all(k in spend for k in ("used", "limit", "pct")):
        out["spend"] = {
            "used": spend["used"], "limit": spend["limit"], "pct": spend["pct"],
            "currency": spend.get("currency") or "USD", **_reset_fields(spend, now),
        }
    scoped = [
        {"name": item.get("name"), **window(item, weekly=True)}
        for item in usage.get("scoped") or () if isinstance(item, dict)
    ]
    if scoped:
        out["scoped"] = scoped
    return out


def _finite(value) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def usage_from_json(obj) -> dict:
    """Inverse of usage_to_json for ``import-usage``; ValueError (with the field path) on bad input.

    Keeps only what was measured; countdown/clock are rebuilt from the reset time.
    """
    now = time.time()

    def window(src, path: str) -> dict:
        if not isinstance(src, dict):
            raise ValueError(f"{path} must be an object")
        pct = src.get("pct")
        if not _finite(pct) or pct < 0:
            raise ValueError(f"{path}.pct must be a finite non-negative number")
        out = {"pct": float(pct)}
        reset = src.get("resetsAt")
        if reset is not None:
            if not isinstance(reset, str):
                raise ValueError(f"{path}.resetsAt must be an ISO-8601 string")
            ts = parse_reset_ts(reset)
            if ts is None:
                raise ValueError(f"{path}.resetsAt is not an ISO-8601 time: {reset!r}")
            out["resets_at"] = reset
            out["countdown"], out["clock"] = _countdown(ts, now), _clock(ts, now)
        return out

    if not isinstance(obj, dict):
        raise ValueError("usage must be an object")
    result: dict = {}
    for key, name in (("fiveHour", "five_hour"), ("sevenDay", "seven_day")):
        if key in obj:
            result[name] = window(obj[key], f"usage.{key}")
    if "spend" in obj:
        src = obj["spend"]
        spend = window(src, "usage.spend")
        for key in ("used", "limit"):
            if not _finite(src.get(key)):
                raise ValueError(f"usage.spend.{key} must be a finite number")
        if not isinstance(src.get("currency"), str):
            raise ValueError("usage.spend.currency must be a string")
        result["spend"] = {"used": src["used"], "limit": src["limit"], "currency": src["currency"], **spend}
    if "scoped" in obj:
        if not isinstance(obj["scoped"], list):
            raise ValueError("usage.scoped must be a list")
        scoped = []
        for i, item in enumerate(obj["scoped"]):
            path = f"usage.scoped[{i}]"
            w = window(item, path)
            if not isinstance(item.get("name"), str) or not item["name"]:
                raise ValueError(f"{path}.name must be a non-empty string")
            scoped.append({"name": item["name"], **w})
        if scoped:
            result["scoped"] = scoped
    if not result:
        raise ValueError("usage carries no windows")
    return result


# ---- account rows ----------------------------------------------------------------------------


def usage_fields(entry, fetched_at: float | None = None, *, now: float | None = None) -> tuple[str, dict | None]:
    """``(usageStatus, usage)`` for a decision value (usage dict, sentinel string or None)."""
    if isinstance(entry, dict):
        return "ok", usage_to_json(entry, fetched_at, now=now)
    if isinstance(entry, str):
        return _STATUS_BY_SENTINEL.get(entry, "no_credentials"), None
    return "unavailable", None


def usage_freshness_fields(fetched_at: float | None, age_s: float | None, *, now: float | None = None) -> dict:
    """usageFetchedAt / usageAgeSeconds for a reading that is served as ``usage``."""
    if fetched_at is None:
        return {}
    if age_s is None:
        age_s = max(0.0, (time.time() if now is None else now) - fetched_at)
    return {"usageFetchedAt": iso_z(fetched_at), "usageAgeSeconds": round(age_s, 1)}


def last_good_usage_fields(
    usage, fetched_at: float | None, age_s: float | None, *, now: float | None = None
) -> dict:
    """Greyed-out older reading (any age), with pace computed at its own fetch time."""
    if not isinstance(usage, dict) or fetched_at is None:
        return {}
    if age_s is None:
        age_s = max(0.0, (time.time() if now is None else now) - fetched_at)
    return {
        "lastGoodUsage": usage_to_json(usage, fetched_at, now=now),
        "lastGoodFetchedAt": iso_z(fetched_at),
        "lastGoodAgeSeconds": round(age_s, 1),
    }


def usage_failure_fields(
    status: str, last_error: str | None, backoff_until: float | None, *, now: float | None = None
) -> dict:
    """Why an ``unavailable`` row has no reading; usageRetryAt only while the backoff is still live."""
    if status != "unavailable" or not last_error:
        return {}
    out = {"usageError": last_error}
    if backoff_until is not None and backoff_until > (time.time() if now is None else now):
        out["usageRetryAt"] = iso_z(backoff_until)
    return out


def _usage_block(
    usage_entry, usage_fetched_at, usage_age_s, last_good_usage, last_error, backoff_until, now
) -> dict:
    status, usage = usage_fields(usage_entry, usage_fetched_at, now=now)
    out = {"usageStatus": status, "usage": usage}
    if usage is not None:
        out.update(usage_freshness_fields(usage_fetched_at, usage_age_s, now=now))
    else:
        out.update(last_good_usage_fields(last_good_usage, usage_fetched_at, usage_age_s, now=now))
        out.update(usage_failure_fields(status, last_error, backoff_until, now=now))
    return out


def _login_expiry(value) -> str | None:
    """ISO-Z for a stored ``refreshTokenExpiresAt`` (epoch ms), or a ready-made string."""
    if isinstance(value, str):
        return value or None
    if _finite(value) and value > 0:
        return iso_z(value / 1000)
    return None


def account_row(
    number,
    email: str,
    org_name: str,
    org_uuid: str,
    active: bool,
    usage_entry,
    *,
    usage_fetched_at: float | None = None,
    usage_age_s: float | None = None,
    last_good_usage: dict | None = None,
    last_error: str | None = None,
    backoff_until: float | None = None,
    alias: str = "",
    disabled: bool = False,
    login_expires_at=None,
    now: float | None = None,
) -> dict:
    """One Claude account in ``list --json``. ``usage_entry`` is the decision value (dict | sentinel | None)."""
    row = {
        "number": int(number), "email": email, "organizationName": org_name or "",
        "organizationUuid": org_uuid or "", "isOrganization": bool(org_uuid), "active": bool(active),
    }
    row.update(_usage_block(
        usage_entry, usage_fetched_at, usage_age_s, last_good_usage, last_error, backoff_until, now
    ))
    if alias:
        row["alias"] = alias
    if disabled:
        row["disabled"] = True
    expiry = _login_expiry(login_expires_at)
    if expiry:
        row["loginExpiresAt"] = expiry
    return row


def status_active(
    number,
    email: str,
    org_name: str,
    org_uuid: str,
    usage_entry,
    *,
    usage_fetched_at: float | None = None,
    usage_age_s: float | None = None,
    last_good_usage: dict | None = None,
    last_error: str | None = None,
    backoff_until: float | None = None,
    alias: str = "",
    now: float | None = None,
) -> dict:
    """The ``active`` object of a managed ``status --json`` (a list row without active/disabled/loginExpiresAt)."""
    row = {
        "number": int(number), "email": email, "organizationName": org_name or "",
        "organizationUuid": org_uuid or "", "isOrganization": bool(org_uuid), "managed": True,
    }
    row.update(_usage_block(
        usage_entry, usage_fetched_at, usage_age_s, last_good_usage, last_error, backoff_until, now
    ))
    if alias:
        row["alias"] = alias
    return row


def list_payload(
    active_number: int | None,
    accounts: list[dict],
    *,
    duplicate_warnings: list[str] = (),
    unclaimed: list = (),
) -> dict:
    """Root of ``list --json``; the diagnostic lists appear only when non-empty."""
    out = {"schemaVersion": SCHEMA_VERSION, "activeAccountNumber": active_number, "accounts": accounts}
    if duplicate_warnings:
        out["duplicateAccountWarnings"] = list(duplicate_warnings)
    if unclaimed:
        out["unclaimedCredentials"] = sorted(unclaimed)
    return out


def status_payload(active: dict | None, total_managed: int | None = None) -> dict:
    out = {"schemaVersion": SCHEMA_VERSION, "active": active}
    if total_managed is not None:
        out["totalManagedAccounts"] = total_managed
    return out


def switch_payload(
    from_ref: dict | None,
    to_ref: dict | None,
    strategy: str,
    reason: str | None,
    message: str,
    warnings: list[str] = (),
) -> dict:
    """Result of a switch or a no-op; ``switched`` means the account changed, not that a write happened."""
    return {
        "schemaVersion": SCHEMA_VERSION, "switched": from_ref != to_ref, "from": from_ref, "to": to_ref,
        "strategy": strategy, "reason": reason, "message": message, "warnings": list(warnings),
    }
