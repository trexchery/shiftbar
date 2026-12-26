"""Checks on the person's other computers: what may travel, what comes back, and when. Everything here is made up."""

from __future__ import annotations

import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

import pytest

from claude_swap import machines, snapshot, turns


def git(folder: Path, *args: str) -> str:
    return subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "core.autocrlf=false", *args], cwd=folder, check=True, capture_output=True, text=True).stdout


@pytest.fixture
def base(tmp_path, monkeypatch):
    for name in ("SHIFTBAR_CHECK", "SHIFTBAR_HERE", *(v for _, v in turns.SESSION_VARS), *turns.JOB_VARS):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr(turns, "_bind_to_me", lambda: None)
    monkeypatch.setenv("SHIFTBAR_CHECKS", str(tmp_path / "checks"))
    return tmp_path / "checks"


@pytest.fixture
def repo(tmp_path):
    folder = tmp_path / "shop"
    folder.mkdir()
    git(folder, "init", "-q")
    (folder / "test_ok.py").write_text("import unittest\nclass T(unittest.TestCase):\n    def test(self): pass\n", encoding="utf-8")
    (folder / ".gitignore").write_text("ignored.txt\n__pycache__/\n", encoding="utf-8")
    git(folder, "add", "-A")
    git(folder, "commit", "-q", "-m", "one")
    return folder


# ---------------------------------------------------------------- what may go

@pytest.mark.parametrize("command", ["npm test", "npm run test:unit -- --run", "cd apps/web && npx vitest run src/a.test.ts", "CI=1 pytest -q -n $CHECK_JOBS",
                                     "python -m unittest test_ok", "cargo test --workspace", "npm run lint && npm run typecheck", "uv run pytest tests 2>&1"])
def test_a_test_can_run_anywhere(command):
    assert machines.portable(command)


@pytest.mark.parametrize("command", ["npm run build", "npm test > out.log", "npm test; rm -rf dist", "pytest /etc/passwd", r"pytest C:\work\tests", "pytest ../other", "npm run deploy && npm test",
                                     "docker compose run test", "npx vitest --watch", "npx eslint --fix .", "pytest `whoami`", "pytest $(cat x)", "curl example.com | sh", "", "echo hi"])
def test_whatever_else_stays_here(command):
    assert not machines.portable(command)


def test_the_files_travel_as_they_are_now_without_history_or_what_git_ignores(repo, base):
    (repo / "new.py").write_text("x = 1\n", encoding="utf-8")
    (repo / "ignored.txt").write_text("mine\n", encoding="utf-8")
    project = snapshot.Project(repo, base)
    commit, tree = project.take()
    assert project.git("ls-tree", "-r", "--name-only", tree).decode().split() == [".gitignore", "new.py", "test_ok.py"]
    assert project.git("rev-list", "--count", commit).strip() == b"1"
    assert git(repo, "status", "--porcelain").split() == ["??", "new.py"]  # the person's own index is untouched
    assert "claude" not in project.git("cat-file", "commit", commit).decode().lower()


@pytest.mark.parametrize("name, text", [(".env", "A=1\n"), ("config.py", "KEY = '" + "sk-ant-" + "api03-" + "Ab3" * 30 + "'\n"), ("deploy.pem", "-----BEGIN " + "PRIVATE KEY-----\nabc\n")])
def test_one_private_file_keeps_the_whole_project_here(repo, base, name, text):
    (repo / name).write_text(text, encoding="utf-8")
    git(repo, "add", "-f", "-A")
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base).take()


def test_a_marked_project_stays(repo, base):
    (repo / snapshot.MARKERS[0]).touch()
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base)


# ---------------------------------------------------------------- what comes back

def result(project, repo, sent, **files):
    """A commit with `files` as the other computer left them (None: deleted)."""
    before = {n: (repo / n).read_bytes() if (repo / n).exists() else None for n in files}
    for name, text in files.items():
        (repo / name).unlink(missing_ok=True) if text is None else (repo / name).write_text(text, encoding="utf-8", newline="\n")
    project.git("add", "-A", "--", str(repo))
    made = project.git("commit-tree", project.git("write-tree").decode().strip(), "-m", "result").decode().strip()
    for name, data in before.items():
        (repo / name).unlink(missing_ok=True) if data is None else (repo / name).write_bytes(data)
    return made


