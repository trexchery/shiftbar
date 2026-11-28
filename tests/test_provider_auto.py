"""Shared provider auto-switch: a fake engine, no credentials, no network."""

from __future__ import annotations

import json
from types import SimpleNamespace

import pytest

from claude_swap.providers import _auto


def row(n, pct=None, active=False, status="ok", reset="2026-12-01T10:00:00+00:00", weekly=None, scoped=None):
    usage = None
    if pct is not None:
        usage = {"fiveHour": {"pct": pct, "resetsAt": reset}}
        if weekly is not None:
            usage["sevenDay"] = {"pct": weekly, "resetsAt": reset}
        if scoped is not None:
            usage["scoped"] = [{"name": "Monthly limit", "pct": scoped, "resetsAt": reset}]
    return {"number": n, "email": f"u{n}@example.com", "active": active,
            "usageStatus": status if usage or status != "ok" else "unavailable", "usage": usage}


class Fake:
    """An engine with the surface `_auto` needs: main, cmd_list, cmd_switch, store_dir."""

    def __init__(self, tmp_path, rows):
        self.rows, self.dir, self.switched = rows, tmp_path / "store", []

    def store_dir(self):
        return self.dir

    def cmd_list(self, refresh):
        return {"schemaVersion": 1, "accounts": [dict(r) for r in self.rows]}

    def cmd_switch(self, n):
        self.switched.append(n)
        return {"switched": True, "to": {"number": n, "email": f"u{n}@example.com"}}

    def main(self, argv):
        if argv[0] == "list":
            print(json.dumps(self.cmd_list(False)))
        elif argv[0] == "switch":
            print(json.dumps(self.cmd_switch(int(argv[1]))))
        elif argv[0] == "remove":
            print(json.dumps({"removed": {"number": int(argv[1]), "email": "x"}}))
        else:
            print("ran " + " ".join(argv))
        return 0


def decide(rows, **kw):
    return _auto.decide(rows, kw.pop("threshold", 95), kw.pop("hysteresis", 10), **kw)


def test_stays_while_the_active_account_has_room():
    assert decide([row(1, 94, active=True), row(2, 0)]) == {"event": "no-switch", "reason": "below-threshold"}


def test_leaves_at_the_line_for_the_account_with_most_room():
    e = decide([row(1, 96, active=True), row(2, 40), row(3, 12), row(4, 12)])
    assert e["event"] == "switch" and e["to"]["number"] == 3 and e["from"]["number"] == 1 and e["trigger"] == "threshold"
    assert decide([row(1, 100, active=True), row(2, 40)])["trigger"] == "at-limit"


def test_every_window_counts():
    assert decide([row(1, 10, active=True, weekly=97), row(2, 5)])["event"] == "switch"
    assert decide([row(1, 10, active=True, scoped=99), row(2, 5, scoped=90)])["event"] == "all-exhausted"


def test_target_must_sit_hysteresis_below_the_line():
    e = decide([row(1, 96, active=True), row(2, 86, reset="2026-12-01T12:00:00+00:00")])
    assert e["event"] == "all-exhausted" and e["earliestResetAt"].startswith("2026-12-01T10:00")


def test_excluded_and_unread_accounts_are_never_chosen():
    rows = [row(1, 99, active=True), row(2, 0), row(3, status="token_expired"), row(4, status="api_key"), row(5, status="no_credentials")]
    assert decide(rows)["to"]["number"] == 2
    assert decide(rows, disabled={2})["event"] == "all-exhausted"


def test_hand_picked_account_stays_until_it_runs_out():
    rows = [row(1, 97, active=True), row(2, 0)]
    assert decide(rows, pin=1) == {"event": "no-switch", "reason": "manual-pin"}
    assert decide([row(1, 100, active=True), row(2, 0)], pin=1)["event"] == "switch"
    assert decide(rows, pin=2)["event"] == "switch"


def test_unknown_usage_or_no_active_account_never_moves():
    assert decide([row(1, active=True), row(2, 0)])["reason"] == "usage-unknown"
    assert decide([row(1, 99), row(2, 0)])["reason"] == "no-active-account"


def test_auto_switches_and_ends_the_hold(tmp_path, capsys):
    fake = Fake(tmp_path, [row(1, 100, active=True), row(2, 3)])
    assert _auto.main(fake, ["switch", "1"]) == 0  # by hand: held
    assert _auto.load_state(fake)["manualPin"] == 1
    fake.switched.clear()
    capsys.readouterr()
    assert _auto.main(fake, ["auto", "--threshold", "95", "--hysteresis", "10", "--json"]) == 0
    event = json.loads(capsys.readouterr().out)
    assert event["event"] == "switch" and event["to"] == {"number": 2, "email": "u2@example.com"}
    assert fake.switched == [2] and "manualPin" not in _auto.load_state(fake)


def test_auto_dry_run_no_op_and_error(tmp_path, capsys):
    fake = Fake(tmp_path, [row(1, 99, active=True), row(2, 3)])
    assert _auto.main(fake, ["auto", "--threshold", "95", "--dry-run", "--json"]) == 2
    assert json.loads(capsys.readouterr().out)["dryRun"] is True and fake.switched == []
    fake.rows = [row(1, 10, active=True), row(2, 3)]
    assert _auto.main(fake, ["auto", "--threshold", "95", "--json"]) == 2
    assert json.loads(capsys.readouterr().out)["reason"] == "below-threshold"

    def boom(n):
        raise OSError("login file is locked")

    fake.rows, fake.cmd_switch = [row(1, 99, active=True), row(2, 3)], boom
    assert _auto.main(fake, ["auto", "--threshold", "95", "--json"]) == 3
    assert json.loads(capsys.readouterr().out) == {"event": "error", "message": "OSError: login file is locked"}


def test_disable_marks_list_rows_and_remove_forgets(tmp_path, capsys):
    fake = Fake(tmp_path, [row(1, 99, active=True), row(2, 3)])
    assert _auto.main(fake, ["disable", "2", "--json"]) == 0
    capsys.readouterr()
    assert _auto.main(fake, ["list", "--json"]) == 0
    rows = json.loads(capsys.readouterr().out)["accounts"]
    assert rows[1]["disabled"] is True and "disabled" not in rows[0]
    assert _auto.main(fake, ["auto", "--threshold", "95", "--json"]) == 2
    assert json.loads(capsys.readouterr().out)["event"] == "all-exhausted"
    assert _auto.main(fake, ["remove", "2", "--json"]) == 0
    assert _auto.load_state(fake)["disabled"] == []
    assert _auto.main(fake, ["disable", "x"]) == 1


def test_account_held_by_a_live_run_is_never_switched_to(tmp_path, capsys):
    import os

    fake = Fake(tmp_path, [row(1, 99, active=True), row(2, 3), row(3, 50)])
    home = fake.dir / "homes" / "2"
    home.mkdir(parents=True)
    (home / ".pid").write_text(str(os.getpid()))
    assert _auto.main(fake, ["auto", "--threshold", "95", "--json"]) == 0
    assert json.loads(capsys.readouterr().out)["to"]["number"] == 3


def test_other_commands_pass_through_untouched(tmp_path, capsys):
    assert _auto.main(Fake(tmp_path, []), ["run", "3"]) == 0
    assert capsys.readouterr().out == "ran run 3\n"


@pytest.mark.parametrize("name", ["codex", "grok"])
def test_real_engines_expose_the_surface(name):
    import importlib

    mod = importlib.import_module(f"claude_swap.providers.{name}")
    assert all(callable(getattr(mod, f)) for f in ("main", "cmd_list", "cmd_switch", "store_dir"))
