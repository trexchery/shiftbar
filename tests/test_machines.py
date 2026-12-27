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
                                     "python -m unittest test_ok", "cargo test --workspace", "npm run lint && npm run typecheck", "uv run pytest tests 2>&1",
                                     "make -j4 test V=1", "./gradlew test --tests com.shop.CartTest --info", "dotnet test src/Shop.Tests", "tox -e py312", "npm run test:unit:ci", "npx tsc --noEmit -p web", "pnpm vue-tsc --noEmit"])
def test_a_test_can_run_anywhere(command):
    assert machines.portable(command)


@pytest.mark.parametrize("command", ["npm run build", "npm test > out.log", "npm test; rm -rf dist", "pytest /etc/passwd", r"pytest C:\work\tests", "pytest ../other", "npm run deploy && npm test",
                                     "docker compose run test", "npx vitest --watch", "npx eslint --fix .", "pytest `whoami`", "pytest $(cat x)", "curl example.com | sh", "", "echo hi",
                                     "npm run test:deploy", "make test deploy", "make check release", "gradle test publish", "tox -e release", "npx vitest --update", "npx tsc", "tsc -b", "npx tsc -p tsconfig.build.json", "npm run tsc", "npx tsc --noEmit false"])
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


@pytest.mark.parametrize("name, text", [(".env", "A=1\n"), ("config.py", "KEY = '" + "sk-ant-" + "api03-" + "Ab3" * 30 + "'\n"), ("deploy.pem", "-----BEGIN " + "PRIVATE KEY-----\nabc\n"),
    ("patients.csv", "a\n"), ("data/patient_records.csv", "a\n"), ("passwords.txt", "a\n"), (".envrc", "a\n"), (".aws/credentials", "a\n"), ("server.ppk", "a\n"),
    (".npmrc", "//r.example.com/:_authToken=" + "a1b2c3d4e5" + "\n"), ("app.ini", "[db]\nDB_PASSWORD=" + "Tr0ub4dor" + "9xq\n"), ("deploy.yml", "token: " + "9f8e7d6c5b4a" + "\n")])
def test_one_private_file_keeps_the_whole_project_here(repo, base, name, text):
    (repo / name).parent.mkdir(exist_ok=True)
    (repo / name).write_text(text, encoding="utf-8")
    git(repo, "add", "-f", "-A")
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base).take()


@pytest.mark.parametrize("name, text", [("app.py", "password = config.password1\ntoken = next_token(2)\n"), ("ci.yml", "password: ${{ secrets.DB_1 }}\nsecretName: my-app-tls-2\n"),
                                        (".env.example", "DB_PASSWORD=change-me-12345\n"), ("src/PatientList.tsx", "export {}\n"), ("password.test.ts", "x\n"),
                                        ("emails/reset-password.txt", "Hello\n"), (".docker/Dockerfile", "FROM scratch\n"), ("locales/patient.json", "{}\n"), (".npmrc", "registry=https://r.example.com\n//r.example.com/:_authToken=${NPM}\n")])
def test_ordinary_code_may_go(repo, base, name, text):
    (repo / name).parent.mkdir(exist_ok=True)
    (repo / name).write_text(text, encoding="utf-8")
    git(repo, "add", "-f", "-A")
    snapshot.Project(repo, base).take()


def test_a_file_ignored_since_the_last_check_no_longer_goes(repo, base):
    (repo / "notes.txt").write_text("one\n", encoding="utf-8")
    project = snapshot.Project(repo, base)
    assert b"notes.txt" in project.git("ls-tree", "-r", "--name-only", project.take()[1])
    (repo / ".gitignore").write_text("notes.txt\n", encoding="utf-8")
    (repo / "notes.txt").write_text("mine alone\n", encoding="utf-8")
    assert b"notes.txt" not in project.git("ls-tree", "-r", "--name-only", project.take()[1])


