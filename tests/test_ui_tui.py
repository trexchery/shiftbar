"""TUI: Textual pilot tests against a stub switcher (synthetic accounts, no store, no network)."""

from __future__ import annotations

import asyncio
import time
import types

import pytest
from textual.widgets import OptionList

from claude_swap import tui
from claude_swap.models import AccountSnapshot, AccountsSnapshot
from claude_swap.tui import cards
from claude_swap.tui.app import CswapApp, ConfirmScreen, TokenScreen
from claude_swap.usage_store import UsageEntry


def usage(five=30, seven=95):
    return {"five_hour": {"pct": five, "resets_at": "2999-01-01T00:00:00Z"},
            "seven_day": {"pct": seven, "resets_at": "2999-01-01T00:00:00Z"}}


class Stub:
    def __init__(self, tmp_path, taken_at=None):
        self.backup_dir = tmp_path
        self.force_usage_refresh = False
        self.calls = []
        self.fail = False
        self.taken_at = taken_at
        self._current = "2"

    def current_account_number(self):
        return self._current

    def accounts_snapshot(self, fetch=None):
        if self.fail:
            raise OSError("offline")
        now = time.time()
        good = UsageEntry(last_good=usage(), fetched_at=now)
        accounts = (AccountSnapshot("1", "a@x.com", "", "", False, "oauth", True, good, "", False),
                    AccountSnapshot("2", "b@x.com", "", "", True, "oauth", True, good, "work", False),
                    AccountSnapshot("3", "c@x.com", "", "", False, "oauth", True, UsageEntry(sentinel="token expired")))
        return AccountsSnapshot("2", accounts, self.taken_at or now)

    def switch_to(self, number, json_output=False):
        self.calls.append(("switch_to", number))
        self._current = str(number)
        return {"switched": True, "message": f"Switched to Account-{number}"}

    def switch(self, strategy=None, json_output=False):
        self.calls.append(("switch", strategy))
        return {"switched": True, "message": "Switched to best"}

    def set_account_disabled(self, number, disabled):
        self.calls.append(("disabled", number, disabled))

    def remove_account(self, number, assume_yes=False):
        self.calls.append(("remove", number, assume_yes))

    def add_account(self, slot=None, assume_yes=False, alias=None):
        self.calls.append(("add", assume_yes))

    def add_account_from_token(self, token, email=None, slot=None, assume_yes=False):
        self.calls.append(("token", token, email, slot, assume_yes))


async def settle(pilot, app, until=None, timeout=3.0):
    end = time.time() + timeout
    while time.time() < end and not (until() if until else not any(w.is_running for w in app.workers)):
        await pilot.pause(0.05)
    await pilot.pause(0.05)


async def ready(pilot, app):
    await settle(pilot, app, lambda: app.snapshot is not None)


def highlighted(app):
    return app.query_one(OptionList).highlighted_option.id


@pytest.mark.asyncio
async def test_cursor_starts_on_the_active_account_and_enter_switches_the_highlighted_one(tmp_path):
    stub = Stub(tmp_path)
    app = CswapApp(stub)
    async with app.run_test() as pilot:
        await ready(pilot, app)
        assert highlighted(app) == "2"
        await pilot.press("j")
        assert highlighted(app) == "3"
        await pilot.press("k", "k")
        assert highlighted(app) == "1"
        await pilot.press("enter")
        await settle(pilot, app, lambda: stub.calls)
        assert stub.calls == [("switch_to", "1")]


@pytest.mark.asyncio
async def test_best_disable_and_remove_confirm(tmp_path):
    stub = Stub(tmp_path)
    app = CswapApp(stub)
    async with app.run_test() as pilot:
        await ready(pilot, app)
        await pilot.press("b")
        await settle(pilot, app, lambda: stub.calls)
        await settle(pilot, app)
        await pilot.press("d")
        await settle(pilot, app, lambda: len(stub.calls) == 2)
        assert stub.calls == [("switch", "best"), ("disabled", "2", True)]
        await settle(pilot, app)
        await pilot.press("x")
        await pilot.pause()
        assert isinstance(app.screen, ConfirmScreen)
        await pilot.press("n")
        await pilot.pause()
        assert len(stub.calls) == 2
        await pilot.press("x")
        await pilot.pause()
        await pilot.press("y")
        await settle(pilot, app, lambda: len(stub.calls) == 3)
        assert stub.calls[-1] == ("remove", "2", True)


