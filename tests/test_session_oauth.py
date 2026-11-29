"""oauth.py: credential helpers, refresh classification, usage parsing and fetch orchestration (no network)."""

from __future__ import annotations

import io
import json
import urllib.error
from unittest.mock import patch

import pytest

from claude_swap import oauth

from ._session_rig import creds


class Reply:
    def __init__(self, body):
        self.body = body

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False

    def read(self):
        return json.dumps(self.body).encode()


def http_error(code, body, headers=None):
    raw = body if isinstance(body, bytes) else json.dumps(body).encode()
    return urllib.error.HTTPError("https://x", code, "err", headers or {}, io.BytesIO(raw))


def urlopen_returning(*results):
    """urlopen stand-in: each call yields the next result (an exception is raised)."""
    calls, queue = [], list(results)

    def fake(request, timeout=None):
        calls.append((request, timeout))
        result = queue.pop(0)
        if isinstance(result, BaseException):
            raise result
        return Reply(result)

    fake.calls = calls
    return fake


def test_fingerprint_survives_access_rotation_and_never_collides():
    a = creds("x")
    rotated = json.loads(a)
    rotated["claudeAiOauth"]["accessToken"] = "other"
    assert oauth.credential_fingerprint(a) == oauth.credential_fingerprint(json.dumps(rotated))
    assert oauth.credential_fingerprint(a).startswith("sha256:")
    assert oauth.credential_fingerprint("sk-ant-api03-key").startswith("sha256-full:")
    assert oauth.credential_fingerprint("") is None
    assert oauth.access_token_fingerprint(a) != oauth.access_token_fingerprint(json.dumps(rotated))


def test_login_expiry_is_iso_or_unknown():
    text = json.dumps({"claudeAiOauth": {"refreshTokenExpiresAt": 1893456000000}})
    assert oauth.login_expires_at_iso(text) == "2030-01-01T00:00:00Z"
    for bad in (0, -5, True, "soon", None):
        assert oauth.login_expires_at_iso(json.dumps({"claudeAiOauth": {"refreshTokenExpiresAt": bad}})) is None


def test_refresh_sends_the_exact_body_and_keeps_siblings():
    original = creds("1", mcpOAuth={"srv": {"token": "keep"}})
    reply = {"access_token": "new-at", "expires_in": 3600, "refresh_token": "new-rt", "scope": "a b",
             "account": {"uuid": " u1 ", "email_address": "a@example.com"}, "organization": {"uuid": "o1"}}
    fake = urlopen_returning(reply)
    with patch("claude_swap.oauth.urllib.request.urlopen", fake):
        outcome = oauth.try_refresh_oauth_credentials(original, timeout_s=3)
    request, timeout = fake.calls[0]
    assert json.loads(request.data) == {"grant_type": "refresh_token", "refresh_token": "rt-1", "client_id": oauth.OAUTH_CLIENT_ID}
    assert request.full_url == oauth.OAUTH_TOKEN_URL and timeout == 3
    data = json.loads(outcome.credentials)
    assert data["claudeAiOauth"]["accessToken"] == "new-at" and data["claudeAiOauth"]["refreshToken"] == "new-rt"
    assert data["claudeAiOauth"]["scopes"] == ["a", "b"] and data["mcpOAuth"] == {"srv": {"token": "keep"}}
    assert outcome.error is None
    assert outcome.token_account == {"uuid": "u1", "email": "a@example.com", "organizationUuid": "o1"}


@pytest.mark.parametrize("failure, kind", [
    (http_error(400, {"error": "invalid_grant"}), "invalid_grant"),
    (http_error(401, {"error": "invalid_grant"}), "invalid_grant"),
    (http_error(403, {"error": "invalid_client"}), "invalid_client"),
    (http_error(400, {"error": {"type": "bad"}}), "transient"),
    (http_error(500, {"error": "invalid_grant"}), "transient"),
    (http_error(400, {"detail": "no invalid_grant at top level", "error_description": "invalid_grant"}), "transient"),
    (http_error(400, b"<html>invalid_grant</html>"), "transient"),
    (urllib.error.URLError("down"), "transient"),
    (TimeoutError(), "transient"),
])
def test_refresh_failure_classification(failure, kind):
    with patch("claude_swap.oauth.urllib.request.urlopen", urlopen_returning(failure)):
        outcome = oauth.try_refresh_oauth_credentials(creds("1"))
    assert (outcome.credentials, outcome.error) == (None, kind)