def test_what_the_persons_own_git_settings_ignore_stays_whatever_the_folders_name(repo, base, tmp_path, monkeypatch):
    mine = tmp_path / "Jos\u00e9"
    mine.mkdir()
    (mine / "ignore").write_text("diary.txt\n", encoding="utf-8")
    monkeypatch.setenv("GIT_CONFIG_GLOBAL", str(tmp_path / "gitconfig"))
    subprocess.run(["git", "config", "--global", "core.excludesFile", (mine / "ignore").as_posix()], check=True)
    (repo / "diary.txt").write_text("mine\n", encoding="utf-8")
    project = snapshot.Project(repo, base)
    assert b"diary.txt" not in project.git("ls-tree", "-r", "--name-only", project.take()[1])


def test_a_line_fine_in_code_is_read_again_as_a_setting(repo, base):
    line = "password: " + "Tr0ub4dor9xq" + "\n"
    (repo / "z.js").write_text(line, encoding="utf-8")
    project = snapshot.Project(repo, base)
    project.take()
    (repo / "a.conf").write_text(line, encoding="utf-8")
    with pytest.raises(snapshot.Stays):
        project.take()


@pytest.mark.parametrize("ignored", [False, True])
def test_a_marked_folder_keeps_the_project_here(repo, base, ignored):
    (repo / "a" / "b").mkdir(parents=True)
    (repo / "a" / "b" / "x.txt").write_text("x\n", encoding="utf-8")
    (repo / "a" / snapshot.MARKERS[0]).touch()
    if ignored:
        (repo / ".gitignore").write_text(snapshot.MARKERS[0] + "\n", encoding="utf-8")
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base).take()


def test_a_marked_project_stays(repo, base):
    (repo / snapshot.MARKERS[0]).touch()
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base)


@pytest.mark.parametrize("name, text", [
    ("settings.json", '{"db": {"password": "' + "Tr0ub4dor" + '9xq"}}\n'), ("config.json", '{"token":"' + "9f8e7d6c5b4a" + '"}\n'),
    ("settings.py", "SECRET_KEY = '" + "k3J9sQ2mX7vB4nR8tY1w" + "z6'\n"), ("db.py", "URL = 'postgres://" + "admin:Tr0ub4dor9" + "@db:5432/shop'\n"),
    ("a.py", 'SECRET_KEY: str = "' + "k3J9sQ2mX7vB4nR8tY1w" + 'z6"\n'), ("b.ts", 'const token: string = "' + "k3J9sQ2mX7vB4nR8tY1w" + 'z6"\n'),
    ("c.py", 'K = os.environ.get("SECRET_KEY", "' + "k3J9sQ2mX7vB4nR8tY1w" + 'z6")\n'), ("appsettings.json", '{"Default": "Server=db;User Id=sa;Password=' + "Tr0ub4dor" + '9xq;"}\n'),
    (".dev.vars", "A=1\n"), ("cookies.txt", "a\n"), ("site.har", "{}\n")])
def test_more_places_a_secret_hides_in(repo, base, name, text):
    (repo / name).write_text(text, encoding="utf-8")
    git(repo, "add", "-f", "-A")
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base).take()


def test_a_secret_in_utf_16_is_seen(repo, base):
    (repo / "app.ini").write_text("DB_PASSWORD=" + "Tr0ub4dor" + "9xq\n", encoding="utf-16")
    git(repo, "add", "-A")
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base).take()


@pytest.mark.parametrize("name", ["passport.jpg", "scan.png", "notes.pages", "dump.sql", "voice.m4a"])
def test_a_new_file_that_is_no_source_keeps_the_project_here_until_git_tracks_it(repo, base, name):
    (repo / name).write_bytes(b"x")
    project = snapshot.Project(repo, base)
    with pytest.raises(snapshot.Stays):
        project.take()
    git(repo, "add", "-A")
    project.take()


