"""transplant: synthetic transcripts in tmp dirs only; no network, no real CLI."""

from __future__ import annotations

import hashlib
import json
import os
import urllib.parse

import pytest

from claude_swap import handoff, transplant

SECRET = "sk-ant-oat01-SYNTHETICabcdef123456"


@pytest.fixture
def homes(tmp_path, monkeypatch):
    for name in ("CODEX_HOME", "GROK_HOME", "CLAUDE_CONFIG_DIR"):
        monkeypatch.setenv(name, str(tmp_path / name.lower()))
    project = tmp_path / "my.proj"
    project.mkdir()
    return tmp_path, project


def _write(path, records):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("".join(json.dumps(r) + "\n" for r in records), encoding="utf-8")
    return path


def _lines(path):
    return [json.loads(l) for l in open(path, encoding="utf-8")]


# One conversation per source: the request, a reply with a tool call, its result, and a final reply.
def claude_src(tmp):
    return _write(tmp / "src" / "c.jsonl", [
        {"type": "user", "isMeta": True, "message": {"role": "user", "content": "<system-reminder>skip</system-reminder>"}},
        {"type": "user", "message": {"role": "user", "content": f"Build the parser, key {SECRET}"}},
        {"type": "assistant", "message": {"content": [{"type": "thinking", "thinking": "hidden"}, {"type": "text", "text": "Reading it."},
                                                      {"type": "tool_use", "id": "t1", "name": "Read", "input": {"file_path": "p.py"}}]}},
        {"type": "user", "message": {"content": [{"type": "tool_result", "tool_use_id": "t1", "content": [{"type": "text", "text": "def parse(): pass"}]}]}},
        {"type": "assistant", "message": {"content": [{"type": "text", "text": "Parser stub found."}]}},
    ])


def codex_src(tmp):
    item = lambda p: {"type": "response_item", "payload": p}
    return _write(tmp / "src" / "rollout.jsonl", [
        {"type": "session_meta", "payload": {"id": "x", "cwd": "C:/w"}},
        item({"type": "message", "role": "developer", "content": [{"type": "input_text", "text": "system stuff"}]}),
        item({"type": "message", "role": "user", "content": [{"type": "input_text", "text": "# AGENTS.md instructions"}]}),
        item({"type": "message", "role": "user", "content": [{"type": "input_text", "text": f"Build the parser, key {SECRET}"}]}),
        item({"type": "reasoning", "summary": [], "encrypted_content": "zzz"}),
        item({"type": "message", "role": "assistant", "content": [{"type": "output_text", "text": "Reading it."}]}),
        item({"type": "function_call", "name": "shell", "arguments": "{\"command\":[\"cat\",\"p.py\"]}", "call_id": "c1"}),
        item({"type": "function_call_output", "call_id": "c1", "output": "def parse(): pass"}),
        item({"type": "message", "role": "assistant", "content": [{"type": "output_text", "text": "Parser stub found."}]}),
    ])


def grok_src(tmp):
    return _write(tmp / "src" / "chat_history.jsonl", [
        {"type": "system", "content": "You are Grok"},
        {"type": "user", "content": [{"type": "text", "text": "<user_info>OS</user_info>"}]},
        {"type": "user", "content": [{"type": "text", "text": "<system-reminder>x</system-reminder>"}], "synthetic_reason": "system_reminder"},
        {"type": "user", "content": [{"type": "text", "text": f"<user_query>\nBuild the parser, key {SECRET}\n</user_query>"}], "prompt_index": 0},
        {"type": "reasoning", "summary": [], "encrypted_content": "zzz"},
        {"type": "assistant", "content": "Reading it.", "tool_calls": [{"id": "c1", "name": "read_file", "arguments": "{\"target_file\":\"p.py\"}"}]},
        {"type": "tool_result", "tool_call_id": "c1", "content": "def parse(): pass"},
        {"type": "assistant", "content": "Parser stub found."},
    ])


SOURCES = {"claude": claude_src, "codex": codex_src, "grok": grok_src}


@pytest.mark.parametrize("source", SOURCES)
def test_every_source_reads_as_request_reply_tool_call_and_result(homes, source):
    tmp, _ = homes
    events = transplant._EVENTS[source](SOURCES[source](tmp))
    kinds = [k for k, _ in events]
    assert kinds == ["user", "assistant", "call", "result", "assistant"]
    assert events[0][1].startswith("Build the parser") and "def parse(): pass" in events[3][1]
    assert not any("hidden" in t or "zzz" in t or "system stuff" in t or "AGENTS" in t for _, t in events)


