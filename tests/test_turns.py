"""cswap check: shares, waiting, exit codes, history and the agents' instruction files. Everything here is made up."""

from __future__ import annotations

import json
import os
import subprocess
import sys
import threading
import time
from pathlib import Path

import pytest

from claude_swap import turns

GB = 2**30
PLENTY = lambda: (20 * GB, 32 * GB)  # noqa: E731


@pytest.fixture
def queue(tmp_path, monkeypatch):
    for name in ("SHIFTBAR_CHECK", "CHECK_WHY", "ANY_CHECK_WHY", *(v for _, v in turns.SESSION_VARS), *turns.JOB_VARS):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("SHIFTBAR_CHECKS", str(tmp_path / "checks"))
    monkeypatch.setattr(turns, "_bind_to_me", lambda: None)  # it would bind the test runner itself
    return turns.Queue(cores=12)


def put(queue, name, queued, workers=0, waiting=False, pid=None):
    record = {"id": name, "pid": pid or os.getpid(), "queued": queued, "start": queued, "workers": workers, "waiting": waiting}
    queue.hold(record)
    queue.write(record)
    return record


def python(code: str) -> str:
    return f'"{Path(sys.executable).as_posix()}" -c "{code}"'


def test_some_cores_always_stay_free():
    assert [turns.budget(n) for n in (1, 2, 4, 8, 12, 24)] == [1, 1, 3, 6, 10, 20]


def test_a_lone_check_leaves_room_for_the_next(queue):
    first = put(queue, "a", 1, waiting=True)
    assert queue.grant(first, reading=PLENTY) == 6
    put(queue, "a", 1, workers=6)
    assert queue.grant(put(queue, "b", 2, waiting=True), reading=PLENTY) == 4
    put(queue, "b", 2, workers=4)
    assert queue.grant(put(queue, "c", 3, waiting=True), reading=PLENTY) == 0


def test_first_come_first_served_and_the_free_share_is_split(queue):
    first, second = put(queue, "a", 1, waiting=True), put(queue, "b", 2, waiting=True)
    assert queue.grant(second, reading=PLENTY) == 0
    assert queue.grant(first, reading=PLENTY) == 5
    assert queue.grant(first, most=2, reading=PLENTY) == 2


def test_short_memory_holds_a_second_check_but_never_the_only_one(queue):
    short = lambda: (GB, 32 * GB)  # noqa: E731
    first = put(queue, "a", 1, waiting=True)
    assert queue.grant(first, reading=short) == 6
    put(queue, "a", 1, workers=2)
    assert queue.grant(put(queue, "b", 2, waiting=True), reading=short) == 0


def test_a_record_whose_process_is_gone_frees_its_share(queue):
    gone = subprocess.Popen([sys.executable, "-c", ""])
    gone.wait()
    put(queue, "a", 1, workers=10, pid=gone.pid)
    assert queue.grant(put(queue, "b", 2, waiting=True), reading=PLENTY) == 6
    assert not (queue.live / "a.json").exists()


def test_exit_code_share_and_record_while_it_runs(queue, monkeypatch, tmp_path):
    monkeypatch.setenv("CLAUDE_CODE_SESSION_ID", "made-up-chat")
    monkeypatch.setenv("OMP_NUM_THREADS", "2")
    seen = tmp_path / "seen.json"
    script = tmp_path / "show.py"
    script.write_text("import glob, json, os, sys\n"
                      "record = json.load(open(glob.glob(os.environ['SHIFTBAR_CHECKS'] + '/live/*.json')[0], encoding='utf-8'))\n"
                      f"json.dump([record, os.environ['CHECK_JOBS'], os.environ['OMP_NUM_THREADS']], open({str(seen)!r}, 'w'))\nsys.exit(7)\n")
    assert turns.run(f'"{Path(sys.executable).as_posix()}" "{script.as_posix()}"', why="Unit tests", queue=queue, reading=PLENTY) == 7
    record, jobs, omp = json.loads(seen.read_text())
    assert (record["label"], record["cli"], record["session"], record["workers"], record["waiting"]) == ("Unit tests", "claude", "made-up-chat", 6, False)
    assert (jobs, omp) == ("6", "2")
    assert queue.records() == []
    assert not (queue.base / "times.json").exists()  # a failed run says nothing about how long it takes