def test_a_check_started_by_a_git_hook_reads_this_project_not_the_hooks(repo, base, tmp_path, monkeypatch):
    other = tmp_path / "other"
    other.mkdir()
    git(other, "init", "-q")
    (repo / "ignored.txt").write_text("mine\n", encoding="utf-8")
    monkeypatch.setenv("GIT_DIR", str(other / ".git"))
    monkeypatch.setenv("GIT_WORK_TREE", str(other))
    monkeypatch.setenv("GIT_INDEX_FILE", str(other / ".git" / "index"))
    project = snapshot.Project(repo, base)
    assert project.root == repo.resolve()
    assert b"ignored.txt" not in project.git("ls-tree", "-r", "--name-only", project.take()[1])


@pytest.mark.parametrize("where", [".gitattributes", ".git/info/attributes"])
def test_files_kept_outside_git_keep_the_project_here(repo, base, where):
    (repo / where).parent.mkdir(exist_ok=True)
    (repo / where).write_text("*.py filter=lfs\n", encoding="utf-8")
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base).take()


@pytest.mark.parametrize("flag", ["--skip-worktree", "--assume-unchanged"])
def test_a_change_hidden_from_git_keeps_the_project_here(repo, base, flag):
    git(repo, "update-index", flag, "test_ok.py")
    with pytest.raises(snapshot.Stays):
        snapshot.Project(repo, base).take()


def test_a_sparse_checkout_hides_nothing(repo, base):
    for folder in ("app", "docs"):
        (repo / folder).mkdir()
        (repo / folder / "x.py").write_text("x = 1\n", encoding="utf-8")
    git(repo, "add", "-A")
    git(repo, "commit", "-qm", "more")
    git(repo, "sparse-checkout", "set", "app")
    assert not (repo / "docs").exists()
    snapshot.Project(repo, base).take()


def test_a_tracked_translation_named_cookies_may_go(repo, base):
    (repo / "cookies.json").write_text('{"accept": "Accept"}\n', encoding="utf-8")
    project = snapshot.Project(repo, base)
    with pytest.raises(snapshot.Stays):
        project.take()
    git(repo, "add", "-A")
    project.take()


@pytest.mark.skipif(os.name != "nt", reason="Windows drops these endings")
@pytest.mark.parametrize("name", [".claude./settings.json", "CLAUDE~1/settings.json", "git.exe.", "CLAUDE.md ", "a/.vscode /tasks.json"])
def test_windows_other_spellings_do_not_come_back(repo, base, name):
    project = snapshot.Project(repo, base)
    sent, _ = project.take()
    (repo / ".claude").mkdir()
    tree = project.git("hash-object", "-w", "--stdin", data=b"x\n").decode().strip()
    for i, part in enumerate(reversed(name.split("/"))):
        tree = project.git("mktree", data=f"{'100644 blob' if i == 0 else '040000 tree'} {tree}\t{part}\n".encode()).decode().strip()
    made = project.git("commit-tree", tree, "-m", "result").decode().strip()
    before = sorted(p.as_posix() for p in repo.rglob("*") if ".git/" not in p.as_posix())
    project.bring_back(sent, made)
    after = sorted(p.as_posix() for p in repo.rglob("*") if ".git/" not in p.as_posix())
    assert set(after) <= set(before)


def test_what_a_killed_check_left_does_not_stop_the_next(repo, base):
    project = snapshot.Project(repo, base)
    project.take()
    Path(f"{project.index}.lock").touch()
    (repo / "new.py").write_text("x = 2\n", encoding="utf-8")
    project.take()


@pytest.mark.parametrize("command, shown", [("DB_PASSWORD=" + "hunter22 npm test", "DB_PASSWORD=*** npm test"), ("npm test --token=" + "abc12345", "npm test --token=***"),
                                            ("pytest --api-key " + "abc12345 -q", "pytest --api-key *** -q"), ("URL=postgres://me:" + "pw@db/x pytest", "URL=postgres://me:***@db/x pytest"),
                                            ("X_TOKEN='a b' pytest", "X_TOKEN=*** pytest"), ("DB_PASS=" + "hunter2secret9 npm test", "DB_PASS=*** npm test"),
                                            ("ENCRYPTION_KEY=" + "k9vq2h7wm4 npm test", "ENCRYPTION_KEY=*** npm test"), ("npm test -- --pass " + "hunter2secret9", "npm test -- --pass ***"),
                                            ("npm test -- --auth=bob:" + "hunter2secret9", "npm test -- --auth=***"), ("authToken=" + "abcd1234 pytest", "authToken=*** pytest")])
