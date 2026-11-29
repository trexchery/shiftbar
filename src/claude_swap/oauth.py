"""Anthropic OAuth over urllib: token refresh, identity profile, usage, credential helpers.

Never call these while holding a credential or config lock, and never log tokens
(logging uses the account number).
"""

from __future__ import annotations

import hashlib
import json
import logging
import sys
import urllib.error
import urllib.request
from dataclasses import dataclass
from datetime import datetime, timezone

OAUTH_CLIENT_ID = "9d1c250a-e61b-44d9-88ed-5944d1962f5e"
OAUTH_TOKEN_URL = "https://platform.claude.com/v1/oauth/token"
OAUTH_PROFILE_URL = "https://api.anthropic.com/api/oauth/profile"
OAUTH_USAGE_URL = "https://api.anthropic.com/api/oauth/usage"
OAUTH_BETA = "oauth-2025-04-20"
USER_AGENT = "claude-swap/1.0"
EXPIRY_BUFFER_MS = 5 * 60 * 1000

# Refresh failures that stop a usage fetch without striking the slot.
_DETERMINISTIC_REFRESH_ERRORS = ("store-unmirrored", "invalid_client", "consume-busy", "stash-unreadable")
_PERMANENT_REFRESH_ERRORS = ("invalid_grant", "no_refresh_token")

_log = logging.getLogger("claude-swap")
_truststore_done = False


@dataclass(frozen=True)
class RefreshOutcome:
    credentials: str | None
    error: str | None
    token_account: dict | None = None
    consumed_fp: str | None = None  # filled by the switcher's consume gate
    stashed: bool = False


@dataclass(frozen=True)
class UsageOutcome:
    usage: dict | None
    error: str | None = None
    retry_after_s: float | None = None
    struck_fp: str | None = None


# ---------------------------------------------------------------- credential helpers

def _is_num(value) -> bool:
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def extract_oauth_data(text: str | None) -> dict | None:
    try:
        data = json.loads(text or "")
    except (TypeError, ValueError):
        return None
    oauth = data.get("claudeAiOauth") if isinstance(data, dict) else None
    return oauth if isinstance(oauth, dict) else None


def extract_access_token(text: str | None) -> str | None:
    token = (extract_oauth_data(text) or {}).get("accessToken")
    return token if isinstance(token, str) and token else None


