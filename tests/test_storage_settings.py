"""settings.json: lenient loading, strict set/unset, preservation of unknown keys."""

import json
import logging
import os
import stat
import sys
from argparse import Namespace

import pytest

from claude_swap import settings as S
from claude_swap.exceptions import ConfigError


@pytest.fixture
def root(tmp_path):
    return tmp_path / "store"


def write(root, data):
    root.mkdir(parents=True, exist_ok=True)
    S.settings_path(root).write_text(data if isinstance(data, str) else json.dumps(data), encoding="utf-8")


def read(root):
    return json.loads(S.settings_path(root).read_text(encoding="utf-8"))


def test_defaults_for_missing_corrupt_and_wrong_types(root, caplog):
    assert S.load_settings(root) == S.AutoSwitchSettings()
    for junk in ("{nope", "[]", '{"autoswitch": []}', '{"autoswitch": {"threshold": "high"}}'):
        write(root, junk)
        assert S.load_settings(root) == S.AutoSwitchSettings()
    assert S.load_ui_settings(root) == S.UiSettings()


@pytest.mark.parametrize("key,low,high,lo_expected,hi_expected", [
    ("threshold", 1, 500, 50.0, 99.9),
    ("intervalSeconds", 1, 99999, 15.0, 3600.0),
    ("cooldownSeconds", -5, 10**9, 0.0, 86400.0),
    ("switchBufferSeconds", -1, 9999, 0, 300),
    ("hysteresisPct", -1, 80, 0.0, 50.0),
    ("unhealthyTicks", 0, 1000, 1, 100),
])
def test_numbers_are_clamped_at_both_bounds(root, key, low, high, lo_expected, hi_expected):
    field = S.SETTING_SPECS[f"autoswitch.{key}"].field
    write(root, {"autoswitch": {key: low}})
    assert getattr(S.load_settings(root), field) == lo_expected
    write(root, {"autoswitch": {key: high}})
    assert getattr(S.load_settings(root), field) == hi_expected


def test_bool_is_not_a_number_and_kinds_coerce(root, caplog):
    write(root, {"autoswitch": {"threshold": True, "unhealthyTicks": 7.9, "includeApiKeyAccounts": 1,
                                "model": "  ", "strategy": "nope"}})
    with caplog.at_level(logging.WARNING, logger="claude-swap"):
        loaded = S.load_settings(root)
    assert loaded.threshold == 90.0 and loaded.unhealthy_ticks == 7 and loaded.include_api_key_accounts is True
    assert loaded.model is None and loaded.strategy == "best"
    assert "strategy" in caplog.text
    write(root, {"ui": {"theme": "neon"}})
    assert S.load_ui_settings(root).theme == "auto"
    write(root, {"ui": {"theme": "dark"}})
    assert S.load_ui_settings(root).theme == "dark"


def test_set_writes_only_its_key_and_keeps_unknown_content(root):
    write(root, {"schemaVersion": 3, "future": {"x": 1}, "autoswitch": {"extra": True}})
    assert S.set_setting(root, "autoswitch.threshold", "80") == 80.0
    assert read(root) == {"schemaVersion": 3, "future": {"x": 1}, "autoswitch": {"extra": True, "threshold": 80.0}}
    S.set_setting(root, "ui.theme", "light")
    assert read(root)["ui"] == {"theme": "light"}


def test_set_on_absent_file_adds_schema_version_only(root):
    S.set_setting(root, "autoswitch.includeApiKeyAccounts", "YES")
    assert read(root) == {"schemaVersion": 1, "autoswitch": {"includeApiKeyAccounts": True}}


def test_set_refuses_corrupt_or_non_object_file(root):
    for junk in ("{broken", "[1]"):
        write(root, junk)
        with pytest.raises(ConfigError):
            S.set_setting(root, "autoswitch.threshold", "80")
        assert S.settings_path(root).read_text() == junk
        with pytest.raises(ConfigError):
            S.unset_setting(root, "autoswitch.threshold")


@pytest.mark.parametrize("key,raw", [
    ("autoswitch.threshold", "49"), ("autoswitch.threshold", "abc"), ("autoswitch.threshold", "nan"),
    ("autoswitch.switchBufferSeconds", "1.5"), ("autoswitch.includeApiKeyAccounts", "maybe"),
    ("autoswitch.strategy", "Best"), ("autoswitch.model", "   "), ("ui.theme", "blue"), ("nope.key", "1"),
])
def test_strict_parse_errors(root, key, raw):
    with pytest.raises(ConfigError):
        S.set_setting(root, key, raw)
    assert not S.settings_path(root).exists()


def test_empty_string_error_points_at_unset(root):
    with pytest.raises(ConfigError, match="unset"):
        S.set_setting(root, "autoswitch.model", " ")


def test_unset_removes_empty_section_and_skips_write_when_absent(root):
    S.set_setting(root, "autoswitch.threshold", "80")
    assert S.unset_setting(root, "autoswitch.threshold") is True
    assert "autoswitch" not in read(root)
    before = S.settings_path(root).stat().st_mtime_ns
    assert S.unset_setting(root, "autoswitch.threshold") is False
    assert S.settings_path(root).stat().st_mtime_ns == before
    assert S.unset_setting(root / "missing", "ui.theme") is False


def test_effective_settings_marks_explicit_equal_default(root):
    S.set_setting(root, "autoswitch.threshold", "90")
    rows = {spec.key: (value, explicit) for spec, value, explicit in S.effective_settings(root)}
    assert rows["autoswitch.threshold"] == (90.0, True)
    assert rows["autoswitch.model"] == (None, False)
    assert len(rows) == len(S.SETTING_SPECS) == 10


def test_format_and_parse_model_names():
    assert [S.format_setting_value(v) for v in (None, True, False, 60.0, 99.9, "best", 3)] == \
        ["(none)", "true", "false", "60", "99.9", "best", "3"]
    assert S.parse_model_names(" Opus, sonnet ,opus,, ") == ("Opus", "sonnet")
    assert S.parse_model_names(None) == ()


def test_merged_with_cli_overrides_and_clamps():
    base = S.AutoSwitchSettings()
    assert S.merged_with_cli(base, Namespace()) is base
    args = Namespace(threshold=10.0, interval=20, cooldown=None, switch_buffer=999, include_api_key_accounts=True,
                     model="opus", strategy="consume-first")
    merged = S.merged_with_cli(base, args)
    assert (merged.threshold, merged.interval_seconds, merged.cooldown_seconds) == (50.0, 20.0, 300.0)
    assert (merged.switch_buffer_seconds, merged.model, merged.strategy) == (300, "opus", "consume-first")
    assert merged.include_api_key_accounts is True


@pytest.mark.skipif(sys.platform == "win32", reason="POSIX modes")
def test_permissions(root):
    S.set_setting(root, "ui.theme", "dark")
    assert stat.S_IMODE(os.stat(S.settings_path(root)).st_mode) == 0o600
    assert stat.S_IMODE(os.stat(root).st_mode) == 0o700


def test_symlinked_settings_file_stays_a_link(root, tmp_path):
    target = tmp_path / "elsewhere.json"
    target.write_text('{"keep": 1}')
    root.mkdir()
    try:
        S.settings_path(root).symlink_to(target)
    except OSError:
        pytest.skip("symlinks unavailable")
    S.set_setting(root, "autoswitch.threshold", "70")
    assert S.settings_path(root).is_symlink()
    assert json.loads(target.read_text())["autoswitch"]["threshold"] == 70.0
    assert json.loads(target.read_text())["keep"] == 1