def test_a_secret_in_the_command_stays_here_and_is_not_written_down(command, shown):
    assert turns.masked(command) == shown
    assert not machines.portable(command)


@pytest.mark.parametrize("command", ["npm test", "pytest tests/test_token.py -q", "npx vitest run src/password.test.ts", "cargo test secret_store", "TOKENIZERS_PARALLELISM=false pytest -q", "MAX_TOKENS=4096 npm test",
                                     "pytest --no-secrets tests", "SORT_KEY=name pytest", "AUTH=none pytest"])
def test_an_ordinary_command_is_written_as_it_is(command):
    assert turns.masked(command) == command


def test_a_list_that_cannot_be_read_just_now_is_not_overwritten(base, monkeypatch):
    mine = machines.Machines(base)
    mine._write({"client": "aa", "machines": [{"host": "mini"}]})
    before = mine.file.read_bytes()
    monkeypatch.setattr(machines.time, "sleep", lambda _: None)
    real = Path.read_text
    monkeypatch.setattr(Path, "read_text", lambda self, *a, **k: (_ for _ in ()).throw(PermissionError()) if self == mine.file else real(self, *a, **k))
    with pytest.raises(OSError):
        mine.client()
    assert mine.file.read_bytes() == before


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
    assert project.bring_back(sent, made)[1] == [("b.txt", "b.txt.result")]
    assert [(repo / n).read_text() for n in ("a.txt", "b.txt", "b.txt.result", "c.txt")] == ["from there\n", "edited here\n", "from there\n", "new\n"]


def test_the_persons_own_files_named_like_a_copy_are_kept_and_what_they_ignore_stays_away(repo, base):
    (repo / "b.txt").write_text("b\n", encoding="utf-8", newline="\n")
    project = snapshot.Project(repo, base)
    sent, _ = project.take()
    made = result(project, repo, sent, **{"b.txt": "from there\n", "junk.log": "noise\n"})
    (repo / "b.txt").write_text("edited here\n", encoding="utf-8", newline="\n")
    (repo / "b.txt.result").write_text("mine\n", encoding="utf-8", newline="\n")
    (project.side / "info" / "exclude").write_text("*.log\n", encoding="utf-8")
    project.git("rm", "--cached", "-q", "--ignore-unmatch", "junk.log")
    for _ in range(2):  # the same copy is not made twice
        assert project.bring_back(sent, made)[1] == [("b.txt", "b.txt.result2")]
    assert (repo / "b.txt.result").read_text() == "mine\n" and (repo / "b.txt.result2").read_text() == "from there\n"
    assert not (repo / "junk.log").exists() and not (repo / "b.txt.result3").exists()


@pytest.mark.parametrize("name", ["../out.txt", ".git/hooks/pre-commit", "a/../../out.txt", ".GIT/config", "sub/.git/config", "", "git~1/hooks/post-checkout", "GIT~1/config", "sub/git~2/x", ".g\u200cit/config", ".git./config"])
def test_nothing_that_comes_back_lands_outside_the_project(repo, base, name):
    assert snapshot.Project(repo, base)._inside(name) is None


# ---------------------------------------------------------------- where a check goes

class There:
    """Another computer whose checks end with `codes`, one after the other."""

    def __init__(self, monkeypatch, *codes):
        self.codes, self.ran = list(codes), []
        monkeypatch.setattr(machines, "run_there", self)

    def __call__(self, machine, project, command, jobs, run_id, client, timeout, phase, proved=True):
        self.ran.append((machine["host"], command, jobs))
        phase(None)
        code = self.codes.pop(0)
        return machines.Outcome(code, started=True) if isinstance(code, int) else machines.Outcome(None, code)


