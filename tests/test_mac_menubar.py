"""menubar: settings, snapshot adapter, formatting, history, leak guard and the shell against a stub rumps."""

from __future__ import annotations

import json
import sys
import time
import types
from datetime import datetime, timezone

import pytest

from shiftbar import engine
from shiftbar import menubar as mb
from shiftbar.engine import ShiftbarError

NOW = datetime(2026, 11, 20, 12, 0, tzinfo=timezone.utc).timestamp()


def iso(delta_s: float) -> str:
    return datetime.fromtimestamp(NOW + delta_s, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def usage(five=40, seven=20, **extra):
    return {"fiveHour": {"pct": five, "resetsAt": iso(2 * 3600 + 600)},
            "sevenDay": {"pct": seven, "resetsAt": iso(3 * 86400)}, **extra}


# ---- settings

def test_settings_load_tolerates_bad_files(tmp_path):
    path = tmp_path / "s.json"
    assert mb.MenuBarSettings.load(path) == mb.MenuBarSettings()
    for text in ("{not json", "[1]", json.dumps({"title_pct": 5, "title_scoped": "x", "bogus": 1, "show_account_name": False})):
        path.write_text(text)
        loaded = mb.MenuBarSettings.load(path)
        assert loaded.title_pct == "both" and loaded.title_scoped is False
    assert loaded.show_account_name is False


def test_settings_save_round_trips(tmp_path):
    path = tmp_path / "deep" / "s.json"
    mb.MenuBarSettings(title_pct="7d", auto_switch_enabled=True).save(path)
    assert mb.MenuBarSettings.load(path) == mb.MenuBarSettings(title_pct="7d", auto_switch_enabled=True)


# ---- formatting

def test_usage_summary_with_countdown_pace_and_spend():
    week = {"pct": 80, "resetsAt": iso(6 * 86400), "aheadOfPace": True}
    text = mb.usage_summary({"fiveHour": {"pct": 41.6, "resetsAt": iso(7500)}, "sevenDay": week,
                             "scoped": [{"name": "Opus", "pct": 100, "resetsAt": iso(86400)}],
                             "spend": {"used": 1, "limit": 2, "pct": 50}}, now=NOW)
    assert text == "5h 42% (2h 5m) · 7d 80% (6d 0h) (ahead) · Opus 100% (!) · $ 50%"


def test_usage_summary_sentinel_and_unavailable():
    assert mb.usage_summary("token expired - log in again") == "token expired - log in again"
    assert mb.usage_summary(None) == "usage unavailable"
    assert mb.usage_summary({}) == "usage unavailable"


def test_passed_weekly_reset_rolls_forward_to_zero():
    old = {"sevenDay": {"pct": 90, "resetsAt": iso(-86400)}}
    windows = mb.usage_windows(old, NOW)
    assert windows[0][1]["pct"] == 0
    assert mb.reset_ts(windows[0][1]["resetsAt"]) == NOW + 6 * 86400


def snapshot(**over):
    base = {"accounts": [(1, "someone.verylongname@x.com", True, usage(), usage(), "", False)],
            "active_email": "someone.verylongname@x.com", "active_usage": usage(), "active_alias": ""}
    return {**base, **over}


def test_title_variants():
    s = mb.MenuBarSettings()
    assert mb.title_text(snapshot(), s, NOW) == "⇄ someone.very* · 40% · 20%"
    assert mb.title_text(snapshot(active_alias="work"), mb.MenuBarSettings(title_pct="5h"), NOW) == "⇄ work · 40%"
    assert mb.title_text(snapshot(), mb.MenuBarSettings(show_account_name=False, title_pct="7d"), NOW) == "⇄ 20%"
    assert mb.title_text(snapshot(), mb.MenuBarSettings(show_account_name=False, title_pct="off"), NOW) == "⇄"
    assert mb.title_text(mb.EMPTY_SNAPSHOT, s, NOW) == "⇄"
    scoped = usage(scoped=[{"name": "Opus", "pct": 55, "resetsAt": iso(86400)}])
    only_scoped = mb.MenuBarSettings(title_scoped=True, show_account_name=False, title_pct="off")
    assert mb.title_text(snapshot(active_usage=scoped), only_scoped, NOW) == "⇄ Opus 55%"


def test_account_row_text():
    row = (2, "b@x.com", False, "token expired", None, "work", True)
    assert mb.account_row_text(row, NOW) == "2  work (b@x.com)  (disabled)  token expired"


def listed():
    return {"accounts": [
        {"number": 1, "email": "a@x.com", "active": True, "usageStatus": "ok", "usage": usage(), "alias": "al"},
        {"number": 2, "email": "b@x.com", "active": False, "usageStatus": "relogin_required", "usage": None, "lastGoodUsage": usage(five=7), "disabled": True},
        {"number": 3, "email": "c@x.com", "active": False, "usageStatus": "unavailable", "usage": None, "lastGoodUsage": usage(five=9)}]}


def test_an_account_whose_limits_cannot_be_read_says_why_else_its_last_reading_stays():
    out = mb.adapt_snapshot(listed())
    assert out["accounts"][0] == (1, "a@x.com", True, usage(), usage(), "al", False)
    assert out["accounts"][1] == (2, "b@x.com", False, "re-login needed", usage(five=7), "", True)
    assert out["accounts"][2][3] == usage(five=9)
    assert (out["active_email"], out["active_alias"]) == ("a@x.com", "al")
    assert mb.adapt_snapshot(None) == mb.EMPTY_SNAPSHOT


def test_switch_history_newest_first_capped_and_skips_junk():
    lines = [f"2026-11-0{i % 9 + 1} 10:{i:02d}:00,123 - INFO - Switched from account {i} (a@x) to {i + 1} (b@y)"
             for i in range(12)]
    lines.insert(3, "garbage")
    lines.append("2026-11-09 11:00:00,000 - INFO - something else")
    out = mb.parse_switch_history(lines)
    assert len(out) == 10
    assert out[0] == "11 (a@x) → 12 (b@y)   2026-11-03 10:11"
    assert mb.parse_switch_history(["nothing"]) == []
    assert mb.parse_switch_history(["2026-11-03 10:11:00,000 - INFO - Switched from account 1 to 2"], names={"1": "a@x"}) == ["a@x → 2   2026-11-03 10:11"]


def test_framework_build_warning():
    assert mb.framework_build_warning("Python.framework", None, "26.0.1")
    assert mb.framework_build_warning("", None, "26.0") is None
    assert mb.framework_build_warning("Python.framework", None, "15.4") is None
    assert mb.framework_build_warning("Python.framework", None, "x") is None


# ---- leak guard

class NativeItem:
    def __init__(self, sub=None):
        self._sub = sub

    def submenu(self):
        return self._sub


class NativeMenu:
    def __init__(self, items):
        self._items = items

    def itemArray(self):
        return self._items


def test_purge_callbacks_walks_submenus_and_tolerates_missing_registry():
    inner = NativeItem()
    outer = NativeItem(NativeMenu([inner]))
    plain = NativeItem()
    registry = {inner: 1, outer: 2, plain: 3, "other": 4}
    rumps = types.SimpleNamespace(rumps=types.SimpleNamespace(NSApp=types.SimpleNamespace(_ns_to_py_and_callback=registry)))
    mb.purge_callbacks(rumps, types.SimpleNamespace(_menu=NativeMenu([outer, plain])))
    assert registry == {"other": 4}
    mb.purge_callbacks(types.SimpleNamespace(), types.SimpleNamespace(_menu=NativeMenu([])))  # no registry: no error


# ---- the shell against a stub rumps

class Item:
    def __init__(self, title, callback=None):
        self.title, self.callback, self.children, self.state = title, callback, [], 0

    def add(self, item):
        self.children.append(item)


class Menu:
    def __init__(self):
        self.items = []

    def clear(self):
        self.items = []

    def update(self, items):
        self.items += list(items)


class StubTimer:
    def __init__(self, callback, interval):
        self.callback, self.interval = callback, interval

    def start(self):
        pass

    def stop(self):
        pass


def stub_rumps():
    app = types.SimpleNamespace(menu=Menu(), title="")
    return types.SimpleNamespace(
        App=lambda *a, **k: app, MenuItem=Item, Timer=StubTimer, alert=lambda **k: 1,
        notification=lambda *a: None, quit_application=lambda: None)


class StubExtension:
    def __init__(self):
        self.auto, self.changed, self.every = [], 0, 180

    def start(self, app):
        pass

    def tick(self, app):
        pass

    def menu(self, app, rumps):
        return [rumps.MenuItem("Shiftbar"), None]

    def auto_switch_changed(self, enabled):
        self.auto.append(enabled)

    def accounts_changed(self):
        self.changed += 1

    def refresh_seconds(self):
        return self.every

    def refresh_every(self, seconds):
        self.every = seconds

    def stop(self):
        pass


@pytest.fixture
def shell(monkeypatch):
    """The menu beside a stub engine, whose calls are in `shell.asked`."""
    asked = []
    monkeypatch.setattr(engine, "call", lambda *args, said=None, **_: asked.append((*args, said)) or "")
    monkeypatch.setattr(engine, "ask", lambda *args, **_: asked.append((*args, None)) or {"switched": True})
    shell = mb._Shell(stub_rumps(), StubExtension(), "Shiftbar", None)
    shell.asked = asked
    shell.take(listed())
    return shell


def wait_for(cond, timeout=3.0):
    end = time.time() + timeout
    while time.time() < end and not cond():
        time.sleep(0.01)
    assert cond()


def item(items, title):
    return next(i for i in items if i is not None and i.title.startswith(title))


def test_menu_lists_extension_items_first_then_accounts_and_fixed_actions(shell):
    titles = [None if i is None else i.title for i in shell.app.menu.items]
    assert titles[0] == "Shiftbar" and titles[1] is None
    assert titles[2].startswith("1  al (a@x.com)") and titles[3].startswith("2  b@x.com")
    assert titles[-1] == "Quit" and "Refresh now" in titles and "Switch history" in titles
    assert shell.app.title.startswith("⇄ al")
    assert not any("threshold" in c.title for c in item(shell.app.menu.items, "Settings").children)


def test_with_the_panel_the_menu_has_nothing_the_panel_has(shell):
    shell.extension.panel = object()
    shell.rebuild_menu()
    titles = [i.title for i in shell.app.menu.items if i is not None]
    assert not any("@" in t for t in titles) and not {"Settings", "Refresh now"} & set(titles) and not any(t.startswith(("Disable", "Remove")) for t in titles)
    assert {"Shiftbar", "Rotate to next", "Switch history", "Title in the menu bar", "Quit"} <= set(titles)


def test_an_account_click_switches_and_notifies(shell):
    item(shell.app.menu.items, "2  b@x.com").callback(None)
    wait_for(lambda: shell.extension.changed == 1)
    assert shell.asked == [("switch", "2", None)]
    assert shell._ui.get() == ("notify", "Account switched", mb.SWITCHED_NOTE)


def test_changes_go_to_the_engine_and_a_token_only_through_its_input(shell):
    shell._front = lambda: None
    answers = iter([types.SimpleNamespace(clicked=1, text=" t@x.com "), types.SimpleNamespace(clicked=1, text=" SYNTHETIC-token ")])
    shell.rumps.Window = lambda **_: types.SimpleNamespace(run=lambda: next(answers))
    menu = shell.app.menu.items
    steps = [lambda: item(menu, "Switch to best").callback(None), lambda: item(item(menu, "Disable").children, "2").callback(None),
             lambda: item(item(menu, "Disable").children, "1").callback(None), lambda: item(item(menu, "Remove").children, "2").callback(None),
             lambda: shell.refresh_credentials(), lambda: shell.add_from_token()]
    for n, step in enumerate(steps, 1):
        step()
        wait_for(lambda: shell.extension.changed == n)
    assert shell.asked == [("switch", "--strategy", "best", None), ("enable", "2", None), ("disable", "1", None), ("remove", "2", "y\n"),
                           ("add", None), ("add-token", "-", "--email", "t@x.com", "SYNTHETIC-token\n")]


def test_a_refusal_is_told_in_the_engines_words(shell, monkeypatch):
    def refuse(*_, **__):
        raise ShiftbarError("No such account.")
    monkeypatch.setattr(engine, "ask", refuse)
    shell.switch(9)
    wait_for(lambda: shell.extension.changed == 1)
    assert shell._ui.get() == ("alert", "Shiftbar", "No such account.")


def test_settings_change_saves_once_and_extension_hears_auto_switch(shell):
    shell.toggle("auto_switch_enabled", lambda: shell.extension.auto_switch_changed(shell.settings.auto_switch_enabled))
    shell.choose("title_pct", "both")  # unchanged: no write, no callback
    assert shell.extension.auto == [True]
    assert json.loads(shell.settings_file.read_text())["auto_switch_enabled"] is True
    every = item(item(shell.app.menu.items, "Settings").children, "Refresh interval").children
    assert [(i.title, i.state) for i in every] == [("1 minute", 0), ("3 minutes", 1), ("5 minutes", 0)]
    every[2].callback(None)
    assert shell.extension.every == 300


def test_the_last_list_stays_when_a_new_one_could_not_be_read(shell):
    shell.take(None)
    assert shell.snapshot["active_email"] == "a@x.com"


def test_a_login_made_elsewhere_is_noticed(shell, temp_home):
    login = temp_home / ".claude.json"
    for n, email in enumerate(("a@x.com", "b@x.com")):
        login.write_text(json.dumps({"oauthAccount": {"emailAddress": email}}))
        shell._config_mtime = n  # as if it had changed since
        shell._on_sync(None)
        assert shell.extension.changed == n  # only another account than the one shown


def test_run_without_rumps_gives_a_clear_error(monkeypatch):
    monkeypatch.setitem(sys.modules, "rumps", None)
    with pytest.raises(ShiftbarError, match="requires 'rumps'"):
        mb.run(StubExtension())
