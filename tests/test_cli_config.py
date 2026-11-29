"""`cswap config` against a throwaway store, plus the list/status/map/alias commands against a real roster."""

from __future__ import annotations

import json
import sys

import pytest

from claude_swap import cli
from claude_swap.paths import get_backup_root
from tests._switcher_rig import Rig


@pytest.fixture(autouse=True)
def quiet_process(monkeypatch):
    monkeypatch.setattr(cli, "_prepare_process", lambda: None)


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


def test_list_json_has_the_shape_the_tray_reads(run):
    code, out, _ = run("config", "--json")
    doc = json.loads(out)
    assert code == 0 and doc["schemaVersion"] == 1 and doc["path"].endswith("settings.json")
    by_key = {row["key"]: row for row in doc["settings"]}
    assert by_key["autoswitch.threshold"] == {"key": "autoswitch.threshold", "value": 90.0, "isSet": False}
    assert by_key["autoswitch.model"]["value"] is None
    assert len(by_key) == 10 and "ui.theme" in by_key


def test_set_get_unset_round_trip(run):
    assert run("config", "set", "autoswitch.switchBufferSeconds", "30")[1].strip() == "autoswitch.switchBufferSeconds = 30"
    assert run("config", "get", "autoswitch.switchBufferSeconds")[1].strip() == "30"
    got = json.loads(run("config", "get", "autoswitch.switchBufferSeconds", "--json")[1])
    assert got == {"schemaVersion": 1, "key": "autoswitch.switchBufferSeconds", "value": 30, "isSet": True}
    assert json.loads(run("config", "--json", "get", "autoswitch.switchBufferSeconds")[1])["value"] == 30  # flag before the verb
    assert run("config", "unset", "autoswitch.switchBufferSeconds")[1].strip() == "autoswitch.switchBufferSeconds unset (default: 0)"
    code, out, err = run("config", "unset", "autoswitch.switchBufferSeconds")
    assert code == 0 and out == "" and "not set; nothing to do" in err


def test_list_marks_defaults_and_pads_columns(run):
    run("config", "set", "autoswitch.threshold", "75")
    lines = run("config", "list")[1].splitlines()
    set_line = next(line for line in lines if line.startswith("autoswitch.threshold "))
    default_line = next(line for line in lines if line.startswith("autoswitch.strategy "))
    assert "(default)" not in set_line and set_line.split() == ["autoswitch.threshold", "75"]
    assert default_line.split() == ["autoswitch.strategy", "best", "(default)"]
    assert run("config")[1] == run("config", "list")[1]  # bare means list


def test_path(run):
    assert run("config", "path")[1].strip() == str(get_backup_root() / "settings.json")


@pytest.mark.parametrize("argv", [["set", "autoswitch.threshold", "10"], ["set", "nope.key", "1"], ["get", "nope.key"],
                                  ["set", "ui.theme", "purple"], ["set", "autoswitch.model", " "]])
def test_strict_validation_is_an_engine_error(run, argv):
    code, out, err = run("config", *argv)
    assert code == 1 and err.startswith("Error: ") and out == ""


def test_json_mode_error_is_the_envelope(run):
    code, out, err = run("config", "get", "nope.key", "--json")
    assert code == 1 and err == "" and json.loads(out)["error"]["message"].startswith("Unknown setting")


# ---------------------------------------------------------------- real roster

@pytest.fixture
def rig(temp_home):
    rig = Rig(temp_home)
    rig.seed(1, "a@example.com")
    rig.seed(2, "b@example.com")
    return rig


def test_alias_and_map_lines_against_a_real_roster(run, rig, tmp_path):
    assert run("alias", "1", "Work")[1].strip() == "Set alias 'work' for Account 1"
    assert run("alias")[1].splitlines() == ["Aliases:", "  1: work (a@example.com)"]
    folder = tmp_path / "proj"
    folder.mkdir()
    out = run("map", "work", str(folder))[1]
    assert out.startswith("Mapped ") and out.rstrip().endswith("→ Account-1 (a@example.com)")
    assert "Account-1" in run("map")[1] or "1: a@example.com" in run("map")[1]
    assert run("unmap", str(folder))[1].startswith("Unmapped ")
    assert run("unmap", str(folder))[1].startswith("No mapping for ")
    assert run("alias", "work", "--unset")[1].strip() == "Removed alias for Account 1"


def test_unclaimed_and_unknown_account(run, rig):
    assert run("unclaimed")[1].strip() == "No unclaimed credential entries"
    code, _, err = run("unclaimed", "--purge", "ghost")
    assert code == 1 and "no unclaimed entry ghost" in err
    code, _, err = run("remove", "9")
    assert code == 1 and err.startswith("Error: ")
