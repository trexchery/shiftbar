"""Session mode (`cswap run`): a per-account profile (CLAUDE_CONFIG_DIR) that claude runs in.

The switcher is passed in (never imported here: it imports this module lazily).
Windows keeps the dormant credential sealed in the backup and the plaintext in a
profile only while a terminal uses it; see `_seal`.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import unicodedata
from pathlib import Path

from claude_swap import claude_locks, macos_keychain, oauth, printer, process_detection
from claude_swap.exceptions import ClaudeSwitchError, CredentialReadError, LockError, SessionError
from claude_swap.fsutil import replace_with_retry
from claude_swap.locking import FileLock
from claude_swap.models import Platform
from claude_swap.paths import get_claude_config_home, get_default_claude_config_home, get_default_global_config_path
from claude_swap.settings import atomic_write_json

AUTH_OVERRIDE_ENV_VARS = (
    "ANTHROPIC_API_KEY",
    "ANTHROPIC_AUTH_TOKEN",
    "CLAUDE_CODE_OAUTH_TOKEN",
    "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR",
    "CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR",
)
RUN_MARKERS = ".cswap-runs"
SHARED_ITEMS = ("settings.json", "keybindings.json", "CLAUDE.md", "skills", "commands", "agents")
HISTORY_ITEMS = ("projects", "history.jsonl")
MANIFEST = ".cswap-shared.json"
MCP_MARKER = ".cswap-mcp-mirror-v1"
MCP_STASH = ".cswap-mcp-displaced.json"
_LEGACY_STALE = ".cswap-stale-credentials"
_SCAN_WINDOW = 2 * 1024 * 1024
_KEYCHAIN_PREFIX = "Claude Code-credentials-"


# ---------------------------------------------------------------- names

def slugify_email(email: str) -> str:
    """Folder-safe spelling of an email: anything but ASCII letters, digits and `._-` becomes `_`."""
    return "".join(c if c.isascii() and (c.isalnum() or c in "._-") else "_" for c in unicodedata.normalize("NFC", email))


def session_dir_for(backup_dir: Path, num: str, email: str) -> Path:
    return Path(backup_dir) / "sessions" / f"{num}-{slugify_email(email)}"


def stale_marker_for(profile: Path) -> Path:
    profile = Path(profile)
    return profile.parent / f".{profile.name}.cswap-stale-credentials"


def keychain_service_name(config_dir: str | Path) -> str:
    """Keychain service claude uses for a config dir: hash of the exact string exported as CLAUDE_CONFIG_DIR."""
    digest = hashlib.sha256(unicodedata.normalize("NFC", str(config_dir)).encode("utf-8")).hexdigest()
    return _KEYCHAIN_PREFIX + digest[:8]


def project_dir_name(path) -> str:
    """Claude's folder name for a project path."""
    return re.sub(r"[^A-Za-z0-9]", "-", os.path.abspath(path))


# ---------------------------------------------------------------- stale markers and identity

def is_session_stale(profile: Path) -> bool:
    return stale_marker_for(profile).exists() or (Path(profile) / _LEGACY_STALE).exists()


def mark_session_stale(profile: Path) -> bool:
    """True when the marker landed (a read-only mount can deny it)."""
    marker = stale_marker_for(profile)
    try:
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.touch()
        return True
    except OSError:
        return False


def clear_session_stale(profile: Path) -> bool:
    for marker in (stale_marker_for(profile), Path(profile) / _LEGACY_STALE):
        try:
            marker.unlink(missing_ok=True)
        except OSError:
            pass
    return not is_session_stale(profile)


def read_session_identity(profile: Path) -> tuple[str, str] | None:
    """(email, org uuid or "") the profile is logged in as, None when unreadable."""
    try:
        account = json.loads((Path(profile) / ".claude.json").read_text(encoding="utf-8"))["oauthAccount"]
        email = account["emailAddress"]
        org = account.get("organizationUuid") or ""
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        return None
    return (email, org) if isinstance(email, str) and email and isinstance(org, str) else None


def session_identity_drifted(profile: Path, email: str, org: str) -> bool:
    """An in-session /login re-points the profile. Unreadable is not drift."""
    identity = read_session_identity(profile)
    if identity is None:
        return False
    return identity[0] != email or bool(identity[1] and org and identity[1] != org)


def invalidate_profile(profile: Path) -> None:
    """Drop the profile's credential (Keychain item, `.credentials.json`, stale markers); keep history and config."""
    delete_macos_keychain_entry(profile)
    try:
        (Path(profile) / ".credentials.json").unlink(missing_ok=True)
    except OSError:
        pass
    clear_session_stale(profile)


