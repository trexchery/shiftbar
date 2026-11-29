"""Tool settings (`<store>/settings.json`): lenient loading, strict `config set`, atomic writes."""

from __future__ import annotations

import dataclasses
import json
import logging
import math
from dataclasses import dataclass
from pathlib import Path

from claude_swap.exceptions import ConfigError
from claude_swap.fsutil import atomic_write_text, read_text_with_retry

SETTINGS_FILENAME = "settings.json"
SETTINGS_SCHEMA_VERSION = 1

_log = logging.getLogger("claude-swap")


def atomic_write_json(path: Path, data: dict) -> None:
    """All-or-nothing JSON write (2-space indent); symlinked targets are written through."""
    atomic_write_text(path, json.dumps(data, indent=2), private_dir=True)


@dataclass
class AutoSwitchSettings:
    threshold: float = 90.0
    interval_seconds: float = 60.0
    cooldown_seconds: float = 300.0
    switch_buffer_seconds: int = 0
    hysteresis_pct: float = 10.0
    strategy: str = "best"
    include_api_key_accounts: bool = False
    unhealthy_ticks: int = 3
    model: str | None = None


@dataclass
class UiSettings:
    theme: str = "auto"


@dataclass(frozen=True)
class SettingSpec:
    key: str  # dotted, e.g. "autoswitch.threshold"
    section: str
    json_key: str
    field: str
    kind: str  # float | int | bool | choice | string
    default: object
    help: str
    lo: float | None = None
    hi: float | None = None
    choices: tuple[str, ...] = ()


def _spec(section, json_key, field, kind, cls, help, lo=None, hi=None, choices=()):
    default = cls.__dataclass_fields__[field].default
    return SettingSpec(f"{section}.{json_key}", section, json_key, field, kind, default, help, lo, hi, choices)


_A, _U = AutoSwitchSettings, UiSettings
SETTING_SPECS: dict[str, SettingSpec] = {s.key: s for s in (
    _spec("autoswitch", "threshold", "threshold", "float", _A, "Switch away at this usage percent", 50.0, 99.9),
    _spec("autoswitch", "intervalSeconds", "interval_seconds", "float", _A, "Seconds between auto-switch checks", 15.0, 3600.0),
    _spec("autoswitch", "cooldownSeconds", "cooldown_seconds", "float", _A, "Minimum seconds between switches", 0.0, 86400.0),
    _spec("autoswitch", "switchBufferSeconds", "switch_buffer_seconds", "int", _A, "Wait this long before a switch takes effect", 0, 300),
    _spec("autoswitch", "hysteresisPct", "hysteresis_pct", "float", _A, "A candidate must beat the current account by this many points", 0.0, 50.0),
    _spec("autoswitch", "strategy", "strategy", "choice", _A, "How to pick the next account", choices=("best", "consume-first")),
    _spec("autoswitch", "includeApiKeyAccounts", "include_api_key_accounts", "bool", _A, "Let auto-switch rotate onto API-key accounts"),
    _spec("autoswitch", "unhealthyTicks", "unhealthy_ticks", "int", _A, "Failed checks before an account counts as unhealthy", 1, 100),
    _spec("autoswitch", "model", "model", "string", _A, "Comma-separated model names to watch, or 'all'"),
    _spec("ui", "theme", "theme", "choice", _U, "Colour theme", choices=("dark", "light", "auto")),
)}


def settings_path(backup_root: Path) -> Path:
    return Path(backup_root) / SETTINGS_FILENAME


def format_setting_value(value) -> str:
    if value is None:
        return "(none)"
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, float) and value.is_integer():
        return str(int(value))
    return str(value)


_fmt = format_setting_value


def setting_spec(dotted_key: str) -> SettingSpec:
    try:
        return SETTING_SPECS[dotted_key]
    except KeyError:
        raise ConfigError(f"Unknown setting '{dotted_key}'. Valid keys: {', '.join(SETTING_SPECS)}") from None


def _coerce(spec: SettingSpec, value):
    """Lenient: clamp numbers into range, fall back to the default for anything unusable."""
    if spec.kind in ("float", "int"):
        if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
            return spec.default
        clamped = min(max(value, spec.lo), spec.hi)
        return int(clamped) if spec.kind == "int" else float(clamped)
    if spec.kind == "bool":
        return bool(value)
    if spec.kind == "string":
        return value if isinstance(value, str) and value.strip() else None
    if isinstance(value, str) and value in spec.choices:  # choice
        return value
    _log.warning("Ignoring invalid %s=%r in settings.json; using %r", spec.key, value, spec.default)
    return spec.default


def _read_raw(path: Path) -> dict:
    """Lenient read: {} for a missing, unreadable or non-object file."""
    try:
        text = read_text_with_retry(path)
    except FileNotFoundError:
        return {}
    except OSError as error:
        _log.warning("Cannot read %s: %s", path, error)
        return {}
    try:
        data = json.loads(text)
    except ValueError:
        _log.warning("Ignoring corrupt settings file %s", path)
        return {}
    if not isinstance(data, dict):
        _log.warning("Ignoring settings file %s: root is not an object", path)
        return {}
    return data


