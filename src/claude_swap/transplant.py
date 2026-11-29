"""``cswap transplant --from <claude|codex|grok|agy> --to <claude|codex|grok|agy> --dir <folder> [--transcript FILE]
[--account N] [--json]``.

Carries a stopped conversation into another CLI as that CLI's *own* session, so the next agent resumes it with its native
resume command and has the whole history instead of summary notes. The source session is only read, never changed.

The conversation is rewritten as plain user and assistant messages: the earlier agent's tool calls and their results
become text in its replies (they ran in another CLI, whose tools the new one does not have, and a vendor's API can refuse
a tool call it never offered). Secrets are redacted the way hand-off notes are, the oldest turns after the first request
are dropped to fit the target's context (the first message says how many), and an Antigravity target, whose
conversation store this does not write, gets the hand-off notes with the whole conversation appended as one Markdown file.

Any failure falls back to the hand-off notes (``"mode": "notes"``), so a carry-on always has something to start from.
"""

from __future__ import annotations

import argparse
import json
import os
import secrets
import sys
import time
import urllib.parse
import uuid
from datetime import datetime, timezone
from pathlib import Path

from claude_swap import handoff
from claude_swap.handoff import HandoffError, TITLES, _grok_query, _read_jsonl, _user_text, redact
from claude_swap.json_output import SCHEMA_VERSION, error_envelope

TARGETS = ("claude", "codex", "grok", "agy")
# Characters the carried conversation may take, about 100k tokens: room for the target's own system prompt, tools and work.
BUDGET = 360_000
CALL_CAP = 1_500
RESULT_CAP = 3_000
TEXT_CAP = 40_000
PROMPT = "You were carried over to this CLI because the previous one reached its usage limit. Continue the task where the conversation above left off."


class TransplantError(Exception):
    pass


def _clip(text: str, n: int) -> str:
    text = text.strip()
    return text if len(text) <= n else text[: n - 1] + "…"


# -- reading: every source as events ("user"|"assistant"|"call"|"result", text) --------------------------------------

def _content_texts(content, kinds=("text", "output_text", "input_text")) -> list[str]:
    if isinstance(content, str):
        return [content]
    if not isinstance(content, list):
        return []
    return [it["text"] for it in content if isinstance(it, dict) and it.get("type", "text") in kinds and isinstance(it.get("text"), str)]


def _call(name, args) -> str:
    if not isinstance(args, str):
        args = json.dumps(args, ensure_ascii=False) if args is not None else ""
    return f"{name or 'tool'} {_clip(args, CALL_CAP)}".strip()


def _result(content) -> str:
    texts = _content_texts(content, ("text", "output_text", "input_text", "tool_result")) if not isinstance(content, str) else [content]
    if not texts and content is not None and not isinstance(content, (str, list)):
        texts = [json.dumps(content, ensure_ascii=False)]
    return _clip("\n".join(texts), RESULT_CAP)


def events_claude(path: Path) -> list[tuple[str, str]]:
    out = []
    for rec in _read_jsonl(path):
        kind = rec.get("type")
        if kind not in ("user", "assistant") or rec.get("isMeta") or rec.get("isSidechain") or rec.get("isApiErrorMessage"):
            continue
        msg = rec.get("message") or {}
        content = msg.get("content") if isinstance(msg, dict) else None
        items = [{"type": "text", "text": content}] if isinstance(content, str) else content
        for it in items if isinstance(items, list) else []:
            if not isinstance(it, dict):
                continue
            t = it.get("type")
            if kind == "user" and t == "text" and (u := _user_text(it.get("text"))):
                out.append(("user", u))
            elif kind == "user" and t == "tool_result":
                out.append(("result", _result(it.get("content"))))
            elif kind == "assistant" and t == "text" and isinstance(it.get("text"), str) and it["text"].strip():
                out.append(("assistant", it["text"]))
            elif kind == "assistant" and t == "tool_use":
                out.append(("call", _call(it.get("name"), it.get("input"))))
    return out


def events_codex(path: Path) -> list[tuple[str, str]]:
    out = []
    for rec in _read_jsonl(path):
        p = rec.get("payload")
        if rec.get("type") != "response_item" or not isinstance(p, dict):
            continue
        kind = p.get("type")
        if kind == "message" and p.get("role") == "user":
            out += [("user", u) for t in _content_texts(p.get("content")) if (u := _user_text(t))]
        elif kind == "message" and p.get("role") == "assistant":
            out += [("assistant", t) for t in _content_texts(p.get("content")) if t.strip()]
        elif kind in ("function_call", "custom_tool_call"):
            out.append(("call", _call(p.get("name"), p.get("arguments", p.get("input")))))
        elif kind == "local_shell_call":
            out.append(("call", _call("shell", p.get("action"))))
        elif kind in ("function_call_output", "custom_tool_call_output", "local_shell_call_output"):
            o = p.get("output")
            if isinstance(o, dict):
                o = o.get("content", o)
            out.append(("result", _result(o)))
    return out


