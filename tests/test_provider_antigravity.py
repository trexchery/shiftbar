"""agy (Antigravity CLI) provider: synthetic credentials only; the live
credential store, HTTP and subprocess are patched (the real Credential
Manager / Keychain entry is never touched)."""

from __future__ import annotations

import json
import sys

import pytest

from claude_swap import dpapi, poll_policy
from claude_swap.providers import antigravity as agy

SECRET = "SYNTHETIC-SECRET"


def make_blob(email: str | None, tag: str = "a", expiry: str = "2099-01-01T00:00:00.1234567-06:00") -> dict:
    blob = {
        "token": {
            "access_token": f"{SECRET}-access-{tag}",
            "token_type": "Bearer",
            "refresh_token": f"{SECRET}-refresh-{tag}",
            "expiry": expiry,
            "expires_in": 3599,
        },
        "auth_method": "consumer",
    }
    if email:
        blob["id_token_email"] = email
    return blob


QUOTA_FIXTURE = {
    "groups": [
        {
            "displayName": "Claude and GPT models",
            "buckets": [
                {"bucketId": "3p-weekly", "window": "weekly", "remainingFraction": 0.75,
                 "resetTime": "2026-12-01T00:00:00Z"},
                {"bucketId": "3p-5h", "window": "5h", "remainingFraction": 1},
            ],
        },
        {
            "displayName": "Gemini models",
            "buckets": [{"bucketId": "g-weekly", "window": "weekly", "remainingFraction": 0}],
        },
    ],
    "description": "synthetic",
}


REAL_READ_LIVE, REAL_WRITE_LIVE = agy.read_live_blob, agy.write_live_blob


@pytest.fixture
def env(tmp_path, monkeypatch):
    live = {"text": None}
    monkeypatch.setattr(agy, "store_dir", lambda: tmp_path / "store")
    monkeypatch.setattr(agy, "read_live_blob", lambda: live["text"])
    monkeypatch.setattr(agy, "write_live_blob", lambda text: live.__setitem__("text", text))

    def forbidden(*a, **k):
        raise AssertionError("tests must never touch the real credential store")

    monkeypatch.setattr(agy, "_wincred_read", forbidden)
    monkeypatch.setattr(agy, "_wincred_write", forbidden)
    monkeypatch.setattr(agy, "agy_log_dir", lambda home=None: tmp_path / "nologs")
    # Never the real agy binary (it carries the OAuth client) nor Google's token endpoint.
    monkeypatch.setattr(agy, "_client_candidates", lambda: [])
    monkeypatch.setattr(agy, "_post_form", forbidden)
    calls = []

    def fake_post(url, body, headers):
        calls.append(headers)
        return 200, QUOTA_FIXTURE

    monkeypatch.setattr(agy, "_http_post", fake_post)
    monkeypatch.setattr(agy, "_http_get", lambda url, headers: (500, None))
    return live, calls


def set_live(live, blob):
    live["text"] = None if blob is None else json.dumps(blob)


def run(capsys, *argv):
    code = agy.main([*argv, "--json"])
    out = capsys.readouterr().out
    assert SECRET not in out
    return code, json.loads(out)


def test_seal_store_roundtrip(env):
    blob = make_blob("a@example.com")
    agy._seal(7, blob)
    raw = agy._cred_path(7).read_text(encoding="utf-8")
    assert SECRET not in raw
    if sys.platform != "darwin":
        assert json.loads(dpapi.unseal(raw)) == {"blob": blob}
    assert agy._unseal(7) == blob


def test_add_current_dedupes_by_email(env, capsys):
    live, _ = env
    set_live(live, make_blob("A@example.com"))
    code, out = run(capsys, "add-current")
    assert code == 0 and out["added"] == {"number": 1, "email": "A@example.com", "created": True}
    set_live(live, make_blob("a@example.com", tag="refreshed"))
    code, out = run(capsys, "add-current")
    assert out["added"]["created"] is False and len(agy._roster()) == 1
    assert agy._unseal(1)["token"]["access_token"].endswith("refreshed")


def test_add_current_signed_out(env, capsys):
    code, out = run(capsys, "add-current")
    assert code == 1 and "error" in out


