"""`cswap run`: argument handling, config dir choice, process hand-off, and Windows sealing."""

from __future__ import annotations

import json
import os
import sys
from pathlib import Path

import pytest

from ._session_rig import ALICE, BOB, FakeSwitcher, config, creds, fake_claude_status  # isort: skip
from claude_swap import process_detection, session
from claude_swap.exceptions import SessionError
from claude_swap.models import Platform


class Exec(Exception):
    """Raised by the fake exec, which on POSIX never returns."""

    def __init__(self, binary, argv, env):
        self.binary, self.argv, self.env = binary, argv, env


@pytest.fixture
def sw(tmp_path, monkeypatch):
    switcher = FakeSwitcher(tmp_path)
    switcher.add(1, ALICE, "a")
    switcher.add(2, BOB, "b")
    monkeypatch.setattr(session.subprocess, "run", fake_claude_status())
    monkeypatch.setattr(session.shutil, "which", lambda name, *a, **k: "claude-bin")

    def fake_exec(binary, argv, env):
        raise Exec(binary, argv, env)

    monkeypatch.setattr(os, "execvpe", fake_exec)
    monkeypatch.setattr(os, "geteuid", lambda: 1000, raising=False)
    return switcher


def run(sw, identifier, args=(), **kwargs):
    with pytest.raises(Exec) as launched:
        session.SessionManager(sw).run(identifier, list(args), **kwargs)
    return launched.value


def test_arguments_after_the_double_dash_reach_claude_verbatim():
    ns, tail = session.parse_run_args(["2", "--no-share", "--restore-rc", "--", "-p", "--no-share", "--", "x y"])
    assert ns.account == "2" and ns.no_share and ns.restore_rc and not ns.share_history
    assert tail == ["-p", "--no-share", "--", "x y"]
    ns, tail = session.parse_run_args(["--share-history", "--require-session", "--debug"])
    assert ns.account is None and ns.share_history and ns.require_session and ns.debug and tail == []
    assert session.parse_run_args(["--no-share-history"])[0].share_history is False


def test_session_launch_sets_the_profile_and_strips_the_auth_overrides(sw, temp_home, monkeypatch, capsys):
    for name in session.AUTH_OVERRIDE_ENV_VARS[:2]:
        monkeypatch.setenv(name, "synthetic")
    monkeypatch.setenv("KEEP_ME", "1")
    launched = run(sw, "2", ["-p", "hi"])
    profile = session.session_dir_for(sw.backup_dir, "2", BOB[0])
    assert launched.binary == "claude-bin" and launched.argv == ["claude-bin", "-p", "hi"]
    assert launched.env["CLAUDE_CONFIG_DIR"] == str(profile) and launched.env["KEEP_ME"] == "1"
    assert not set(session.AUTH_OVERRIDE_ENV_VARS) & set(launched.env) and "CLAUDE_SECURESTORAGE_CONFIG_DIR" not in launched.env
    out = capsys.readouterr().out
    assert "ANTHROPIC_API_KEY, ANTHROPIC_AUTH_TOKEN" in out and "CLAUDE_CODE_OAUTH_TOKEN" not in out.split("Ignoring")[1].split("-")[0]
    assert "Launching" in out and "Account-2" in out
    assert not (profile / session.RUN_MARKERS).exists()  # POSIX registers nothing


def test_the_active_account_takes_the_fast_path(sw, temp_home, monkeypatch, capsys):
    sw.current = ALICE
    monkeypatch.setenv("ANTHROPIC_API_KEY", "synthetic")
    launched = run(sw, "1", ["-p", "x"])
    assert launched.argv == ["claude-bin", "-p", "x"] and launched.env == dict(os.environ)
    assert "already the active default login" in capsys.readouterr().out
    assert not session.session_dir_for(sw.backup_dir, "1", ALICE[0]).exists() and sw.consume_calls == []
    with pytest.raises(SessionError, match="active default login"):
        session.SessionManager(sw).run("1", [], require_session=True)


def test_a_preset_config_dir_disables_the_fast_path(sw, temp_home, monkeypatch, capsys):
    sw.current = ALICE
    monkeypatch.setenv("CLAUDE_CONFIG_DIR", str(temp_home / "elsewhere"))
    launched = run(sw, "1")
    assert launched.env["CLAUDE_CONFIG_DIR"] == str(session.session_dir_for(sw.backup_dir, "1", ALICE[0]))
    assert "CLAUDE_CONFIG_DIR" in capsys.readouterr().out