# ---------------------------------------------------------------- reading a profile's credential

def _keychain_services(config_dir: str) -> list[str]:
    services = [keychain_service_name(config_dir)]
    if os.path.islink(config_dir):
        target = os.readlink(config_dir)
        if os.path.isabs(target):
            services.append(keychain_service_name(target))
    return services


def _read_keychain(services: list[str], strict: bool) -> tuple[str | None, bool]:
    """(text or None, unreadable). Strict retries once, then raises."""
    account = macos_keychain.keychain_account_name()
    for service in services:
        for attempt in range(2 if strict else 1):
            try:
                text = macos_keychain.get_password(service, account)
                break
            except macos_keychain.KEYCHAIN_ERRORS:
                if not strict:
                    return None, True
                if attempt == 0:
                    time.sleep(0.3)
                    continue
                raise CredentialReadError("The macOS Keychain is unreadable right now: unlock it and retry.") from None
        else:
            continue
        if text:
            return text, False
    return None, False


def read_config_dir_credentials(config_dir: str, *, strict_keychain: bool = False, keychain_service: str | None = None) -> str | None:
    """Current credential of a config dir: Keychain first on macOS (claude migrates the seed there), then the file."""
    config_dir = str(config_dir)
    if not os.path.isdir(config_dir):
        return None
    if sys.platform == "darwin":
        services = [keychain_service] if keychain_service else _keychain_services(config_dir)
        text, _ = _read_keychain(services, strict_keychain)
        if text:
            return text
    try:
        return Path(config_dir, ".credentials.json").read_text(encoding="utf-8") or None
    except (OSError, ValueError):
        return None


def read_session_credentials(profile: Path) -> str | None:
    return read_config_dir_credentials(str(profile))


def delete_macos_keychain_entry(profile: Path) -> None:
    """Best effort; claude reads the Keychain before the file, so a stale item would shadow a seed."""
    if sys.platform != "darwin":
        return
    try:
        macos_keychain.delete_password(keychain_service_name(str(profile)), macos_keychain.keychain_account_name())
    except macos_keychain.KEYCHAIN_ERRORS:
        pass


def _may_have_credential_material(profile: Path) -> bool:
    """False only when everything is positively empty; an unreadable store leans present."""
    try:
        if (Path(profile) / ".credentials.json").read_text(encoding="utf-8").strip():
            return True
    except FileNotFoundError:
        pass
    except (OSError, ValueError):
        return True
    if sys.platform == "darwin":
        text, unreadable = _read_keychain(_keychain_services(str(profile)), False)
        return bool(text) or unreadable
    return False


# ---------------------------------------------------------------- live sessions and run markers

def scan_live_sessions(profile: Path):
    """(live claude sessions, unreadable record count) of a profile."""
    if not Path(profile).is_dir():
        return [], 0
    return process_detection.scan_sessions(claude_dir=Path(profile))


def profile_is_quiescent(profile: Path) -> bool:
    try:
        live, unreadable = scan_live_sessions(profile)
    except OSError:
        return False  # not knowing is not "nobody here"
    return not live and not unreadable


def _marker_live(marker: Path) -> bool:
    try:
        pid = int(marker.name)
    except ValueError:
        return False
    if not process_detection.is_pid_alive(pid):
        return False
    try:
        stamp = marker.read_text(encoding="ascii").strip()
    except (OSError, ValueError):
        return True
    if stamp.isdigit():  # a recycled PID has another creation time
        created = process_detection.process_created(pid)
        return created is None or created == int(stamp)
    return True


def live_run_marker_pids(profile: Path, ignore: int | None = None) -> list[int]:
    """PIDs of live `cswap run` wrappers on the profile (a headless `claude -p` leaves no record). Dead markers go."""
    try:
        entries = list(os.scandir(Path(profile) / RUN_MARKERS))
    except FileNotFoundError:
        return []
    pids = []
    for entry in entries:
        if entry.name == str(ignore):
            continue
        if _marker_live(Path(entry.path)):
            pids.append(int(entry.name))
        else:
            try:
                os.unlink(entry.path)
            except OSError:
                pass
    return pids


def live_run_markers(profile: Path, ignore: int | None = None) -> bool:
    return bool(live_run_marker_pids(profile, ignore))


def _in_use(profile: Path) -> bool:
    """Anything live (claude, an unreadable record, a peer wrapper) that must not lose its credential."""
    return not profile_is_quiescent(profile) or live_run_markers(profile, ignore=os.getpid())