def test_email_fallbacks(env, tmp_path, monkeypatch):
    blob = make_blob(None)
    monkeypatch.setattr(agy, "_http_get", lambda url, headers: (200, {"email": "u@example.com"}))
    assert agy.email_of(blob) == "u@example.com"
    monkeypatch.setattr(agy, "_http_get", lambda url, headers: (401, None))
    logs = tmp_path / "logs"
    logs.mkdir()
    (logs / "cli-20261128_000000.log").write_text(
        "I1128 server_oauth.go:226] OAuth: authenticated successfully as l@example.com\n", encoding="utf-8")
    assert agy.email_of(blob, logs) == "l@example.com"
    with pytest.raises(agy.AgyError):
        agy.email_of(blob, tmp_path / "missing")


def test_expiry_parses_go_nanoseconds():
    assert agy._expired(make_blob("a@x", expiry="2000-01-01T00:00:00.123456789Z"), 1e9)
    assert not agy._expired(make_blob("a@x"), 1e9)


def test_switch_writes_target_and_preserves_live(env, capsys):
    live, _ = env
    set_live(live, make_blob("b@example.com", tag="b"))
    run(capsys, "add-current")
    set_live(live, make_blob("a@example.com", tag="a"))
    run(capsys, "add-current")
    set_live(live, make_blob("a@example.com", tag="a2"))  # agy refreshed it since
    code, out = run(capsys, "switch", "1")
    assert code == 0 and out["switched"] is True
    assert out["from"] == {"number": 2, "email": "a@example.com"}
    assert "restarted" in out["note"]
    written = json.loads(live["text"])
    assert written["id_token_email"] == "b@example.com"
    assert written["token"]["access_token"].endswith("-b")
    assert agy._unseal(2)["token"]["access_token"].endswith("a2")  # refreshed live login kept
    assert json.loads(agy._credentials.read(agy._cred_path("live-backup"), agy._atomic_write))["blob"]["raw"]
    code, out = run(capsys, "switch", "1")
    assert out["switched"] is False and out["reason"] == "already active"


def test_switch_and_list_follow_the_unified_entry_agy_reads_first(env, capsys, monkeypatch):
    ring: dict = {}
    monkeypatch.setattr(agy, "read_live_blob", REAL_READ_LIVE)
    monkeypatch.setattr(agy, "write_live_blob", REAL_WRITE_LIVE)
    monkeypatch.setattr(agy, "_keyring_read", ring.get)
    monkeypatch.setattr(agy, "_keyring_write", ring.__setitem__)
    old, new = agy.KEYRING_USER, agy.UNIFIED_USER
    ring[old] = json.dumps(make_blob("a@example.com", tag="a"))
    run(capsys, "add-current")
    unified = dict(make_blob("b@example.com", tag="b"), unified=True, writer_id="w")
    ring[new] = json.dumps(unified)
    run(capsys, "add-current")
    # Both entries exist: agy signs in as b, so b is the active one.
    assert run(capsys, "list")[1]["activeAccountNumber"] == 2
    code, out = run(capsys, "switch", "1")
    assert code == 0 and out["switched"] is True and out["from"]["number"] == 2
    # Both entries follow: without a unified one agy 1.6.4 is signed out.
    for entry in (old, new):
        assert json.loads(ring[entry])["token"]["access_token"].endswith("-a")
    assert json.loads(ring[new])["unified"] is True
    assert run(capsys, "list")[1]["activeAccountNumber"] == 1
    assert run(capsys, "switch", "2")[1]["switched"] is True
    assert json.loads(ring[new])["writer_id"] == "w"
    assert json.loads(ring[new])["token"]["refresh_token"] == unified["token"]["refresh_token"]
    assert run(capsys, "list")[1]["activeAccountNumber"] == 2


def test_switch_enrolls_unknown_live_login(env, capsys):
    live, _ = env
    set_live(live, make_blob("b@example.com", tag="b"))
    run(capsys, "add-current")
    set_live(live, make_blob("new@example.com", tag="n"))  # never enrolled
    code, out = run(capsys, "switch", "1")
    assert code == 0 and out["from"] == {"number": 2, "email": "new@example.com"}
    assert agy._unseal(2)["token"]["access_token"].endswith("-n")  # not lost


