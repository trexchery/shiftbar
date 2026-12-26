"""Command routing, validation, JSON/exit-code contract of `cli.main`. The switcher is a mock; nothing touches a store."""

from __future__ import annotations

import json
import os
import sys
import types
from unittest.mock import MagicMock

import pytest

from claude_swap import cli
from claude_swap.exceptions import ClaudeSwitchError, SwitchError


@pytest.fixture(autouse=True)
def quiet_process(monkeypatch):
    monkeypatch.setattr(cli, "_prepare_process", lambda: None)
    monkeypatch.setattr("claude_swap.session.SessionManager.seal_idle_profiles", lambda self: None)


@pytest.fixture
def sw(monkeypatch):
    mock = MagicMock()
    for name in ("list_accounts", "status", "switch", "switch_to"):  # payload-returning calls print JSON when given one
        getattr(mock, name).return_value = None
    monkeypatch.setattr(cli, "_switcher", lambda args: mock)
    return mock


@pytest.fixture
def recorded(monkeypatch):
    """`switch_recorded` calls: (manual,) per call; the wrapped action still runs."""
    calls = []

    def fake(switcher, run, manual, state_path=None):
        calls.append(manual)
        return run()

    monkeypatch.setattr("claude_swap.autoswitch.switch_recorded", fake)
    return calls


@pytest.fixture
def run(monkeypatch, capsys):
    def invoke(*argv):
        monkeypatch.setattr(sys, "argv", ["cswap", *argv])
        code = 0
        try:
            cli.main()
        except SystemExit as exc:
            code = exc.code if isinstance(exc.code, int) else (0 if exc.code is None else 1)
        out, err = capsys.readouterr()
        return code, out, err

    return invoke


# ---------------------------------------------------------------- entry and dispatch order

def test_version(run):
    code, out, _ = run("--version")
    assert (code, out.strip()) == (0, f"cswap {cli.__version__}")


def test_no_command_is_a_usage_error_without_a_terminal(run, monkeypatch):
    monkeypatch.setattr(cli, "_interactive", lambda: False)
    code, out, err = run()
    assert code == 2 and "no command given" in err and out == ""


def test_bare_command_on_a_terminal_opens_the_tui(run, monkeypatch, sw):
    calls = []
    monkeypatch.setattr(cli, "_interactive", lambda: True)
    monkeypatch.setitem(sys.modules, "claude_swap.tui", types.SimpleNamespace(run=lambda s, **kw: calls.append(kw) or 4))
    assert run()[0] == 4 and calls == [{}]
    assert run("watch")[0] == 4 and calls[-1] == {"start": "watch"}


@pytest.mark.parametrize("word, module", [("codex", "codex"), ("grok", "grok"), ("agy", "antigravity")])
def test_provider_subtrees_dispatch_before_anything_else(run, monkeypatch, word, module):
    seen = []
    monkeypatch.setattr("claude_swap.providers._auto.main", lambda mod, rest: seen.append((mod.__name__, rest)) or 7)
    monkeypatch.setattr(cli, "_setup_theme", lambda argv: pytest.fail("theme probe before a provider"))
    assert run(word, "list", "--json")[0] == 7
    assert seen == [(f"claude_swap.providers.{module}", ["list", "--json"])]


@pytest.mark.parametrize("word, module", [("handoff", "handoff"), ("transplant", "transplant"), ("stats-sync", "stats_merge"), ("check", "turns")])
def test_module_commands_exit_with_their_code(run, monkeypatch, word, module):
    seen = []
    monkeypatch.setattr(f"claude_swap.{module}.main", lambda rest: seen.append(rest) or 3)
    assert run(word, "--json")[0] == 3 and seen == [["--json"]]


def test_run_passes_everything_after_the_separator_untouched(run, monkeypatch):
    seen = []
    monkeypatch.setattr("claude_swap.session.run_command", lambda rest, factory: seen.append((rest, factory)))
    monkeypatch.setattr(cli, "_setup_theme", lambda argv: None)
    run("run", "2", "--restore-rc", "--", "--resume", "-x", "it's")
    assert seen[0][0] == ["2", "--restore-rc", "--", "--resume", "-x", "it's"]