def test_mapped_directory_decides_the_account(sw, temp_home, capsys):
    sw.mapping = ("2", BOB[0])
    assert run(sw, None).env["CLAUDE_CONFIG_DIR"].endswith("2-bob_example.com")
    sw.mapping = (None, "gone@example.com")
    launched = run(sw, None, ["--resume", "1"])
    assert launched.argv == ["claude-bin", "--resume", "1"] and launched.env == dict(os.environ)
    assert "no longer exists" in capsys.readouterr().out
    sw.mapping = (None, None)
    assert run(sw, None).env == dict(os.environ)
    assert "No account mapped" in capsys.readouterr().out


def test_restore_rc_looks_in_the_profile_that_will_run(sw, temp_home, monkeypatch):
    work = temp_home / "w"
    work.mkdir()
    monkeypatch.chdir(work)
    profile = session.session_dir_for(sw.backup_dir, "2", BOB[0])
    folder = profile / "projects" / session.project_dir_name(work)
    folder.mkdir(parents=True)
    (folder / "s.jsonl").write_text(json.dumps({"type": "bridge-session"}) + "\n")
    assert run(sw, "2", ["--resume", "1"], restore_rc=True).argv[-1] == "--remote-control"
    assert "--remote-control" not in run(sw, "2", ["--resume", "1"]).argv
    default_folder = temp_home / ".claude" / "projects" / session.project_dir_name(work)  # never another profile's history
    default_folder.mkdir(parents=True)
    (default_folder / "s.jsonl").write_text(json.dumps({"type": "bridge-session"}) + "\n")
    sw.current = ALICE
    assert run(sw, "1", [], restore_rc=True).argv[-1] == "--remote-control"  # fast path reads the default home


def test_refusals(sw, temp_home, monkeypatch):
    manager = session.SessionManager(sw)
    sw.accounts["2"]["kind"] = "api_key"
    with pytest.raises(SessionError, match="API-key"):
        manager.run("2", [])
    monkeypatch.setattr(session.shutil, "which", lambda *a, **k: None)
    with pytest.raises(SessionError, match="not found on PATH"):
        manager.run("1", [])
    with pytest.raises(SessionError, match="not found on PATH"):
        manager.exec_default([])
    monkeypatch.setattr(session.shutil, "which", lambda *a, **k: "claude-bin")
    sw.platform = Platform.WINDOWS
    with pytest.raises(SessionError, match="not supported on Windows"):
        manager.run("1", [], share_history=True)


def test_run_command_reports_errors_and_cancellation(sw, capsys):
    with pytest.raises(SystemExit) as error:
        session.run_command(["9"], lambda debug: sw)
    assert error.value.code == 1 and "Error: Account not found" in capsys.readouterr().err

    class Cancelling(session.SessionManager):
        def run(self, *args, **kwargs):
            raise KeyboardInterrupt

    original = session.SessionManager
    session.SessionManager = Cancelling
    try:
        with pytest.raises(SystemExit) as error:
            session.run_command(["1"], lambda debug: sw)
    finally:
        session.SessionManager = original
    assert error.value.code == 130 and "Operation cancelled" in capsys.readouterr().err


# ---------------------------------------------------------------- Windows wrapper and sealing

@pytest.fixture
def winsw(sw):
    sw.platform = Platform.WINDOWS
    return sw


class FakeChild:
    """Stands in for the claude child: records the launch, then "rotates" the profile's login while it runs."""

    launches: list = []
    waits: list = [0]
    on_run = None

    def __init__(self, cmd, env=None, **kwargs):
        type(self).launches.append((cmd, env))
        if type(self).on_run:
            type(self).on_run(Path(env["CLAUDE_CONFIG_DIR"]))

    def wait(self):
        step = type(self).waits.pop(0)
        if isinstance(step, BaseException):
            raise step
        return step


@pytest.fixture
def child(monkeypatch):
    FakeChild.launches, FakeChild.waits, FakeChild.on_run = [], [0], None
    monkeypatch.setattr(session.subprocess, "Popen", FakeChild)
    return FakeChild


def adopting(sw, num="1", email=ALICE[0]):
    """A switcher whose adopt step copies the profile's (newer) login into the backup, as the real gate does."""

    def adopt(n, e, org, live=False):
        profile = session.session_dir_for(sw.backup_dir, n, e)
        sw.backups[(n, e)] = (profile / ".credentials.json").read_text()
        return True

    sw._adopt_session_credential = adopt


