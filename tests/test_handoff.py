"""handoff: synthetic transcripts in tmp dirs only; no network."""

from __future__ import annotations

import json
import os
import re
import time

import pytest

from claude_swap import handoff
from claude_swap.paths import get_backup_root

SECRETS = [
    "sk-ant-oat01-SYNTHETICabcdef123456",
    "Bearer SYNTHETICtoken1234567890",
    "sk-SYNTHETICopenaikey1234567890",
    "xai-SYNTHETICgrokkey1234567890",
    "eyJhbGciOiJub25lIn0.eyJzdWIiOiJzeW50aGV0aWMifQ.c2ln",
    "ghp_SYNTHETICgithubtoken0123456789",
    "github_pat_SYNTHETIC_finegrained_0123",
    "AKIAIOSFODNN7EXAMPLE",
    "xoxb-SYNTHETIC-slack-token",
    "AIzaSYNTHETICgooglekey0123456789ab",
    "sk_live_SYNTHETICstripe12345",
    "-----BEGIN RSA PRIVATE KEY-----\nSYNTHETICkeymaterial\n-----END RSA PRIVATE KEY-----",
]


@pytest.fixture
def project(tmp_path, monkeypatch):
    monkeypatch.delenv("CODEX_HOME", raising=False)
    d = tmp_path / "my.proj"
    d.mkdir()
    return d


def _write(path, records, mtime=None):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("\n".join(json.dumps(r) for r in records) + "\n", encoding="utf-8")
    if mtime:
        os.utime(path, (mtime, mtime))
    return path


def _claude_records(first="Build the parser", extra=()):
    recs = [
        {"type": "user", "message": {"role": "user", "content": "<system-reminder>ignore</system-reminder>"}},
        {"type": "user", "message": {"role": "user", "content": first}},
        {"type": "assistant", "message": {"content": [
            {"type": "text", "text": "ok"},
            {"type": "tool_use", "name": "Edit", "input": {"file_path": "src/parser.py", "old_string": "x"}},
            {"type": "tool_use", "name": "Bash", "input": {"command": "pytest -q"}},
        ]}},
        {"type": "user", "message": {"content": [{"type": "tool_result", "content": "TOOL OUTPUT"}]}},
    ]
    recs += [{"type": "user", "message": {"content": [{"type": "text", "text": t}]}} for t in extra]
    return recs


def _encoded(d):
    return re.sub(r"[^A-Za-z0-9]", "-", os.path.abspath(d))


def test_claude_default_profile(project):
    root = handoff.claude_project_dirs()[0]
    _write(root / _encoded(project) / "a.jsonl", _claude_records())
    r = handoff.run("claude", str(project))
    text = open(r["path"], encoding="utf-8").read()
    assert r["source"] == "claude" and r["chars"] == len(text)
    assert "Build the parser" in text
    assert "- Edit: src/parser.py" in text and "- Bash: pytest -q" in text
    assert "TOOL OUTPUT" not in text and "ignore" not in text
    assert "not a resume" in text and "ask the user" in text


def test_claude_per_account_profile_wins_when_newer(project):
    now = time.time()
    _write(handoff.claude_project_dirs()[0] / _encoded(project) / "old.jsonl", _claude_records("OLD task"), now - 100)
    prof = get_backup_root() / "sessions" / "2-x_example.com" / "projects" / _encoded(project) / "new.jsonl"
    _write(prof, _claude_records("NEW task"), now)
    r = handoff.run("claude", str(project))
    assert r["transcript"] == str(prof)
    assert "NEW task" in open(r["path"], encoding="utf-8").read()


def test_codex_matches_cwd(project, tmp_path):
    sessions = handoff.codex_session_dirs()[0]
    meta = lambda cwd: {"type": "session_meta", "payload": {"id": "s", "cwd": cwd}}
    msg = lambda t: {"type": "response_item", "payload": {"type": "message", "role": "user",
                                                           "content": [{"type": "input_text", "text": t}]}}
    call = {"type": "response_item", "payload": {"type": "function_call", "name": "shell",
                                                 "arguments": json.dumps({"command": ["git", "status"]})}}
    mine = _write(sessions / "2026/10/01/rollout-a.jsonl",
                  [meta(str(project)), msg("<environment_context>x</environment_context>"), msg("Fix the bug"), call],
                  time.time() - 50)
    _write(sessions / "2026/10/02/rollout-b.jsonl", [meta(str(tmp_path / "other")), msg("Other")], time.time())
    r = handoff.run("codex", str(project))
    text = open(r["path"], encoding="utf-8").read()
    assert r["transcript"] == str(mine)
    assert "Fix the bug" in text and "- shell: git status" in text and "Other" not in text