def _load(cls, section: str, backup_root: Path):
    block = _read_raw(settings_path(backup_root)).get(section)
    if not isinstance(block, dict):
        return cls()
    values = {s.field: _coerce(s, block[s.json_key])
              for s in SETTING_SPECS.values() if s.section == section and s.json_key in block}
    return cls(**values)


def load_settings(backup_root: Path) -> AutoSwitchSettings:
    return _load(AutoSwitchSettings, "autoswitch", backup_root)


def load_ui_settings(backup_root: Path) -> UiSettings:
    return _load(UiSettings, "ui", backup_root)


def parse_model_names(value: str | None) -> tuple[str, ...]:
    seen: dict[str, str] = {}
    for part in (value or "").split(","):
        name = part.strip()
        if name:
            seen.setdefault(name.lower(), name)
    return tuple(seen.values())


_CLI_OVERRIDES = {  # argparse attribute -> settings field
    "threshold": "threshold",
    "interval": "interval_seconds",
    "cooldown": "cooldown_seconds",
    "switch_buffer": "switch_buffer_seconds",
    "include_api_key_accounts": "include_api_key_accounts",
    "model": "model",
    "strategy": "strategy",
}


def merged_with_cli(settings: AutoSwitchSettings, args) -> AutoSwitchSettings:
    overrides = {field: getattr(args, attr, None) for attr, field in _CLI_OVERRIDES.items()}
    overrides = {field: value for field, value in overrides.items() if value is not None}
    if not overrides:
        return settings
    merged = dataclasses.replace(settings, **overrides)
    by_field = {s.field: s for s in SETTING_SPECS.values() if s.section == "autoswitch"}
    return dataclasses.replace(merged, **{f: _coerce(by_field[f], getattr(merged, f)) for f in overrides})


def parse_setting_value(spec: SettingSpec, raw: str):
    """Strict parse of a CLI string; ConfigError names the key and the allowed values."""
    text = raw.strip()
    if spec.kind == "bool":
        lowered = text.lower()
        if lowered in ("true", "1", "yes"):
            return True
        if lowered in ("false", "0", "no"):
            return False
        raise ConfigError(f"{spec.key} must be true or false")
    if spec.kind == "choice":
        if raw not in spec.choices:
            raise ConfigError(f"{spec.key} must be one of: {', '.join(spec.choices)}")
        return raw
    if spec.kind == "string":
        if not text:
            raise ConfigError(f"{spec.key} cannot be empty; use 'config unset {spec.key}' to clear it")
        return text
    try:
        number = int(text) if spec.kind == "int" else float(text)
    except ValueError:
        raise ConfigError(f"{spec.key} must be a number between {_fmt(spec.lo)} and {_fmt(spec.hi)}") from None
    if not math.isfinite(number) or not spec.lo <= number <= spec.hi:
        raise ConfigError(f"{spec.key} must be between {_fmt(spec.lo)} and {_fmt(spec.hi)}")
    return number


def _read_for_write(path: Path) -> dict:
    """Strict read for read-modify-write: only an absent file starts empty."""
    try:
        text = read_text_with_retry(path)
    except FileNotFoundError:
        return {}
    except OSError as error:
        raise ConfigError(f"Cannot read {path}: {error}") from error
    try:
        data = json.loads(text)
    except ValueError:
        raise ConfigError(f"{path} is not valid JSON; fix or delete it before changing settings") from None
    if not isinstance(data, dict):
        raise ConfigError(f"{path} must contain a JSON object; fix or delete it before changing settings")
    return data


def set_setting(backup_root: Path, dotted_key: str, raw: str):
    spec = setting_spec(dotted_key)
    value = parse_setting_value(spec, raw)
    path = settings_path(backup_root)
    data = _read_for_write(path)
    data.setdefault("schemaVersion", SETTINGS_SCHEMA_VERSION)
    block = data.setdefault(spec.section, {})
    if not isinstance(block, dict):
        raise ConfigError(f"'{spec.section}' in {path} is not an object; fix or delete it first")
    block[spec.json_key] = value
    atomic_write_json(path, data)
    return value


def unset_setting(backup_root: Path, dotted_key: str) -> bool:
    spec = setting_spec(dotted_key)
    path = settings_path(backup_root)
    data = _read_for_write(path)
    block = data.get(spec.section)
    if not isinstance(block, dict) or spec.json_key not in block:
        return False
    del block[spec.json_key]
    if not block:
        del data[spec.section]
    atomic_write_json(path, data)
    return True


def effective_settings(backup_root: Path) -> list[tuple[SettingSpec, object, bool]]:
    raw = _read_raw(settings_path(backup_root))
    loaded = {"autoswitch": load_settings(backup_root), "ui": load_ui_settings(backup_root)}
    rows = []
    for spec in SETTING_SPECS.values():
        block = raw.get(spec.section)
        explicit = isinstance(block, dict) and spec.json_key in block
        rows.append((spec, getattr(loaded[spec.section], spec.field), explicit))
    return rows