def _sha(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


def credential_fingerprint(text: str | None) -> str | None:
    """Credential generation: refresh-token hash, else a hash of the whole text (API keys, setup tokens)."""
    if not text:
        return None
    refresh = (extract_oauth_data(text) or {}).get("refreshToken")
    if isinstance(refresh, str) and refresh:
        return "sha256:" + _sha(refresh)
    return "sha256-full:" + _sha(text)


def access_token_fingerprint(text: str | None) -> str | None:
    token = extract_access_token(text)
    return "sha256-at:" + _sha(token) if token else None


def login_expires_at_iso(text: str | None) -> str | None:
    ms = (extract_oauth_data(text) or {}).get("refreshTokenExpiresAt")
    if not _is_num(ms) or ms <= 0:
        return None
    try:
        return datetime.fromtimestamp(ms / 1000, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    except (OverflowError, OSError, ValueError):
        return None


def _now_ms() -> int:
    return int(datetime.now(timezone.utc).timestamp() * 1000)


def is_oauth_token_expired(expires_at_ms) -> bool:
    return _is_num(expires_at_ms) and _now_ms() >= expires_at_ms - EXPIRY_BUFFER_MS


def build_token_status(text: str | None) -> str | None:
    oauth = extract_oauth_data(text)
    if oauth is None:
        return None
    refresh = "yes" if oauth.get("refreshToken") else "no"
    expires = oauth.get("expiresAt")
    if not _is_num(expires):
        return f"oauth: unknown expiry, refresh token {refresh}"
    iso = datetime.fromtimestamp(expires / 1000, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    reset = format_reset(iso)
    state = "expired" if is_oauth_token_expired(expires) else "fresh"
    when = f"expires {reset[1]} in {reset[0]}" if reset else "expires unknown"
    return f"oauth: {state}, refresh token {refresh}, {when}"


# ---------------------------------------------------------------- HTTP

def _urlopen(request: urllib.request.Request, timeout: float):
    """Blocking request through the system trust store (corporate proxies, custom CAs)."""
    global _truststore_done
    if not _truststore_done:
        _truststore_done = True
        try:
            import truststore

            truststore.inject_into_ssl()
        except Exception:  # noqa: BLE001 - fall back to the bundled CAs
            pass
    return urllib.request.urlopen(request, timeout=timeout)


def _json_request(url: str, *, headers: dict, body: dict | None = None, timeout: float):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    request = urllib.request.Request(
        url, data=data, headers={"User-Agent": USER_AGENT, **headers}, method="POST" if data is not None else "GET"
    )
    with _urlopen(request, timeout) as response:
        return json.loads(response.read().decode("utf-8"))


def _clean_str(value) -> str | None:
    return value if isinstance(value, str) else None


def _identity(account, org, email_key: str) -> dict | None:
    """{"uuid", "email", "organizationUuid"} from a response's account/organization blocks, or None."""
    if not isinstance(account, dict):
        return None
    uuid = account.get("uuid")
    if not isinstance(uuid, str) or not uuid.strip():
        return None
    org_uuid = org.get("uuid") if isinstance(org, dict) else None
    return {
        "uuid": uuid.strip(),
        "email": _clean_str(account.get(email_key)),
        "organizationUuid": _clean_str(org_uuid),
    }


# ---------------------------------------------------------------- refresh

def try_refresh_oauth_credentials(credentials: str, timeout_s: float = 10.0) -> RefreshOutcome:
    """Rotate the access token with the refresh token; the error vocabulary is in the module docs of callers."""
    try:
        data = json.loads(credentials)
    except (TypeError, ValueError):
        return RefreshOutcome(None, "transient")  # a torn read is not a verdict
    if not isinstance(data, dict):
        return RefreshOutcome(None, "transient")
    oauth = data.get("claudeAiOauth")
    refresh = oauth.get("refreshToken") if isinstance(oauth, dict) else None
    if not isinstance(refresh, str) or not refresh:
        return RefreshOutcome(None, "no_refresh_token")
    body = {"grant_type": "refresh_token", "refresh_token": refresh, "client_id": OAUTH_CLIENT_ID}
    try:
        reply = _json_request(
            OAUTH_TOKEN_URL, headers={"Content-Type": "application/json"}, body=body, timeout=timeout_s
        )
    except urllib.error.HTTPError as exc:
        return RefreshOutcome(None, _refusal_kind(exc))
    except Exception as exc:  # noqa: BLE001 - network, timeout, bad body: all transient
        _log.debug("token refresh failed: %s", type(exc).__name__)
        return RefreshOutcome(None, "transient")
    try:
        token, ttl = reply["access_token"], reply["expires_in"]
        if not isinstance(token, str) or not token or not _is_num(ttl):
            raise ValueError
    except (KeyError, TypeError, ValueError):
        return RefreshOutcome(None, "transient")
    oauth["accessToken"] = token
    oauth["expiresAt"] = _now_ms() + int(ttl * 1000)
    if isinstance(reply.get("refresh_token"), str) and reply["refresh_token"]:
        oauth["refreshToken"] = reply["refresh_token"]
    if isinstance(reply.get("scope"), str):
        oauth["scopes"] = reply["scope"].split()
    try:
        identity = _identity(reply.get("account"), reply.get("organization"), "email_address")
    except Exception:  # noqa: BLE001 - identity is opportunistic
        identity = None
    return RefreshOutcome(json.dumps(data, separators=(",", ":")), None, identity)


def _refusal_kind(exc: urllib.error.HTTPError) -> str:
    """Only the top-level `error` member of a 400/401/403 JSON body gives a verdict."""
    if exc.code in (400, 401, 403):
        try:
            error = json.loads(exc.read().decode("utf-8")).get("error")
        except Exception:  # noqa: BLE001
            return "transient"
        if error in ("invalid_grant", "invalid_client"):
            return error
    return "transient"


def refresh_oauth_credentials(credentials: str) -> str | None:
    return try_refresh_oauth_credentials(credentials).credentials


# ---------------------------------------------------------------- profile

def fetch_oauth_profile(access_token: str) -> dict | None:
    """Identity behind an access token, or None on any failure (advisory: callers fail open)."""
    try:
        reply = _json_request(
            OAUTH_PROFILE_URL,
            headers={"Authorization": f"Bearer {access_token}", "Content-Type": "application/json"},
            timeout=5.0,
        )
        return _identity(reply.get("account"), reply.get("organization"), "email")
    except urllib.error.HTTPError as exc:
        if exc.code == 401:
            _log.warning("OAuth profile lookup was refused (401); proceeding without identity")
        else:
            _log.debug("OAuth profile lookup failed: http-%s", exc.code)
    except Exception as exc:  # noqa: BLE001
        _log.debug("OAuth profile lookup failed: %s", type(exc).__name__)
    return None


# ---------------------------------------------------------------- reset strings

def _parse_iso(value) -> datetime | None:
    if not isinstance(value, str):
        return None
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return None
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=timezone.utc)


def format_reset(resets_at, now: datetime | None = None) -> tuple[str, str] | None:
    """(countdown, clock) for an ISO reset time: "2d 3h" / "3h 5m" / "5m", and local "HH:MM" or "Mon D HH:MM"."""
    when = _parse_iso(resets_at)
    if when is None:
        return None
    now = now or datetime.now(timezone.utc)
    minutes = max(0, int((when - now).total_seconds())) // 60
    days, hours, mins = minutes // 1440, minutes // 60 % 24, minutes % 60
    countdown = f"{days}d {hours}h" if days else f"{hours}h {mins}m" if hours else f"{mins}m"
    local, local_now = when.astimezone(), now.astimezone()
    clock = local.strftime("%H:%M") if local.date() == local_now.date() else f"{local:%b} {local.day} {local:%H:%M}"
    return countdown, clock


def reset_clock_string(resets_at, now: datetime | None = None) -> str | None:
    formatted = format_reset(resets_at, now)
    return formatted[1] if formatted else None


def fresh_reset_strings(window: dict) -> tuple[str | None, str | None]:
    """(countdown, clock) recomputed from `resets_at` now; the stored strings when it is absent or unparseable."""
    formatted = format_reset(window.get("resets_at"))
    return formatted if formatted else (window.get("countdown"), window.get("clock"))


# ---------------------------------------------------------------- usage

def _window(raw, extra: dict | None = None) -> dict | None:
    if not isinstance(raw, dict) or not _is_num(raw.get("utilization")):
        return None
    out = {"pct": raw["utilization"], **(extra or {})}
    resets = raw.get("resets_at")
    formatted = format_reset(resets) if isinstance(resets, str) else None
    if formatted:
        out.update(resets_at=resets, countdown=formatted[0], clock=formatted[1])
    return out


def build_usage_result(data) -> dict | None:
    """Usage endpoint JSON -> {five_hour, seven_day, spend, scoped} (only the parts present), or None."""
    if not isinstance(data, dict):
        return None
    result: dict = {}
    for key in ("five_hour", "seven_day"):
        window = _window(data.get(key))
        if window:
            result[key] = window
    extra = data.get("extra_usage")
    if isinstance(extra, dict) and extra.get("is_enabled"):
        try:
            used, limit = extra["used_credits"], extra["monthly_limit"]
            if used is not None and limit is not None and extra.get("utilization") is not None:
                spend = _window(extra, {"used": used / 100, "limit": limit / 100,
                                        "currency": extra.get("currency") or "USD"})
                if spend:
                    result["spend"] = spend
        except (KeyError, TypeError, ValueError):
            pass
    scoped = []
    for limit in data.get("limits") or []:
        try:
            name = limit["scope"]["model"]["display_name"]
            if isinstance(name, str) and _is_num(limit.get("percent")):
                window = _window({"utilization": limit["percent"], "resets_at": limit.get("resets_at")}, {"name": name})
                scoped.append(window)
        except (KeyError, TypeError):
            continue
    if scoped:
        result["scoped"] = scoped
    return result or None


def relevant_windows(usage: dict, models=()) -> list[tuple[str, float, str | None]]:
    """(label, pct, resets_at) for 5h, 7d and the scoped windows named in `models` ("all" = every one)."""
    out = []
    for label, key in (("5h", "five_hour"), ("7d", "seven_day")):
        window = usage.get(key)
        if isinstance(window, dict) and _is_num(window.get("pct")):
            out.append((label, window["pct"], window.get("resets_at")))
    wanted = {m.casefold() for m in models}
    for item in usage.get("scoped") or []:
        name = item.get("name")
        if _is_num(item.get("pct")) and isinstance(name, str) and ("all" in wanted or name.casefold() in wanted):
            out.append((name, item["pct"], item.get("resets_at")))
    return out


def account_headroom(usage: dict, models=()) -> float | None:
    windows = relevant_windows(usage, models)
    return 100 - max(w[1] for w in windows) if windows else None


def request_usage_data(access_token: str) -> dict:
    """Raw usage JSON; raises on any failure."""
    return _json_request(
        OAUTH_USAGE_URL,
        headers={"Authorization": f"Bearer {access_token}", "anthropic-beta": OAUTH_BETA},
        timeout=5.0,
    )


def _classify_usage_error(exc: BaseException) -> str:
    if isinstance(exc, urllib.error.HTTPError):
        return f"http-{exc.code}"
    if isinstance(exc, TimeoutError) or (isinstance(exc, urllib.error.URLError) and isinstance(exc.reason, TimeoutError)):
        return "timeout"
    if isinstance(exc, urllib.error.URLError):
        return "network"
    if isinstance(exc, ValueError):  # JSON decode and friends
        return "bad-response"
    return type(exc).__name__


def _retry_after(exc: BaseException) -> float | None:
    if not isinstance(exc, urllib.error.HTTPError):
        return None
    try:
        return max(0.0, float(exc.headers.get("Retry-After")))
    except (AttributeError, TypeError, ValueError):
        return None


def _refresh_stop(outcome: RefreshOutcome, credentials: str) -> UsageOutcome | None:
    """The usage outcome a failed refresh ends in, or None when it was only transient."""
    if outcome.error in _PERMANENT_REFRESH_ERRORS:
        return UsageOutcome(None, error=outcome.error, struck_fp=outcome.consumed_fp or credential_fingerprint(credentials))
    if outcome.error in _DETERMINISTIC_REFRESH_ERRORS:
        return UsageOutcome(None, error=outcome.error)
    return None


def try_fetch_usage_for_account(num, email, credentials, is_active, persist_credentials=None, refresh_via=None) -> UsageOutcome:
    """Usage for one account. Only inactive accounts are refreshed (claude owns the active credential)."""
    oauth = extract_oauth_data(credentials) or {}
    token = oauth.get("accessToken")
    if not token:
        return UsageOutcome(None, error="no-access-token")
    refreshable = not is_active and bool(oauth.get("refreshToken"))

    def refresh() -> tuple[str | None, UsageOutcome | None]:
        if refresh_via is not None:
            outcome = refresh_via(num, email, credentials)
        else:
            outcome = try_refresh_oauth_credentials(credentials)
            if outcome.credentials and persist_credentials is not None:
                try:
                    persist_credentials(num, email, outcome.credentials)
                except Exception as exc:  # noqa: BLE001
                    _log.warning("could not store the refreshed token for Account-%s: %s", num, type(exc).__name__)
                    print(f"Warning: could not store the refreshed token for Account-{num}; if the next refresh "
                          "fails, re-add the account.", file=sys.stderr)
        new_token = extract_access_token(outcome.credentials) if outcome.credentials else None
        if new_token:
            return new_token, None
        return None, _refresh_stop(outcome, credentials)

    if refreshable and is_oauth_token_expired(oauth.get("expiresAt")):
        new_token, stop = refresh()
        if stop:
            return stop
        token = new_token or token  # transient: try the token we have
    try:
        return UsageOutcome(build_usage_result(request_usage_data(token)))
    except Exception as exc:  # noqa: BLE001
        error, retry = _classify_usage_error(exc), _retry_after(exc)
        if error == "http-429":
            _log.warning("usage endpoint budget reached for Account-%s; backing off%s", num,
                         f" (retry-after {retry:g}s)" if retry is not None else "")
        if not (error == "http-401" and refreshable):
            return UsageOutcome(None, error=error, retry_after_s=retry)
    new_token, stop = refresh()  # 401 on an inactive account: one refresh, one retry
    if stop:
        return stop
    if not new_token:
        return UsageOutcome(None, error="refresh-failed")
    try:
        return UsageOutcome(build_usage_result(request_usage_data(new_token)))
    except Exception as exc:  # noqa: BLE001
        return UsageOutcome(None, error=_classify_usage_error(exc), retry_after_s=_retry_after(exc))


def fetch_usage(access_token: str) -> dict | None:
    try:
        return build_usage_result(request_usage_data(access_token))
    except Exception as exc:  # noqa: BLE001
        _log.debug("usage fetch failed: %s", _classify_usage_error(exc))
        return None


def fetch_usage_for_account(num, email, credentials, is_active, **kwargs) -> dict | None:
    return try_fetch_usage_for_account(num, email, credentials, is_active, **kwargs).usage