@pytest.mark.parametrize("source", SOURCES)
@pytest.mark.parametrize("target", ["claude", "codex", "grok"])
def test_each_source_lands_in_each_target_as_alternating_turns_without_secrets_and_leaves_the_source_alone(homes, source, target):
    tmp, project = homes
    src = SOURCES[source](tmp)
    before = hashlib.sha256(src.read_bytes()).hexdigest()
    r = transplant.run(source, target, str(project), str(src), now=1_800_000_000)
    assert r["mode"] == "transplant" and r["sessionId"] and r["args"][-1] == transplant.PROMPT
    assert r["args"][:2] == (["resume", r["sessionId"]] if target == "codex" else ["--resume", r["sessionId"]])
    path = r["path"]
    text = open(path, encoding="utf-8").read()
    assert SECRET not in text and "[redacted]" in text
    assert "Build the parser" in text and "def parse(): pass" in text and "Parser stub found." in text
    assert hashlib.sha256(src.read_bytes()).hexdigest() == before  # never changed
    roles = {"claude": lambda: [x["type"] for x in _lines(path)],
             "codex": lambda: [x["payload"]["role"] for x in _lines(path) if x["type"] == "response_item"],
             "grok": lambda: [x["type"] for x in _lines(path)]}[target]()
    assert roles == ["user", "assistant"]  # one request, one reply carrying the tool call and result


def test_a_claude_target_is_a_resumable_chain_under_its_project_folder(homes):
    tmp, project = homes
    r = transplant.run("grok", "claude", str(project), str(grok_src(tmp)))
    path = r["path"]
    assert path == str(tmp / "claude_config_dir" / "projects" / handoff.project_dir_name(project) / f"{r['sessionId']}.jsonl")
    recs = _lines(path)
    assert recs[0]["parentUuid"] is None and recs[1]["parentUuid"] == recs[0]["uuid"]
    assert all(x["sessionId"] == r["sessionId"] and x["cwd"] == str(project) for x in recs)
    assert recs[1]["message"]["role"] == "assistant" and recs[1]["message"]["content"][0]["type"] == "text"
    assert "[tool call] read_file" in recs[1]["message"]["content"][0]["text"]


def test_a_codex_target_is_a_dated_rollout_with_its_session_meta_first(homes):
    tmp, project = homes
    r = transplant.run("claude", "codex", str(project), str(claude_src(tmp)), now=1_800_000_000)
    path = r["path"]
    assert os.path.basename(path).startswith("rollout-2027-01-15T") and path.endswith(f"{r['sessionId']}.jsonl")
    assert path.startswith(str(tmp / "codex_home" / "sessions" / "2027" / "01" / "15"))
    meta = _lines(path)[0]
    assert meta["type"] == "session_meta" and meta["payload"]["id"] == r["sessionId"] and meta["payload"]["cwd"] == str(project)


def test_a_grok_target_has_its_summary_updates_and_a_model(homes):
    tmp, project = homes
    old = _write(tmp / "grok_home" / "sessions" / "x" / "old" / "chat_history.jsonl", [])
    (old.parent / "summary.json").write_text(json.dumps({"current_model_id": "grok-9"}), encoding="utf-8")
    r = transplant.run("codex", "grok", str(project), str(codex_src(tmp)))
    d = os.path.dirname(r["path"])
    assert d == str(tmp / "grok_home" / "sessions" / urllib.parse.quote(str(project), safe="") / r["sessionId"])
    summary = json.load(open(os.path.join(d, "summary.json"), encoding="utf-8"))
    assert summary["info"] == {"id": r["sessionId"], "cwd": str(project)} and summary["current_model_id"] == "grok-9"
    assert summary["generated_title"].startswith("Build the parser")
    updates = _lines(os.path.join(d, "updates.jsonl"))
    assert [u["params"]["update"]["sessionUpdate"] for u in updates] == ["user_message_chunk", "agent_message_chunk"]
    assert _lines(r["path"])[0]["content"][0]["text"].startswith("<user_query>")
    # Grok's own hand-off reader reads the transplanted session back
    users, _ = handoff.parse_grok(handoff.Path(r["path"]))
    assert users[0].startswith("Build the parser")