def test_no_session_errors(project, capsys):
    assert handoff.main(["--from", "claude", "--dir", str(project), "--json"]) == 1
    assert "no recent session found" in json.loads(capsys.readouterr().out)["error"]["message"]
    with pytest.raises(handoff.HandoffError, match="no recent session"):
        handoff.run("grok", str(project))


def test_grok_reads_the_folders_newest_session(project, tmp_path, monkeypatch):
    import urllib.parse

    monkeypatch.delenv("GROK_HOME", raising=False)
    root = handoff.grok_session_dirs()[0]
    folder = urllib.parse.quote(str(project), safe="")
    user = lambda t, **k: {"type": "user", "content": [{"type": "text", "text": t}], **k}
    tool = {"type": "assistant", "content": "", "tool_calls": [{"id": "1", "name": "run_command",
                                                                "arguments": json.dumps({"command": "npm test"})}]}
    _write(root / folder / "old" / "chat_history.jsonl", [user("OLD task")], time.time() - 100)
    mine = _write(root / folder / "new" / "chat_history.jsonl",
                  [user("reminder", synthetic_reason="system_reminder"), user("Ship the fix"), tool], time.time())
    _write(root / urllib.parse.quote(str(tmp_path / "other"), safe="") / "x" / "chat_history.jsonl", [user("Other")], time.time() + 50)
    r = handoff.run("grok", str(project))
    text = open(r["path"], encoding="utf-8").read()
    assert r["transcript"] == str(mine)
    assert "Ship the fix" in text and "- run_command: npm test" in text
    assert "OLD task" not in text and "Other" not in text and "reminder" not in text


def test_given_transcript_wins_and_agy_has_no_transcript(project, tmp_path, monkeypatch):
    monkeypatch.setattr(handoff, "agy_home", lambda: tmp_path / "no-agy")
    root = handoff.claude_project_dirs()[0]
    _write(root / _encoded(project) / "newest.jsonl", _claude_records("NEWEST"), time.time())
    stopped = _write(root / _encoded(project) / "stopped.jsonl", _claude_records("THE STOPPED ONE"), time.time() - 500)
    r = handoff.run("claude", str(project), str(stopped))
    assert "THE STOPPED ONE" in open(r["path"], encoding="utf-8").read()
    r = handoff.run("agy", str(project))
    text = open(r["path"], encoding="utf-8").read()
    assert r["transcript"] is None and "Antigravity" in text and "could not be read" in text and "Working tree now" in text


def test_caps_and_redaction(project):
    big = "word " * 3000
    extra = [f"msg {i} " + " ".join(SECRETS) for i in range(6)] + [big]
    recs = _claude_records("start " + SECRETS[0], extra)
    recs += [{"type": "assistant", "message": {"content": [
        {"type": "tool_use", "name": "Bash", "input": {"command": f"curl -H 'Authorization: {SECRETS[1]}' n{i}"}}]}}
        for i in range(40)]
    _write(handoff.claude_project_dirs()[0] / _encoded(project) / "a.jsonl", recs)
    text = open(handoff.run("claude", str(project))["path"], encoding="utf-8").read()
    for s in SECRETS:
        assert s not in text and handoff.redact(s) == "[redacted]"
    assert "msg 0" not in text  # only the last 3 follow-ups
    assert text.count("- Bash:") == 15
    transcript_part = text.split("## Working tree now")[0]
    assert len(transcript_part) < handoff.TRANSCRIPT_CAP + 600
    assert handoff.redact('"access_token": "abc"  refresh_token=xyz id_token=j').count("[redacted]") == 3
    ordinary = r"edit C:\Users\dev\my.proj\src\app.py, then mail dev@example.com"
    assert handoff.redact(ordinary) == ordinary
    assert "MIIE" not in handoff.redact("secret_key=" + SECRETS[-1].replace("SYNTHETICkeymaterial", "MIIEsynthetic"))
    assert handoff.redact("-----BEGIN PRIVATE KEY-----\nMIIEtruncated") == "[redacted]"
    # Quoted values (TOML, .env, JSON) are redacted whole, spaces included.
    for quoted in ('password = "hunter two"', "access_token = 'abc def'", '{"api_key": "abc 123"}'):
        out = handoff.redact(quoted)
        assert "hunter" not in out and "abc" not in out, out


def test_git_missing(project, monkeypatch):
    def boom(*a, **k):
        raise FileNotFoundError("git")
    monkeypatch.setattr(handoff.subprocess, "run", boom)
    assert handoff._git(str(project)) == "_git not available._"