def test_run_never_probes_the_terminal_theme(monkeypatch):
    from claude_swap import appearance, printer

    monkeypatch.setattr(printer, "colors_enabled", lambda: True)
    monkeypatch.setattr(appearance, "detect_terminal_theme", lambda: pytest.fail("probed"))
    cli._setup_theme(["run", "2"])


def test_auto_exit_code_is_the_engines(run, monkeypatch):
    seen = []
    monkeypatch.setattr("claude_swap.autoswitch.run_auto", lambda rest: seen.append(rest) or 3)
    assert run("auto", "--once", "--json")[0] == 3 and seen == [["--once", "--json"]]


def test_help_lists_the_surface(run):
    code, out, _ = run("help")
    assert code == 0 and "Multi-Account Switcher for Claude Code" in out
    assert "ls=list  rm=remove  update=upgrade" in out
    for word in ("list", "switch", "run", "auto", "config", "import-usage", "stats-sync", "menubar", "purge"):
        assert f"  {word}" in out


def test_root_is_refused_except_for_upgrade(run, monkeypatch, sw):
    monkeypatch.setattr("os.geteuid", lambda: 0, raising=False)
    monkeypatch.setattr("claude_swap.update_check.run_upgrade", lambda: 0)
    code, _, err = run("list")
    assert code == 1 and "Do not run this script as root" in err
    assert run("upgrade")[0] == 0


# ---------------------------------------------------------------- verbs and aliases

@pytest.mark.parametrize("argv, method, expected", [
    (["list", "--json", "--refresh"], "list_accounts", dict(show_token_status=False, json_output=True)),
    (["ls", "--token-status"], "list_accounts", dict(show_token_status=True, json_output=False)),
    (["status", "--json"], "status", dict(json_output=True)),
    (["add", "--slot", "3", "--alias", "work"], "add_account", dict(slot=3, alias="work")),
    (["add-token", "-", "--email", "a@example.com"], "add_account_from_token", dict(email="a@example.com", slot=None)),
])
def test_keyword_verbs(run, sw, argv, method, expected):
    code, _, _ = run(*argv)
    assert code == 0
    getattr(sw, method).assert_called_once()
    assert getattr(sw, method).call_args.kwargs == expected


@pytest.mark.parametrize("argv, method, args", [
    (["remove", "2"], "remove_account", ("2",)),
    (["rm", "work"], "remove_account", ("work",)),
    (["disable", "2"], "set_account_disabled", ("2", True)),
    (["enable", "2"], "set_account_disabled", ("2", False)),
    (["swap", "1", "2"], "swap_accounts", ("1", "2")),
    (["move", "1", "3"], "move_account", ("1", "3")),
    (["purge"], "purge", ()),
])
def test_positional_verbs(run, sw, argv, method, args):
    assert run(*argv)[0] == 0
    getattr(sw, method).assert_called_once_with(*args)


def test_list_sets_the_refresh_flag(run, sw):
    sw.list_accounts.return_value = None
    run("list", "--refresh")
    assert sw.force_usage_refresh is True


def test_transfer_commands(run, sw, monkeypatch):
    calls = []
    for name in ("export_accounts", "import_accounts", "import_usage"):
        monkeypatch.setattr(f"claude_swap.transfer.{name}", lambda *a, _n=name, **k: calls.append((_n, a[1:], k)))
    run("export", "out.json", "--account", "1", "--full")
    run("import", "in.json", "--force")
    run("import-usage", "-", "--hold", "30")
    run("import-usage", "-")
    assert calls == [("export_accounts", ("out.json",), dict(account="1", full=True)),
                     ("import_accounts", ("in.json",), dict(force=True)),
                     ("import_usage", ("-",), dict(hold_s=30.0)),
                     ("import_usage", ("-",), dict(hold_s=None))]


def test_update_alias_routes_to_upgrade(run, monkeypatch):
    monkeypatch.setattr("claude_swap.update_check.run_upgrade", lambda: print("Shiftbar 1 is up to date.") or 0)
    assert "up to date" in run("update")[1]