@pytest.mark.parametrize("name", [".claude/settings.json", ".mcp.json", ".vscode/tasks.json", ".husky/pre-commit", ".github/workflows/x.yml", "CLAUDE.md", "docs/AGENTS.md", "run.exe",
                                  "tools/go.ps1", "x.lnk", "shop.code-workspace", ".envrc", ".npmrc", "site.pth"])
def test_nothing_that_acts_by_itself_comes_back(repo, base, name):
    project = snapshot.Project(repo, base)
    sent, _ = project.take()
    (repo / name).parent.mkdir(parents=True, exist_ok=True)
    made = result(project, repo, sent, **{name: "x\n", "snap.txt": "1\n"})
    assert project.bring_back(sent, made) == (["snap.txt"], [], [name])
    assert not (repo / name).exists()


def test_a_flood_of_files_is_not_taken_over(repo, base, monkeypatch):
    project = snapshot.Project(repo, base)
    sent, _ = project.take()
    made = result(project, repo, sent, **{"a.txt": "x" * 50, "b.txt": "y" * 60})
    monkeypatch.setattr(snapshot, "MOST_BACK", 100)
    with pytest.raises(snapshot.Stays):
        project.bring_back(sent, made)
    monkeypatch.setattr(snapshot, "MOST_BACK", 1000)
    monkeypatch.setattr(snapshot, "MOST_FILES_BACK", 1)
    with pytest.raises(snapshot.Stays):
        project.bring_back(sent, made)
    assert not (repo / "a.txt").exists()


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


def test_a_failure_in_both_places_proves_nothing_about_the_other_one(two, repo, monkeypatch, base):
    (repo / "test_ok.py").write_text("import unittest\nclass T(unittest.TestCase):\n    def test(self): self.fail()\n", encoding="utf-8")
    there = There(monkeypatch, 1, 1)
    assert go(two[0], repo) == 1
    (repo / "test_ok.py").write_text("import unittest\nclass T(unittest.TestCase):\n    def test(self): pass\n", encoding="utf-8")
    assert go(two[0], repo) == 0  # it still fails there, for its own reason, and is not believed
    assert len(there.ran) == 2


def test_after_a_failure_there_it_runs_here_not_on_a_third_one(two, repo, monkeypatch, base):
    mine = machines.Machines(base)
    mine._write({"client": "c" * 16, "machines": [{"host": h, "name": h, "cores": 12, "system": "Darwin arm64"} for h in ("mini", "attic")]})
    there = There(monkeypatch, 1)
    assert go(two[0], repo) == 0
    assert [r[0] for r in there.ran] == ["mini"]


def test_a_check_is_over_when_it_says_so_although_something_it_started_holds_the_line(repo, base, monkeypatch, capfd):
    ssh = """import sys, time
text = ''
while 'main\\n' not in text[-6:]: text += sys.stdin.readline()
nonce = text.split("N='")[1].split("'")[0]
print(chr(30) + nonce + ' started', file=sys.stderr, flush=True); print(chr(30) + nonce + ' exit 0 -', file=sys.stderr, flush=True)
time.sleep(60)"""
    monkeypatch.setattr(machines, "ssh_command", lambda host, awake=False: [sys.executable, "-c", ssh])
    project = snapshot.Project(repo, base)
    real = project.git
    monkeypatch.setattr(project, "git", lambda *a, **k: b"" if a[0] == "push" else real(*a, **k))
    begun = time.monotonic()
    done = machines.run_there({"host": "mini", "name": "Mini"}, project, "true", {}, "1-a", "c", 30, lambda _: None)
    assert done.code == 0 and time.monotonic() - begun < 25


