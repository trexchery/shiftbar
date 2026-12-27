"""The login item: its file and names (no real launchd)."""
import plistlib
from pathlib import Path

from shiftbar import launch_agent as la


def test_paths(tmp_path):
    assert la.plist_path("x.y", tmp_path) == tmp_path / "Library" / "LaunchAgents" / "x.y.plist"
    assert la.log_paths("x.y", tmp_path) == (tmp_path / "Library" / "Logs" / "x.y.log", tmp_path / "Library" / "Logs" / "x.y.err")


def test_build_plist_round_trips_special_characters():
    program = ["/opt/a&b/<bin>/Shiftbar"]
    data = plistlib.loads(la.build_plist(program, "com.test.app", Path("/Users/me")))
    assert data["Label"] == "com.test.app"
    assert data["ProgramArguments"] == [*program, "menubar"]
    assert data["RunAtLoad"] is True and data["KeepAlive"] == {"SuccessfulExit": False}
    path = data["EnvironmentVariables"]["PATH"].split(":")
    assert path[:4] == ["/opt/a&b/<bin>", "/Users/me/.local/bin", "/opt/homebrew/bin", "/usr/local/bin"]
    assert path[-4:] == ["/usr/bin", "/bin", "/usr/sbin", "/sbin"] and len(path) == len(set(path))
