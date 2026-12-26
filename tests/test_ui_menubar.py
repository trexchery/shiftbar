"""menubar: settings, snapshot adapter, formatting, history, leak guard and the shell against a stub rumps."""

from __future__ import annotations

import json
import sys
import time
import types
from datetime import datetime, timezone

import pytest

from claude_swap import menubar as mb
from claude_swap.exceptions import ClaudeSwitchError
from claude_swap.models import AccountSnapshot, AccountsSnapshot
from claude_swap.poll_policy import parse_reset_ts
from claude_swap.usage_store import UsageEntry

NOW = datetime(2026, 11, 20, 12, 0, tzinfo=timezone.utc).timestamp()


def iso(delta_s: float) -> str:
    return datetime.fromtimestamp(NOW + delta_s, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def usage(five=40, seven=20, **extra):
    return {"five_hour": {"pct": five, "resets_at": iso(2 * 3600 + 600)},
            "seven_day": {"pct": seven, "resets_at": iso(3 * 86400)}, **extra}


# ---- settings

def test_settings_load_tolerates_bad_files(tmp_path):
    path = tmp_path / "s.json"
    assert mb.MenuBarSettings.load(path) == mb.MenuBarSettings()
    for text in ("{not json", "[1]", json.dumps({"title_pct": 5, "refresh_interval": "x", "bogus": 1, "show_account_name": False})):
        path.write_text(text)
        loaded = mb.MenuBarSettings.load(path)
        assert loaded.title_pct == "both" and loaded.refresh_interval == 60
    assert loaded.show_account_name is False


def test_settings_save_round_trips(tmp_path):
    path = tmp_path / "deep" / "s.json"
    mb.MenuBarSettings(title_pct="7d", auto_switch_enabled=True).save(path)
    assert mb.MenuBarSettings.load(path) == mb.MenuBarSettings(title_pct="7d", auto_switch_enabled=True)


# ---- formatting

def test_usage_summary_with_countdown_pace_and_spend():
    # 7d at 80% only one day into the week: well ahead of an even spread
    week = {"pct": 80, "resets_at": iso(6 * 86400)}
    text = mb.usage_summary({"five_hour": {"pct": 41.6, "resets_at": iso(7500)}, "seven_day": week,
                             "scoped": [{"name": "Opus", "pct": 100, "resets_at": iso(86400)}],
                             "spend": {"used": 1, "limit": 2, "pct": 50}}, fetched_at=NOW, now=NOW)
    assert text == "5h 42% (2h 5m) · 7d 80% (6d 0h) (ahead) · Opus 100% (!) · $ 50%"


def test_usage_summary_sentinel_and_unavailable():
    assert mb.usage_summary("token expired - log in again") == "token expired - log in again"
    assert mb.usage_summary(None) == "usage unavailable"
    assert mb.usage_summary({}) == "usage unavailable"


def test_passed_weekly_reset_rolls_forward_to_zero():
    old = {"seven_day": {"pct": 90, "resets_at": iso(-86400)}}
    windows = mb.usage_windows(old, NOW, NOW)
    assert windows[0][1]["pct"] == 0
    assert parse_reset_ts(windows[0][1]["resets_at"]) == NOW + 6 * 86400


def snapshot(**over):
    base = {"accounts": [(1, "someone.verylongname@x.com", True, usage(), usage(), "", False, NOW)],
            "active_email": "someone.verylongname@x.com", "active_usage": usage(), "active_alias": ""}
    return {**base, **over}


def test_title_variants():
    s = mb.MenuBarSettings()
    assert mb.title_text(snapshot(), s, NOW) == "⇄ someone.very* · 40% · 20%"
    assert mb.title_text(snapshot(active_alias="work"), mb.MenuBarSettings(title_pct="5h"), NOW) == "⇄ work · 40%"
    assert mb.title_text(snapshot(), mb.MenuBarSettings(show_account_name=False, title_pct="7d"), NOW) == "⇄ 20%"
    assert mb.title_text(snapshot(), mb.MenuBarSettings(show_account_name=False, title_pct="off"), NOW) == "⇄"
    assert mb.title_text(mb.EMPTY_SNAPSHOT, s, NOW) == "⇄"
    scoped = usage(scoped=[{"name": "Opus", "pct": 55, "resets_at": iso(86400)}])
    only_scoped = mb.MenuBarSettings(title_scoped=True, show_account_name=False, title_pct="off")
    assert mb.title_text(snapshot(active_usage=scoped), only_scoped, NOW) == "⇄ Opus 55%"


def test_account_row_text():
    row = (2, "b@x.com", False, "token expired", None, "work", True, None)
    assert mb.account_row_text(row, NOW) == "2  work (b@x.com)  (disabled)  token expired"


def test_adapt_snapshot_uses_sentinel_note_else_last_good():
    good = UsageEntry(last_good=usage(), fetched_at=NOW)
    dead = UsageEntry(sentinel="token expired")
    accounts = (AccountSnapshot("1", "a@x", "", "", True, "oauth", True, good, "al", False),
                AccountSnapshot("2", "b@x", "", "", False, "oauth", True, dead))
    out = mb.adapt_snapshot(AccountsSnapshot("1", accounts, NOW))
    assert out["accounts"][0] == (1, "a@x", True, good.last_good, good.last_good, "al", False, NOW)
    assert out["accounts"][1][3] == mb.SENTINEL_NOTES["token expired"]
    assert (out["active_email"], out["active_alias"]) == ("a@x", "al")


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


class StubSwitcher:
    def __init__(self, tmp_path):
        self.backup_dir = tmp_path
        self.force_usage_refresh = False
        self.calls = []
        self._logger = types.SimpleNamespace(info=lambda *a: None)
        good = UsageEntry(last_good=usage(), fetched_at=time.time())
        self.snap = AccountsSnapshot("1", (AccountSnapshot("1", "a@x.com", "", "", True, "oauth", True, good),
                                           AccountSnapshot("2", "b@x.com", "", "", False, "oauth", True, good)), time.time())

    def accounts_snapshot(self, fetch=None):
        return self.snap

    def switch_to(self, number, json_output=False):
        self.calls.append(("switch_to", number))
        return {"switched": True, "message": "Switched to Account-2"}

    def current_account_number(self):
        return "1"

    def _get_claude_config_path(self):
        return self.backup_dir / "missing.json"

    def _get_current_account(self):
        return None


class StubExtension:
    hosts_auto_switch = True

    def __init__(self):
        self.auto = []

    def start(self, app):
        pass

    def tick(self, app):
        pass

    def menu(self, app, rumps):
        return [rumps.MenuItem("Shiftbar"), None]

    def auto_switch_changed(self, enabled):
        self.auto.append(enabled)

    def stop(self):
        pass


def make_shell(tmp_path):
    switcher, ext = StubSwitcher(tmp_path), StubExtension()
    return mb._Shell(stub_rumps(), switcher, ext, "Shiftbar", None), switcher, ext


def wait_for(cond, timeout=3.0):
    end = time.time() + timeout
    while time.time() < end and not cond():
        time.sleep(0.01)
    assert cond()


def test_menu_lists_extension_items_first_then_accounts_and_fixed_actions(tmp_path):
    shell, switcher, _ = make_shell(tmp_path)
    shell.snapshot = mb.adapt_snapshot(switcher.snap)
    shell.rebuild_menu()
    titles = [None if i is None else i.title for i in shell.app.menu.items]
    assert titles[0] == "Shiftbar" and titles[1] is None
    assert titles[2].startswith("1  a@x.com") and titles[3].startswith("2  b@x.com")
    assert titles[-1] == "Quit" and "Refresh now" in titles and "Switch history" in titles
    assert shell.app.title.startswith("⇄ a")
    settings = next(i for i in shell.app.menu.items if i is not None and i.title == "Settings")
    assert not any("threshold" in c.title for c in settings.children)


def test_account_click_switches_recorded_and_notifies(tmp_path):
    shell, switcher, _ = make_shell(tmp_path)
    shell.snapshot = mb.adapt_snapshot(switcher.snap)
    shell.rebuild_menu()
    row = next(i for i in shell.app.menu.items if i is not None and i.title.startswith("2  b@x.com"))
    row.callback(None)
    wait_for(lambda: not shell._ui.empty())
    assert switcher.calls == [("switch_to", 2)]
    assert shell._ui.get() == ("notify", "Account switched", mb.SWITCHED_NOTE)


def test_settings_change_saves_once_and_extension_hears_auto_switch(tmp_path):
    shell, _, ext = make_shell(tmp_path)
    shell.toggle("auto_switch_enabled", lambda: ext.auto_switch_changed(shell.settings.auto_switch_enabled))
    shell.choose("title_pct", "both")  # unchanged: no write, no callback
    assert ext.auto == [True]
    assert json.loads((tmp_path / mb.SETTINGS_NAME).read_text())["auto_switch_enabled"] is True


def test_refresh_keeps_last_snapshot_when_fetch_fails(tmp_path):
    shell, switcher, _ = make_shell(tmp_path)
    shell._take(False)
    assert shell._fresh["active_email"] == "a@x.com"
    shell._fresh = None

    def down(fetch=None):
        raise OSError("down")

    switcher.accounts_snapshot = down
    shell._take(True)
    assert shell._fresh is None and switcher.force_usage_refresh is False


def test_run_without_rumps_gives_a_clear_error(tmp_path, monkeypatch):
    monkeypatch.setitem(sys.modules, "rumps", None)
    with pytest.raises(ClaudeSwitchError, match="requires 'rumps'"):
        mb.run(StubSwitcher(tmp_path), extension=StubExtension())
