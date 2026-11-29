"""Sessions of the other CLIs that stopped at a usage limit: ``cswap <provider> stops --json``.

Read-only. Each CLI writes the limit somewhere of its own:

- Codex: its session file (``$CODEX_HOME/sessions/**/rollout-*.jsonl``) ends a turn with
  ``task_complete`` whose ``error.codex_error_info`` is ``usage_limit_exceeded``.
- Grok Build: ``$GROK_HOME/logs/unified.jsonl`` logs ``shell.turn.inference_failed`` with
  status 402 ("usage balance exhausted") under the session id and the process id.
- Antigravity: each process logs to ``~/.gemini/antigravity-cli/log/cli-*.log``; a limit is
  ``RESOURCE_EXHAUSTED`` ("Individual quota reached ... Resets in 3h21m"), the conversation is
  the latest ``cascade_id`` before it, and ``presence/<cascade>.lock`` is held while it runs.

A stop counts only while it is the session's last word: a later successful turn means the
user carried on. ``live`` says whether the session's process still runs (``None``: cannot
tell); the tray reopens a session itself only when it is ``False``.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import time
from datetime import datetime, timedelta, timezone
from pathlib import Path

WINDOW_S = 24 * 3600
SCHEMA_VERSION = 1


def _iso(ts: float) -> str:
    return datetime.fromtimestamp(ts, timezone.utc).isoformat().replace("+00:00", "Z")


def _parse_iso(text: str | None) -> float | None:
    if not text:
        return None
    try:
        return datetime.fromisoformat(text.replace("Z", "+00:00")).timestamp()
    except ValueError:
        return None


def _recent(paths, now: float, window: float):
    for p in paths:
        try:
            if now - p.stat().st_mtime <= window:
                yield p
        except OSError:
            continue


# -- Codex ---------------------------------------------------------------------

def codex_home() -> Path:
    return Path(os.environ.get("CODEX_HOME") or Path.home() / ".codex")


def _codex_cli_cmdlines() -> list[str] | None:
    """Command lines of interactive codex processes (the desktop app's ``app-server`` and
    helpers excluded); ``None`` when they cannot be listed."""
    if sys.platform != "win32":
        try:
            out = subprocess.run(["ps", "-axo", "command="], capture_output=True, text=True, timeout=10).stdout
        except (OSError, subprocess.SubprocessError):
            return None
        lines = [l for l in out.splitlines() if re.search(r"(^|/)codex(\s|$)", l)]
    else:
        try:
            out = subprocess.run(
                ["powershell", "-NoProfile", "-NonInteractive", "-Command",
                 "Get-CimInstance Win32_Process -Filter \"Name='codex.exe'\" | ForEach-Object { $_.CommandLine }"],
                capture_output=True, text=True, timeout=20).stdout
        except (OSError, subprocess.SubprocessError):
            return None
        lines = [l for l in out.splitlines() if l.strip()]
    skip = ("app-server", " mcp", "exec ", "proto", "login")
    return [l for l in lines if not any(s in l for s in skip)]


def scan_codex(now: float | None = None, window: float = WINDOW_S, cmdlines=_codex_cli_cmdlines, since: float = 0) -> list[dict]:
    now = time.time() if now is None else now
    root = codex_home() / "sessions"
    stops = []
    for f in _recent(root.rglob("rollout-*.jsonl") if root.is_dir() else [], now, window):
        sid = cwd = None
        stop = None
        try:
            with f.open(encoding="utf-8", errors="replace") as fh:
                for line in fh:
                    try:
                        d = json.loads(line)
                    except ValueError:
                        continue
                    payload = d.get("payload") if isinstance(d.get("payload"), dict) else {}
                    if d.get("type") == "session_meta":
                        sid = payload.get("session_id") or payload.get("id") or sid
                        cwd = payload.get("cwd") or cwd
                    elif d.get("type") == "turn_context" and payload.get("cwd"):
                        cwd = payload["cwd"]
                    elif d.get("type") == "event_msg":
                        kind = payload.get("type")
                        err = payload.get("error") if isinstance(payload.get("error"), dict) else None
                        if kind == "task_complete" and err and err.get("codex_error_info") == "usage_limit_exceeded":
                            stop = {"at": _parse_iso(d.get("timestamp")), "message": err.get("message") or "usage limit"}
                        elif kind in ("task_started", "user_message") or (kind == "task_complete" and not err):
                            stop = None  # carried on after it
        except OSError:
            continue
        if stop and sid and cwd and stop["at"] and now - stop["at"] <= window:
            stops.append({"sessionId": sid, "cwd": cwd, "stoppedAt": _iso(stop["at"]), "resetsAt": None,
                          "message": stop["message"], "transcript": str(f), "pid": None, "live": None})
    fresh = [s for s in stops if (_parse_iso(s["stoppedAt"]) or 0) >= since]
    if fresh:  # listing processes costs a second: only for stops the tray may act on
        lines = cmdlines()
        for s in fresh:
            if lines is None:
                s["live"] = None
            elif not lines:
                s["live"] = False
            elif any(s["sessionId"] in l for l in lines):
                s["live"] = True
            # else: some codex runs but it does not name this session: cannot tell (None)
    return stops


# -- Grok Build ----------------------------------------------------------------

def grok_home() -> Path:
    return Path(os.environ.get("GROK_HOME") or Path.home() / ".grok")


def _grok_session_dir(sid: str) -> Path | None:
    root = grok_home() / "sessions"
    if not root.is_dir():
        return None
    for d in root.glob(f"*/{sid}"):
        return d
    return None


def scan_grok(now: float | None = None, window: float = WINDOW_S, alive=None, since: float = 0) -> list[dict]:
    from urllib.parse import unquote

    if alive is None:
        from claude_swap.process_detection import is_pid_alive as alive
    now = time.time() if now is None else now
    log = grok_home() / "logs" / "unified.jsonl"
    if not log.is_file():
        return []
    last: dict[str, dict] = {}
    cwds: dict[str, str] = {}
    try:
        with log.open(encoding="utf-8", errors="replace") as fh:
            for line in fh:
                try:
                    d = json.loads(line)
                except ValueError:
                    continue
                sid = d.get("sid")
                if not sid:
                    continue
                ctx = d.get("ctx") if isinstance(d.get("ctx"), dict) else {}
                if ctx.get("cwd"):
                    cwds[sid] = ctx["cwd"]
                msg = d.get("msg") or ""
                if msg == "shell.turn.inference_failed" and (
                        ctx.get("status_code") == 402 or "exhausted" in str(ctx.get("message", "")).lower()):
                    last[sid] = {"at": _parse_iso(d.get("ts")), "pid": d.get("pid"),
                                 "message": str(ctx.get("message") or "usage balance exhausted")}
                elif msg == "shell.turn.inference_done":
                    last.pop(sid, None)  # a later turn went through
    except OSError:
        return []
    stops = []
    for sid, s in last.items():
        if not s["at"] or now - s["at"] > window:
            continue
        sdir = _grok_session_dir(sid)
        cwd = cwds.get(sid) or (unquote(sdir.parent.name) if sdir else None)
        if not cwd:
            continue
        pid = s["pid"] if isinstance(s["pid"], int) else None
        transcript = sdir / "chat_history.jsonl" if sdir else None
        stops.append({"sessionId": sid, "cwd": cwd, "stoppedAt": _iso(s["at"]), "resetsAt": None,
                      "message": s["message"], "transcript": str(transcript) if transcript and transcript.is_file() else None,
                      "pid": pid, "live": bool(pid and alive(pid)) if pid else None})
    return stops


# -- Antigravity ---------------------------------------------------------------

def agy_dir() -> Path:
    return Path.home() / ".gemini" / "antigravity-cli"


_GLOG = re.compile(r"^[IWEF](\d{2})(\d{2}) (\d{2}):(\d{2}):(\d{2})")
_RESETS = re.compile(r"Resets in (?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s)?")
_CASCADE = re.compile(r"cascade(?:_id)?[:= \"]+([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})")
_WORKSPACE = re.compile(r"\bworkspace ([A-Za-z]:\\[^\s\"]+|/[^\s\"]+)")


def _lock_held(path: Path) -> bool:
    """Whether a running agy holds ``path`` (presence lock). A free lock can be renamed."""
    if not path.exists():
        return False
    if sys.platform != "win32":
        try:
            import fcntl

            with path.open("rb") as fh:
                try:
                    fcntl.flock(fh, fcntl.LOCK_EX | fcntl.LOCK_NB)
                except OSError:
                    return True
                fcntl.flock(fh, fcntl.LOCK_UN)
                return False
        except OSError:
            return False
    probe = path.with_name(path.name + ".probe")
    try:
        os.rename(path, probe)
    except OSError:
        return True
    try:
        os.rename(probe, path)
    except OSError:
        pass
    return False


def scan_agy(now: float | None = None, window: float = WINDOW_S, held=_lock_held, since: float = 0) -> list[dict]:
    now = time.time() if now is None else now
    logs = agy_dir() / "log"
    if not logs.is_dir():
        return []
    stops: dict[str, dict] = {}
    for f in _recent(sorted(logs.glob("cli-*.log")), now, window):
        m = re.match(r"cli-(\d{4})(\d{2})(\d{2})_", f.name)
        year = int(m.group(1)) if m else datetime.now().year
        cascade = workspace = None
        try:
            with f.open(encoding="utf-8", errors="replace") as fh:
                for line in fh:
                    c = _CASCADE.search(line)
                    if c:
                        cascade = c.group(1)
                    w = _WORKSPACE.search(line)
                    if w:
                        workspace = w.group(1)
                    if "RESOURCE_EXHAUSTED" not in line and "ResourceExhausted" not in line:
                        continue
                    t = _GLOG.match(line)
                    if not (t and cascade and workspace):
                        continue
                    mo, dd, hh, mi, ss = (int(x) for x in t.groups())
                    at = datetime(year, mo, dd, hh, mi, ss).astimezone().timestamp()
                    r = _RESETS.search(line)
                    resets = (at + timedelta(hours=int(r.group(1) or 0), minutes=int(r.group(2) or 0),
                                             seconds=int(r.group(3) or 0)).total_seconds()) if r and any(r.groups()) else None
                    stops[cascade] = {"sessionId": cascade, "cwd": workspace, "stoppedAt": _iso(at),
                                      "resetsAt": _iso(resets) if resets else None,
                                      "message": "Individual quota reached", "transcript": None, "pid": None,
                                      "live": None, "_at": at, "_resets": resets}
        except OSError:
            continue
    out = []
    for s in stops.values():
        if now - s.pop("_at") > window:
            continue
        resets = s.pop("_resets")
        if resets and resets <= now:
            continue  # the quota came back: nothing stopped any more
        s["live"] = held(agy_dir() / "presence" / f"{s['sessionId']}.lock")
        conv = agy_dir() / "conversations" / f"{s['sessionId']}.db"  # the hand-off reads that conversation's prompts by its id
        s["transcript"] = str(conv) if conv.is_file() else None
        out.append(s)
    return out


SCANNERS = {"codex": scan_codex, "grok": scan_grok, "agy": scan_agy}


def cmd_stops(provider: str, since: float = 0) -> dict:
    """``since``: stops older than this are listed without the (slower) liveness check."""
    scan = SCANNERS.get(provider)
    stops = scan(since=since) if scan else []
    stops.sort(key=lambda s: s["stoppedAt"])
    return {"schemaVersion": SCHEMA_VERSION, "provider": provider, "stops": stops}