def test_list_envelope_and_usage(env, capsys):
    live, calls = env
    set_live(live, make_blob("b@example.com", tag="b"))
    run(capsys, "add-current")
    set_live(live, make_blob("a@example.com"))
    run(capsys, "add-current")
    code, out = run(capsys, "list")
    assert code == 0 and out["schemaVersion"] == 1 and out["activeAccountNumber"] == 2
    a1, a2 = out["accounts"]
    assert a2["active"] is True and a1["active"] is False
    assert a1["usageStatus"] == "ok"
    # every limit is named by its model group: there is no unlabelled headline pair that could belong to either
    assert "fiveHour" not in a1["usage"] and "sevenDay" not in a1["usage"]
    windows = {w["name"]: w for w in a1["usage"]["scoped"]}
    assert windows["Claude and GPT models · weekly"]["pct"] == 25.0
    assert windows["Claude and GPT models · weekly"]["resetsAt"] == "2026-12-01T00:00:00Z"
    assert windows["Claude and GPT models · 5-hour"]["pct"] == 0.0
    assert windows["Gemini models · weekly"]["pct"] == 100.0
    assert len(calls) == 2
    assert all("antigravity/" in h["User-Agent"] for h in calls)


def test_the_quota_request_says_it_is_the_cli_and_asks_the_daily_host_first(env, capsys, monkeypatch):
    live, _ = env
    calls = []
    monkeypatch.setattr(agy, "_http_post", lambda url, body, headers: (calls.append((url, headers)), (200, QUOTA_FIXTURE))[1])
    set_live(live, make_blob("x@example.com"))
    run(capsys, "add-current")
    run(capsys, "list")
    url, headers = calls[0]
    assert url == agy.QUOTA_URLS[0] and "daily-cloudcode-pa" in url
    ua = headers["User-Agent"]
    # The server lists the Gemini Models group (and counts its use) only for a client that identifies as the CLI.
    assert ua.startswith(f"antigravity/cli/{agy.CLIENT_VERSION} (aidev_client; os_type=") and "auth_method=consumer)" in ua
    assert len(calls) == 1  # one request is enough when the daily host answers


def test_the_production_host_is_asked_when_the_daily_one_fails(env, capsys, monkeypatch):
    live, calls = env
    seen = []

    def post(url, body, headers):
        seen.append(url)
        return (503, None) if url == agy.QUOTA_URLS[0] else (200, QUOTA_FIXTURE)

    monkeypatch.setattr(agy, "_http_post", post)
    set_live(live, make_blob("x@example.com"))
    run(capsys, "add-current")
    _, out = run(capsys, "list")
    assert seen == list(agy.QUOTA_URLS) and out["accounts"][0]["usageStatus"] == "ok"


def test_both_hosts_failing_is_unavailable_not_a_crash(env, capsys, monkeypatch):
    live, _ = env
    monkeypatch.setattr(agy, "_http_post", lambda u, b, h: (500, None))
    set_live(live, make_blob("x@example.com"))
    run(capsys, "add-current")
    _, out = run(capsys, "list")
    assert out["accounts"][0]["usageStatus"] == "unavailable" and out["accounts"][0]["usageError"] == "http-500"


def test_the_gemini_group_reads_as_its_own_named_windows():
    usage = agy.parse_usage({"groups": [
        {"displayName": "Gemini Models", "buckets": [
            {"window": "weekly", "remainingFraction": 0.53638875, "resetTime": "2026-12-05T18:37:27Z"},
            {"window": "5h", "remainingFraction": 0.16468734, "resetTime": "2026-11-29T04:37:27Z"}]},
        {"displayName": "Claude and GPT models", "buckets": [{"window": "5h", "remainingFraction": 1}]}]})
    windows = {w["name"]: w["pct"] for w in usage["scoped"]}
    assert windows == {"Gemini Models · weekly": 46.4, "Gemini Models · 5-hour": 83.5, "Claude and GPT models · 5-hour": 0.0}


def test_parse_usage_skips_unknown_and_disabled():
    assert agy.parse_usage({}) == {}
    assert agy.parse_usage({"groups": [{"buckets": [
        {"window": "5h"}, {"window": "weekly", "remainingFraction": 0.5, "disabled": True}]}]}) == {}


def test_expired_token_never_hits_network(env, capsys):
    live, calls = env
    set_live(live, make_blob("x@example.com", expiry="2000-01-01T00:00:00Z"))
    run(capsys, "add-current")
    set_live(live, None)
    _, out = run(capsys, "list")
    row = out["accounts"][0]
    assert row["usageStatus"] == "token_expired" and "sign in again" in row["usageNote"]
    assert out["activeAccountNumber"] is None
    assert calls == []