@pytest.mark.asyncio
async def test_watch_is_read_only_until_armed(tmp_path):
    stub = Stub(tmp_path)
    app = CswapApp(stub, start="watch")
    async with app.run_test() as pilot:
        await ready(pilot, app)
        await pilot.press("b", "d", "x", "enter")
        await pilot.pause(0.1)
        assert stub.calls == [] and not isinstance(app.screen, ConfirmScreen)
        await pilot.press("s")
        await pilot.press("b")
        await settle(pilot, app, lambda: stub.calls)
        assert stub.calls == [("switch", "best")]


@pytest.mark.asyncio
async def test_token_form_validates_and_confirms_an_occupied_slot(tmp_path):
    stub = Stub(tmp_path)
    app = CswapApp(stub)
    async with app.run_test() as pilot:
        await ready(pilot, app)
        await pilot.press("t")
        await pilot.pause()
        assert isinstance(app.screen, TokenScreen)
        await pilot.press("enter")  # no token yet: stays open
        await pilot.pause()
        assert isinstance(app.screen, TokenScreen)
        await pilot.press(*"sk-test", "tab", *"me@x.com", "tab", "2", "enter")
        await pilot.pause()
        assert isinstance(app.screen, ConfirmScreen)  # slot 2 is taken
        await pilot.press("y")
        await settle(pilot, app, lambda: stub.calls)
        assert stub.calls == [("token", "sk-test", "me@x.com", 2, True)]


@pytest.mark.asyncio
async def test_age_note_only_when_the_snapshot_is_old_and_failed_refresh_keeps_cards(tmp_path):
    stub = Stub(tmp_path)
    app = CswapApp(stub)
    async with app.run_test() as pilot:
        await ready(pilot, app)
        assert app.sub_title == ""
        stub.fail = True
        await pilot.press("f")
        await settle(pilot, app)
        assert app.query_one(OptionList).option_count == 3
        app.snapshot = AccountsSnapshot("2", app.snapshot.accounts, time.time() - 120)
        app.show_age()
        assert app.sub_title.startswith("updated 1")


@pytest.mark.asyncio
async def test_title_override_and_theme_from_settings(tmp_path):
    (tmp_path / "settings.json").write_text('{"ui": {"theme": "light"}}')
    app = CswapApp(Stub(tmp_path))
    app.TITLE = "Shiftbar · accounts"
    async with app.run_test() as pilot:
        await ready(pilot, app)
        assert app.title == "Shiftbar · accounts"
        assert app.theme == "cswap-light"


@pytest.mark.asyncio
async def test_auto_theme_resolves_to_dark(tmp_path):
    app = CswapApp(Stub(tmp_path))
    async with app.run_test() as pilot:
        await ready(pilot, app)
        assert app.theme == "cswap-dark"


def test_run_returns_the_exit_code(tmp_path, monkeypatch):
    seen = {}

    class Fake:
        return_code = None

        def __init__(self, switcher, start="dashboard"):
            seen["start"] = start

        def run(self):
            pass

    monkeypatch.setattr("claude_swap.tui.app.CswapApp", Fake)
    assert tui.run(object(), start="watch") == 0 and seen["start"] == "watch"


def test_card_shows_threshold_tick_severity_and_notes():
    colors = cards.PALETTES["dark"]
    acc = AccountSnapshot("1", "a@x.com", "", "", True, "oauth", True,
                          UsageEntry(last_good=usage(40, 95), fetched_at=time.time()), "work", True)
    plain = cards.card(acc, time.time(), 90, colors).plain
    assert "work" in plain and "disabled" in plain and cards.TICK in plain
    assert plain.count(cards.FILLED) > 0 and "95%" in plain
    assert cards.severity(69) == "ok" and cards.severity(70) == "warn" and cards.severity(90) == "crit"
    dead = AccountSnapshot("2", "b@x.com", "", "", False, "oauth", True, UsageEntry(sentinel="token expired"))
    assert "token expired" in cards.card(dead, time.time(), None, colors).plain