# ---------------------------------------------------------------- file helpers

def _atomic_write_text(path: Path, text: str, prefix: str = ".tmp-") -> None:
    """Temp file in the same folder (0600), then replace."""
    fd, tmp = tempfile.mkstemp(dir=path.parent, prefix=prefix, suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="") as out:
            out.write(text)
        replace_with_retry(tmp, path)
    except BaseException:
        Path(tmp).unlink(missing_ok=True)
        raise
    if sys.platform != "win32":
        os.chmod(path, 0o600)


def _read_json(path: Path):
    try:
        return json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None


def _child_env(profile: Path | None = None) -> dict:
    env = {k: v for k, v in os.environ.items() if k not in AUTH_OVERRIDE_ENV_VARS}
    if profile is not None:
        env["CLAUDE_CONFIG_DIR"] = str(profile)
    return env


# ---------------------------------------------------------------- validity probe

def _session_validity(profile: Path, email: str, org: str) -> str:
    """valid | invalid | unknown | unreachable, from `claude auth status --json` run inside the profile."""
    if not Path(profile).is_dir():
        return "invalid"
    try:
        result = subprocess.run(
            [shutil.which("claude") or "claude", "auth", "status", "--json"],
            env=_child_env(profile), capture_output=True, text=True, errors="replace",
            stdin=subprocess.DEVNULL, timeout=10,
        )
    except subprocess.TimeoutExpired:
        return "unknown"
    except OSError:
        return "unreachable"
    if result.returncode != 0:
        return "invalid"
    try:
        status = json.loads(result.stdout)
    except ValueError:
        return "unknown"
    if not isinstance(status, dict):
        return "unknown"
    org_id = status.get("orgId")
    ok = (status.get("loggedIn") is True and status.get("authMethod") == "claude.ai" and status.get("email") == email
          and not (org_id and org and org_id != org))
    return "valid" if ok else "invalid"


def _session_verdict(profile: Path, email: str, org: str) -> str:
    """The probe's verdict with "unknown" settled by local artifacts (credential material present, no drift)."""
    verdict = _session_validity(profile, email, org)
    if verdict == "unknown" and _may_have_credential_material(profile) and not session_identity_drifted(profile, email, org):
        return "valid"
    return verdict


def _is_session_valid(profile: Path, email: str, org: str) -> bool:
    return _session_verdict(profile, email, org) == "valid"


# ---------------------------------------------------------------- restore Remote Control

def _scan_window(path: Path) -> bytes:
    size = path.stat().st_size
    with open(path, "rb") as f:
        if size <= 2 * _SCAN_WINDOW:
            return f.read()
        head = f.read(_SCAN_WINDOW)
        f.seek(size - _SCAN_WINDOW)
        return head + b"\n" + f.read()


def last_session_used_remote_control(config_dir, cwd=None) -> bool:
    """Did the newest transcript of this project (else of any) in the profile start a Remote Control bridge?"""
    root = Path(config_dir)
    settings = _read_json(root / "settings.json")
    if isinstance(settings, dict) and settings.get("remoteControlAtStartup") is True:
        return False  # claude starts it itself
    try:
        projects = root / "projects"
        files = list((projects / project_dir_name(cwd or os.getcwd())).glob("*.jsonl")) or list(projects.glob("*/*.jsonl"))
        if not files:
            return False
        for line in _scan_window(max(files, key=lambda p: p.stat().st_mtime)).splitlines():
            if b"bridge-session" in line:
                try:
                    if json.loads(line).get("type") == "bridge-session":
                        return True
                except (ValueError, AttributeError):
                    continue
    except OSError:
        pass
    return False


def with_restored_rc(args, config_dir, restore: bool) -> list[str]:
    args = list(args)
    if not restore or any(a in ("--remote-control", "--rc") or a.startswith(("--remote-control=", "--rc=")) for a in args):
        return args
    return [*args, "--remote-control"] if last_session_used_remote_control(config_dir, os.getcwd()) else args


# ---------------------------------------------------------------- sharing (mirror of ~/.claude into a profile)

def _read_manifest(profile: Path) -> set[str]:
    data = _read_json(profile / MANIFEST)
    items = data.get("items") if isinstance(data, dict) else None
    return {i for i in items if i in SHARED_ITEMS + HISTORY_ITEMS} if isinstance(items, list) else set()