def test_401_marks_login_expired(env, capsys, monkeypatch):
    live, _ = env
    set_live(live, make_blob("a@example.com"))
    run(capsys, "add-current")
    monkeypatch.setattr(agy, "_http_post", lambda u, b, h: (401, None))
    _, out = run(capsys, "list")
    assert out["accounts"][0]["usageStatus"] == "token_expired"


def test_cache_ttl_and_network_failure(env, capsys, monkeypatch):
    live, calls = env
    set_live(live, make_blob("a@example.com"))
    run(capsys, "add-current")
    now = [1_000_000.0]
    monkeypatch.setattr(agy.time, "time", lambda: now[0])
    run(capsys, "list")
    now[0] += 30
    run(capsys, "list", "--refresh")
    assert len(calls) == 1  # forced refresh still floored at 60 s
    now[0] += 100
    run(capsys, "list")
    assert len(calls) == 1  # 130 s < 180 s TTL
    run(capsys, "list", "--refresh")
    assert len(calls) == 2

    def boom(url, body, headers):
        raise OSError("timed out")

    monkeypatch.setattr(agy, "_http_post", boom)
    now[0] += 200
    code, out = run(capsys, "list")
    row = out["accounts"][0]
    assert code == 0 and row["usageStatus"] == "unavailable" and row["usageError"] == "timeout"
    assert {w["name"]: w["pct"] for w in row["lastGoodUsage"]["scoped"]}["Claude and GPT models · weekly"] == 25.0 and row["lastGoodAgeSeconds"] == 200


def test_login_env_redirects_profile(env, capsys, tmp_path):
    code, out = run(capsys, "login-env", str(tmp_path / "iso"))
    assert code == 0
    assert out["env"]["USERPROFILE"] == str(tmp_path / "iso")
    assert out["env"][agy.FORCE_FILE_ENV] == "1"


def test_enroll_remove_and_run(env, capsys, tmp_path, monkeypatch):
    iso = tmp_path / "iso"
    token_dir = iso / ".gemini" / "antigravity-cli"
    token_dir.mkdir(parents=True)
    (token_dir / "settings.json").write_text(json.dumps({"model": "x"}), encoding="utf-8")
    (token_dir / "tokens.json").write_text(json.dumps(make_blob("c@example.com", tag="c")), encoding="utf-8")
    code, out = run(capsys, "enroll", str(iso))
    assert code == 0 and out["added"]["email"] == "c@example.com"
    assert agy._layout() == {"relpath": ".gemini/antigravity-cli/tokens.json", "shape": "stored"}

    seen = {}

    def fake_call(cmd, env):
        home = env["USERPROFILE"]
        seen["home"] = home
        seen["force"] = env.get(agy.FORCE_FILE_ENV)
        p = agy.Path(home) / ".gemini" / "antigravity-cli" / "tokens.json"
        seen["had_token"] = p.is_file()
        p.write_text(json.dumps(make_blob("c@example.com", tag="c2")), encoding="utf-8")
        return 0

    monkeypatch.setattr(agy, "_agy_exe", lambda: "agy")
    monkeypatch.setattr(agy.subprocess, "call", fake_call)
    code, out = run(capsys, "run", "1")
    assert code == 0 and seen["had_token"] and seen["force"] == "1"
    assert agy.Path(seen["home"]).is_relative_to(tmp_path / "store")
    assert not (agy.Path(seen["home"]) / ".gemini" / "antigravity-cli" / "tokens.json").exists()
    assert agy._unseal(1)["token"]["access_token"].endswith("c2")

    code, out = run(capsys, "remove", "1")
    assert code == 0 and agy._roster() == [] and not agy._cred_path(1).exists()


def test_enroll_bare_oauth2_file_and_missing(env, capsys, tmp_path):
    iso = tmp_path / "iso"
    iso.mkdir()
    code, out = run(capsys, "enroll", str(iso))
    assert code == 1 and "add-current" in out["error"]["message"]
    bare = make_blob(None, tag="d")["token"]
    (iso / "tok").write_text(json.dumps(bare), encoding="utf-8")
    code, out = run(capsys, "enroll", str(iso))
    assert code == 1  # no email anywhere (userinfo fails, no logs)
    logs = iso / ".gemini" / "antigravity-cli" / "log"
    logs.mkdir(parents=True)
    (logs / "cli-1.log").write_text("OAuth: authenticated successfully as d@example.com\n", encoding="utf-8")
    agy_log_dir = agy.agy_log_dir
    try:
        agy.agy_log_dir = lambda home=None: (home or tmp_path) / ".gemini" / "antigravity-cli" / "log"
        code, out = run(capsys, "enroll", str(iso))
    finally:
        agy.agy_log_dir = agy_log_dir
    assert code == 0 and out["added"]["email"] == "d@example.com"
    assert agy._layout()["shape"] == "oauth2"