def test_a_check_waits_for_the_one_before_it(queue, tmp_path, capfd):
    marks = tmp_path / "marks"
    blocker = put(queue, "a", 1, workers=10)
    done = []
    thread = threading.Thread(target=lambda: done.append(_wait_run(queue, marks)))
    thread.start()
    time.sleep(1.2)
    assert not marks.exists() and [r["waiting"] for r in queue.records()] == [False, True]
    queue.drop(blocker)
    thread.join(20)
    assert done == [0] and marks.exists()
    assert "waiting for a turn" in capfd.readouterr().err


def _wait_run(queue, marks):
    # signal handlers belong to the main thread; the command itself is what this test is about
    original, turns._spawn = turns._spawn, lambda command, cwd, env, timeout: (marks.write_text(env["CHECK_JOBS"]), 0)[1]
    try:
        return turns.run("x", queue=queue, reading=PLENTY)
    finally:
        turns._spawn = original


def test_it_starts_in_the_end_even_when_no_room_comes(queue, monkeypatch):
    put(queue, "a", 1, workers=10)
    monkeypatch.setattr(turns, "_spawn", lambda command, cwd, env, timeout: int(env["CHECK_JOBS"]) + 40)
    assert turns.run("x", queue=queue, reading=PLENTY, max_wait=0.1) == 41


def test_a_check_inside_a_check_runs_at_once(queue, monkeypatch):
    put(queue, "a", 1, workers=10)
    monkeypatch.setenv(turns.NESTED, "a")
    assert turns.run(python("import sys; sys.exit(3)"), queue=queue, reading=PLENTY) == 3


def test_a_check_is_stopped_at_its_time_limit(queue, capfd):
    started = time.time()
    assert turns.run(python("import time; time.sleep(30)"), timeout=1, queue=queue, reading=PLENTY) == 124
    assert time.time() - started < 15
    assert "stopped after" in capfd.readouterr().err


def test_times_are_kept_by_hash_only(queue):
    command = python("print(1)")
    assert turns.run(command, queue=queue, reading=PLENTY) == 0
    text = (queue.base / "times.json").read_text()
    assert "print" not in text and turns.History(queue.base).estimate(turns.history_key(os.getcwd(), command)) is not None


def test_everything_it_started_ends_with_it(tmp_path):
    """A real `cswap check`, stopped hard: the command under it must not live on."""
    if sys.platform != "win32":
        pytest.skip("a hard kill leaves no chance to clean up there; SIGTERM is covered by the group kill")
    beat = tmp_path / "beat"
    script = tmp_path / "beat.py"
    script.write_text(f"import time\nwhile True:\n    open({str(beat)!r}, 'a').write('x'); time.sleep(0.1)\n")
    env = {**os.environ, "SHIFTBAR_CHECKS": str(tmp_path / "checks"), "PYTHONPATH": str(Path(turns.__file__).parents[1])}
    env.pop(turns.NESTED, None)
    check = subprocess.Popen([sys.executable, "-m", "claude_swap", "check", f'"{Path(sys.executable).as_posix()}" "{script.as_posix()}"'], env=env)
    try:
        deadline = time.time() + 30
        while not beat.exists() and time.time() < deadline:
            time.sleep(0.1)
        assert beat.exists()
    finally:
        check.kill()
        check.wait(10)
    time.sleep(1)
    size = beat.stat().st_size
    time.sleep(1)
    assert beat.stat().st_size == size


# ---------------------------------------------------------------- the agents' instructions

@pytest.fixture
def clis(tmp_path):
    for name in (".claude", ".codex", ".gemini"):
        (tmp_path / name).mkdir()
    return tmp_path