def _write_manifest(profile: Path, items: set[str], mode: str) -> None:
    path = profile / MANIFEST
    if not items:
        path.unlink(missing_ok=True)
        return
    text = json.dumps({"items": sorted(items), "mode": mode}, indent=2) + "\n"
    try:
        if path.read_text(encoding="utf-8") == text:
            return
    except OSError:
        pass
    _atomic_write_text(path, text, prefix=".cswap-shared-")


def _remove(path: Path) -> None:
    if path.is_symlink() or path.is_file():
        path.unlink(missing_ok=True)
    elif path.is_dir():
        shutil.rmtree(path, ignore_errors=True)


def _merge_history(dest: Path, src: Path) -> None:
    """Fold a profile's own history into the shared source: first writer wins, history.jsonl by unique lines."""
    if dest.is_dir():
        for path in sorted(dest.rglob("*")):
            target = src / path.relative_to(dest)
            if path.is_dir():
                target.mkdir(mode=0o700, parents=True, exist_ok=True)
            elif not target.exists():
                target.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
                shutil.copy2(path, target)
                os.chmod(target, 0o600)
    elif dest.is_file():
        have = set(src.read_text(encoding="utf-8").splitlines())
        new = [ln for ln in dest.read_text(encoding="utf-8").splitlines() if ln and ln not in have]
        if new:
            with open(src, "a", encoding="utf-8") as out:
                out.write("".join(ln + "\n" for ln in new))


def _edit_config(profile: Path, mutate) -> bool:
    """Run `mutate(config) -> changed` on the profile's `.claude.json` under claude's own lock. Fails open."""
    cfg = profile / ".claude.json"
    try:
        if cfg.is_symlink() or not cfg.is_file():
            return False
        with claude_locks.proper_lockfile(cfg.with_name(cfg.name + ".lock")):
            data = json.loads(cfg.read_text(encoding="utf-8"))
            if not isinstance(data, dict) or not mutate(data):
                return False
            atomic_write_json(cfg, data)
            return True
    except (OSError, ValueError, LockError):
        return False


def _source_mcp() -> dict | None:
    data = _read_json(get_default_global_config_path())
    if not isinstance(data, dict):
        return None
    servers = data.get("mcpServers", {})
    return servers if isinstance(servers, dict) else None


def _sync_mcp(profile: Path, share: bool) -> None:
    """Pure mirror of the default profile's user-scope MCP servers; `--no-share` removes it only once adopted."""
    marker = profile / MCP_MARKER
    source = _source_mcp() if share else {}
    if source is None or (not share and not marker.exists()):
        return
    current = _read_json(profile / ".claude.json")
    if not isinstance(current, dict):
        return
    if (current.get("mcpServers") or {}) == source:
        if share and not marker.exists():
            marker.touch()
        return

    def mutate(data: dict) -> bool:
        servers = data.get("mcpServers")
        if share and not marker.exists() and isinstance(servers, dict):
            displaced = {k: v for k, v in servers.items() if source.get(k) != v}
            stash = profile / MCP_STASH
            if displaced:
                if os.path.lexists(stash):
                    saved = _read_json(stash)
                    if not (stash.is_file() and not stash.is_symlink() and isinstance(saved, dict)
                            and isinstance(saved.get("mcpServers"), dict)):
                        raise OSError("invalid MCP stash")  # an invalid squatter blocks the reset
                else:
                    _atomic_write_text(stash, json.dumps({"schemaVersion": 1, "mcpServers": displaced}, indent=2) + "\n")
                    print(printer.dimmed(f"Saved this profile's own MCP servers to {MCP_STASH}"))
        if source:
            data["mcpServers"] = source
        else:
            data.pop("mcpServers", None)
        return True

    if _edit_config(profile, mutate) and share:
        marker.touch()


def _trusts(config, folder: str, win: bool) -> bool:
    def key(path: str) -> str:
        path = path.replace("\\", "/")
        return path.lower() if win else path

    projects = config.get("projects") if isinstance(config, dict) else None
    target = key(folder)
    return isinstance(projects, dict) and any(
        isinstance(v, dict) and v.get("hasTrustDialogAccepted") is True and isinstance(k, str)
        and (target == key(k) or target.startswith(key(k).rstrip("/") + "/"))
        for k, v in projects.items()
    )