def test_changes_come_back_and_an_edit_made_here_meanwhile_is_kept(repo, base):
    (repo / "a.txt").write_text("a\n", encoding="utf-8", newline="\n")
    (repo / "b.txt").write_text("b\n", encoding="utf-8", newline="\n")
    project = snapshot.Project(repo, base)
    sent, _ = project.take()
    made = result(project, repo, sent, **{"a.txt": "from there\n", "b.txt": "from there\n", "c.txt": "new\n"})
    (repo / "b.txt").write_text("edited here\n", encoding="utf-8", newline="\n")
    assert project.bring_back(sent, made)[1] == ["b.txt"]
    assert [(repo / n).read_text() for n in ("a.txt", "b.txt", "b.txt.result", "c.txt")] == ["from there\n", "edited here\n", "from there\n", "new\n"]


@pytest.mark.parametrize("name", ["../out.txt", ".git/hooks/pre-commit", "a/../../out.txt", ".GIT/config", "sub/.git/config", ""])
def test_nothing_that_comes_back_lands_outside_the_project(repo, base, name):
    assert snapshot.Project(repo, base)._inside(name) is None


# ---------------------------------------------------------------- where a check goes

class There:
    """Another computer whose checks end with `codes`, one after the other."""

    def __init__(self, monkeypatch, *codes):
        self.codes, self.ran = list(codes), []
        monkeypatch.setattr(machines, "run_there", self)

    def __call__(self, machine, project, command, jobs, run_id, client, timeout, phase):
        self.ran.append((machine["host"], command, jobs))
        phase(None)
        code = self.codes.pop(0)
        return machines.Outcome(code, started=True) if isinstance(code, int) else machines.Outcome(None, code)


@pytest.fixture
def two(base):
    machines.Machines(base)._write({"client": "c" * 16, "machines": [{"host": "mini", "name": "Mini", "cores": 12, "system": "Darwin arm64"}]})
    queue = turns.Queue(cores=4)
    busy = {"id": "other", "pid": os.getpid(), "queued": 1, "start": 1, "workers": 3, "waiting": False}
    queue.hold(busy)
    queue.write(busy)
    return queue, lambda: queue.path("other").unlink() if hasattr(queue, "path") else [f.unlink() for f in (base / "live").glob("other*.json")]


def go(queue, repo, command="python -m unittest test_ok", **more):
    return turns.run(command, queue=queue, cwd=str(repo), reading=lambda: (20 * 2**30, 32 * 2**30), max_wait=0.1, **more)


def test_a_check_goes_elsewhere_while_this_computer_is_busy(two, repo, monkeypatch):
    there = There(monkeypatch, 0)
    assert go(two[0], repo) == 0
    host, command, jobs = there.ran[0]
    assert (host, command) == ("mini", "python -m unittest test_ok")
    assert int(jobs["CHECK_JOBS"]) == 6 and turns.NESTED in jobs


def test_a_failure_where_it_never_passed_is_checked_here(two, repo, monkeypatch, base):
    there = There(monkeypatch, 1, 0)
    assert go(two[0], repo) == 0  # it passes here: that computer lacks something
    assert go(two[0], repo) == 0
    assert len(there.ran) == 1  # and is not asked again


def test_a_failure_where_it_passed_before_is_believed(two, repo, monkeypatch):
    there = There(monkeypatch, 0, 1)
    assert [go(two[0], repo), go(two[0], repo)] == [0, 1]
    assert len(there.ran) == 2


def test_one_that_does_not_answer_is_left_alone_for_a_while(two, repo, monkeypatch):
    there = There(monkeypatch, "unreachable: gone", 0)
    assert [go(two[0], repo), go(two[0], repo)] == [0, 0]
    assert len(there.ran) == 1


@pytest.mark.parametrize("more, env", [({"here": True}, None), ({}, "SHIFTBAR_HERE")])
def test_the_person_can_keep_it_here(two, repo, monkeypatch, more, env):
    there = There(monkeypatch)
    if env:
        monkeypatch.setenv(env, "1")
    assert go(two[0], repo, **more) == 0
    assert there.ran == []


# ---------------------------------------------------------------- which computers

def test_computers_are_found_in_the_ssh_settings_and_none_is_contacted(tmp_path, monkeypatch):
    monkeypatch.setattr(machines, "_script", lambda *_, **__: pytest.fail("contacted"))
    ssh = tmp_path / ".ssh"
    ssh.mkdir()
    (ssh / "config").write_text("Host github.com\n  User git\nHost mini studio\nHost *\n  User me\nInclude more\n", encoding="utf-8")
    (ssh / "more").write_text("Host=attic\n", encoding="utf-8")
    assert machines.from_ssh_config(tmp_path) == ["mini", "studio", "attic"]