def test_windows_wrapper_mirrors_the_exit_code_and_seals_afterwards(winsw, temp_home, child):
    adopting(winsw)
    child.waits = [3]
    seen = {}

    def rotate(profile):
        seen["markers"] = [p.name for p in (profile / session.RUN_MARKERS).iterdir()]
        text = (profile / ".credentials.json").read_text().replace("rt-a", "rt-a-rotated")
        (profile / ".credentials.json").write_text(text)

    child.on_run = rotate
    with pytest.raises(SystemExit) as done:
        session.SessionManager(winsw).run("1", ["--flag"])
    profile = session.session_dir_for(winsw.backup_dir, "1", ALICE[0])
    assert done.value.code == 3 and seen["markers"] == [str(os.getpid())]
    assert child.launches[0][0] == ["claude-bin", "--flag"] and child.launches[0][1]["CLAUDE_CONFIG_DIR"] == str(profile)
    assert not (profile / ".credentials.json").exists() and (profile / ".claude.json").exists()
    assert "rt-a-rotated" in winsw.backups[("1", ALICE[0])] and not list((profile / session.RUN_MARKERS).iterdir())


def test_ctrl_c_goes_to_claude_and_the_wrapper_exits_130_after_sealing(winsw, temp_home, child, monkeypatch):
    adopting(winsw)
    child.waits = [KeyboardInterrupt(), 0]
    order = []
    original = session.SessionManager._seal_after_exit
    monkeypatch.setattr(session.SessionManager, "_seal_after_exit", lambda self, *a: (order.append("seal"), original(self, *a)))
    with pytest.raises(SystemExit) as done:
        session.SessionManager(winsw).run("1", [])
    assert done.value.code == 130 and order == ["seal"]
    assert not (session.session_dir_for(winsw.backup_dir, "1", ALICE[0]) / ".credentials.json").exists()


def test_a_second_ctrl_c_during_the_seal_keeps_claudes_code(winsw, temp_home, child, monkeypatch):
    child.waits = [5]

    def interrupted(self, *a):
        raise KeyboardInterrupt

    monkeypatch.setattr(session.SessionManager, "_seal_after_exit", interrupted)
    with pytest.raises(SystemExit) as done:
        session.SessionManager(winsw).run("1", [])
    assert done.value.code == 5


def test_a_failed_setup_still_drops_the_run_marker(winsw, temp_home, child, monkeypatch):
    def refuse(self, *a, **k):
        raise SessionError("nope")

    monkeypatch.setattr(session.SessionManager, "setup_session", refuse)
    with pytest.raises(SessionError, match="nope"):
        session.SessionManager(winsw).run("1", [])
    profile = session.session_dir_for(winsw.backup_dir, "1", ALICE[0])
    assert not list((profile / session.RUN_MARKERS).iterdir()) and child.launches == []


def test_a_login_lost_between_setup_and_launch_is_retried_once(winsw, temp_home, child, monkeypatch):
    calls = []

    def vanishing(self, identifier, share, share_history=False):
        calls.append(1)
        profile = session.session_dir_for(self.sw.backup_dir, "1", ALICE[0])
        profile.mkdir(parents=True, exist_ok=True)
        return profile, "1", ALICE[0]

    monkeypatch.setattr(session.SessionManager, "setup_session", vanishing)
    with pytest.raises(SessionError, match="lost its login while starting"):
        session.SessionManager(winsw).run("1", [])
    assert len(calls) == 2 and child.launches == []


def make_profile(sw, tag="a", identity=ALICE, num="1"):
    """A profile holding plaintext, as after a launch."""
    profile = session.session_dir_for(sw.backup_dir, num, identity[0])
    profile.mkdir(parents=True)
    (profile / ".credentials.json").write_text(sw.backups[(num, identity[0])])
    (profile / ".claude.json").write_text(config(*identity))
    return profile