def events_grok(path: Path) -> list[tuple[str, str]]:
    out = []
    for rec in _read_jsonl(path):
        kind = rec.get("type")
        if kind == "user" and not rec.get("synthetic_reason"):
            out += [("user", u) for t in _content_texts(rec.get("content")) if (u := _user_text(_grok_query(t)))]
        elif kind == "assistant":
            out += [("assistant", t) for t in _content_texts(rec.get("content")) if t.strip()]
            for c in rec.get("tool_calls") or []:
                if isinstance(c, dict):
                    out.append(("call", _call(c.get("name"), c.get("arguments"))))
        elif kind == "tool_result":
            out.append(("result", _result(rec.get("content"))))
    return out


_EVENTS = {"claude": events_claude, "codex": events_codex, "grok": events_grok}


def read_events(source: str, project: str, transcript: str | None) -> tuple[Path | None, list[tuple[str, str]], str]:
    """``(source file, events oldest first, title)``. Antigravity keeps only its prompts readable (handoff.read_agy)."""
    if source == "agy":
        path, prompts, title = handoff.read_agy(project, transcript)
        return path, [("user", p) for p in prompts], title
    find, _ = handoff._READERS[source]
    path = Path(transcript) if transcript else find(project)
    if path is None or not path.is_file():
        raise TransplantError("no recent session found for this folder")
    return path, _EVENTS[source](path), ""


# -- shaping: events into alternating turns, redacted and trimmed ---------------------------------------------------

def turns_of(events: list[tuple[str, str]]) -> list[list]:
    """``[[role, text], …]`` alternating, starting with the user: tool calls and results join the assistant's reply."""
    turns: list[list] = []
    for kind, text in events:
        text = redact(text)  # before clipping, so a cut can't shorten a secret below the patterns' minimum length
        role = "user" if kind == "user" else "assistant"
        piece = (_clip(text, TEXT_CAP) if kind in ("user", "assistant")
                 else f"[tool call] {text}" if kind == "call" else f"[tool result]\n{text}")
        if turns and turns[-1][0] == role:
            turns[-1][1] += "\n\n" + piece
        else:
            turns.append([role, piece])
    if turns and turns[0][0] == "assistant":
        turns.insert(0, ["user", "(The conversation's first request was not recorded.)"])
    return turns


def trim(turns: list[list], budget: int = BUDGET) -> tuple[list[list], int]:
    """Drops the oldest turns after the first request until the rest fits ``budget`` characters: ``(turns, dropped)``.
    Turns drop in user+assistant pairs so the roles keep alternating."""
    size = sum(len(t[1]) for t in turns)
    if size <= budget or len(turns) <= 2:
        return turns, 0
    first, rest = turns[:1], turns[1:]
    dropped = 0
    while size > budget and len(rest) > 2:
        pair = rest[:2]  # an assistant reply and the user turn after it: the first request is still followed by a reply
        size -= sum(len(t[1]) for t in pair)
        rest = rest[2:]
        dropped += len(pair)
    out = first + rest
    if size > budget:  # one huge turn left: cut its middle
        for t in out:
            over = sum(len(x[1]) for x in out) - budget
            if over > 0 and len(t[1]) > over + 200:
                t[1] = t[1][: len(t[1]) - over - 100] + "\n…(cut to fit)…"
    return out, dropped


def preamble(source: str, target: str, project: str, dropped: int, title: str) -> str:
    note = f" {dropped} earlier messages were left out to fit this CLI's context; the first request is kept." if dropped else ""
    named = f" (\"{title}\")" if title else ""
    return (f"[Shiftbar] This conversation{named} was carried over from a {TITLES[source]} session in {project} that stopped "
            f"at a usage limit, and continues here in {TITLES[target]}. The earlier agent's tool calls and their results "
            f"are shown as text: they ran in that other CLI, so re-read files before relying on them.{note}")


def shape(source: str, target: str, project: str, events: list[tuple[str, str]], title: str = "",
          budget: int = BUDGET) -> list[list]:
    turns, dropped = trim(turns_of(events), budget)
    if not turns:
        raise TransplantError("the transcript had no readable messages")
    # The request first, so the target's session list shows the task; then where the conversation came from.
    turns[0][1] += "\n\n---\n\n" + preamble(source, target, project, dropped, title)
    if turns[-1][0] == "user":  # stopped before it answered: the resume prompt must not be a second user turn in a row
        turns.append(["assistant", "(Stopped here by the usage limit, before answering.)"])
    return turns