def test_unclaimed_unknown_id_exits_1(run, sw):
    sw.unclaimed.return_value = False
    assert run("unclaimed", "--purge", "nope")[0] == 1
    sw.unclaimed.assert_called_once_with("nope")


def test_enroll_prints_the_email_and_refuses_in_a_session_shell(run, sw, monkeypatch):
    monkeypatch.setattr("claude_swap.enroll.enroll", lambda switcher, directory: "a@example.com")
    assert run("enroll", "somewhere")[1].strip() == "Enrolled a@example.com"
    sw._refuse_session_shell.side_effect = SwitchError("inside a session")
    code, _, err = run("enroll", "somewhere")
    assert code == 1 and "inside a session" in err


# ---------------------------------------------------------------- map / unmap / alias

def test_map_lists_with_no_account_and_maps_cwd_by_default(run, sw, tmp_path, monkeypatch):
    from claude_swap.mappings import normalize_path

    run("map")
    sw.list_mappings.assert_called_once_with()
    monkeypatch.chdir(tmp_path)
    run("map", "2")
    sw.map_directory.assert_called_with(normalize_path(tmp_path), "2")
    run("map", "work", str(tmp_path / "x"))
    sw.map_directory.assert_called_with(normalize_path(tmp_path / "x"), "work")
    run("unmap", str(tmp_path / "x"))
    sw.unmap_directory.assert_called_with(normalize_path(tmp_path / "x"))


def test_alias_round_trip_lines(run, sw):
    sw.list_aliases.return_value = []
    assert run("alias")[1].strip() == "No aliases set"
    sw.list_aliases.return_value = [("2", "work", "b@example.com")]
    assert run("alias")[1].splitlines() == ["Aliases:", "  2: work (b@example.com)"]
    sw.set_alias.return_value = ("2", "work")
    assert run("alias", "2", "Work")[1].strip() == "Set alias 'work' for Account 2"
    sw.unset_alias.return_value = "2"
    assert run("alias", "2", "--unset")[1].strip() == "Removed alias for Account 2"


# ---------------------------------------------------------------- validation: usage errors exit 2

@pytest.mark.parametrize("argv", [
    ["bogus"], ["list", "--json", "--token-status"], ["list", "--strategy", "best"], ["status", "--token-status"],
    ["switch", "--model", "opus"], ["switch", "2", "--strategy", "best"], ["switch", "--auto"], ["switch", "--force"],
    ["add", "--email", "a@example.com"], ["add-token", "--alias", "x"], ["export", "p", "--force"], ["import", "p", "--full"],
    ["import-usage", "p", "--hold", "-1"], ["import-usage", "p", "--hold", "nan"], ["import-usage", "p", "--hold", "x"],
    ["alias", "--unset"], ["alias", "2"], ["alias", "2", "x", "--unset"], ["list", "--install-service"],
    ["menubar", "--install-service", "--service-status"], ["config", "set", "ui.theme", "dark", "--json"],
    ["config", "get"], ["config", "frobnicate"], ["swap", "1"],
])
def test_usage_errors_exit_2(run, sw, argv):
    code, out, err = run(*argv)
    assert code == 2 and out == "" and "error:" in err


# ---------------------------------------------------------------- switch

def test_switch_rotation_is_manual_and_recorded(run, sw, recorded):
    sw.switch.return_value = None
    assert run("switch")[0] == 0
    sw.switch.assert_called_once_with(None, json_output=False, models=(), model_source=None)
    assert recorded == [True]


def test_switch_target_prints_the_payload_indented(run, sw, recorded):
    payload = {"schemaVersion": 1, "reason": "switched"}
    sw.switch_to.return_value = payload
    code, out, _ = run("switch", "2", "--json", "--exclusive")
    assert code == 0 and out == json.dumps(payload, indent=2) + "\n"
    sw.switch_to.assert_called_once_with("2", json_output=True, force=False, exclusive=True)


def test_switch_auto_is_not_a_manual_choice(run, sw, recorded):
    sw.switch_to.return_value = None
    run("switch", "work", "--auto")
    assert recorded == [False]