def test_seal_needs_every_condition(winsw, temp_home):
    profile = make_profile(winsw)
    manager = session.SessionManager(winsw)
    seal = lambda: manager._seal_profile(profile, "1", ALICE[0], ALICE[1])  # noqa: E731
    adopting(winsw)

    winsw._adopt_session_credential = lambda *a, **k: None  # live claude / unreadable record: undecidable
    seal()
    assert (profile / ".credentials.json").exists()
    adopting(winsw)

    (profile / session.RUN_MARKERS).mkdir()
    (profile / session.RUN_MARKERS / str(os.getppid())).write_text("")  # another live wrapper
    seal()
    assert (profile / ".credentials.json").exists()
    (profile / session.RUN_MARKERS / str(os.getppid())).unlink()

    winsw.backups[("1", ALICE[0])] = creds("different")  # profile and backup on different generations
    winsw._adopt_session_credential = lambda *a, **k: False
    seal()
    assert (profile / ".credentials.json").exists()
    winsw.backups[("1", ALICE[0])] = (profile / ".credentials.json").read_text()

    seal()
    assert not (profile / ".credentials.json").exists() and (profile / ".claude.json").exists()


def test_siblings_reach_the_backup_before_the_plaintext_goes(winsw, temp_home):
    profile = make_profile(winsw)
    newer = json.loads((profile / ".credentials.json").read_text())
    newer["mcpOAuth"] = {"srv": {"token": "t"}}
    newer["claudeAiOauth"]["accessToken"] = "refreshed"
    (profile / ".credentials.json").write_text(json.dumps(newer))
    winsw._adopt_session_credential = lambda *a, **k: False
    manager = session.SessionManager(winsw)
    (profile / ".claude.json").write_text(config("someone@else.com", "org-x"))  # an in-session /login drifted it
    manager._seal_profile(profile, "1", ALICE[0], ALICE[1])
    assert (profile / ".credentials.json").exists() and "mcpOAuth" not in winsw.backups[("1", ALICE[0])]
    (profile / ".claude.json").write_text(config(*ALICE))
    manager._seal_profile(profile, "1", ALICE[0], ALICE[1])
    assert not (profile / ".credentials.json").exists()
    assert json.loads(winsw.backups[("1", ALICE[0])]) == newer


def test_unreadable_backup_or_identity_leaves_the_profile_alone(winsw, temp_home):
    profile = make_profile(winsw)
    winsw._adopt_session_credential = lambda *a, **k: False
    winsw._read_account_credentials_ex = lambda num, email: ("", True)
    session.SessionManager(winsw)._seal_profile(profile, "1", ALICE[0], ALICE[1])
    assert (profile / ".credentials.json").exists()
    winsw._read_account_credentials_ex = lambda num, email: (winsw.backups[(num, email)], False)
    newer = json.loads((profile / ".credentials.json").read_text())
    newer["pluginSecrets"] = {"a": 1}
    (profile / ".credentials.json").write_text(json.dumps(newer))
    (profile / ".claude.json").write_text("{broken")  # identity unreadable: never write the profile into the backup
    session.SessionManager(winsw)._seal_profile(profile, "1", ALICE[0], ALICE[1])
    assert (profile / ".credentials.json").exists() and "pluginSecrets" not in winsw.backups[("1", ALICE[0])]


@pytest.mark.skipif(sys.platform != "win32", reason="creation-time stamps exist on Windows only")
def test_a_recycled_pid_is_not_a_live_wrapper_and_dead_markers_are_removed(tmp_path):
    profile = tmp_path / "p"
    markers = profile / session.RUN_MARKERS
    markers.mkdir(parents=True)
    me = os.getpid()
    created = process_detection.process_created(me)
    (markers / str(me)).write_text(str(created))
    assert session.live_run_marker_pids(profile) == [me]
    assert session.live_run_marker_pids(profile, ignore=me) == []
    (markers / str(me)).write_text(str(created + 10**9))  # same PID, different process
    assert session.live_run_marker_pids(profile) == [] and not (markers / str(me)).exists()
    (markers / "99999999").write_text("")
    (markers / str(me)).write_text("garbage")  # an unreadable stamp counts as live
    assert session.live_run_markers(profile) and not (markers / "99999999").exists()


def test_the_idle_sweep_seals_closed_windows_silently(winsw, temp_home, capsys):
    adopting(winsw)
    profile = make_profile(winsw)
    session.SessionManager(winsw).seal_idle_profiles()
    assert not (profile / ".credentials.json").exists()
    assert capsys.readouterr().out == ""
    posix = FakeSwitcher(temp_home.parent / "x")
    posix.add(1, ALICE, "a")
    other = make_profile(posix)
    session.SessionManager(posix).seal_idle_profiles()  # not Windows: nothing is sealed
    assert (other / ".credentials.json").exists()
