"""update_check (injected fetcher, no network) and appearance (theme resolution and reply parsing)."""

from __future__ import annotations

import io
import json

import pytest

from claude_swap import appearance, update_check
from claude_swap.exceptions import ClaudeSwitchError


class Tty(io.StringIO):
    def isatty(self):
        return True


# ---------------------------------------------------------------- versions

@pytest.mark.parametrize("latest, current, newer", [
    ("0.28.0", "0.27.2", True), ("0.27.2", "0.27.2", False), ("0.27", "0.27.0", False), ("0.27.0.1", "0.27", True),
    ("0.28.0b1", "0.27.2", False),  # a final is never told about a pre-release
    ("0.28.0b2", "0.28.0b1", True), ("0.28.0", "0.28.0rc1", True), ("0.28.0rc1", "0.28.0b3", True),
    ("0.28.0a1", "0.28.0b1", False), ("v1.0", "0.9.9", True), ("nonsense", "1.0", False), ("1.0", "nonsense", False),
])
def test_is_newer(latest, current, newer):
    assert update_check.is_newer(latest, current) is newer


def test_notice_text_names_both_versions_and_the_releases_page():
    text = update_check.notice_text("0.30.0", "0.27.2")
    assert text == ("A newer version of Shiftbar is available (0.30.0). You are using 0.27.2. "
                    "Download it from https://github.com/trexchery/shiftbar/releases/latest")


# ---------------------------------------------------------------- fetch and notice

class _Response:
    def __init__(self, body: bytes):
        self.body = body

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False

    def read(self):
        return self.body


def test_fetch_latest_strips_the_v_and_wraps_failures():
    assert update_check.fetch_latest(opener=lambda req, timeout: _Response(b'{"tag_name": "v0.30.1"}')) == "0.30.1"
    for opener in (lambda req, timeout: _Response(b"not json"), lambda req, timeout: _Response(b'{"tag_name": 5}'),
                   lambda req, timeout: (_ for _ in ()).throw(OSError("offline"))):
        with pytest.raises(ClaudeSwitchError, match="could not check for updates"):
            update_check.fetch_latest(opener=opener)


def test_notice_needs_both_streams_to_be_terminals(tmp_path, monkeypatch, capsys):
    calls = []
    fetch = lambda: calls.append(1) or "9.0.0"  # noqa: E731
    update_check.maybe_notify(tmp_path, current="1.0.0", fetch=fetch)  # pytest's streams are not terminals
    assert calls == [] and capsys.readouterr().err == ""
    err = Tty()
    monkeypatch.setattr("sys.stdout", Tty())
    update_check.maybe_notify(tmp_path, current="1.0.0", fetch=fetch, stream=err)
    assert "9.0.0" in err.getvalue() and err.getvalue().startswith("\n") and calls == [1]


def test_answer_is_cached_for_a_day_including_failures(tmp_path, monkeypatch):
    monkeypatch.setattr("sys.stdout", Tty())
    clock = [1000.0]
    calls = []

    def fetch():
        calls.append(1)
        raise ClaudeSwitchError("offline")

    for _ in range(3):
        update_check.maybe_notify(tmp_path, current="1.0", fetch=fetch, now=lambda: clock[0], stream=Tty())
    assert calls == [1]  # the failure is cached, and silent
    clock[0] += update_check.CACHE_TTL_S + 1
    update_check.maybe_notify(tmp_path, current="1.0", fetch=fetch, now=lambda: clock[0], stream=Tty())
    assert calls == [1, 1]
    assert json.loads((tmp_path / "cache" / "update_check.json").read_text())["latest"] is None


def test_upgrade_reports_without_downloading(capsys):
    assert update_check.run_upgrade(current="1.0.0", fetch=lambda: "1.0.0") == 0
    assert capsys.readouterr().out.strip() == "Shiftbar 1.0.0 is up to date."
    assert update_check.run_upgrade(current="1.0.0", fetch=lambda: "1.1.0") == 0
    assert "1.1.0" in capsys.readouterr().out
    with pytest.raises(ClaudeSwitchError):
        update_check.run_upgrade(fetch=lambda: (_ for _ in ()).throw(ClaudeSwitchError("could not check for updates: x")))


# ---------------------------------------------------------------- appearance

def test_resolve_theme_truth_table():
    assert appearance.resolve_theme("dark", detect=lambda: "light") == "dark"
    assert appearance.resolve_theme("light", detect=lambda: pytest.fail("asked")) == "light"
    assert appearance.resolve_theme("auto", detect=lambda: "light") == "light"
    assert appearance.resolve_theme("auto", detect=lambda: None) == "dark"


def test_probe_and_theme_policy():
    assert appearance.cli_should_probe(["list"], colors_enabled=True)
    assert not appearance.cli_should_probe(["list"], colors_enabled=False)
    assert not appearance.cli_should_probe(["run", "2"], colors_enabled=True)
    assert not appearance.cli_should_probe(["list", "--json"], colors_enabled=True)
    assert appearance.cli_theme("auto", detect=lambda: pytest.fail("asked"), colors=False) == "dark"
    assert appearance.cli_theme("auto", detect=lambda: "light", colors=True) == "light"


@pytest.mark.parametrize("reply, theme", [
    (b"\x1b]11;rgb:ffff/ffff/ffff\x1b\\\x1b[?62;c", "light"), (b"\x1b]11;rgb:00/00/00\x07", "dark"),
    (b"\x1b]11;rgb:fa/f7/f2\x1b\\", "light"), (b"\x1b]11;#141414\x07", "dark"), (b"\x1b]11;#faf7f2\x07", "light"),
    (b"\x1b]11;rgb:0000/ffff/0000\x07", "light"),  # green dominates the luminance
    (b"\x1b[?62;c", None), (b"", None),
])
def test_classify_reply(reply, theme):
    assert appearance.classify_reply(reply) == theme


def test_no_probe_without_a_posix_terminal(monkeypatch):
    monkeypatch.setattr(appearance, "_probed", False)
    assert appearance.detect_terminal_theme() is None  # pytest's stdin is not a terminal
    monkeypatch.setattr(appearance, "_probed", False)