def test_setup_then_undo_leaves_every_file_as_it_was(clis):
    mine = "# My rules\r\n\r\nBe brief. Ünïcode stays.\r\n".encode()
    (clis / ".claude" / "CLAUDE.md").write_bytes(mine)
    assert not turns.is_set_up(clis)
    changed, left = turns.set_up(True, clis, "C:/x/cswap.exe")
    assert left == []
    assert {f.parent.name for f in changed} == {".claude", ".codex", ".gemini"}  # Grok is not installed here
    text = (clis / ".claude" / "CLAUDE.md").read_bytes().decode()
    assert text.startswith("# My rules\r\n") and "'C:/x/cswap.exe' check 'npm test'" in text and "\n" not in text.replace("\r\n", "")
    assert turns.is_set_up(clis)
    assert turns.set_up(True, clis, "C:/x/cswap.exe") == ([], [])  # nothing new to say
    turns.set_up(True, clis, "C:/moved/cswap.exe")
    assert (clis / ".claude" / "CLAUDE.md").read_text(encoding="utf-8").count(turns.BEGIN) == 1
    turns.set_up(False, clis)
    assert (clis / ".claude" / "CLAUDE.md").read_bytes() == mine
    assert not (clis / ".codex" / "AGENTS.md").exists()  # it held only our part


def test_text_added_after_our_part_survives_the_undo(clis):
    turns.set_up(True, clis, "cswap")
    file = clis / ".codex" / "AGENTS.md"
    file.write_text(file.read_text(encoding="utf-8") + "\nMine, later.\n", encoding="utf-8")
    turns.set_up(False, clis)
    assert file.read_text(encoding="utf-8").strip() == "Mine, later."


def test_a_file_that_is_not_text_is_left_alone(clis, capsys):
    (clis / ".codex" / "AGENTS.md").write_bytes(b"\xff\xfe\x00bad")
    turns.set_up(True, clis, "cswap")
    assert (clis / ".codex" / "AGENTS.md").read_bytes() == b"\xff\xfe\x00bad"


def test_status_lists_the_checks(queue, capsys):
    record = {"id": "a", "pid": os.getpid(), "queued": 1, "start": time.time() - 5, "workers": 3, "label": "Unit tests"}
    queue.hold(record)
    queue.write(record)
    assert turns.main(["--status"]) == 0
    assert "Unit tests  (3 workers, 5s)" in capsys.readouterr().out
    turns.main(["--status", "--json"])
    assert json.loads(capsys.readouterr().out)["runs"][0]["id"] == "a"


@pytest.mark.parametrize("missing", [turns.BEGIN, turns.END])
def test_with_one_marker_gone_nothing_of_the_persons_is_touched(clis, missing):
    file = turns.instruction_files(clis)["claude"]
    turns.set_up(True, clis, "cswap")
    file.write_text(file.read_text(encoding="utf-8").replace(missing, "") + "\nMy own notes.\n", encoding="utf-8")
    before = file.read_bytes()
    for on in (True, True, False):
        _, left = turns.set_up(on, clis, "cswap")
        assert any(str(file) in why for why in left)
        assert file.read_bytes() == before


def test_every_copy_of_our_part_goes(clis):
    file = turns.instruction_files(clis)["claude"]
    before = file.read_bytes() if file.exists() else b""
    part = turns.instructions("cswap").encode()
    file.write_bytes(before + b"\n\n" + part + b"\n\nbetween\n\n" + part + b"\n")
    turns.set_up(False, clis, "cswap")
    after = file.read_bytes()
    assert turns.BEGIN.encode() not in after and b"between" in after and after.startswith(before)


@pytest.mark.parametrize("raw", [b"\xef\xbb\xbf# Mine\r\none\ntwo", b"# Mine\n\n\n\n", b"no end of line", b"a\r\nb\r\n"])
def test_the_undo_gives_back_every_byte(clis, raw):
    file = turns.instruction_files(clis)["claude"]
    file.write_bytes(raw)
    turns.set_up(True, clis, "cswap")
    assert file.read_bytes() != raw
    turns.set_up(False, clis, "cswap")
    assert file.read_bytes() == raw