def test_refresh_needs_a_whole_credential_and_a_refresh_token():
    with patch("claude_swap.oauth.urllib.request.urlopen", side_effect=AssertionError("no network")):
        assert oauth.try_refresh_oauth_credentials('{"claudeAiOau').error == "transient"
        assert oauth.try_refresh_oauth_credentials("[1]").error == "transient"
        assert oauth.try_refresh_oauth_credentials('{"claudeAiOauth": {"accessToken": "a"}}').error == "no_refresh_token"
        assert oauth.try_refresh_oauth_credentials('{"other": 1}').error == "no_refresh_token"


@pytest.mark.no_oauth_profile_fake
def test_profile_lookup_normalizes_and_fails_open(caplog):
    good = {"account": {"uuid": " u ", "email": "a@example.com"}, "organization": {"uuid": 5}}
    fake = urlopen_returning(good)
    with patch("claude_swap.oauth.urllib.request.urlopen", fake):
        assert oauth.fetch_oauth_profile("tok") == {"uuid": "u", "email": "a@example.com", "organizationUuid": None}
    request, timeout = fake.calls[0]
    assert request.get_header("Authorization") == "Bearer tok" and timeout == 5.0
    for bad in ({}, {"account": "x"}, {"account": {"uuid": ""}}, {"account": {"uuid": 3}}):
        with patch("claude_swap.oauth.urllib.request.urlopen", urlopen_returning(bad)):
            assert oauth.fetch_oauth_profile("tok") is None
    with patch("claude_swap.oauth.urllib.request.urlopen", urlopen_returning(http_error(401, {}))):
        assert oauth.fetch_oauth_profile("tok") is None
    assert any("401" in r.message for r in caplog.records if r.levelname == "WARNING")


def test_usage_result_shapes():
    data = {
        "five_hour": {"utilization": 12.5, "resets_at": "2999-01-01T00:00:00Z"},
        "seven_day": {"utilization": 3, "resets_at": None},
        "extra_usage": {"is_enabled": True, "used_credits": 250, "monthly_limit": 1000, "utilization": 25.0},
        "limits": [{"scope": {"model": {"display_name": "Opus"}}, "percent": 40, "resets_at": None},
                   {"scope": {}, "percent": 5}, {"scope": {"model": {"display_name": "X"}}, "percent": "n"}],
    }
    result = oauth.build_usage_result(data)
    assert result["five_hour"]["pct"] == 12.5 and {"countdown", "clock", "resets_at"} <= set(result["five_hour"])
    assert result["seven_day"] == {"pct": 3}
    assert result["spend"]["used"] == 2.5 and result["spend"]["limit"] == 10.0 and result["spend"]["currency"] == "USD"
    assert [s["name"] for s in result["scoped"]] == ["Opus"]
    assert oauth.build_usage_result({}) is None
    unlimited = {"five_hour": {"utilization": 1}, "extra_usage": {"is_enabled": True, "used_credits": 5,
                                                                    "monthly_limit": None, "utilization": None}}
    assert "spend" not in oauth.build_usage_result(unlimited)
    assert "spend" not in oauth.build_usage_result({"five_hour": {"utilization": 1}, "extra_usage": {"is_enabled": False}})


def test_windows_and_headroom():
    usage = {"five_hour": {"pct": 40}, "seven_day": {"pct": 70}, "scoped": [{"name": "Opus", "pct": 95}]}
    assert [w[0] for w in oauth.relevant_windows(usage)] == ["5h", "7d"]
    assert oauth.account_headroom(usage) == 30
    assert oauth.account_headroom(usage, ["opus"]) == 5
    assert oauth.account_headroom(usage, ["all"]) == 5
    assert oauth.account_headroom({}) is None


def test_reset_formatting_is_floored_and_never_negative():
    from datetime import datetime, timezone

    now = datetime(2026, 1, 1, 12, 0, tzinfo=timezone.utc)
    assert oauth.format_reset("2026-01-03T15:30:00Z", now)[0] == "2d 3h"
    assert oauth.format_reset("2026-01-01T15:30:59Z", now)[0] == "3h 30m"
    assert oauth.format_reset("2026-01-01T12:09:59Z", now)[0] == "9m"
    assert oauth.format_reset("2025-01-01T00:00:00Z", now)[0] == "0m"
    assert oauth.format_reset("garbage", now) is None
    assert oauth.fresh_reset_strings({"resets_at": "nope", "countdown": "1h 0m", "clock": "10:00"}) == ("1h 0m", "10:00")