def _carry_trust(profile: Path, siblings: Path, win: bool) -> None:
    """If the default profile or a sibling trusts this folder (or an ancestor), the session profile will too."""
    folder = os.path.abspath(os.getcwd())
    if _trusts(_read_json(profile / ".claude.json"), folder, win):
        return
    sources = [get_default_global_config_path()]
    if siblings.is_dir():
        sources += [d / ".claude.json" for d in siblings.iterdir() if d != profile and d.is_dir()]
    for cfg in sources:
        if cfg.is_symlink() or not cfg.is_file() or not _trusts(_read_json(cfg), folder, win):
            continue

        def mutate(data: dict) -> bool:
            projects = data.setdefault("projects", {})
            if not isinstance(projects, dict):
                return False
            entry = projects.setdefault(folder.replace("\\", "/"), {})
            if not isinstance(entry, dict):
                return False
            entry["hasTrustDialogAccepted"] = True
            return True

        _edit_config(profile, mutate)
        return


# ---------------------------------------------------------------- the manager

class SessionManager:
    """`cswap run` and the profile lifecycle, on top of a ClaudeAccountSwitcher."""

    def __init__(self, switcher):
        self.sw = switcher

    @property
    def windows(self) -> bool:
        return self.sw.platform == Platform.WINDOWS

    def _log(self, message: str, *args) -> None:
        self.sw._logger.debug(message, *args)

    @staticmethod
    def _label(num, email) -> str:
        return f"Account-{num} ({email})"

    # -- launching

    @staticmethod
    def _require_claude() -> str:
        claude = shutil.which("claude")
        if not claude:
            raise SessionError("'claude' was not found on PATH. Install Claude Code first.")
        return claude

    def exec_default(self, claude_args, restore_rc: bool = False):
        """Plain claude on the default login with the environment untouched."""
        claude = self._require_claude()
        self._launch(claude, with_restored_rc(claude_args, get_claude_config_home(), restore_rc), dict(os.environ))

    def _launch(self, claude: str, args: list[str], env: dict, on_exit=None):
        if not self.windows:
            return os.execvpe(claude, [claude, *args], env)  # no lock may be held here
        # Windows: os.exec* would detach the console, so stay resident and mirror the exit code.
        child = subprocess.Popen([claude, *args], env=env)
        interrupted, code = False, None
        while code is None:
            try:
                code = child.wait()
            except KeyboardInterrupt:  # Ctrl+C reaches claude too; wait for it
                interrupted = True
        if on_exit is not None:
            try:
                on_exit()
            except KeyboardInterrupt:
                pass  # the next list sweep seals
        sys.exit(130 if interrupted else code)

    def _mapped_identifier(self) -> str | None:
        slot, email = self.sw.slot_for_directory(os.getcwd())
        if slot is not None:
            return str(slot)
        if email:
            printer.warning(f"Mapped account {email} no longer exists - launching the default account.")
        else:
            print(printer.dimmed(f"No account mapped for {os.getcwd()} - launching the default account."))
        return None

    def run(self, identifier, claude_args, share: bool = True, share_history: bool = False,
            require_session: bool = False, restore_rc: bool = False):
        sw = self.sw
        if hasattr(os, "geteuid") and os.geteuid() == 0:
            raise SessionError("Refusing to run as root.")
        claude = self._require_claude()
        if share_history and self.windows:
            raise SessionError("--share-history is not supported on Windows yet (copies would fork the history).")
        if identifier is None:
            identifier = self._mapped_identifier()
            if identifier is None:
                return self.exec_default(claude_args, restore_rc)
        num, email, org = sw.resolve_account(identifier)
        if sw._account_kind(num) == "api_key":
            raise SessionError(f"{self._label(num, email)} is an API-key account; session mode is OAuth-only. "
                               f"Use `cswap --switch-to {num}` instead.")
        if self.windows:
            self.seal_idle_profiles()
        env = dict(os.environ)
        if env.get("CLAUDE_CONFIG_DIR"):
            printer.warning("CLAUDE_CONFIG_DIR is already set; overriding it for this session.")
        else:
            current = sw._get_current_account()
            if current is not None and (current[0], current[1] or "") == (email, org or ""):
                if require_session:
                    raise SessionError(f"{self._label(num, email)} is the active default login, so a session would run "
                                       "on the same credential. Switch the default login first.")
                print(printer.dimmed(f"{self._label(num, email)} is already the active default login - "
                                     "launching claude directly."))
                return self._launch(claude, with_restored_rc(claude_args, get_claude_config_home(), restore_rc), env)
        dropped = [n for n in AUTH_OVERRIDE_ENV_VARS if env.get(n)]
        for name in AUTH_OVERRIDE_ENV_VARS:
            env.pop(name, None)
        if dropped:
            printer.warning(f"Ignoring {', '.join(dropped)} for this session - session mode uses the account's own login.")

        profile = session_dir_for(sw.backup_dir, num, email)
        if self.windows:
            self._register_run(profile)
        try:
            profile = self.setup_session(identifier, share, share_history)[0]
            if self.windows and not (profile / ".credentials.json").exists():
                profile = self.setup_session(identifier, share, share_history)[0]  # a backup write invalidated it
                if not (profile / ".credentials.json").exists():
                    raise SessionError(f"{self._label(num, email)} lost its login while starting. Retry.")
        except BaseException:
            if self.windows:
                self._seal_after_exit(profile, num, email, org)
            raise
        print(f"{printer.accent('Launching')} {printer.muted(f'{self._label(num, email)} [session mode]')}")
        env["CLAUDE_CONFIG_DIR"] = str(profile)
        on_exit = (lambda: self._seal_after_exit(profile, num, email, org)) if self.windows else None
        self._launch(claude, with_restored_rc(claude_args, profile, restore_rc), env, on_exit)

    # -- profile lifecycle

    def setup_session(self, identifier, share: bool, share_history: bool = False) -> tuple[Path, str, str]:
        """Make sure the account's profile exists and holds a verified login; returns (profile, num, email)."""
        sw = self.sw
        num, email, org = sw.resolve_account(identifier)
        if sw._account_kind(num) == "api_key":
            raise SessionError(f"{self._label(num, email)} is an API-key account; session mode is OAuth-only.")
        profile = session_dir_for(sw.backup_dir, num, email)
        label = self._label(num, email)
        stale = is_session_stale(profile) and not _in_use(profile)
        if not stale and _is_session_valid(profile, email, org):
            self._sync_sharing(profile, share, share_history)
            return profile, num, email
        self._refresh_before_lock(num, email, profile)
        with FileLock(sw.lock_file, timeout=30):  # the bootstrap includes a probe subprocess
            if is_session_stale(profile) and not _in_use(profile):
                invalidate_profile(profile)
            if _is_session_valid(profile, email, org):
                if self._behind_backup(profile, num, email) and not _in_use(profile):
                    self._seed(profile, num, email)  # a peer seeded from a pre-rotation backup
                self._sync_sharing(profile, share, share_history)
                return profile, num, email
            if _in_use(profile):
                raise SessionError(f"{label} is in use by a running Claude Code session and could not be verified. "
                                   "Retry after that session exits.")
            self._seed(profile, num, email)
            self._sync_sharing(profile, share, share_history)
            verdict = _session_verdict(profile, email, org)
            if verdict == "valid":
                return profile, num, email
            if verdict == "invalid":
                if not _in_use(profile):
                    delete_macos_keychain_entry(profile)
                    shutil.rmtree(profile, ignore_errors=True)
                    clear_session_stale(profile)
                raise SessionError(f"{label} failed validation. Log in with that account and re-add it: "
                                   f"cswap --add-account --slot {num}")
            raise SessionError(f"{label} could not be verified. The profile is left in place - check that claude is on PATH.")

    def _refresh_before_lock(self, num, email, profile: Path) -> None:
        """One rotation of the backup credential so the seed is fresh. Network: never under the store lock."""
        sw = self.sw
        creds, _ = sw._read_account_credentials_ex(num, email)
        if not creds:
            return  # the seed step reports it
        data = oauth.extract_oauth_data(creds)
        if data is not None and not data.get("refreshToken"):
            return  # setup-token accounts have nothing to rotate
        if _in_use(profile):
            return
        outcome = sw.consume_backup_grant(num, email, creds)
        if not outcome.error:
            return
        label = f"Account-{num}"
        if outcome.credentials:  # rotated, but not persisted: seeding now would use a spent grant
            if outcome.stashed:
                raise SessionError(f"{label}'s refreshed login could not be stored but was stashed. Retry: the next run adopts it.")
            raise SessionError(f"{label}'s refreshed login was neither stored nor stashed. Fix the storage failure first; "
                               f"re-adding is the remedy if the slot strikes (cswap --add-account --slot {num}).")
        printer.warning(f"Could not refresh the token for {label}; continuing with the stored credentials.")

    def _behind_backup(self, profile: Path, num, email) -> bool:
        """The profile sits on another credential generation than the backup (unreadable counts as same)."""
        mine = read_session_credentials(profile)
        backup, unreadable = self.sw._read_account_credentials_ex(num, email)
        if not mine or not backup or unreadable:
            return False
        return oauth.credential_fingerprint(mine) != oauth.credential_fingerprint(backup)

    def _seed(self, profile: Path, num, email) -> None:
        """Write the backup credential (byte for byte) and the oauthAccount into the profile. Caller holds the lock."""
        sw = self.sw
        label = self._label(num, email)
        delete_macos_keychain_entry(profile)  # claude reads the Keychain first; a stale item would shadow the seed
        creds, unreadable = sw._read_account_credentials_ex(num, email)
        if not creds:
            if unreadable:
                raise SessionError(f"The stored login for {label} is unreadable right now. Retry from a GUI terminal; "
                                   "do not re-add it.")
            raise SessionError(f"{label} has no stored credentials. Re-add with: cswap --add-account --slot {num}")
        config = _read_json_text(sw.read_account_config(num, email))
        account = config.get("oauthAccount") if isinstance(config, dict) else None
        if not isinstance(account, dict):
            raise SessionError(f"{label} has no stored config backup. Re-add with: cswap --add-account --slot {num}")
        profile.mkdir(parents=True, exist_ok=True)
        if sys.platform != "win32":
            os.chmod(profile, 0o700)
        _atomic_write_text(profile / ".credentials.json", creds)
        cfg_path = profile / ".claude.json"
        cfg = _read_json(cfg_path)
        cfg = cfg if isinstance(cfg, dict) else {}
        cfg["oauthAccount"] = account
        cfg["hasCompletedOnboarding"] = True  # with `theme`, what stops claude from showing onboarding
        if "theme" not in cfg:
            cfg["theme"] = config.get("theme") or "dark"
        atomic_write_json(cfg_path, cfg)

    def _sync_sharing(self, profile: Path, share: bool, share_history: bool) -> None:
        """Mirror customizations (and optionally history) from ~/.claude; idempotent, never touches user-owned entries."""
        win = self.windows
        share_history = share_history and not win
        default_home = get_default_claude_config_home()
        mode = "copy" if win else "symlink"
        managed = _read_manifest(profile)
        for name in SHARED_ITEMS + HISTORY_ITEMS:
            history = name in HISTORY_ITEMS
            dest, src = profile / name, default_home / name
            try:
                if not (share_history if history else share):
                    if name in managed:
                        if dest.is_symlink() or not history:
                            _remove(dest)
                        managed.discard(name)
                    continue
                if history and not os.path.lexists(src):  # something must exist to link to
                    if name.endswith(".jsonl"):
                        src.touch(mode=0o600)
                    else:
                        src.mkdir(mode=0o700, parents=True, exist_ok=True)
                if not os.path.lexists(src):
                    if name in managed:
                        _remove(dest)
                        managed.discard(name)
                    continue
                if self._sync_item(profile, name, dest, src, name in managed, mode, history):
                    managed.add(name)
                else:
                    managed.discard(name)
            except OSError as exc:  # never abort a launch over sharing
                self._log("sharing %s skipped: %s", name, exc)
        try:
            _write_manifest(profile, managed, mode)
        except OSError as exc:
            self._log("sharing manifest not written: %s", exc)
        _sync_mcp(profile, share)
        if share:
            _carry_trust(profile, profile.parent, win)

    def _sync_item(self, profile, name, dest: Path, src: Path, managed: bool, mode: str, history: bool) -> bool:
        """Bring one entry in line; True when cswap manages it afterwards."""
        if mode == "symlink":
            target = os.path.realpath(src) if src.is_symlink() else str(src)  # never link to a link
            if dest.is_symlink():
                if os.readlink(dest) != target:
                    dest.unlink()
                    os.symlink(target, dest)
                return True
            if os.path.lexists(dest):
                if not (history and profile_is_quiescent(profile)):
                    if history:
                        print(printer.dimmed(f"Not sharing {name} this time: a session is using the profile."))
                    else:
                        print(printer.dimmed(f"Not sharing {name}: the session profile already has its own copy."))
                    return False
                _merge_history(dest, src)
                _remove(dest)
            os.symlink(target, dest, target_is_directory=src.is_dir())
            return True
        if dest.is_symlink():
            dest.unlink()  # a link left by a profile that lived on POSIX
        elif os.path.lexists(dest) and not managed:
            print(printer.dimmed(f"Not sharing {name}: the session profile already has its own copy."))
            return False
        if src.is_dir():
            _remove(dest)
            shutil.copytree(src, dest)
        else:
            try:
                same = (src.stat().st_size, src.stat().st_mtime_ns) == (dest.stat().st_size, dest.stat().st_mtime_ns)
            except OSError:
                same = False
            if not same:
                shutil.copy2(src, dest)
        return True

    # -- Windows sealing

    def _register_run(self, profile: Path) -> None:
        """Mark this wrapper as using the profile, before setup, so a peer's exit seal cannot take the login."""
        with FileLock(self.sw.lock_file, timeout=30):
            markers = profile / RUN_MARKERS
            markers.mkdir(parents=True, exist_ok=True)
            stamp = process_detection.process_created(os.getpid())
            (markers / str(os.getpid())).write_text("" if stamp is None else str(stamp), encoding="ascii")

    def _seal_after_exit(self, profile: Path, num, email, org) -> None:
        try:
            (profile / RUN_MARKERS / str(os.getpid())).unlink(missing_ok=True)
        except OSError:
            pass
        self._seal_profile(profile, num, email, org)

    def _seal_profile(self, profile: Path, num, email, org) -> None:
        try:
            self._seal(profile, num, email, org)
        except Exception as exc:  # noqa: BLE001 - sealing is best effort
            self._log("seal of %s skipped: %s", profile, type(exc).__name__)

    def _seal(self, profile: Path, num, email, org) -> None:
        """Delete the profile's plaintext once nothing uses it and the backup holds the same (or newer) login."""
        sw = self.sw
        if not (profile / ".credentials.json").exists():
            return
        if sw._adopt_session_credential(num, email, org) is None:
            return  # a live claude, an unreadable record or identity
        with FileLock(sw.lock_file, timeout=30):
            if _in_use(profile):
                return
            mine = read_session_credentials(profile)
            backup, unreadable = sw._read_account_credentials_ex(num, email)
            if not mine or not backup or unreadable:
                return
            if oauth.credential_fingerprint(mine) != oauth.credential_fingerprint(backup):
                return
            if json.loads(mine) != json.loads(backup):  # siblings (MCP/plugin OAuth, access token) moved on
                identity = read_session_identity(profile)
                if identity is None or session_identity_drifted(profile, email, org):
                    return
                sw._store._write_account_credentials(num, email, mine)  # the pure write: no invalidation
            invalidate_profile(profile)

    def seal_idle_profiles(self) -> None:
        """Windows: seal every profile nobody uses (a closed window never ran its exit hook). Silent."""
        if not self.windows:
            return
        try:
            for num, record in (self.sw._get_sequence_data() or {}).get("accounts", {}).items():
                profile = session_dir_for(self.sw.backup_dir, num, record["email"])
                if (profile / ".credentials.json").exists():
                    self._seal_profile(profile, num, record["email"], record.get("organizationUuid") or "")
        except Exception as exc:  # noqa: BLE001
            self._log("seal sweep skipped: %s", type(exc).__name__)