def test_a_file_that_cannot_be_written_stops_none_of_the_others(clis, monkeypatch):
    files = list(turns.instruction_files(clis).values())
    real = turns._replace

    def fail_first(file, content):
        if file == files[0]:
            raise PermissionError(13, "Permission denied")
        real(file, content)

    monkeypatch.setattr(turns, "_replace", fail_first)
    changed, left = turns.set_up(True, clis, "cswap")
    assert files[0] not in changed and len(left) == 1 and len(changed) >= 1


def test_a_record_left_by_a_killed_check_does_not_count_though_its_number_lives(queue):
    stale = {"id": "z", "pid": os.getpid(), "queued": 0, "start": 0, "workers": 0, "waiting": True}
    queue.live.mkdir(parents=True, exist_ok=True)
    queue.write(stale)  # nobody holds its lock
    assert queue.grant(put(queue, "a", 1, waiting=True), reading=PLENTY) > 0


def test_without_a_queue_folder_the_command_still_runs(queue, tmp_path, monkeypatch, capfd):
    (tmp_path / "file").write_text("x")
    monkeypatch.setenv("SHIFTBAR_CHECKS", str(tmp_path / "file" / "checks"))
    assert turns.run("exit 7", queue=turns.Queue(cores=12)) == 7
    assert "without a turn" in capfd.readouterr().err


@pytest.mark.parametrize("command", [r"printf '%s\n' 'a\\b'", r"printf %s\\n a b", "echo one\necho two", "echo \"a 'b' $((1+2))\"", "echo 'x  y' | cat"])
def test_a_command_reaches_the_shell_as_written(queue, tmp_path, command, capfd):
    start, _ = turns.shell_command("true")
    if not isinstance(start, list):
        pytest.skip("no bash here")
    script = tmp_path / "same.sh"
    script.write_bytes(command.encode())
    want = subprocess.run([start[0], script.as_posix()], capture_output=True, text=True).stdout
    assert turns.run(command, queue=queue) == 0
    assert capfd.readouterr().out == want


@pytest.mark.skipif(sys.platform == "win32", reason="signals")
def test_what_ignores_the_first_signal_is_ended_all_the_same(queue, tmp_path):
    mark = tmp_path / "mark"
    assert turns.run(f"trap '' TERM; (trap '' TERM; while :; do date > {mark}; sleep 0.1; done) & wait", timeout=1, queue=queue) == 124
    time.sleep(0.3)
    mark.unlink(missing_ok=True)
    time.sleep(0.5)
    assert not mark.exists()
    assert turns.run("kill -SEGV $$", queue=queue) == 139


def test_the_undo_never_joins_two_of_the_persons_lines(clis):
    file = turns.instruction_files(clis)["claude"]
    file.write_bytes(b"above")
    turns.set_up(True, clis, "/x/cswap")
    file.write_bytes(file.read_bytes().rstrip(b"\n") + b"\nbelow\n")
    turns.set_up(False, clis)
    assert file.read_bytes() == b"above\nbelow\n"


def test_a_path_with_an_apostrophe_is_quoted_for_both_shells():
    said = turns.instructions("/Users/o'neil/cswap")
    assert "'/Users/o'\\''neil/cswap' check" in said and "& '/Users/o''neil/cswap' check" in said


def test_a_secret_in_a_command_is_not_in_the_queue(queue, monkeypatch):
    seen = []
    hold = queue.hold
    monkeypatch.setattr(queue, "hold", lambda record: (seen.append(record["command"]), hold(record)))
    turns.run("MY_TOKEN=" + "abc12345 true", queue=queue)
    assert seen == ["MY_TOKEN=*** true"]


def test_two_copies_of_our_part_leave_the_lines_apart(clis):
    file = turns.instruction_files(clis)["claude"]
    part = turns.instructions("/x/cswap").encode()
    file.write_bytes(b"Rule A\n" + part + b"\n" + part + b"\nRule B\n")
    turns.set_up(False, clis)
    assert file.read_bytes() == b"Rule A\nRule B\n"