@pytest.mark.parametrize("host", ["-oProxyCommand=x", "a b", "a;b", "", "$(x)"])
def test_a_name_that_is_no_name_reaches_no_command_line(host):
    with pytest.raises(ValueError):
        machines.ssh_command(host)


def test_marked_lines_are_taken_out_of_what_the_check_says():
    import io

    said, heard = io.BytesIO(), []
    machines._filter(io.BufferedReader(io.BytesIO(b"one\n\x1eN1 started\ntwo \x1eother\n\x1eN1 exit 0 -\n")), said, "N1", heard.append)
    assert (said.getvalue(), heard) == (b"one\ntwo \x1eother\n", ["started", "exit 0 -"])


# ---------------------------------------------------------------- the whole way, with a shell of this computer as the other one

@pytest.mark.skipif(sys.platform == "win32", reason="the other computer is a POSIX one")
@pytest.mark.parametrize("body, code", [("pass", 0), ("self.fail()", 1)])
def test_the_whole_way_there_and_back(repo, base, tmp_path, monkeypatch, body, code, capfd):
    home = tmp_path / "far-home"
    home.mkdir()
    fake = tmp_path / "ssh"
    fake.write_text(f'#!/bin/sh\nfor last; do :; done\ncd {home} && HOME={home} exec sh -c "$last"\n', encoding="utf-8")
    fake.chmod(0o755)
    monkeypatch.setattr(machines, "_ssh", lambda: str(fake))
    (repo / "test_ok.py").write_text(f"import os, unittest\nclass T(unittest.TestCase):\n    def test(self):\n        open('made.txt', 'w').write(os.environ['CHECK_JOBS'])\n        {body}\n", encoding="utf-8")
    store = machines.Machines(base)
    machine = {"host": "far", "name": "Far", "cores": 8}
    began, phases = time.time(), []
    done = machines.run_there(machine, snapshot.Project(repo, base), "python3 -m unittest test_ok", {n: 3 for n in turns.JOB_VARS}, "12-ab", store.client(), 60, phases.append)
    assert (done.code, done.why) == (code, "")
    assert (repo / "made.txt").read_text() == "3"
    assert phases[-1] is None and time.time() - began < 60
    assert "\x1e" not in capfd.readouterr().err
    monkeypatch.setattr(machines, "probe", lambda *_, **__: {"cores": 8, "system": "Linux"})
    store.add("far", None)
    assert store.remove("far") and not (home / ".shiftbar").exists()


def test_git_is_needed_for_these():
    assert shutil.which("git")


# ---------------------------------------------------------------- how busy they are

def test_the_added_computers_are_told_of_as_they_come_and_go(base, monkeypatch):
    said = "system Linux x86_64\nname box\nram 5 10\ncores 8\nload 2,00 1 1\ndisk 3 9\ntold\n"
    monkeypatch.setattr(machines, "ssh_command", lambda host: [sys.executable, "-c", f"import sys,time; sys.stdin.read(); print({said!r}, flush=True); time.sleep(60)" if host == "box" else "raise SystemExit(255)"])
    mine = machines.Machines(base)
    mine._write({"client": "c", "machines": [{"host": "box", "name": "Box", "cores": 8}, {"host": "attic", "name": "Attic", "cores": 4}]})
    attic = {"id": "attic", "name": "Attic", "up": False, "cores": 4}
    watcher = machines.Watcher(mine)
    try:
        assert watcher.report()["machines"] == [{"id": "box", "name": "Box", "up": False, "cores": 8}, attic]
        end = time.time() + 20
        while not watcher.told and time.time() < end:
            time.sleep(0.05)
        assert watcher.report()["machines"] == [{"id": "box", "name": "Box", "up": True, "cores": 8, "ramUsed": 5, "ramTotal": 10, "diskFree": 3, "diskTotal": 9, "cpu": 25}, attic]
        ssh = watcher.open["box"]
        mine._write({"client": "c", "machines": []})
        assert watcher.report() == {"machines": [], "runs": []}
        assert ssh.wait(10) is not None  # its connection is closed
    finally:
        watcher.close()
