"""Shiftbar's macOS menu for Codex, Grok and Antigravity: synthetic accounts and fake CLIs only."""
from __future__ import annotations

import os
import types
from pathlib import Path
from unittest.mock import MagicMock

import pytest

from claude_swap import shiftbar_mac
from claude_swap.exceptions import ClaudeSwitchError


def _account(n, active=False, plan=None, five=None, seven=None, **extra):
    usage = {}
    if five is not None:
        usage["fiveHour"] = {"pct": five}
    if seven is not None:
        usage["sevenDay"] = {"pct": seven}
    return {"number": n, "email": f"synthetic{n}@example.invalid", "active": active, "plan": plan,
            "usage": usage or None, **extra}


def test_label_marks_the_active_login_and_shows_plan_and_meters():
    label = shiftbar_mac.provider_account_label(_account(1, True, "team", 96.4, 20))
    assert label == "● synthetic1@example.invalid · Team · 5h 96% · 7d 20%"
    assert shiftbar_mac.provider_account_label(_account(2, alias="work", disabled=True, five=1, seven=2)) \
        == "   work · 5h 1% · 7d 2% · excluded"


def test_label_shows_a_monthly_limit_and_a_missing_reading():
    scoped = _account(3)
    scoped["usage"] = {"scoped": [{"name": "Monthly limit", "pct": 41.2}]}
    assert shiftbar_mac.provider_account_label(scoped).endswith("Monthly limit 41%")
    assert shiftbar_mac.provider_account_label(_account(4)).endswith("no usage reading")


class _Item:
    def __init__(self, title, callback=None):
        self.title, self.callback, self.children = title, callback, []

    def add(self, item):
        self.children.append(item)


def _extension(providers):
    ext = shiftbar_mac.MenuExtension.__new__(shiftbar_mac.MenuExtension)
    ext.snapshot = {"providers": providers}
    ext.client = MagicMock()
    ext._background = lambda fn: fn()
    ext._refresh = MagicMock()
    return ext


def test_a_section_per_cli_in_use_with_a_click_that_switches_that_login():
    ext = _extension({"codex": [_account(1, True, "plus", 5, 5), _account(2, False, "team", 10, 10)], "agy": []})
    sections = ext._provider_sections(types.SimpleNamespace(MenuItem=_Item))
    assert [s.title for s in sections] == ["Codex · 2 accounts", "Antigravity · 0 accounts"]  # grok is not in use
    codex = sections[0].children
    assert codex[0].title.startswith("● synthetic1") and codex[1].title.startswith("   synthetic2")
    assert codex[-2].title == "Sign in another Codex account…"
    assert codex[-1].title == "Move open Codex sessions too" and codex[-1].state == 0  # Codex only
    codex[-1].callback(None)
    ext.client.request.assert_called_once_with("codexLiveSwap", {"on": True})
    ext.client.request.reset_mock()
    ext._refresh.reset_mock()
    assert [c.title for c in sections[1].children] == ["Add Antigravity account…"]
    codex[1].callback(None)
    ext.client.request.assert_called_once_with("providerSwitch", {"provider": "codex", "number": 2})
    ext._refresh.assert_called_once()


def _fake_module(calls, auth_file=None):
    def cmd_enroll(directory):
        calls.append(("enroll", directory))
        return {"added": {"email": "synthetic9@example.invalid"}}

    return types.SimpleNamespace(
        cmd_list=lambda refresh: {"accounts": []},
        cmd_add_current=lambda: calls.append(("add-current",)),
        cmd_enroll=cmd_enroll,
        cmd_login_env=lambda directory: {"env": {"AGY_HOME": str(Path(directory) / "home")}},
    )


@pytest.fixture
def login(monkeypatch):
    seen = {}
    calls = []
    monkeypatch.setattr(shiftbar_mac, "child_environment",
                        lambda: {"PATH": "/usr/bin", "GROK_AUTH": "synthetic-inline", "GROK_AUTH_PATH": "/elsewhere"})
    monkeypatch.setattr(shiftbar_mac, "provider_cli", lambda name, path: f"/fake/{name}")
    monkeypatch.setattr(shiftbar_mac, "provider_module", lambda name: _fake_module(calls))

    def run(command, env, check):
        seen.update(command=command, env=dict(env), home=env.get("CODEX_HOME") or env.get("GROK_HOME"))
        for var in ("CODEX_HOME", "GROK_HOME"):
            if var in env:
                seen["config"] = (Path(env[var]) / "config.toml").read_text() if (Path(env[var]) / "config.toml").exists() else None
        return types.SimpleNamespace(returncode=seen.get("code", 0))

    monkeypatch.setattr(shiftbar_mac.subprocess, "run", run)
    return seen, calls


def test_codex_signs_in_inside_a_temporary_home_with_a_file_credential_store(login):
    seen, calls = login
    assert shiftbar_mac.add_provider("codex") == "Codex synthetic9@example.invalid"
    assert seen["command"] == ["/fake/codex", "login"]
    assert seen["home"] != str(Path.home() / ".codex") and "shiftbar-login-" in seen["home"]
    assert seen["config"] == 'cli_auth_credentials_store = "file"\n'
    assert calls == [("add-current",), ("enroll", seen["home"])]  # the login already here is kept first, then the new one
    assert not os.path.exists(seen["home"])  # the temporary profile is gone


def test_grok_drops_an_inline_credential_so_the_temporary_home_is_used(login):
    seen, _ = login
    shiftbar_mac.add_provider("grok")
    assert seen["command"] == ["/fake/grok", "login"]
    assert "GROK_AUTH" not in seen["env"] and "GROK_AUTH_PATH" not in seen["env"]
    assert seen["env"]["GROK_HOME"] == seen["home"]


def test_antigravity_runs_plain_agy_in_the_engines_login_environment(login):
    seen, calls = login
    assert shiftbar_mac.add_provider("agy").startswith("Antigravity ")
    assert seen["command"] == ["/fake/agy"]
    assert seen["env"]["AGY_HOME"].endswith("home")
    assert calls[-1][0] == "enroll"


def test_a_login_that_did_not_finish_adds_nothing(login):
    seen, calls = login
    seen["code"] = 1
    with pytest.raises(ClaudeSwitchError, match="No account was added"):
        shiftbar_mac.add_provider("codex")
    assert ("enroll",) not in [c[:1] for c in calls]


def test_a_missing_cli_is_said_not_run(monkeypatch):
    monkeypatch.setattr(shiftbar_mac, "child_environment", lambda: {"PATH": "/nowhere"})
    monkeypatch.setattr(shiftbar_mac, "provider_cli", lambda name, path: None)
    with pytest.raises(ClaudeSwitchError, match="Grok is not installed on this Mac. Install it"):
        shiftbar_mac.add_provider("grok")
    with pytest.raises(ClaudeSwitchError, match="Unknown CLI"):
        shiftbar_mac.add_provider("nope")


def test_an_antigravity_line_shows_a_five_hour_and_weekly_pair():
    from claude_swap.shiftbar_mac import provider_account_label

    row = {"number": 1, "email": "synthetic@example.invalid", "active": True, "usage": {"scoped": [
        {"name": "Gemini Models · weekly", "pct": 82}, {"name": "Gemini Models · 5-hour", "pct": 22},
        {"name": "Claude and GPT models · weekly", "pct": 0}, {"name": "Claude and GPT models · 5-hour", "pct": 0}]}}
    label = provider_account_label(row)
    assert "5h 22%" in label and "7d 82%" in label and "Gemini" not in label