def test_an_antigravity_target_gets_the_notes_with_the_whole_conversation(homes):
    tmp, project = homes
    r = transplant.run("claude", "agy", str(project), str(claude_src(tmp)))
    assert r["mode"] == "file" and r["sessionId"] is None
    text = open(r["path"], encoding="utf-8").read()
    assert text.startswith("# Hand-off notes") and "## The whole earlier conversation" in text
    assert "def parse(): pass" in text and SECRET not in text


def test_the_oldest_turns_after_the_request_drop_to_fit_and_the_first_message_says_so(homes):
    tmp, project = homes
    recs = [{"type": "user", "content": [{"type": "text", "text": "<user_query>\nFIRST REQUEST\n</user_query>"}]}]
    for i in range(30):
        recs += [{"type": "assistant", "content": f"reply {i} " + "x" * 1000},
                 {"type": "user", "content": [{"type": "text", "text": f"<user_query>\nfollow-up {i}\n</user_query>"}]}]
    recs.append({"type": "assistant", "content": "LAST REPLY"})
    src = _write(tmp / "src" / "chat_history.jsonl", recs)
    r = transplant.run("grok", "claude", str(project), str(src), budget=10_000)
    turns = [(x["type"], x["message"]["content"] if x["type"] == "user" else x["message"]["content"][0]["text"]) for x in _lines(r["path"])]
    assert turns[0][1].startswith("FIRST REQUEST") and "earlier messages were left out" in turns[0][1]
    assert turns[-1] == ("assistant", "LAST REPLY") and "reply 0 " not in json.dumps(turns)
    assert [t for t, _ in turns] == ["user", "assistant"] * (len(turns) // 2)
    assert sum(len(t) for _, t in turns) < 12_000


def test_a_session_stopped_before_its_reply_ends_with_a_note_so_the_resume_prompt_is_not_two_user_turns(homes):
    tmp, project = homes
    src = _write(tmp / "src" / "chat_history.jsonl", [{"type": "user", "content": [{"type": "text", "text": "<user_query>\nDo it\n</user_query>"}]}])
    r = transplant.run("grok", "codex", str(project), str(src))
    roles = [x["payload"]["role"] for x in _lines(r["path"]) if x["type"] == "response_item"]
    assert roles == ["user", "assistant"]


def test_any_failure_falls_back_to_the_hand_off_notes(homes, monkeypatch):
    tmp, project = homes
    src = claude_src(tmp)
    monkeypatch.setattr(transplant, "write_codex", lambda *a: (_ for _ in ()).throw(PermissionError("denied")))
    r = transplant.run_or_notes("claude", "codex", str(project), str(src))
    assert r["mode"] == "notes" and r["args"] == [] and "PermissionError" in r["fallback"]
    assert open(r["path"], encoding="utf-8").read().startswith("# Hand-off notes")


def test_the_claude_target_follows_the_account_cswap_run_starts_on(homes, monkeypatch):
    tmp, _ = homes
    import claude_swap.switcher as sw_mod

    class Fake:
        backup_dir = tmp / "backup"

        def resolve_account(self, ident):
            return ident, f"u{ident}@example.com", "org"

        def _get_current_account(self):
            return ("u1@example.com", "org")

    monkeypatch.setattr(sw_mod, "ClaudeAccountSwitcher", Fake)
    monkeypatch.delenv("CLAUDE_CONFIG_DIR")
    from claude_swap.paths import get_claude_config_home
    from claude_swap.session import session_dir_for

    assert transplant.claude_config_dir("1") == get_claude_config_home()  # the active login: plain claude
    assert transplant.claude_config_dir("2") == session_dir_for(tmp / "backup", "2", "u2@example.com")
    assert transplant.claude_config_dir(None) == get_claude_config_home()


def test_cli_prints_json_and_refuses_bad_arguments(homes, capsys):
    tmp, project = homes
    assert transplant.main(["--from", "grok", "--to", "codex", "--dir", str(project), "--transcript", str(grok_src(tmp)), "--json"]) == 0
    out = json.loads(capsys.readouterr().out)
    assert out["mode"] == "transplant" and out["target"] == "codex"
    assert transplant.main(["--from", "nope", "--to", "codex", "--dir", "x", "--json"]) == 1


def test_uuid7_is_time_ordered_and_versioned():
    a, b = transplant.uuid7(1_800_000_000), transplant.uuid7(1_800_000_001)
    assert a < b and a[14] == "7" and a[19] in "89ab"