def test_run_requires_layout_and_refuses_live(env, capsys):
    live, _ = env
    set_live(live, make_blob("a@example.com"))
    run(capsys, "add-current")
    code, out = run(capsys, "run", "1")
    assert code == 1 and "live login" in out["error"]["message"]
    set_live(live, None)
    code, out = run(capsys, "run", "1")
    assert code == 1 and "enroll" in out["error"]["message"]


def test_list_sweeps_orphaned_run_home(env, capsys):
    agy._import(make_blob("b@example.com", tag="b"), "b@example.com")
    agy._atomic_write(agy.store_dir() / "layout.json", json.dumps({"relpath": "t/tok.json", "shape": "stored"}))
    home = agy.store_dir() / "homes" / "1"
    (home / "t").mkdir(parents=True)
    (home / "t" / "tok.json").write_text(json.dumps(make_blob("b@example.com", tag="b2")), encoding="utf-8")
    run(capsys, "list")
    assert not (home / "t" / "tok.json").exists()
    assert agy._unseal(1)["token"]["access_token"].endswith("-b2")


def test_run_signs_in_every_agy_release_whatever_file_name_enroll_learned(env, capsys, monkeypatch):
    """agy 1.6.4 reads antigravity-oauth-token; the layout learned from an older one says -unified."""
    current, older = agy.TOKEN_FILES
    agy._import(make_blob("b@example.com", tag="b"), "b@example.com")
    agy._atomic_write(agy.store_dir() / "layout.json", json.dumps({"relpath": older, "shape": "stored"}))
    home = agy.store_dir() / "homes" / "1"
    seen = []

    def fake_call(cmd, env):
        seen.extend(agy.parse_blob((home / rel).read_text(encoding="utf-8")) for rel in agy.TOKEN_FILES)
        (home / current).write_text(json.dumps(make_blob("b@example.com", tag="b2")), encoding="utf-8")
        return 0

    monkeypatch.setattr(agy, "_agy_exe", lambda: "agy")
    monkeypatch.setattr(agy.subprocess, "call", fake_call)
    code, _ = run(capsys, "run", "1")
    assert code == 0 and [b["id_token_email"] for b in seen] == ["b@example.com"] * 2
    assert all(b["unified"] is True for b in seen)  # agy 1.6.4 is refused by Google without it
    assert agy._unseal(1)["token"]["access_token"].endswith("-b2")
    assert not any((home / rel).exists() for rel in agy.TOKEN_FILES)

    (home / current).write_text(json.dumps(make_blob("b@example.com", tag="b3")), encoding="utf-8")
    (home / ".pid").unlink()
    run(capsys, "list")  # a run that died: the plaintext goes, the refreshed login stays
    assert not (home / current).exists()
    assert agy._unseal(1)["token"]["access_token"].endswith("-b3")


def test_list_paces_network_fetches(env, capsys, monkeypatch):
    live, calls = env
    set_live(live, make_blob("a@example.com"))
    run(capsys, "add-current")
    set_live(live, make_blob("x@example.com", tag="x", expiry="2000-01-01T00:00:00Z"))
    run(capsys, "add-current")
    set_live(live, make_blob("c@example.com", tag="c"))
    run(capsys, "add-current")
    monkeypatch.setattr(poll_policy, "USAGE_GAP_S", (2.0, 7.0))
    monkeypatch.setattr(poll_policy.random, "uniform", lambda a, b: b)
    monkeypatch.setattr(poll_policy.time, "sleep", calls.append)
    run(capsys, "list")
    # the expired row makes no request, so no gap
    assert ["post" if isinstance(c, dict) else c for c in calls] == ["post", 7.0, "post"]