def test_not_a_repo(project):
    assert handoff._git(str(project)) == "_Not a git repository._"


def test_cleanup_old_files(tmp_path):
    old, new = tmp_path / "old.md", tmp_path / "new.md"
    old.write_text("x"), new.write_text("y")
    os.utime(old, (time.time() - 8 * 86400,) * 2)
    handoff.cleanup(tmp_path)
    assert not old.exists() and new.exists()


def test_odd_records_dont_crash(project):
    root = handoff.claude_project_dirs()[0]
    f = _write(root / _encoded(project) / "a.jsonl", [
        {"type": "user", "message": {"content": 5}},
        {"type": "user", "message": {"content": [{"type": "text", "text": {"x": 1}}]}},
        {"type": "user", "message": ["not", "a", "dict"]},
        {"type": "assistant", "message": {"content": [{"type": "tool_use", "name": "Bash", "input": {"command": ["git", 1]}}]}},
        {"type": "user", "message": {"content": "[Request interrupted by user]"}},
    ] + _claude_records())
    with open(f, "a", encoding="utf-8") as fh:
        fh.write("{broken\n" + "[" * 100000 + "\n")
    text = open(handoff.run("claude", str(project))["path"], encoding="utf-8").read()
    assert "Build the parser" in text and "- Bash: git 1" in text
    assert "Request interrupted" not in text


def _agy(tmp_path, monkeypatch, project, records, title=None):
    home = tmp_path / "agyhome"
    monkeypatch.setattr(handoff, "agy_home", lambda: home)
    _write(home / "history.jsonl", records)
    if title is not None:
        import sqlite3
        db = sqlite3.connect(home / "conversation_summaries.db")
        db.execute("create table conversation_summaries (conversation_id text, title text)")
        db.execute("insert into conversation_summaries values (?, ?)", ("c1", title))
        db.commit()
        db.close()
    return home


def test_agy_notes_carry_the_stopped_conversations_prompts_and_title(project, tmp_path, monkeypatch):
    ws = str(project)
    home = _agy(tmp_path, monkeypatch, project, [
        {"display": "/model", "type": "slash_command", "workspace": ws, "conversationId": "c1"},
        {"display": "Port the parser to Rust", "workspace": ws, "conversationId": "c1"},
        {"display": "another chat entirely", "workspace": ws, "conversationId": "c2"},
        {"display": "keep the tests green", "workspace": ws, "conversationId": "c1"},
    ], title="Parser port")
    r = handoff.run("agy", ws, str(home / "conversations" / "c1.db"))
    text = open(r["path"], encoding="utf-8").read()
    assert "Port the parser to Rust" in text and "keep the tests green" in text and 'conversation "Parser port"' in text
    assert "another chat entirely" not in text and "/model" not in text


def test_agy_notes_without_a_conversation_take_the_folders_prompts(project, tmp_path, monkeypatch):
    _agy(tmp_path, monkeypatch, project, [
        {"display": "Fix the build", "workspace": str(project), "conversationId": "c1"},
        {"display": "elsewhere", "workspace": str(tmp_path), "conversationId": "c3"},
    ])
    text = open(handoff.run("agy", str(project))["path"], encoding="utf-8").read()
    assert "Fix the build" in text and "elsewhere" not in text


def test_notes_say_what_the_previous_agent_last_said(project):
    root = handoff.claude_project_dirs()[0]
    recs = _claude_records("Build it") + [{"type": "assistant", "message": {"content": [{"type": "text", "text": "Next I will wire the CLI flag."}]}}]
    t = _write(root / _encoded(project) / "s.jsonl", recs, time.time())
    text = open(handoff.run("claude", str(project), str(t))["path"], encoding="utf-8").read()
    assert "## What the previous agent last said" in text and "> Next I will wire the CLI flag." in text


def test_grok_reads_the_prompt_inside_its_user_query_tags(project, tmp_path, monkeypatch):
    import urllib.parse

    monkeypatch.delenv("GROK_HOME", raising=False)
    folder = urllib.parse.quote(str(project), safe="")
    user = lambda t, **k: {"type": "user", "content": [{"type": "text", "text": t}], **k}
    t = _write(handoff.grok_session_dirs()[0] / folder / "s" / "chat_history.jsonl", [
        user("<user_info>\nOS Version: windows\nWorkspace Path: C:/w\n</user_info>"),
        user("<user_query>\nCreate hello.txt containing hi.\n</user_query>\n<context>open files</context>", prompt_index=0),
    ], time.time())
    text = open(handoff.run("grok", str(project), str(t))["path"], encoding="utf-8").read()
    assert "Create hello.txt containing hi." in text and "OS Version" not in text and "open files" not in text