def test_what_nobody_reads_does_not_lose_how_the_check_ended():
    import io

    class Closed(io.BytesIO):
        def write(self, _):
            raise BrokenPipeError

    heard = []
    machines._filter(io.BufferedReader(io.BytesIO(b"one\n\x1eN1 exit 0 -\n")), Closed(), "N1", heard.append)
    assert heard == ["exit 0 -"]


def test_a_removed_computer_that_does_not_answer_is_told(base, monkeypatch):
    def gone(*_, **__):
        raise machines.Unreachable("gone")

    monkeypatch.setattr(machines, "_script", gone)
    mine = machines.Machines(base)
    mine._write({"client": "c" * 16, "machines": [{"host": "mini", "name": "Mini", "cores": 1}]})
    assert "still there: ~/.shiftbar/remote/" + "c" * 16 in mine.remove("mini")
    assert mine.all() == [] and mine.remove("mini") is None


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
    assert phases[-2:] == [None, "Bringing results back"] and time.time() - began < 60
    assert "\x1e" not in capfd.readouterr().err
    monkeypatch.setattr(machines, "probe", lambda *_, **__: {"cores": 8, "system": "Linux"})
    store.add("far", None)
    assert store.remove("far") and not (home / ".shiftbar").exists()


@pytest.mark.skipif(sys.platform == "win32", reason="the other computer is a POSIX one")
@pytest.mark.parametrize("proved, left", [(False, "good"), (True, "bad")])
def test_what_a_failure_changed_there_comes_back_only_where_the_command_has_passed_before(repo, base, tmp_path, monkeypatch, proved, left):
    home = tmp_path / "far-home"
    home.mkdir()
    fake = tmp_path / "ssh"
    fake.write_text(f'#!/bin/sh\nfor last; do :; done\ncd {home} && HOME={home} exec sh -c "$last"\n', encoding="utf-8")
    fake.chmod(0o755)
    monkeypatch.setattr(machines, "_ssh", lambda: str(fake))
    (repo / "snap.txt").write_text("good")
    git(repo, "add", "snap.txt")
    phases = []
    done = machines.run_there({"host": "far", "name": "Far"}, snapshot.Project(repo, base), "printf bad > snap.txt; exit 1", {}, "13-ab", "c" * 16, 60, phases.append, proved=proved)
    assert (done.code, (repo / "snap.txt").read_text(), "Bringing results back" in phases) == (1, left, proved)


def test_our_copy_of_a_project_is_tidied_once_a_week_and_then_forgotten(repo, base):
    project = snapshot.Project(repo, base)
    project.take()
    (repo / "notes.pem").write_text("made up")
    with pytest.raises(snapshot.Stays) as why:
        project.take()
    assert why.value.name == "notes.pem"
    blob = project.git("hash-object", "notes.pem").decode().strip()
    there = lambda: subprocess.run(["git", "--git-dir", str(project.side), "cat-file", "-e", blob], capture_output=True).returncode == 0
    assert there()
    (repo / "notes.pem").unlink()
    old, other = time.time() - 40 * 86400, project.side.parent / "0123456789abcdef.git"
    shutil.copytree(project.side, other)
    os.utime(other / "tidied", (old, old))
    os.utime(project.side / "tidied", (old, old))
    for loose in (project.side / "objects").rglob("*"):
        if loose.is_file():
            os.chmod(loose, 0o644)
            os.utime(loose, (old, old))
    project.take()
    assert not there() and not other.exists()
    project.take()  # and it goes on as before


def test_git_is_needed_for_these():
    assert shutil.which("git")


# ---------------------------------------------------------------- how busy they are

def test_the_added_computers_are_told_of_as_they_come_and_go(base, monkeypatch):
    said = "system Linux x86_64\nname box\nram 5 10\ncores 8\nload 2,00 1 1\ndisk 3 9\ntold\n"
    monkeypatch.setattr(machines, "ssh_command", lambda host, awake=False: [sys.executable, "-c", f"import sys,time; sys.stdin.read(); print({said!r}, flush=True); time.sleep(60)" if host == "box" else "raise SystemExit(255)"])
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
