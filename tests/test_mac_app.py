"""Synthetic desktop transport/lifecycle tests, with no account access."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
import queue
import time
import types
from unittest.mock import MagicMock, patch

import pytest

from shiftbar import app as shiftbar_mac
from shiftbar import engine
from shiftbar.engine import ShiftbarError


FAKE_HOST = r'''
import json, sys
for line in sys.stdin:
    m = json.loads(line)
    if m['method'] == 'crash':
        sys.exit(7)
    elif m['method'] == 'quit':
        print(json.dumps({'id':m['id'],'result':True}), flush=True)
        break
    else:
        print(json.dumps({'event':'notify','title':'synthetic','body':'before the answer'}), flush=True)
        print(json.dumps({'id':m['id'],'result':{'schemaVersion':1,'accounts':None}}), flush=True)
'''


@pytest.fixture
def client():
    value = shiftbar_mac.BackendClient([sys.executable, "-u", "-c", FAKE_HOST])
    value.start()
    try:
        yield value
    finally:
        value.close()


def test_events_arrive_beside_answers(client):
    assert client.request("status", timeout=8)["schemaVersion"] == 1
    assert client.events.get(timeout=5)["event"] == "notify"


def test_backend_crash_unblocks_waiting_request_and_reports_stop(client):
    with pytest.raises(ShiftbarError, match="backend stopped"):
        client.request("crash", timeout=8)
    assert client.events.get(timeout=5)["event"] == "stopped"


def test_backend_close_waits_for_clean_shutdown(client):
    process = client.process
    client.close()
    assert process.poll() == 0


@pytest.fixture
def app_bundle(monkeypatch, tmp_path):
    """The app as installed: its engine beside its own program."""
    binary = tmp_path / "Contents" / "MacOS" / "Shiftbar"
    binary.parent.mkdir(parents=True)
    (binary.parent / "cswap").touch(mode=0o755)
    monkeypatch.setattr(sys, "frozen", True, raising=False)
    monkeypatch.setattr(sys, "executable", str(binary))
    for prefix in engine.ENV_PREFIXES:
        for name in ("ENGINE", "ENGINE_ARGS"):
            monkeypatch.delenv(prefix + name, raising=False)
    return binary.parent


def test_login_item_and_terminals_start_the_app_not_its_python(app_bundle, monkeypatch, tmp_path):
    import plistlib
    monkeypatch.setattr(sys, "executable", str(app_bundle / "python"))  # what py2app says
    assert shiftbar_mac.app_command("--add-account") == [str(app_bundle / "Shiftbar"), "--add-account"]
    _clear_data_env(monkeypatch)
    item = tmp_path / "item.plist"
    monkeypatch.setattr(shiftbar_mac.launch_agent, "plist_path", lambda label, home=None: item)
    extension, _client = _browser_extension()
    extension.follow_login_item()
    assert not item.exists()  # start at login is off, and stays so
    item.write_bytes(shiftbar_mac.launch_agent.build_plist(["/old/Shiftbar.app/Contents/MacOS/python"], "com.shiftbar.app"))
    extension.follow_login_item()
    assert plistlib.loads(item.read_bytes())["ProgramArguments"] == [str(app_bundle / "Shiftbar"), "menubar"]


def test_the_backend_gets_the_engine_in_the_app(app_bundle):
    env = shiftbar_mac.child_environment()
    assert env["SHIFTBAR_ENGINE"] == str(app_bundle / "cswap") and env["SHIFTBAR_ENGINE_ARGS"] == "[]"
    assert engine.engine_command() == [str(app_bundle / "cswap")]


def test_an_override_under_an_old_name_keeps_its_own_arguments(app_bundle, monkeypatch):
    monkeypatch.setenv("PATCH_GOBLINS_ENGINE", "/dev/engine")
    monkeypatch.setenv("PATCH_GOBLINS_ENGINE_ARGS", '["-m", "x"]')
    env = shiftbar_mac.child_environment()
    assert "SHIFTBAR_ENGINE" not in env and "SHIFTBAR_ENGINE_ARGS" not in env  # the backend reads the user's pair
    assert engine.engine_command() == ["/dev/engine", "-m", "x"]


def test_a_terminal_an_older_version_opened_still_reaches_the_engine(app_bundle, monkeypatch):
    ran = []
    monkeypatch.setattr(shiftbar_mac.os, "execv", lambda exe, argv: ran.append((exe, argv)) or sys.exit(0))
    with pytest.raises(SystemExit):
        shiftbar_mac.main(["--engine", "run", "2"])
    assert ran == [(str(app_bundle / "cswap"), [str(app_bundle / "cswap"), "run", "2"])]


def test_native_smoke_refuses_unisolated_account_stores(monkeypatch):
    monkeypatch.setattr(sys, "platform", "darwin")
    monkeypatch.delenv("SHIFTBAR_SMOKE_HOME", raising=False)
    with patch("shiftbar.menubar.run") as native:
        with pytest.raises(SystemExit) as failure:
            shiftbar_mac.main(["--native-smoke"])
    assert failure.value.code == 1
    native.assert_not_called()


def test_backend_auto_switch_setting_updates_menu_without_rewriting_backend(monkeypatch, tmp_path):
    from shiftbar.menubar import MenuBarSettings
    monkeypatch.setitem(sys.modules, "rumps", types.SimpleNamespace())
    client = MagicMock()
    client.events = queue.Queue()
    with patch("shiftbar.app.BackendClient", return_value=client):
        extension = shiftbar_mac.MenuExtension()
    extension._last_refresh = time.monotonic()
    extension.snapshot = {"config": {"autoSwitch": True}}
    settings = MenuBarSettings(auto_switch_enabled=False)
    settings.save = MagicMock(wraps=settings.save)
    app = types.SimpleNamespace(settings=settings,
                                settings_file=tmp_path / "menubar_settings.json", take=MagicMock())
    client.events.put({"event": "ui_changed"})
    extension.tick(app)
    assert settings.auto_switch_enabled is True
    assert json.loads((tmp_path / "menubar_settings.json").read_text())["auto_switch_enabled"] is True
    settings.save.assert_called_once()
    client.request.assert_not_called()
    client.events.put({"event": "ui_changed"})
    extension.tick(app)
    settings.save.assert_called_once()  # an unchanged backend snapshot does not churn the file


def test_desktop_settings_offer_only_account_settings():
    class Item:
        def __init__(self, title, callback=None):
            self.title = title
            self.callback = callback
            self.children = []

        def add(self, item):
            self.children.append(item)

    with patch("shiftbar.app.BackendClient", return_value=MagicMock()):
        extension = shiftbar_mac.MenuExtension()
    extension.snapshot = {"config": {"moveWorkflows": True, "agentIssues": 3}}
    menu = extension._desktop_settings(types.SimpleNamespace(MenuItem=Item))
    titles = [item.title for item in menu.children if item is not None]
    assert "Move running workflows" not in titles
    assert "Start 5-hour windows early (Auto-Prime)" in titles
    assert not any("pull request" in t.lower() or "issues" in t.lower() or "approval" in t.lower() for t in titles)


class _Item:
    def __init__(self, title, callback=None):
        self.title = title
        self.callback = callback
        self.children = []
        self.state = 0

    def add(self, item):
        self.children.append(item)


def _browser_extension():
    client = MagicMock()
    with patch("shiftbar.app.BackendClient", return_value=client):
        extension = shiftbar_mac.MenuExtension()
    extension._background = lambda fn: fn()
    extension._refresh = MagicMock()
    extension.browser = {"browser": "chrome-canary",
                         "installed": [{"id": "chrome", "name": "Google Chrome"}, {"id": "chrome-canary", "name": "Google Chrome Canary"}],
                         "profiles": [{"dir": "Default", "name": "a@example.com", "userName": ""},
                                      {"dir": "Profile 2", "name": "Work", "userName": "w@example.com"}],
                         "resolved": {"A@example.com": "Default", "b@example.com": "Profile 2"}}
    return extension, client


def test_browser_settings_offer_installed_browsers_and_save_the_choice():
    extension, client = _browser_extension()
    extension.snapshot = {"config": {"browserFollowsAccount": True}}
    menu = extension._desktop_settings(types.SimpleNamespace(MenuItem=_Item))
    toggles = {item.title: item for item in menu.children if item is not None}
    assert toggles["Open each account's browser profile"].state == 1
    assert toggles["Close the old account's windows"].state == 1  # on by default
    browsers = toggles["Browser to use"].children
    assert [(b.title, b.state) for b in browsers] == [("Google Chrome", 0), ("Google Chrome Canary", 1)]
    browsers[0].callback(None)
    client.request.assert_called_once_with("settings", {"values": {"browser": "chrome"}})
    extension.browser = {}
    menu = extension._desktop_settings(types.SimpleNamespace(MenuItem=_Item))
    assert [b.title for b in next(i for i in menu.children if i is not None and i.title == "Browser to use").children] == ["No supported browser found"]


def test_desktop_settings_follow_the_windows_sections_and_names(monkeypatch, tmp_path):
    """The same sections and words as the Windows settings panel, for the settings macOS has; headers have no action."""
    from shiftbar import launch_agent
    monkeypatch.setattr(launch_agent, "plist_path", lambda label: tmp_path / f"{label}.plist")
    extension, client = _browser_extension()
    extension.snapshot = {"config": {"autoPrime": True}}
    menu = extension._desktop_settings(types.SimpleNamespace(MenuItem=_Item))
    layout = [None if item is None else item.title for item in menu.children]
    assert layout == [
        "Accounts & sessions", "Show what every agent is running", "Let my agents take turns", "Other computers", "Start 5-hour windows early (Auto-Prime)", "Use a folder's assigned account",
        "Restore Remote Control in new terminals", "Terminal start folder…", None,
        "Notifications", "Usage limit alerts", None,
        "Browser", "Open each account's browser profile", "Browser to use", "Close the old account's windows", None,
        "Startup", "Start at login",
    ]
    items = {item.title: item for item in menu.children if item is not None}
    for header in ("Accounts & sessions", "Notifications", "Browser", "Startup"):
        assert items[header].callback is None
    assert items["Start 5-hour windows early (Auto-Prime)"].state == 1
    assert items["Restore Remote Control in new terminals"].state == 1  # on by default
    assert items["Usage limit alerts"].state == 0
    assert items["Start at login"].state == 0  # no LaunchAgent yet
    items["Usage limit alerts"].callback(None)
    client.request.assert_called_once_with("settings", {"values": {"quotaNotifications": True}})


def test_account_browser_profile_menu_marks_auto_or_the_pick_and_saves_overrides():
    extension, client = _browser_extension()
    extension.snapshot = {"config": {"browserFollowsAccount": True, "browserProfiles": {"B@EXAMPLE.COM": "profile 2"}}}
    app = types.SimpleNamespace(snapshot={"accounts": [(1, "a@example.com", True, "", None, None, False),
                                                       (2, "b@example.com", False, "", None, None, False)]})
    menu = extension._account_tools(app, types.SimpleNamespace(MenuItem=_Item))
    first, second = (next(c for c in account.children if c.title == "Browser profile") for account in menu.children[:2])
    assert [(c.title, c.state) for c in first.children] == [("Auto: match email (a@example.com)", 1), ("a@example.com", 0), ("Work · w@example.com", 0)]
    assert [(c.title, c.state) for c in second.children] == [("Auto: match email", 0), ("a@example.com", 0), ("Work · w@example.com", 1)]
    first.children[2].callback(None)
    client.request.assert_called_with("settings", {"values": {"browserProfile": {"email": "a@example.com", "dir": "Profile 2"}}})
    second.children[0].callback(None)
    client.request.assert_called_with("settings", {"values": {"browserProfile": {"email": "b@example.com", "dir": None}}})


def test_account_browser_profile_menu_is_hidden_while_off_or_without_profiles():
    extension, _client = _browser_extension()
    app = types.SimpleNamespace(snapshot={"accounts": [(1, "a@example.com", True, "", None, None, False)]})
    def titles():
        return [c.title for c in extension._account_tools(app, types.SimpleNamespace(MenuItem=_Item)).children[0].children]
    extension.snapshot = {"config": {}}
    assert "Browser profile" not in titles()
    extension.snapshot = {"config": {"browserFollowsAccount": True}}
    assert "Browser profile" in titles()
    extension.browser = {}
    assert "Browser profile" not in titles()


def test_terminal_command_quotes_paths_and_never_uses_shell(monkeypatch, tmp_path):
    monkeypatch.setattr(sys, "platform", "darwin")
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    folder = tmp_path / "a folder's $dir"
    folder.mkdir()
    with patch("shiftbar.app.subprocess.run") as opened:
        script = shiftbar_mac.run_terminal(["/app/My Apps/Shiftbar", "--engine", "run", "2"], cwd=str(folder))
    content = script.read_text()
    assert "exec '/app/My Apps/Shiftbar' --engine run 2" in content
    assert 'rm -- "$0"' in content
    assert "'\"'\"'" in content
    opened.assert_called_once_with(["/usr/bin/open", "-a", "Terminal", str(script)], check=True)


def test_terminal_script_of_an_isolated_instance_stays_in_its_data_folder(monkeypatch, tmp_path):
    monkeypatch.setattr(sys, "platform", "darwin")
    monkeypatch.setattr(Path, "home", lambda: tmp_path / "home")
    monkeypatch.setenv("SHIFTBAR_DATA", str(tmp_path / "iso"))
    with patch("shiftbar.app.subprocess.run"):
        script = shiftbar_mac.run_terminal(["/app/Shiftbar", "--engine", "list"])
    assert script.parent == tmp_path / "iso" / "terminal"
    assert not (tmp_path / "home").exists()


def test_official_login_is_isolated_and_secret_overrides_removed(monkeypatch, temp_home):
    captured = {}
    monkeypatch.setenv("ANTHROPIC_API_KEY", "SYNTHETIC-api-key")
    forgotten = []
    def login(argv, **kwargs):
        if argv[0] == "/usr/bin/security":  # on a Mac: the Keychain item the login left is taken away again
            forgotten.append(argv[1])
            return subprocess.CompletedProcess(argv, 0)
        captured.update(kwargs["env"])
        assert argv == ["/fake/claude", "auth", "login"]
        assert "ANTHROPIC_API_KEY" not in kwargs["env"]
        return subprocess.CompletedProcess(argv, 0)
    with patch("shiftbar.app.shutil.which", return_value="/fake/claude"), \
         patch("shiftbar.app.subprocess.run", side_effect=login), \
         patch.object(engine, "call", return_value="Enrolled synthetic@example.com\n") as enroll:
        assert shiftbar_mac.add_account() == "synthetic@example.com"
    assert captured["CLAUDE_CONFIG_DIR"] == captured["CLAUDE_SECURESTORAGE_CONFIG_DIR"]
    assert not Path(captured["CLAUDE_CONFIG_DIR"]).exists()
    assert enroll.call_args.args == ("enroll", captured["CLAUDE_CONFIG_DIR"])
    assert set(forgotten) <= {"delete-generic-password"} and bool(forgotten) == (sys.platform == "darwin")



def _asked_of_the_engine(monkeypatch):
    asked = []
    monkeypatch.setattr(engine, "call", lambda *args, **how: asked.append(args) or "")
    monkeypatch.setattr(engine, "engine_command", lambda: ["/app/cswap"])
    return asked


def test_folders_and_names_are_changed_by_the_engine(monkeypatch, tmp_path):
    asked = _asked_of_the_engine(monkeypatch)
    extension, _client = _browser_extension()
    extension._guard = lambda fn: fn()
    extension._choose_folder = lambda: str(tmp_path)
    extension._map(None, 2)
    extension._map(None, None)
    for name in ("work", " "):
        extension._input = lambda *_: types.SimpleNamespace(clicked=1, text=name)
        extension._alias(None, 2)
    assert asked == [("map", "2", str(tmp_path)), ("unmap", str(tmp_path)), ("alias", "2", "work"), ("alias", "2", "--unset")]


def test_account_terminal_honors_folder_mapping_and_remote_control_setting(monkeypatch, tmp_path):
    _asked_of_the_engine(monkeypatch)
    extension, _client = _browser_extension()
    extension._guard = lambda fn: fn()
    inside = tmp_path / "project" / "deep"
    inside.mkdir(parents=True)
    extension._choose_folder = lambda: str(inside)
    engine.backup_dir().mkdir(parents=True)
    (engine.backup_dir() / "mappings.json").write_text(json.dumps({"mappings": {str((tmp_path / "project").resolve()): {"email": "a@x"}}}))

    def opened(**config):
        extension.snapshot = {"config": config}
        with patch("shiftbar.app.run_terminal") as terminal:
            extension._claude_terminal(2)
        return terminal.call_args.args[0]
    assert opened(autoProjectAccount=True, preserveRemoteControl=False) == ["/app/cswap", "run"]
    assert opened(autoProjectAccount=False) == ["/app/cswap", "run", "2", "--restore-rc"]
    (engine.backup_dir() / "mappings.json").write_text("{broken")
    assert opened(autoProjectAccount=True, preserveRemoteControl=False) == ["/app/cswap", "run", "2"]


FAKE_ENGINE = r"""
import json, os, sys
args = sys.argv[1:]
if args[0] == "said": print(sys.stdin.readline().strip() == "SYNTHETIC-token")
elif args[0] == "bad": print(json.dumps({"error": {"type": "SwitchError", "message": "No such account."}})); sys.exit(1)
elif args[0] == "loud": print("Error: Claude Code is not signed in.", file=sys.stderr); sys.exit(1)
else: print(json.dumps({"args": args, "color": os.environ.get("NO_COLOR")}))
"""


def test_the_engine_is_asked_and_its_own_words_are_told(monkeypatch):
    monkeypatch.setattr(engine, "engine_command", lambda: [sys.executable, "-c", FAKE_ENGINE])
    assert engine.ask("list") == {"args": ["list", "--json"], "color": "1"}
    assert engine.call("said", "-", said="SYNTHETIC-token\n").strip() == "True"  # through its input, never an argument
    with pytest.raises(ShiftbarError, match="^No such account.$"):
        engine.ask("bad")
    with pytest.raises(ShiftbarError, match="^Claude Code is not signed in.$"):
        engine.call("loud")


def _old_install(home: Path, *, agent: str | None = "com.patch-goblins.menubar") -> Path:
    old = home / "Library" / "Application Support" / "patch-goblins"
    (old / "auto-prime").mkdir(parents=True)
    (old / "settings.json").write_text('{"AutoPrime": true}')
    (old / "auto-prime" / "ledger.json").write_text("{}")
    if agent:
        (home / "Library" / "LaunchAgents").mkdir(parents=True)
        (home / "Library" / "LaunchAgents" / f"{agent}.plist").write_bytes(b"old")
    return old


def _clear_data_env(monkeypatch):
    for prefix in engine.ENV_PREFIXES:
        monkeypatch.delenv(prefix + "DATA", raising=False)


def test_migration_moves_patch_goblins_data_and_login_item(monkeypatch, tmp_path):
    import plistlib
    _clear_data_env(monkeypatch)
    old = _old_install(tmp_path)
    scripts = tmp_path / "Library" / "Application Support" / "Patch Goblins" / "terminal"
    scripts.mkdir(parents=True)
    (scripts / "session-1.command").write_text("#!/bin/bash")
    shiftbar_mac.migrate_from_patch_goblins(tmp_path, running=lambda _: False)
    new = tmp_path / "Library" / "Application Support" / "shiftbar"
    assert not old.exists()
    assert not scripts.parent.exists()  # the old throwaway Terminal scripts are gone
    assert (new / "settings.json").read_text() == '{"AutoPrime": true}'
    assert (new / "auto-prime" / "ledger.json").is_file()
    agents = tmp_path / "Library" / "LaunchAgents"
    assert not (agents / "com.patch-goblins.menubar.plist").exists()
    assert plistlib.loads((agents / "com.shiftbar.app.plist").read_bytes())["Label"] == "com.shiftbar.app"
    shiftbar_mac.migrate_from_patch_goblins(tmp_path, running=lambda _: pytest.fail("nothing left to migrate"))


def test_migration_merges_into_existing_folder_and_keeps_login_off(monkeypatch, tmp_path):
    _clear_data_env(monkeypatch)
    old = _old_install(tmp_path, agent=None)
    new = tmp_path / "Library" / "Application Support" / "shiftbar"
    new.mkdir(parents=True)
    (new / "settings.json").write_text("{}")
    shiftbar_mac.migrate_from_patch_goblins(tmp_path, running=lambda _: False)
    assert (new / "settings.json").read_text() == "{}"  # what Shiftbar already has wins
    assert (new / "auto-prime" / "ledger.json").is_file()
    assert (old / "settings.json").is_file()  # the clash stays behind, untouched
    assert not (tmp_path / "Library" / "LaunchAgents").exists()  # launch at login was off: it stays off


def test_migration_leaves_the_retired_agents_folder_where_git_knows_it(monkeypatch, tmp_path):
    _clear_data_env(monkeypatch)
    old = _old_install(tmp_path, agent=None)
    (old / "agents" / "repo-1").mkdir(parents=True)
    shiftbar_mac.migrate_from_patch_goblins(tmp_path, running=lambda _: False)
    new = tmp_path / "Library" / "Application Support" / "shiftbar"
    assert (new / "settings.json").is_file()
    assert not (new / "agents").exists()
    assert (old / "agents" / "repo-1").is_dir()
    # Only the agents folder left: nothing to carry over, the old app is not even asked about.
    shiftbar_mac.migrate_from_patch_goblins(tmp_path, running=lambda _: pytest.fail("nothing left to migrate"))


def test_migration_refuses_while_patch_goblins_runs(monkeypatch, tmp_path):
    _clear_data_env(monkeypatch)
    old = _old_install(tmp_path, agent="com.patchgoblins.app")
    with pytest.raises(ShiftbarError, match="still running"):
        shiftbar_mac.migrate_from_patch_goblins(tmp_path, running=lambda path: path == old)
    assert (old / "settings.json").is_file()
    assert (tmp_path / "Library" / "LaunchAgents" / "com.patchgoblins.app.plist").exists()
    assert not (tmp_path / "Library" / "Application Support" / "shiftbar").exists()


def test_migration_skips_isolated_instances(monkeypatch, tmp_path):
    _clear_data_env(monkeypatch)
    monkeypatch.setenv("PATCH_GOBLINS_DATA", str(tmp_path / "isolated"))  # the pre-rename variable still isolates
    old = _old_install(tmp_path)
    shiftbar_mac.migrate_from_patch_goblins(tmp_path, running=lambda _: pytest.fail("isolated: never checked"))
    assert old.is_dir()


def test_other_computers_are_added_only_by_a_click_and_a_refusal_is_told(monkeypatch):
    extension, client = _browser_extension()
    extension.computers = {"machines": [{"host": "mini", "name": "Mac mini", "cores": 12}], "found": ["box"]}
    extension._background = lambda fn: fn()
    extension._refresh = lambda: None
    asked = []
    monkeypatch.setattr(extension, "_machines", lambda *args: asked.append(args))
    menu = extension._computers_menu(types.SimpleNamespace(MenuItem=_Item))
    assert [i and i.title for i in menu.children] == ["Mac mini · 12 cores", None, "Connect a computer", None, "Add box over SSH", "Add another over SSH…"] and asked == []
    menu.children[4].callback(None)
    menu.children[0].children[0].callback(None)
    assert asked == [("add", "--", "box"), ("remove", "--", "mini")]

    def refuse(*_):
        raise shiftbar_mac.ShiftbarError("Could not add box.")
    monkeypatch.setattr(extension, "_machines", refuse)
    menu.children[4].callback(None)
    client.events.put.assert_called_once_with({"event": "ui_error", "message": "Could not add box."})


def test_a_click_in_the_panel_switches_only_to_another_account():
    extension, client = _browser_extension()
    extension.snapshot = {"panel": [{"cli": "claude", "accounts": [{"number": 1, "active": True}, {"number": 2, "active": False}]},
                                    {"cli": "codex", "accounts": [{"number": 3, "active": False}]}]}
    extension._background = lambda fn: fn()
    switched, others = [], []
    extension._switch_provider = lambda cli, n: others.append((cli, n))
    app = types.SimpleNamespace(switch=switched.append)
    for about in (("claude", 1), ("claude", 2), ("codex", 3), ("grok", 1)):
        extension.panel_act(app, "account", about)
    assert (switched, others) == ([2], [("codex", 3)])


def test_a_stopped_backend_raises_no_alert_when_the_panel_opens_and_a_restarted_one_hears_that_it_is_open():
    extension, client = _browser_extension()
    client.request.side_effect = ShiftbarError("stopped")
    extension.panel_act(None, "open", True)
    client.events.put.assert_not_called()
    client.request.side_effect = None
    client.request.reset_mock()
    extension.panel = MagicMock()
    client.events.get_nowait.side_effect = [{"event": "ready"}, queue.Empty]
    with patch.dict(sys.modules, {"rumps": MagicMock()}):
        extension.tick(MagicMock())
    client.request.assert_any_call("look", {"on": True})


def test_the_backend_lists_again_after_an_account_was_changed_here(monkeypatch):
    extension, client = _browser_extension()
    extension._last_refresh = 5.0
    monkeypatch.setattr(shiftbar_mac.time, "sleep", lambda _: None)
    client.request.side_effect = [False, True]
    extension.accounts_changed()
    assert client.request.call_count == 2 and extension._last_refresh == 0.0


def test_the_shells_path_is_read_from_among_what_its_start_up_files_print():
    assert shiftbar_mac.read_shell_path("welcome\n<<not it\n<</Users/a/.nvm/bin:/usr/bin>>\nbye") == "/Users/a/.nvm/bin:/usr/bin"
    assert shiftbar_mac.read_shell_path("<</Users/a/.bun/bin /usr/bin>>") == "/Users/a/.bun/bin:/usr/bin"  # fish
    assert shiftbar_mac.read_shell_path("nothing") == ""


def test_someone_without_claude_code_sees_their_own_account_in_the_menu_bar():
    from shiftbar import menubar
    extension, _ = _browser_extension()
    assert extension.other_account() is None
    extension.snapshot = {"panel": [{"cli": "codex", "accounts": [
        {"name": "spare", "active": False, "meters": []}, {"name": "me", "active": True, "meters": [{"kind": "5h", "pct": None}, {"kind": "wk", "pct": 41.4}]}]}]}
    name, used = extension.other_account()
    assert menubar.other_title(name, used, menubar.MenuBarSettings(title_pct="both")) == "\u21c4 me \u00b7 41%"


def test_the_setup_is_drawn_as_the_backend_says_it_and_its_buttons_go_back_to_it(monkeypatch):
    extension, client = _browser_extension()
    extension._background = lambda fn: fn()
    extension._refresh = MagicMock()
    extension.panel = panel = MagicMock()
    pressed = lambda: client.request.call_args.args
    extension.connect_computer()
    assert pressed() == ("setup", {"press": "another"})
    view = {"clis": None, "now": {"title": "Which are yours?", "note": "", "rows": [], "holds": True}}
    extension._asked(view)
    assert extension.panel_state()["setup"] == view and panel.held is True  # it stays open: the person is at the other computer
    extension.panel_act(None, "setup", "same:123 456")
    assert pressed() == ("setup", {"press": "same:123 456"})
    extension.panel_act(None, "open", False)  # closed: nobody is left to compare numbers
    assert pressed() == ("setup", {"press": "leave"})
    extension._asked(None)
    assert panel.held is False and extension.panel_state()["setup"] == {}


def test_starting_with_the_mac_is_turned_on_by_the_setup_but_not_by_a_copy_that_runs_beside(monkeypatch, tmp_path):
    from shiftbar import launch_agent
    extension, _ = _browser_extension()
    extension._guard = lambda fn: fn()
    file = tmp_path / "agents" / "shiftbar.plist"
    monkeypatch.setattr(launch_agent, "plist_path", lambda *a: file)
    monkeypatch.setattr(launch_agent, "log_paths", lambda *a: (tmp_path / "logs" / "out", tmp_path / "logs" / "err"))
    monkeypatch.setattr(launch_agent, "service_target", lambda *a: "gui/0/test")
    monkeypatch.setattr(launch_agent, "build_plist", lambda *a: b"plist")
    monkeypatch.setattr(shiftbar_mac.subprocess, "run", MagicMock())
    monkeypatch.setenv("SHIFTBAR_DATA", str(tmp_path))
    extension._starts(True)
    assert not file.exists()
    monkeypatch.delenv("SHIFTBAR_DATA")
    extension._starts(True)
    assert file.read_bytes() == b"plist"
    extension._starts(False)
    extension._starts(False)  # it is off already
    assert not file.exists()
    extension.toggle_login()
    assert file.exists()