def test_switch_best_reports_the_models_it_counted(run, sw, recorded):
    sw.switch.return_value = {"schemaVersion": 1}
    out = json.loads(run("switch", "--strategy", "best", "--model", "Opus, Sonnet", "--json")[1])
    assert out["models"] == ["Opus", "Sonnet"] and out["modelSource"] == "cli"
    assert sw.switch.call_args.kwargs["models"] == ("Opus", "Sonnet")


def test_switch_best_falls_back_to_the_saved_model_setting(run, sw, recorded):
    from claude_swap import settings
    from claude_swap.paths import get_backup_root

    settings.set_setting(get_backup_root(), "autoswitch.model", "all")
    sw.switch.return_value = {"schemaVersion": 1}
    out = json.loads(run("switch", "--strategy", "best", "--json")[1])
    assert out["models"] == ["all"] and out["modelSource"] == "autoswitch.model"
    sw.switch.return_value = {"schemaVersion": 1}
    assert "models" not in json.loads(run("switch", "--json")[1])  # plain rotation never counts models


# ---------------------------------------------------------------- errors, exit codes, Ctrl-C

def test_json_error_goes_to_stdout_as_the_envelope(run, sw):
    sw.status.side_effect = ClaudeSwitchError("boom")
    code, out, err = run("status", "--json")
    assert code == 1 and err == ""
    assert json.loads(out) == {"schemaVersion": 1, "error": {"type": "ClaudeSwitchError", "message": "boom"}}


def test_human_error_is_one_stderr_line(run, sw):
    sw.status.side_effect = ClaudeSwitchError("boom")
    code, out, err = run("status")
    assert (code, out, err.strip()) == (1, "", "Error: boom")


@pytest.mark.parametrize("argv, stream, text", [
    (["status"], "out", "Operation cancelled"),
    (["status", "--json"], "err", "Operation cancelled"),
    (["upgrade"], "out", "Upgrade cancelled"),
])
def test_ctrl_c(run, sw, monkeypatch, argv, stream, text):
    sw.status.side_effect = KeyboardInterrupt
    monkeypatch.setattr("claude_swap.update_check.run_upgrade", lambda: (_ for _ in ()).throw(KeyboardInterrupt()))
    code, out, err = run(*argv)
    assert code == 130 and text in (out if stream == "out" else err)


def test_program_name_comes_from_argv0(monkeypatch):
    for typed, expected in ((os.path.join("x", "claude-swap.exe"), "claude-swap"), ("/u/bin/cswap", "cswap"), ("__main__.py", "cswap"),
                            ("python", "cswap"), ("", "cswap")):
        monkeypatch.setattr(sys, "argv", [typed])
        assert cli._prog() == expected


# ---------------------------------------------------------------- menubar service flags

def test_menubar_is_macos_only(run, sw, monkeypatch):
    monkeypatch.setattr(sys, "platform", "win32")
    code, _, err = run("menubar", "--service-status")
    assert code == 1 and "only available on macOS" in err


def test_menubar_service_flags_on_macos(run, sw, monkeypatch):
    monkeypatch.setattr(sys, "platform", "darwin")
    la = types.SimpleNamespace(
        install=lambda: {"label": "L", "plist": "/p.plist", "stdout_log": "/o", "stderr_log": "/e"},
        uninstall=lambda: {"label": "L", "was_loaded": False, "removed_plist": False},
        status=lambda: {"label": "L", "installed": True, "loaded": True, "state": "running", "pid": 12, "plist": "/p.plist"})
    monkeypatch.setattr("claude_swap.launch_agent.install", la.install)
    monkeypatch.setattr("claude_swap.launch_agent.uninstall", la.uninstall)
    monkeypatch.setattr("claude_swap.launch_agent.status", la.status)
    monkeypatch.setitem(sys.modules, "claude_swap.menubar", types.SimpleNamespace(framework_build_warning=lambda: None))
    assert run("menubar", "--install-service")[1].splitlines()[:3] == [
        "Menu bar service installed (L).", "  plist: /p.plist", "  logs:  /e"]
    assert run("menubar", "--uninstall-service")[1].strip() == "Menu bar service was not installed."
    assert run("menubar", "--service-status")[1].splitlines()[:2] == ["Menu bar service: running (pid 12)", "  plist: /p.plist"]
