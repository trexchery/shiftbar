"""launch_agent: pure helpers and the launchctl-backed functions with a fake launchctl (no real launchd)."""

from __future__ import annotations

import plistlib
import subprocess
import sys
from pathlib import Path

import pytest

from claude_swap import launch_agent as la
from claude_swap.exceptions import ClaudeSwitchError


def test_paths_and_targets(tmp_path):
    assert la.plist_path("x.y", tmp_path) == tmp_path / "Library" / "LaunchAgents" / "x.y.plist"
    assert la.log_paths("x.y", tmp_path) == (tmp_path / "Library" / "Logs" / "x.y.log", tmp_path / "Library" / "Logs" / "x.y.err")
    assert la.service_target("x.y", 501) == "gui/501/x.y"
    assert la.domain_target(501) == "gui/501"


def test_build_plist_round_trips_special_characters(tmp_path):
    program = ["/opt/a&b/<bin>/cswap"]
    home = Path("/Users/me")
    data = plistlib.loads(la.build_plist(program, "com.test.app", home))
    assert data["Label"] == "com.test.app"
    assert data["ProgramArguments"] == [*program, "menubar"]
    assert data["RunAtLoad"] is True and data["KeepAlive"] == {"SuccessfulExit": False}
    assert data["ProcessType"] == "Interactive"
    path = data["EnvironmentVariables"]["PATH"].split(":")
    assert path[0] == "/opt/a&b/<bin>"
    assert path[1:4] == ["/Users/me/.local/bin", "/opt/homebrew/bin", "/usr/local/bin"]
    assert path[-4:] == ["/usr/bin", "/bin", "/usr/sbin", "/sbin"] and len(path) == len(set(path))
    assert data["StandardOutPath"].endswith("com.test.app.log") and data["StandardErrorPath"].endswith("com.test.app.err")


def test_resolve_program_prefers_cswap_script_then_path_then_interpreter(monkeypatch, tmp_path):
    script = tmp_path / "cswap"
    script.write_text("")
    monkeypatch.setattr(sys, "argv", [str(script)])
    assert la.resolve_program() == [str(script)]
    monkeypatch.setattr(sys, "argv", [str(tmp_path / "other")])
    monkeypatch.setattr(la.shutil, "which", lambda name: str(script))
    assert la.resolve_program() == [str(script)]
    monkeypatch.setattr(la.shutil, "which", lambda name: None)
    assert la.resolve_program() == [sys.executable, "-m", "claude_swap"]


def test_stateful_functions_refuse_off_macos(monkeypatch):
    monkeypatch.setattr(sys, "platform", "win32")
    for call in (la.is_loaded, la.status, la.install, la.uninstall):
        with pytest.raises(ClaudeSwitchError, match="only available on macOS"):
            call()


class FakeLaunchctl:
    """Answers `print` from a loaded flag; bootstrap/bootout flip it."""

    def __init__(self, loaded=False, print_out="", bootstrap_rc=0, unload_after=0):
        self.loaded, self.print_out, self.bootstrap_rc = loaded, print_out, bootstrap_rc
        self.calls, self.unload_after, self.prints_since_bootout = [], unload_after, 0

    def __call__(self, argv, **kwargs):
        verb = argv[1]
        self.calls.append(argv[1:])
        rc, out, err = 0, "", ""
        if verb == "print":
            if self.calls and any(c[0] == "bootout" for c in self.calls):
                self.prints_since_bootout += 1
                if self.prints_since_bootout > self.unload_after:
                    self.loaded = False
            rc, out = (0, self.print_out) if self.loaded else (113, "")
        elif verb == "bootstrap":
            rc, err = self.bootstrap_rc, ("Bootstrap failed: 5" if self.bootstrap_rc else "")
            self.loaded = self.bootstrap_rc == 0
        return subprocess.CompletedProcess(argv, rc, out, err)


@pytest.fixture
def mac(monkeypatch):
    monkeypatch.setattr(sys, "platform", "darwin")
    monkeypatch.setattr(la.time, "sleep", lambda s: None)
    monkeypatch.setattr(la.os, "getuid", lambda: 501, raising=False)


def test_install_writes_plist_and_boots_out_a_loaded_job_first(mac, monkeypatch, tmp_path):
    fake = FakeLaunchctl(loaded=True, unload_after=1)
    monkeypatch.setattr(la.subprocess, "run", fake)
    info = la.install("com.t.app", tmp_path, ["/bin/cswap"])
    assert Path(info["plist"]).is_file() and info["program"] == ["/bin/cswap", "menubar"]
    assert Path(info["stdout_log"]).parent.is_dir()
    verbs = [c[0] for c in fake.calls]
    assert verbs.index("bootout") < verbs.index("bootstrap")
    assert fake.calls[-1] == ["bootstrap", "gui/501", info["plist"]]


def test_install_reports_bootstrap_failure_with_detail(mac, monkeypatch, tmp_path):
    monkeypatch.setattr(la.subprocess, "run", FakeLaunchctl(bootstrap_rc=5))
    with pytest.raises(ClaudeSwitchError, match=r"bootstrap failed \(exit 5\): Bootstrap failed: 5"):
        la.install("com.t.app", tmp_path, ["/bin/cswap"])


def test_uninstall_handles_every_partial_state(mac, monkeypatch, tmp_path):
    plist = la.plist_path("com.t.app", tmp_path)
    plist.parent.mkdir(parents=True)
    plist.write_bytes(b"x")
    monkeypatch.setattr(la.subprocess, "run", FakeLaunchctl(loaded=True))
    assert la.uninstall("com.t.app", tmp_path) == {"label": "com.t.app", "was_loaded": True, "removed_plist": True}
    assert not plist.exists()
    monkeypatch.setattr(la.subprocess, "run", FakeLaunchctl(loaded=False))
    assert la.uninstall("com.t.app", tmp_path) == {"label": "com.t.app", "was_loaded": False, "removed_plist": False}


def test_status_reads_only_top_level_state_and_pid(mac, monkeypatch, tmp_path):
    out = "gui/501/com.t.app = {\n\tstate = running\n\tpid = 4242\n\tinner = {\n\t\tstate = waiting\n\t\tpid = 7\n\t}\n}\n"
    monkeypatch.setattr(la.subprocess, "run", FakeLaunchctl(loaded=True, print_out=out))
    info = la.status("com.t.app", home=tmp_path)
    assert (info["loaded"], info["installed"], info["state"], info["pid"]) == (True, False, "running", 4242)
    monkeypatch.setattr(la.subprocess, "run", FakeLaunchctl(loaded=False))
    info = la.status("com.t.app", home=tmp_path)
    assert (info["loaded"], info["state"], info["pid"]) == (False, None, None)