def _read_json_text(text: str | None):
    try:
        return json.loads(text or "")
    except ValueError:
        return None


# ---------------------------------------------------------------- command line

def parse_run_args(argv: list[str]) -> tuple[argparse.Namespace, list[str]]:
    """`[NUM|EMAIL] [flags] [-- claude-args...]`: everything after the first `--` goes to claude untouched."""
    argv = list(argv)
    head, tail = (argv[: argv.index("--")], argv[argv.index("--") + 1:]) if "--" in argv else (argv, [])
    parser = argparse.ArgumentParser(prog="cswap run", description="Run claude as a stored account in its own profile.")
    parser.add_argument("account", nargs="?", help="slot number or email (default: the folder's mapped account)")
    parser.add_argument("--no-share", action="store_true", help="do not mirror customizations and MCP servers")
    parser.add_argument("--share-history", action=argparse.BooleanOptionalAction, default=False)
    parser.add_argument("--require-session", action="store_true", help="refuse the active-account fast path")
    parser.add_argument("--restore-rc", action="store_true", help="resume Remote Control if the last session used it")
    parser.add_argument("--debug", action="store_true")
    return parser.parse_args(head), tail


def run_command(argv: list[str], switcher_factory):
    """Entry for `cswap run ...` (argv after `run`); `switcher_factory(debug)` builds the switcher. Never returns."""
    namespace, tail = parse_run_args(argv)
    try:
        SessionManager(switcher_factory(namespace.debug)).run(
            namespace.account, tail, share=not namespace.no_share, share_history=namespace.share_history,
            require_session=namespace.require_session, restore_rc=namespace.restore_rc,
        )
    except KeyboardInterrupt:
        print(printer.dimmed("Operation cancelled"), file=sys.stderr)
        sys.exit(130)
    except ClaudeSwitchError as exc:
        print(f"Error: {exc}", file=sys.stderr)
        sys.exit(1)