def test_keychain_decode_go_keyring_prefixes():
    text = json.dumps(make_blob("m@example.com"))
    import base64
    assert agy._keychain_decode("go-keyring-base64:" + base64.b64encode(text.encode()).decode()) == text
    assert agy._keychain_decode("go-keyring-encoded:" + text.encode().hex()) == text
    assert agy._keychain_decode(text + "\n") == text


def test_cli_dispatches_agy(monkeypatch, env, capsys):
    from claude_swap import cli
    monkeypatch.setattr(sys, "argv", ["cswap", "agy", "list", "--json"])
    with pytest.raises(SystemExit) as exc:
        cli.main()
    assert exc.value.code == 0
    assert json.loads(capsys.readouterr().out)["accounts"] == []


# -- renewing a dormant account's access token ----------------------------------

EXPIRED = "2000-01-01T00:00:00-06:00"


def test_renew_tries_pairs_seals_the_working_one_and_the_token(env, monkeypatch):
    pairs = [("1-wrong.apps.googleusercontent.com", "GOCSPX-synthetic-wrong"),
             ("2-right.apps.googleusercontent.com", "GOCSPX-synthetic-right")]
    monkeypatch.setattr(agy, "_client_candidates", lambda: pairs)
    tried = []

    def token_endpoint(url, form):
        tried.append(form["client_id"])
        if form["client_secret"] != "GOCSPX-synthetic-right":
            return 401, {"error": "invalid_client"}
        return 200, {"access_token": f"{SECRET}-fresh", "expires_in": 3599}

    monkeypatch.setattr(agy, "_post_form", token_endpoint)
    blob = make_blob("b@example.com", "b", expiry=EXPIRED)
    fresh = agy._renew(2, blob, 1_000_000.0)
    assert fresh["token"]["access_token"] == f"{SECRET}-fresh"
    assert fresh["token"]["refresh_token"] == blob["token"]["refresh_token"]
    assert not agy._expired(fresh, 1_000_000.0)
    assert agy._unseal(2)["token"]["access_token"] == f"{SECRET}-fresh"
    assert agy._unseal("oauth-client") == {"id": pairs[1][0], "secret": pairs[1][1]}
    # Next time the sealed pair goes first: one request.
    tried.clear()
    agy._renew(2, blob, 1_000_000.0)
    assert tried == [pairs[1][0]]
    # Neither the secret nor any token is stored in plaintext.
    for f in (agy.store_dir()).rglob("*"):
        if f.is_file():
            raw = f.read_bytes()
            assert b"GOCSPX" not in raw and SECRET.encode() not in raw


def test_renew_revoked_login_returns_none(env, monkeypatch):
    monkeypatch.setattr(agy, "_client_candidates", lambda: [("3-x.apps.googleusercontent.com", "GOCSPX-synthetic-x")])
    monkeypatch.setattr(agy, "_post_form", lambda url, form: (400, {"error": "invalid_grant"}))
    assert agy._renew(3, make_blob("c@example.com", "c", expiry=EXPIRED), 1_000_000.0) is None


def test_an_expired_live_login_is_renewed_for_reading_and_the_live_store_is_left_alone(env, capsys, monkeypatch):
    # agy refreshes its login only while it runs: an idle agy used to leave the active account "token expired" for good,
    # through delete/re-add and sign-in too. List now renews it like a dormant one, into the account's sealed record.
    live, calls = env
    set_live(live, make_blob("x@example.com", "x", expiry=EXPIRED))
    run(capsys, "add-current")
    before = live["text"]
    monkeypatch.setattr(agy, "_client_candidates", lambda: [("5-ok.apps.googleusercontent.com", "GOCSPX-synthetic-ok")])
    monkeypatch.setattr(agy, "_post_form", lambda url, form: (200, {"access_token": f"{SECRET}-fresh", "expires_in": 3599}))
    _, out = run(capsys, "list")
    row = out["accounts"][0]
    assert out["activeAccountNumber"] == row["number"] and row["active"]
    assert row["usageStatus"] == "ok"
    assert calls[-1]["Authorization"] == f"Bearer {SECRET}-fresh"
    assert live["text"] == before  # agy's own store is never written
    assert agy._unseal(row["number"])["token"]["access_token"] == f"{SECRET}-fresh"


def test_renew_without_agy_installed_is_a_noop(env):
    assert agy._renew(4, make_blob("d@example.com", "d", expiry=EXPIRED), 1_000_000.0) is None
