"""cswap <provider> stops: sessions stopped at a usage limit, from synthetic CLI records only."""

from __future__ import annotations

import json
import os
import time
from datetime import datetime, timezone

from claude_swap.providers import _stops

NOW = datetime(2026, 11, 28, 22, 0, 0, tzinfo=timezone.utc).timestamp()


def _iso(ts: float) -> str:
    return datetime.fromtimestamp(ts, timezone.utc).isoformat().replace("+00:00", "Z")


def _touch(path, ts=NOW - 60):
    os.utime(path, (ts, ts))


# -- Codex ---------------------------------------------------------------------

def _rollout(tmp_path, monkeypatch, lines):
    monkeypatch.setenv("CODEX_HOME", str(tmp_path / "codex"))
    d = tmp_path / "codex" / "sessions" / "2026" / "11" / "28"
    d.mkdir(parents=True)
    f = d / "rollout-2026-11-28T20-00-00-sess1.jsonl"
    meta = {"timestamp": _iso(NOW - 3600), "type": "session_meta",
            "payload": {"session_id": "sess-1", "cwd": "C:\\work\\proj"}}
    f.write_text("\n".join(json.dumps(x) for x in [meta, *lines]) + "\n", encoding="utf-8")
    _touch(f)
    return f


def _limit(ts):
    return {"timestamp": _iso(ts), "type": "event_msg", "payload": {
        "type": "task_complete", "error": {"message": "Your workspace is out of credits.", "codex_error_info": "usage_limit_exceeded"}}}


def test_codex_stop_found_and_dead_when_no_cli_runs(tmp_path, monkeypatch):
    f = _rollout(tmp_path, monkeypatch, [_limit(NOW - 120)])
    stops = _stops.scan_codex(now=NOW, cmdlines=lambda: [])
    assert [(s["sessionId"], s["cwd"], s["live"], s["transcript"]) for s in stops] == [("sess-1", "C:\\work\\proj", False, str(f))]


def test_codex_stop_live_when_a_cli_names_it_unknown_otherwise(tmp_path, monkeypatch):
    _rollout(tmp_path, monkeypatch, [_limit(NOW - 120)])
    assert _stops.scan_codex(now=NOW, cmdlines=lambda: ["codex resume sess-1"])[0]["live"] is True
    assert _stops.scan_codex(now=NOW, cmdlines=lambda: ["codex"])[0]["live"] is None
    assert _stops.scan_codex(now=NOW, cmdlines=lambda: None)[0]["live"] is None


def test_codex_stop_cleared_by_a_later_turn(tmp_path, monkeypatch):
    later = {"timestamp": _iso(NOW - 60), "type": "event_msg", "payload": {"type": "user_message", "message": "go on"}}
    _rollout(tmp_path, monkeypatch, [_limit(NOW - 120), later])
    assert _stops.scan_codex(now=NOW, cmdlines=lambda: []) == []


def test_codex_old_stop_skips_the_process_listing(tmp_path, monkeypatch):
    _rollout(tmp_path, monkeypatch, [_limit(NOW - 7200)])

    def boom():
        raise AssertionError("listing processes is only for stops the tray may act on")

    stops = _stops.scan_codex(now=NOW, cmdlines=boom, since=NOW - 600)
    assert len(stops) == 1 and stops[0]["live"] is None


# -- Grok ----------------------------------------------------------------------

def _grok(tmp_path, monkeypatch, records):
    monkeypatch.setenv("GROK_HOME", str(tmp_path / "grok"))
    logs = tmp_path / "grok" / "logs"
    logs.mkdir(parents=True)
    (logs / "unified.jsonl").write_text("\n".join(json.dumps(r) for r in records) + "\n", encoding="utf-8")
    sdir = tmp_path / "grok" / "sessions" / "C%3A%5Cwork%5Cg" / "gsid"
    sdir.mkdir(parents=True)
    (sdir / "chat_history.jsonl").write_text("{}\n", encoding="utf-8")


def _fail(ts):
    return {"ts": _iso(ts), "lvl": "error", "sid": "gsid", "pid": 4242, "msg": "shell.turn.inference_failed",
            "ctx": {"status_code": 402, "message": "API error (status 402 Payment Required): Grok Build usage balance exhausted"}}


def test_grok_stop_with_pid_liveness_and_cwd_from_session_dir(tmp_path, monkeypatch):
    _grok(tmp_path, monkeypatch, [_fail(NOW - 100)])
    alive = _stops.scan_grok(now=NOW, alive=lambda pid: True)
    dead = _stops.scan_grok(now=NOW, alive=lambda pid: False)
    assert alive[0]["live"] is True and dead[0]["live"] is False
    assert dead[0]["cwd"] == "C:\\work\\g" and dead[0]["transcript"].endswith("chat_history.jsonl")


def test_grok_stop_cleared_by_a_later_successful_turn(tmp_path, monkeypatch):
    ok = {"ts": _iso(NOW - 50), "lvl": "info", "sid": "gsid", "pid": 4242, "msg": "shell.turn.inference_done", "ctx": {}}
    _grok(tmp_path, monkeypatch, [_fail(NOW - 100), ok])
    assert _stops.scan_grok(now=NOW, alive=lambda pid: False) == []


# -- Antigravity ---------------------------------------------------------------

def _agy(tmp_path, monkeypatch, text):
    monkeypatch.setattr(_stops.Path, "home", classmethod(lambda cls: tmp_path))
    logs = tmp_path / ".gemini" / "antigravity-cli" / "log"
    logs.mkdir(parents=True)
    f = logs / "cli-20261128_150000.log"
    f.write_text(text, encoding="utf-8")
    _touch(f)


def _glog(ts: float) -> str:
    return datetime.fromtimestamp(ts).strftime("I%m%d %H:%M:%S.000000")


def test_agy_stop_with_cascade_workspace_reset_and_lock(tmp_path, monkeypatch):
    t = NOW - 300
    _agy(tmp_path, monkeypatch,
         f"{_glog(t - 60)} 1 x.go:1] workspace C:\\work\\a\n"
         f"{_glog(t - 30)} 1 x.go:1] cascade_id:0b1c2d3e-0000-4000-8000-00000000abcd\n"
         f"W{_glog(t)[1:]} 1 x.go:1] transport error (ResourceExhausted, HTTP 429): Individual quota reached. Resets in 2h0m0s.: RESOURCE_EXHAUSTED\n")
    stops = _stops.scan_agy(now=NOW, held=lambda p: False)
    assert len(stops) == 1
    s = stops[0]
    assert (s["sessionId"], s["cwd"], s["live"]) == ("0b1c2d3e-0000-4000-8000-00000000abcd", "C:\\work\\a", False)
    assert s["resetsAt"] is not None


def test_agy_stop_dropped_once_the_quota_reset_passed(tmp_path, monkeypatch):
    t = NOW - 3 * 3600
    _agy(tmp_path, monkeypatch,
         f"{_glog(t)} 1 x.go:1] workspace C:\\work\\a\n"
         f"{_glog(t)} 1 x.go:1] cascade_id:0b1c2d3e-0000-4000-8000-00000000abcd\n"
         f"W{_glog(t)[1:]} 1 x.go:1] RESOURCE_EXHAUSTED (code 429): Individual quota reached. Resets in 1h0m0s.\n")
    assert _stops.scan_agy(now=NOW, held=lambda p: False) == []


def test_cmd_stops_unknown_provider_is_empty():
    assert _stops.cmd_stops("nope")["stops"] == []