# -- writing: each target's own session format ---------------------------------------------------------------------

def uuid7(now: float | None = None) -> str:
    ms = int((now or time.time()) * 1000)
    r = int.from_bytes(secrets.token_bytes(10), "big")
    v = (ms << 80) | (0x7 << 76) | ((r >> 64) & 0xFFF) << 64 | (0b10 << 62) | (r & ((1 << 62) - 1))
    return str(uuid.UUID(int=v))


def _iso(t: float) -> str:
    return datetime.fromtimestamp(t, timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


def _write_lines(path: Path, records: list[dict]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(path.name + ".tmp")
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        for r in records:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")
    os.replace(tmp, path)  # the target CLI never reads a half-written session


def claude_config_dir(account: str | None) -> Path:
    """The config dir ``cswap run N`` gives Claude Code for account ``N``: the default one when N is the active login (or
    no N), else N's session profile."""
    from claude_swap.paths import get_claude_config_home

    if not account:
        return get_claude_config_home()
    from claude_swap.session import session_dir_for
    from claude_swap.switcher import ClaudeAccountSwitcher

    sw = ClaudeAccountSwitcher()
    num, email, org = sw.resolve_account(str(account))
    if sw._get_current_account() == (email, org) and not os.environ.get("CLAUDE_CONFIG_DIR"):
        return get_claude_config_home()
    return session_dir_for(sw.backup_dir, num, email)


def write_claude(turns: list[list], project: str, config_dir: Path, now: float) -> tuple[str, Path]:
    sid = str(uuid.uuid4())
    parent, records = None, []
    for i, (role, text) in enumerate(turns):
        u = str(uuid.uuid4())
        rec = {"parentUuid": parent, "isSidechain": False, "type": role, "uuid": u, "timestamp": _iso(now + i * 0.001),
               "userType": "external", "entrypoint": "cli", "cwd": project, "sessionId": sid}
        if role == "user":
            rec["message"] = {"role": "user", "content": text}
        else:
            rec["message"] = {"id": "msg_" + secrets.token_hex(12), "type": "message", "role": "assistant", "model": "<synthetic>",
                              "content": [{"type": "text", "text": text}], "stop_reason": "end_turn", "stop_sequence": None,
                              "usage": {"input_tokens": 0, "output_tokens": 0}}
        records.append(rec)
        parent = u
    path = config_dir / "projects" / handoff.project_dir_name(project) / f"{sid}.jsonl"
    _write_lines(path, records)
    return sid, path


def write_codex(turns: list[list], project: str, home: Path, now: float) -> tuple[str, Path]:
    sid = uuid7(now)
    ts = _iso(now)
    records = [{"timestamp": ts, "type": "session_meta",
                "payload": {"id": sid, "timestamp": ts, "cwd": project, "originator": "codex_cli_rs", "cli_version": "0.0.0",
                            "source": "cli", "model_provider": "openai"}}]
    for role, text in turns:
        kind = "input_text" if role == "user" else "output_text"
        records.append({"timestamp": ts, "type": "response_item",
                        "payload": {"type": "message", "role": role, "content": [{"type": kind, "text": text}]}})
        records.append({"timestamp": ts, "type": "event_msg",
                        "payload": {"type": "user_message", "message": text, "images": []} if role == "user"
                        else {"type": "agent_message", "message": text}})
    d = datetime.fromtimestamp(now, timezone.utc)
    path = home / "sessions" / f"{d:%Y}" / f"{d:%m}" / f"{d:%d}" / f"rollout-{d:%Y-%m-%dT%H-%M-%S}-{sid}.jsonl"
    _write_lines(path, records)
    return sid, path


def _grok_model(home: Path) -> str:
    """The model the newest Grok session used (a resumed session must name one), else Grok's general model."""
    newest = handoff._newest((home / "sessions").glob("*/*/summary.json"))
    try:
        model = json.loads(newest.read_text(encoding="utf-8")).get("current_model_id") if newest else None
    except (OSError, ValueError):
        model = None
    return model if isinstance(model, str) and model else "grok-build"


def write_grok(turns: list[list], project: str, home: Path, now: float, title: str) -> tuple[str, Path]:
    sid = uuid7(now)
    d = home / "sessions" / urllib.parse.quote(project, safe="") / sid
    chat, updates, prompt = [], [], 0
    for i, (role, text) in enumerate(turns):
        ms = int(now * 1000) + i
        if role == "user":
            chat.append({"type": "user", "content": [{"type": "text", "text": f"<user_query>\n{text}\n</user_query>"}], "prompt_index": prompt})
            update = {"sessionUpdate": "user_message_chunk", "content": {"type": "text", "text": text}, "_meta": {"promptIndex": prompt}}
            prompt += 1
        else:
            chat.append({"type": "assistant", "content": text})
            update = {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": text}}
        updates.append({"timestamp": ms // 1000, "timestamp_us": ms * 1000, "method": "session/update",
                        "params": {"sessionId": sid, "update": update, "_meta": {"eventId": f"{sid}-{i}", "agentTimestampMs": ms}}})
    _write_lines(d / "chat_history.jsonl", chat)
    _write_lines(d / "updates.jsonl", updates)
    iso = _iso(now)
    summary = {"info": {"id": sid, "cwd": project}, "session_summary": title, "created_at": iso, "updated_at": iso,
               "last_active_at": iso, "num_messages": len(chat), "num_chat_messages": len(chat), "chat_format_version": 1,
               "current_model_id": _grok_model(home), "next_trace_turn": prompt,
               "generated_title": title, "grok_home": str(home)}
    tmp = d / "summary.json.tmp"
    tmp.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(tmp, d / "summary.json")  # written last: the session shows up only once complete
    return sid, d / "chat_history.jsonl"


def markdown(turns: list[list]) -> str:
    return "\n\n".join(f"### {'User' if role == 'user' else 'Agent'}\n\n{text}" for role, text in turns)


def resume_args(target: str, sid: str) -> list[str]:
    return {"claude": ["--resume", sid, PROMPT], "codex": ["resume", sid, PROMPT], "grok": ["--resume", sid, PROMPT]}[target]


def _title(turns: list[list], fallback: str) -> str:
    first = turns[0][1].rsplit("\n\n---\n\n", 1)[0] if turns else ""
    return fallback or " ".join(first.split())[:60] or "Carried over"


def run(source: str, target: str, project: str, transcript: str | None = None, account: str | None = None,
        now: float | None = None, budget: int = BUDGET) -> dict:
    if not os.path.isdir(project):
        raise TransplantError(f"folder not found: {project}")
    project = os.path.abspath(project)
    now = now or time.time()
    path_in, events, title = read_events(source, project, transcript)
    turns = shape(source, target, project, events, title, budget)
    base = {"schemaVersion": SCHEMA_VERSION, "mode": "transplant", "source": source, "target": target,
            "transcript": str(path_in) if path_in else None, "messages": len(turns)}
    if target == "agy":
        notes = handoff.run(source, project, transcript)
        p = Path(notes["path"])
        text = p.read_text(encoding="utf-8") + "\n\n## The whole earlier conversation\n\n" + redact(markdown(turns)) + "\n"
        tmp = p.with_suffix(".tmp")
        tmp.write_text(text, encoding="utf-8")
        os.replace(tmp, p)
        return {**base, "mode": "file", "path": str(p), "sessionId": None, "args": []}
    if target == "claude":
        sid, path = write_claude(turns, project, claude_config_dir(account), now)
    elif target == "codex":
        from claude_swap.providers import codex

        sid, path = write_codex(turns, project, codex.codex_home(), now)
    else:
        from claude_swap.providers import grok

        sid, path = write_grok(turns, project, grok.grok_home(), now, _title(turns, title))
    return {**base, "sessionId": sid, "path": str(path), "args": resume_args(target, sid)}


def run_or_notes(source: str, target: str, project: str, transcript: str | None = None, account: str | None = None) -> dict:
    """The transplant, else today's hand-off notes (``"mode": "notes"``, with why in ``"fallback"``)."""
    try:
        return run(source, target, project, transcript, account)
    except Exception as e:  # any failure: the notes still carry the work over
        notes = handoff.run(source, project, transcript)
        return {**notes, "mode": "notes", "target": target, "sessionId": None, "args": [],
                "fallback": redact(f"{type(e).__name__}: {e}")[:300]}


def main(argv: list[str]) -> int:
    p = argparse.ArgumentParser(prog="cswap transplant")
    p.add_argument("--from", dest="source", choices=handoff.SOURCES, required=True)
    p.add_argument("--to", dest="target", choices=TARGETS, required=True)
    p.add_argument("--dir", required=True)
    p.add_argument("--transcript")
    p.add_argument("--account", help="Claude target: the account `cswap run` will start it on")
    p.add_argument("--json", action="store_true")
    try:
        args = p.parse_args(argv)
    except SystemExit:
        print(json.dumps(error_envelope(TransplantError("invalid arguments"))))
        return 1
    try:
        result = run_or_notes(args.source, args.target, args.dir, args.transcript, args.account)
    except (HandoffError, TransplantError, OSError) as e:
        print(json.dumps(error_envelope(e)) if args.json else f"error: {e}")
        return 1
    print(json.dumps(result) if args.json else result["path"])
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