def test_usage_error_classification_and_retry_after():
    assert oauth._classify_usage_error(http_error(429, {})) == "http-429"
    assert oauth._classify_usage_error(TimeoutError()) == "timeout"
    assert oauth._classify_usage_error(urllib.error.URLError(TimeoutError())) == "timeout"
    assert oauth._classify_usage_error(urllib.error.URLError("x")) == "network"
    assert oauth._classify_usage_error(json.JSONDecodeError("m", "d", 0)) == "bad-response"
    assert oauth._retry_after(http_error(429, {}, {"Retry-After": "30"})) == 30.0
    assert oauth._retry_after(http_error(429, {}, {"Retry-After": "-5"})) == 0.0
    assert oauth._retry_after(http_error(429, {}, {"Retry-After": "Wed, 21 Oct 2026 07:28:00 GMT"})) is None


def expired(tag="1"):
    data = json.loads(creds(tag))
    data["claudeAiOauth"]["expiresAt"] = 1000
    return json.dumps(data)


def test_inactive_expired_token_is_refreshed_and_persisted_once():
    persisted = []
    fresh = creds("2")
    with patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=oauth.RefreshOutcome(fresh, None)) as refresh, \
         patch("claude_swap.oauth.urllib.request.urlopen", urlopen_returning({"five_hour": {"utilization": 9}})) as _:
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", expired(), False,
                                                    persist_credentials=lambda *a: persisted.append(a))
    assert refresh.call_count == 1 and persisted == [("1", "a@example.com", fresh)]
    assert outcome.usage["five_hour"]["pct"] == 9 and outcome.error is None


def test_active_account_is_never_refreshed():
    with patch("claude_swap.oauth.try_refresh_oauth_credentials", side_effect=AssertionError("claude owns it")), \
         patch("claude_swap.oauth.urllib.request.urlopen", urlopen_returning(http_error(401, {}))):
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", expired(), True)
    assert (outcome.usage, outcome.error) == (None, "http-401")


def test_permanent_refresh_failure_skips_the_usage_call_and_carries_the_strike():
    dead = oauth.RefreshOutcome(None, "invalid_grant", consumed_fp="sha256:posted")
    with patch("claude_swap.oauth.urllib.request.urlopen", side_effect=AssertionError("must not call")):
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", expired(), False, refresh_via=lambda *a: dead)
    assert (outcome.error, outcome.struck_fp) == ("invalid_grant", "sha256:posted")
    with patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=oauth.RefreshOutcome(None, "no_refresh_token")):
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", expired(), False)
    assert outcome.struck_fp == oauth.credential_fingerprint(expired())


@pytest.mark.parametrize("kind", ["store-unmirrored", "invalid_client", "consume-busy", "stash-unreadable"])
def test_deterministic_refusals_keep_their_identity_without_a_strike(kind):
    with patch("claude_swap.oauth.urllib.request.urlopen", side_effect=AssertionError("must not call")):
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", expired(), False,
                                                    refresh_via=lambda *a: oauth.RefreshOutcome(None, kind))
    assert (outcome.error, outcome.struck_fp) == (kind, None)


def test_a_401_on_an_inactive_account_refreshes_and_retries_once():
    valid = creds("1")
    fresh = oauth.RefreshOutcome(creds("2"), None)
    fake = urlopen_returning(http_error(401, {}), {"seven_day": {"utilization": 5}})
    with patch("claude_swap.oauth.urllib.request.urlopen", fake):
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", valid, False, refresh_via=lambda *a: fresh)
    assert outcome.usage["seven_day"]["pct"] == 5 and len(fake.calls) == 2
    assert fake.calls[1][0].get_header("Authorization") == "Bearer at-2"
    fake = urlopen_returning(http_error(401, {}))
    with patch("claude_swap.oauth.urllib.request.urlopen", fake):
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", valid, False,
                                                    refresh_via=lambda *a: oauth.RefreshOutcome(None, "transient"))
    assert outcome.error == "refresh-failed"


def test_persist_failure_warns_on_stderr_only(capsys):
    def boom(*args):
        raise OSError("disk")

    with patch("claude_swap.oauth.try_refresh_oauth_credentials", return_value=oauth.RefreshOutcome(creds("2"), None)), \
         patch("claude_swap.oauth.urllib.request.urlopen", urlopen_returning({"five_hour": {"utilization": 1}})):
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", expired(), False, persist_credentials=boom)
    captured = capsys.readouterr()
    assert outcome.usage and captured.out == "" and "re-add" in captured.err


def test_missing_access_token_and_retry_after_on_429():
    assert oauth.try_fetch_usage_for_account("1", "a@example.com", '{"claudeAiOauth": {}}', True).error == "no-access-token"
    with patch("claude_swap.oauth.urllib.request.urlopen", urlopen_returning(http_error(429, {}, {"Retry-After": "12"}))):
        outcome = oauth.try_fetch_usage_for_account("1", "a@example.com", creds("1"), True)
    assert (outcome.error, outcome.retry_after_s) == ("http-429", 12.0)
