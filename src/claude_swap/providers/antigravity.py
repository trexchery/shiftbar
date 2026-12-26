"""Antigravity CLI (``agy``) provider for Patch Goblins: ``cswap agy <cmd> --json``.

Store (``<backup root>/providers/agy/``):
  accounts.json        roster, no secrets: number, email, authMethod, alias
  creds/<n>.enc        ``{"blob": <agy stored token>}``, sealed like grok's
  creds/live-backup.enc  the live login as it was before the last ``switch``
  layout.json          where agy's file token storage keeps its token, learned
                       by ``enroll`` (relative path + shape; no secrets)
  cache.json           last usage reading per identity (no secrets)
  homes/<n>/           transient profile for ``run`` (plaintext deleted on exit)

agy keeps one login. On Windows it is the generic credential
``gemini:antigravity`` (user ``antigravity``) in Credential Manager; on macOS
the Keychain item service ``gemini`` account ``antigravity`` (go-keyring
layout, ``go-keyring-base64:`` prefix; untested here). The value is agy's
``StoredToken`` JSON::

    {"token": {"access_token", "token_type", "refresh_token", "expiry",
               "expires_in"}, "auth_method": "consumer", "id_token_email": ...}

agy 1.6.4 added a second entry, user ``antigravity-unified`` (target
``gemini:antigravity-unified``, same JSON plus ``"unified": true``), and reads
only that one while the empty file ``~/.gemini/antigravity-unified-session``
exists, only the first one otherwise. The two kinds of login belong to different
OAuth clients: agy cannot renew one kind from the other's entry, so a login
always stays in its own.

``switch`` overwrites the login's own entry and sets or clears that file, after sealing the live one. Running
agy sessions keep their in-memory token and write their own login back when
they refresh it (Google access tokens last an hour), so they keep their
account until restarted. The live login's store is never written here (agy owns it).
Usage comes from agy itself: ``agy usage --json``, for the live login as it is, for the others with the login in a profile of its
own (``homes/<n>``, as ``run`` does). agy renews an expired token on the way; what it renewed goes back into the account's sealed
record. Google's quota service is never asked directly: since 2026-12-25 it refuses clients other than its own.

``enroll <dir>``: agy has no alternate credential path, but
``AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`` makes it keep its token in a file under
the user profile instead of the keyring. Launching ``agy`` with
``login_env(dir)`` (profile redirected into ``dir``, see ``login-env``) signs a
new account in without touching the live login; ``enroll <dir>`` then finds the
token file by its shape and remembers where it was (``layout.json``) so
``run`` can recreate it. The plain fallback is: sign in with plain ``agy``,
then ``add-current``.
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from datetime import datetime
from pathlib import Path

from claude_swap.fsutil import read_text_with_retry, replace_with_retry
from claude_swap.json_output import SCHEMA_VERSION, error_envelope, usage_to_json
from claude_swap.paths import get_backup_root
from claude_swap.process_detection import is_pid_alive
from claude_swap.providers import _credentials

KEYRING_SERVICE = "gemini"
KEYRING_USER = "antigravity"
UNIFIED_USER = "antigravity-unified"
UNIFIED_MARK = ".gemini/antigravity-unified-session"  # under the user profile
GO_KEYRING_B64 = "go-keyring-base64:"
GO_KEYRING_HEX = "go-keyring-encoded:"
USERINFO_URL = "https://openidconnect.googleapis.com/v1/userinfo"
FETCH_TTL_S = 180
IDLE_TTL_S = 900  # an account not in use changes only when a window resets
ASK_TIMEOUT_S = 45
FORCED_MIN_S = 60
EXPIRY_SKEW_S = 30
FORCE_FILE_ENV = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE"
# Where agy's file storage keeps a consumer login. The name moved between releases (1.6.4 ignores the "-unified" file
# older ones used) and agy updates itself, so ``run`` writes both, plus whatever ``enroll`` learned.
TOKEN_FILES = (
    ".gemini/antigravity-cli/antigravity-oauth-token",
    ".gemini/antigravity-cli/antigravity-oauth-token-unified",
)
SCAN_SKIP_DIRS = {"conversations", "brain", "builtin", "plugins", "log", "cache", "sandbox",
                  "node_modules", "crashes", "persistent_terminals", "annotations", "implicit"}
SCAN_MAX_BYTES = 64 * 1024
RESTART_NOTE = (
    "running agy sessions keep their account until restarted (they write their own "
    "login back when they refresh it, which can undo the switch); new agy sessions "
    "use the new account"
)


class AgyError(Exception):
    pass


def store_dir() -> Path:
    return get_backup_root() / "providers" / "agy"


def agy_log_dir(home: Path | None = None) -> Path:
    return (home or Path.home()) / ".gemini" / "antigravity-cli" / "log"


def login_env(home: Path | str) -> dict:
    """Environment that keeps an ``agy`` process's login inside ``home``."""
    home = Path(home)
    return {
        "USERPROFILE": str(home),
        "HOME": str(home),
        "APPDATA": str(home / "AppData" / "Roaming"),
        "LOCALAPPDATA": str(home / "AppData" / "Local"),
        FORCE_FILE_ENV: "1",
    }


# -- files -------------------------------------------------------------------

def _atomic_write(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=path.parent, prefix=f".{path.name}.", suffix=".tmp")
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            f.write(text)
        replace_with_retry(tmp, path)
    except BaseException:
        Path(tmp).unlink(missing_ok=True)
        raise


def _read_json(path: Path, default):
    try:
        return json.loads(read_text_with_retry(path))
    except FileNotFoundError:
        return default


def _roster() -> list[dict]:
    return _read_json(store_dir() / "accounts.json", {"accounts": []})["accounts"]


def _save_roster(accounts: list[dict]) -> None:
    _atomic_write(store_dir() / "accounts.json", json.dumps({"accounts": accounts}, indent=2))


def _cred_path(n: int | str) -> Path:
    return store_dir() / "creds" / f"{n}.enc"


def _seal(n: int | str, blob: dict) -> None:
    _credentials.write(_cred_path(n), json.dumps({"blob": blob}), _atomic_write)


def _unseal(n: int) -> dict:
    try:
        data = json.loads(_credentials.read(_cred_path(n), _atomic_write))
    except FileNotFoundError:
        raise AgyError(f"account {n} has no stored credentials") from None
    return data["blob"]


def _layout() -> dict | None:
    data = _read_json(store_dir() / "layout.json", None)
    if not isinstance(data, dict) or not isinstance(data.get("relpath"), str):
        return None
    rel = Path(data["relpath"])
    if rel.is_absolute() or ".." in rel.parts:
        return None
    return data


def _token_files(home: Path, layout: dict | None) -> dict[Path, str]:
    """``{path: shape}`` of every file an agy release may read its login from."""
    files = {home / rel: "stored" for rel in TOKEN_FILES}
    if layout is not None:
        files[home / layout["relpath"]] = layout.get("shape", "stored")
    return files


def _newest_first(paths) -> list[Path]:
    return sorted((p for p in paths if p.exists()), key=lambda p: p.stat().st_mtime_ns, reverse=True)


# -- live credential (Credential Manager / Keychain) -------------------------

def _wincred_read(user: str) -> str | None:
    import ctypes
    from ctypes import wintypes as w

    class CREDENTIALW(ctypes.Structure):
        _fields_ = [("Flags", w.DWORD), ("Type", w.DWORD), ("TargetName", w.LPWSTR),
                    ("Comment", w.LPWSTR), ("LastWritten", w.FILETIME),
                    ("CredentialBlobSize", w.DWORD), ("CredentialBlob", ctypes.POINTER(ctypes.c_ubyte)),
                    ("Persist", w.DWORD), ("AttributeCount", w.DWORD), ("Attributes", ctypes.c_void_p),
                    ("TargetAlias", w.LPWSTR), ("UserName", w.LPWSTR)]

    adv = ctypes.WinDLL("advapi32", use_last_error=True)
    adv.CredReadW.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, ctypes.POINTER(ctypes.POINTER(CREDENTIALW))]
    adv.CredReadW.restype = w.BOOL
    adv.CredFree.argtypes = [ctypes.c_void_p]
    ptr = ctypes.POINTER(CREDENTIALW)()
    if not adv.CredReadW(f"{KEYRING_SERVICE}:{user}", 1, 0, ctypes.byref(ptr)):
        err = ctypes.get_last_error()
        if err == 1168:  # ERROR_NOT_FOUND
            return None
        raise AgyError(f"Credential Manager read failed (error {err})")
    try:
        cred = ptr.contents
        raw = ctypes.string_at(cred.CredentialBlob, cred.CredentialBlobSize)
    finally:
        adv.CredFree(ptr)
    try:
        return raw.decode("utf-8")
    except UnicodeError:
        raise AgyError("agy credential is not UTF-8 text") from None


def _wincred_write(user: str, text: str) -> None:
    import ctypes
    from ctypes import wintypes as w

    class CREDENTIALW(ctypes.Structure):
        _fields_ = [("Flags", w.DWORD), ("Type", w.DWORD), ("TargetName", w.LPWSTR),
                    ("Comment", w.LPWSTR), ("LastWritten", w.FILETIME),
                    ("CredentialBlobSize", w.DWORD), ("CredentialBlob", ctypes.POINTER(ctypes.c_ubyte)),
                    ("Persist", w.DWORD), ("AttributeCount", w.DWORD), ("Attributes", ctypes.c_void_p),
                    ("TargetAlias", w.LPWSTR), ("UserName", w.LPWSTR)]

    data = text.encode("utf-8")
    if len(data) > 5 * 512:  # CRED_MAX_CREDENTIAL_BLOB_SIZE
        raise AgyError("agy credential exceeds the Credential Manager size limit")
    buf = (ctypes.c_ubyte * len(data)).from_buffer_copy(data)
    cred = CREDENTIALW()
    cred.Type = 1  # CRED_TYPE_GENERIC
    cred.TargetName = f"{KEYRING_SERVICE}:{user}"
    cred.CredentialBlobSize = len(data)
    cred.CredentialBlob = ctypes.cast(buf, ctypes.POINTER(ctypes.c_ubyte))
    cred.Persist = 2  # CRED_PERSIST_LOCAL_MACHINE, as agy (wincred) writes it
    cred.UserName = user
    adv = ctypes.WinDLL("advapi32", use_last_error=True)
    adv.CredWriteW.argtypes = [ctypes.POINTER(CREDENTIALW), w.DWORD]
    adv.CredWriteW.restype = w.BOOL
    if not adv.CredWriteW(ctypes.byref(cred), 0):
        raise AgyError(f"Credential Manager write failed (error {ctypes.get_last_error()})")


def _keychain_decode(value: str) -> str:
    value = value.strip()
    if value.startswith(GO_KEYRING_B64):
        return base64.b64decode(value[len(GO_KEYRING_B64):]).decode("utf-8")
    if value.startswith(GO_KEYRING_HEX):
        return bytes.fromhex(value[len(GO_KEYRING_HEX):]).decode("utf-8")
    return value


def _keyring_read(user: str) -> str | None:
    if sys.platform == "win32":
        return _wincred_read(user)
    if sys.platform == "darwin":
        from claude_swap import macos_keychain
        try:
            value = macos_keychain.get_password(KEYRING_SERVICE, user)
        except macos_keychain.KEYCHAIN_ERRORS:
            raise AgyError("Keychain is unavailable; unlock it and retry") from None
        return None if value is None else _keychain_decode(value)
    raise AgyError("agy accounts are supported on Windows and macOS only")


def _keyring_write(user: str, text: str) -> None:
    if sys.platform == "win32":
        _wincred_write(user, text)
        if _wincred_read(user) != text:
            raise AgyError("Credential Manager write verification failed")
        return
    if sys.platform == "darwin":
        from claude_swap import macos_keychain
        encoded = GO_KEYRING_B64 + base64.b64encode(text.encode("utf-8")).decode("ascii")
        try:
            macos_keychain.set_password(KEYRING_SERVICE, user, encoded)
        except macos_keychain.KEYCHAIN_ERRORS:
            raise AgyError("Keychain write failed; unlock it and retry") from None
        return
    raise AgyError("agy accounts are supported on Windows and macOS only")


def _unified_mark() -> Path:
    return Path.home() / UNIFIED_MARK


def read_live_blob() -> str | None:
    """The login text agy signs in with, or ``None`` when signed out."""
    return _keyring_read(UNIFIED_USER if _unified_mark().exists() else KEYRING_USER)


def write_live_blob(text: str) -> None:
    """Make ``text`` the login agy signs in with next. The mark moves last: until then agy keeps the login it had."""
    if (parse_blob(text) or {}).get("unified"):
        _keyring_write(UNIFIED_USER, text)
        _unified_mark().parent.mkdir(parents=True, exist_ok=True)
        _unified_mark().touch()
    else:
        _keyring_write(KEYRING_USER, text)
        _unified_mark().unlink(missing_ok=True)


# -- auth parsing ------------------------------------------------------------

def as_blob(obj: object) -> dict | None:
    """A StoredToken dict from agy's stored JSON, or a bare oauth2 token."""
    if not isinstance(obj, dict):
        return None
    token = obj.get("token")
    if isinstance(token, dict) and (token.get("access_token") or token.get("refresh_token")):
        return obj
    if obj.get("refresh_token") and obj.get("access_token"):
        return {"token": obj}
    return None


def parse_blob(text: str | None) -> dict | None:
    if not text:
        return None
    try:
        return as_blob(json.loads(text))
    except json.JSONDecodeError:
        return None


def _parse_time(value) -> datetime | None:
    if not isinstance(value, str) or not value:
        return None
    # Go writes up to 9 fractional digits; datetime takes at most 6.
    text = re.sub(r"(\.\d{6})\d+", r"\1", value.replace("Z", "+00:00"))
    try:
        dt = datetime.fromisoformat(text)
    except ValueError:
        return None
    return dt if dt.tzinfo else None


def _expiry(blob: dict) -> float | None:
    dt = _parse_time((blob.get("token") or {}).get("expiry"))
    return dt.timestamp() if dt else None


def _expired(blob: dict, now: float) -> bool:
    exp = _expiry(blob)
    return exp is not None and exp <= now + EXPIRY_SKEW_S


def _http_get(url: str, headers: dict) -> tuple[int, dict | None]:
    """GET returning ``(status, json)``; raises ``OSError`` on network failure."""
    req = urllib.request.Request(url, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            return resp.status, json.loads(resp.read())
    except urllib.error.HTTPError as e:
        return e.code, None


def _email_from_logs(log_dir: Path) -> str | None:
    """Last ``OAuth: authenticated successfully as <email>`` in agy's newest logs."""
    try:
        logs = sorted(log_dir.glob("cli-*.log"), key=lambda p: p.stat().st_mtime, reverse=True)[:3]
    except OSError:
        return None
    for path in logs:
        try:
            found = re.findall(r"authenticated successfully as (\S+@\S+)", read_text_with_retry(path))
        except (OSError, UnicodeError):
            continue
        if found:
            return found[-1]
    return None


def email_of(blob: dict, log_dir: Path | None = None, now: float | None = None) -> str:
    """The Google account email of a login: stored claim, else userinfo, else logs."""
    email = blob.get("id_token_email")
    if isinstance(email, str) and "@" in email:
        return email
    access = (blob.get("token") or {}).get("access_token")
    if access and not _expired(blob, time.time() if now is None else now):
        try:
            code, body = _http_get(USERINFO_URL, {"Authorization": f"Bearer {access}",
                                                  "Accept": "application/json"})
            if code == 200 and isinstance(body, dict) and isinstance(body.get("email"), str):
                return body["email"]
        except (OSError, ValueError):
            pass
    if log_dir is not None:
        email = _email_from_logs(log_dir)
        if email:
            return email
    raise AgyError("could not tell which Google account this agy login belongs to")


def _key(email: str) -> str:
    return email.strip().lower()


def _live() -> dict | None:
    return parse_blob(read_live_blob())


def _find(n: int) -> dict:
    for acc in _roster():
        if acc["number"] == n:
            return acc
    raise AgyError(f"no agy account {n}")


def _live_key(live: dict | None) -> str | None:
    if live is None:
        return None
    email = live.get("id_token_email")
    if isinstance(email, str) and email:
        return _key(email)
    # No stored claim: match by token instead of a network/log lookup.
    for acc in _roster():
        try:
            if (_unseal(acc["number"]).get("token") or {}).get("refresh_token") == \
                    (live.get("token") or {}).get("refresh_token"):
                return _key(acc["email"])
        except (AgyError, ValueError, OSError, KeyError):
            continue
    return None


# -- usage -------------------------------------------------------------------

def parse_usage(groups) -> dict:
    """The groups of ``agy usage --json`` -> internal usage dict.

    Antigravity limits belong to model groups ("Claude and GPT models", "Gemini Models"), each with its own 5-hour and
    weekly window, so every bucket becomes a named ``scoped`` window ("<group> · 5-hour" / "<group> · weekly") instead of
    the one headline pair, which would hide which group it is. A bucket without a known fraction is skipped.
    """
    scoped: list[dict] = []
    for group in groups if isinstance(groups, list) else []:
        if not isinstance(group, dict):
            continue
        for bucket in group.get("buckets") or []:
            if not isinstance(bucket, dict) or bucket.get("disabled"):
                continue
            frac = bucket.get("remaining_fraction")
            if isinstance(frac, bool) or not isinstance(frac, (int, float)):
                continue
            kind = {"5h": "5-hour", "weekly": "weekly"}.get(str(bucket.get("window", "")).lower())
            if kind is None:
                continue
            entry: dict = {"name": f"{group.get('name') or 'Antigravity'} · {kind}",
                           "pct": round((1.0 - min(1.0, max(0.0, float(frac)))) * 100, 1)}
            reset = bucket.get("reset_time")
            if _parse_time(reset):
                entry["resets_at"] = reset
            scoped.append(entry)
    return {"scoped": scoped} if scoped else {}


def _agy(args: list[str], env: dict) -> tuple[int, str, str]:
    """Runs agy unseen and returns ``(exit code, output, errors)``; raises ``OSError`` or ``subprocess.TimeoutExpired``."""
    exe = _agy_exe()
    if not exe:
        raise FileNotFoundError("agy")
    done = subprocess.run([exe, *args], check=False, env=env, stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf-8",
                          errors="replace", timeout=ASK_TIMEOUT_S, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    return done.returncode, done.stdout, done.stderr


def _tells_usage(cache: dict) -> bool:
    """Whether the installed agy has the ``usage`` command. Asked once per release: an older one would take the word for a prompt."""
    exe = _agy_exe()
    if not exe:
        return False
    stat = os.stat(exe)
    release = f"{stat.st_size}-{stat.st_mtime_ns}"
    known = cache.get("agy-release")
    if not isinstance(known, dict) or known.get("release") != release:
        _, out, err = _agy(["usage", "--help"], dict(os.environ))
        known = cache["agy-release"] = {"release": release, "usage": bool(re.search(r"agy(\.exe)? usage", out + err, re.IGNORECASE))}
    return bool(known["usage"])


def _ask(env: dict) -> tuple[str, dict | None, str | None]:
    """``(status, usage, error)`` of the login agy finds in ``env``; never raises."""
    try:
        code, out, err = _agy(["--no-server", "usage", "--json"], env)
    except subprocess.TimeoutExpired:
        return "unavailable", None, "timeout"
    except OSError:
        return "unavailable", None, "agy-not-started"
    if code != 0:
        return ("token_expired", None, None) if "sign in" in (out + err).lower() else ("unavailable", None, f"agy-exit-{code}")
    try:
        usage = parse_usage(json.loads(out)["command"]["data"]["groups"])
    except (ValueError, KeyError, TypeError):
        return "unavailable", None, "unreadable"
    return ("ok", usage, None) if usage else ("unavailable", None, "no-windows")


def _fetch(acc: dict, active: bool, blob: dict) -> tuple[str, dict | None, str | None]:
    if active:
        return _ask(dict(os.environ))
    home = store_dir() / "homes" / str(acc["number"])
    if _home_in_use(home):  # a `run` of this account: its agy keeps the login there up to date
        return _ask({**os.environ, **login_env(home)})
    with _signed_in(acc, blob, _layout()) as env:
        return _ask(env)


def _due(entry: dict, active: bool, refresh: bool, now: float) -> bool:
    return now - entry.get("attemptAt", 0) >= (FORCED_MIN_S if refresh else FETCH_TTL_S if active else IDLE_TTL_S)


def _row(acc: dict, active: bool, blob: dict | None, entry: dict, now: float) -> dict:
    row: dict = {"number": acc["number"], "email": acc["email"], "active": active}
    if acc.get("alias"):
        row["alias"] = acc["alias"]
    status = entry.get("status") if blob is not None else "no_credentials"
    usage, fetched = entry.get("usage"), entry.get("fetchedAt")
    age = round(now - fetched, 1) if fetched else None
    if status == "ok" and usage:
        row.update(usageStatus="ok", usage=usage_to_json(usage), usageAgeSeconds=age)
        return row
    row.update(usageStatus=status or "unavailable", usage=None)
    if usage:  # stale reading, shown as last-known
        row.update(lastGoodUsage=usage_to_json(usage), lastGoodAgeSeconds=age)
    if entry.get("error"):
        row["usageError"] = entry["error"]
    if status == "token_expired":
        row["usageNote"] = "login expired and could not be renewed; sign in again with agy, then re-add"
    elif entry.get("error") == "agy-too-old":
        row["usageNote"] = "update Antigravity (agy update) to see its usage"
    elif not usage:
        row["usageNote"] = "usage not available"
    return row


# -- commands ----------------------------------------------------------------

def _serialize(blob: dict, shape: str) -> str:
    return json.dumps(blob["token"] if shape == "oauth2" else blob, separators=(",", ":"))


def _sweep_homes() -> None:
    """Delete plaintext tokens left in homes/<n> by a ``run`` that died
    (console closed) after sealing back a same-account refreshed login."""
    layout = _layout()
    for home in (store_dir() / "homes").glob("*"):
        paths = _newest_first(_token_files(home, layout))
        if not paths:
            continue
        if _home_in_use(home):
            continue
        try:
            blob = parse_blob(read_text_with_retry(paths[0]))
            acc = _find(int(home.name))
            if blob and _key(email_of(blob, agy_log_dir(home))) == _key(acc["email"]):
                _seal(acc["number"], blob)
        except (AgyError, OSError, ValueError, KeyError):
            pass
        for path in paths:
            path.unlink(missing_ok=True)


def cmd_list(refresh: bool) -> dict:
    _sweep_homes()
    live = _live()
    live_key = _live_key(live)
    cache_path = store_dir() / "cache.json"
    cache = _read_json(cache_path, {})
    now = time.time()
    found, ask, active_num = [], [], None
    for acc in _roster():
        active = _key(acc["email"]) == live_key
        if active:
            active_num = acc["number"]
            blob = live
        else:
            try:
                blob = _unseal(acc["number"])
            except (AgyError, ValueError, OSError, KeyError):
                blob = None
        found.append((acc, active, blob))
        if blob is not None and _due(cache.get(_key(acc["email"]), {}), active, refresh, now):
            ask.append((acc, active, blob))
    if ask:
        try:
            able = _tells_usage(cache)
        except (OSError, subprocess.TimeoutExpired):
            able = False
        if able:
            with ThreadPoolExecutor(max_workers=2) as pool:  # each is an agy of its own for a couple of seconds
                answers = list(pool.map(lambda a: _fetch(*a), ask))
        else:
            answers = [("unavailable", None, "agy-too-old" if _agy_exe() else "agy-not-found")] * len(ask)
        for (acc, _, _), (status, usage, err) in zip(ask, answers):
            entry = dict(cache.get(_key(acc["email"]), {}), attemptAt=now, status=status, error=err)
            if usage:
                entry.update(usage=usage, fetchedAt=now)
            cache[_key(acc["email"])] = entry
    rows = [_row(acc, active, blob, cache.get(_key(acc["email"]), {}), now) for acc, active, blob in found]
    _atomic_write(cache_path, json.dumps(cache))
    return {"schemaVersion": SCHEMA_VERSION, "activeAccountNumber": active_num, "accounts": rows}


def _import(blob: dict, email: str) -> dict:
    """Add or overwrite (same email) an account; returns its roster entry."""
    accounts = _roster()
    acc = next((a for a in accounts if _key(a["email"]) == _key(email)), None)
    created = acc is None
    if created:
        acc = {"number": max((a["number"] for a in accounts), default=0) + 1}
        accounts.append(acc)
    acc["email"] = email
    if blob.get("auth_method"):
        acc["authMethod"] = str(blob["auth_method"])
    if not blob.get("id_token_email"):
        blob = {**blob, "id_token_email": email}  # agy reads it too; keeps identity offline
    _seal(acc["number"], blob)
    _save_roster(accounts)
    return {"number": acc["number"], "email": acc["email"], "created": created}


def cmd_add_current() -> dict:
    live = _live()
    if live is None:
        raise AgyError("no agy login found (sign in by running `agy`)")
    return {"schemaVersion": SCHEMA_VERSION, "added": _import(live, email_of(live, agy_log_dir()))}


def _scan_for_token(root: Path) -> tuple[Path, str, dict] | None:
    """Newest file under ``root`` holding an agy token: ``(path, shape, blob)``."""
    best = None
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in SCAN_SKIP_DIRS]
        for name in filenames:
            path = Path(dirpath) / name
            try:
                st = path.stat()
                if st.st_size > SCAN_MAX_BYTES or st.st_size < 20:
                    continue
                obj = json.loads(read_text_with_retry(path))
            except (OSError, ValueError, UnicodeError):
                continue
            blob = as_blob(obj)
            if blob is None:
                continue
            shape = "stored" if blob is obj else "oauth2"
            if best is None or st.st_mtime > best[0]:
                best = (st.st_mtime, path, shape, blob)
    return None if best is None else best[1:]


def cmd_enroll(config_dir: str) -> dict:
    root = Path(config_dir).expanduser()
    found = _scan_for_token(root) if root.is_dir() else None
    if found is None:
        raise AgyError(f"no agy login found in {config_dir} (did the sign-in finish? "
                       "otherwise sign in with plain `agy` and use add-current)")
    path, shape, blob = found
    email = email_of(blob, agy_log_dir(root))
    added = _import(blob, email)
    _atomic_write(store_dir() / "layout.json",
                  json.dumps({"relpath": path.relative_to(root).as_posix(), "shape": shape}))
    return {"schemaVersion": SCHEMA_VERSION, "added": added}


def cmd_login_env(config_dir: str) -> dict:
    """Environment the tray sets on ``agy`` before ``enroll <dir>``."""
    return {"schemaVersion": SCHEMA_VERSION, "env": login_env(Path(config_dir).expanduser())}


def cmd_switch(n: int) -> dict:
    target = _find(n)
    to_ref = {"number": n, "email": target["email"]}
    blob = _unseal(n)
    live_text = read_live_blob()
    live = parse_blob(live_text)
    if live is not None and _live_key(live) == _key(target["email"]):
        return {"schemaVersion": SCHEMA_VERSION, "switched": False, "from": None,
                "to": to_ref, "reason": "already active"}
    from_ref = None
    if live_text:
        # Keep the live login as it is right now, whatever it is.
        _seal("live-backup", {"raw": live_text})
    if live is not None:
        # Keep the live login's (possibly refreshed) tokens, enrolling it if new.
        try:
            kept = _import(live, email_of(live, agy_log_dir()))
            from_ref = {"number": kept["number"], "email": kept["email"]}
        except AgyError:
            pass  # unidentifiable; still kept in live-backup
    write_live_blob(_serialize(blob, "stored"))
    return {"schemaVersion": SCHEMA_VERSION, "switched": True, "from": from_ref,
            "to": to_ref, "reason": None, "note": RESTART_NOTE}


def cmd_remove(n: int) -> dict:
    acc = _find(n)
    if sys.platform == "darwin":
        _credentials.delete(_cred_path(n))
    _save_roster([a for a in _roster() if a["number"] != n])
    if sys.platform != "darwin":
        _cred_path(n).unlink(missing_ok=True)
    return {"schemaVersion": SCHEMA_VERSION, "removed": {"number": n, "email": acc["email"]}}


def _agy_exe() -> str | None:
    exe = shutil.which("agy")
    if exe:
        return exe
    if sys.platform == "win32" and os.environ.get("LOCALAPPDATA"):
        default = Path(os.environ["LOCALAPPDATA"]) / "agy" / "bin" / "agy.exe"
        if default.is_file():
            return str(default)
    return None


def _home_in_use(home: Path) -> bool:
    try:
        return is_pid_alive(int(read_text_with_retry(home / ".pid")))
    except (OSError, ValueError):
        return False


@contextmanager
def _signed_in(acc: dict, blob: dict, layout: dict | None):
    """The environment in which agy finds this account's login, in a profile of its own. Afterwards what agy renewed there goes
    back into the sealed record, and the plaintext is deleted."""
    home = store_dir() / "homes" / str(acc["number"])
    originals = {path: _serialize(blob, shape) for path, shape in _token_files(home, layout).items()}
    _atomic_write(home / ".pid", str(os.getpid()))
    try:
        for path, original in originals.items():
            _atomic_write(path, original)
        yield {**os.environ, **login_env(home)}
        try:
            for path in _newest_first(originals):
                updated = read_text_with_retry(path)
                if updated == originals[path]:
                    continue
                new_blob = parse_blob(updated)
                if new_blob and _key(email_of(new_blob, agy_log_dir(home))) == _key(acc["email"]):
                    _seal(acc["number"], new_blob)
                break  # the newest file agy wrote is its login; older ones are stale
        except (FileNotFoundError, AgyError):
            pass
    finally:
        for path in originals:
            path.unlink(missing_ok=True)
        (home / ".pid").unlink(missing_ok=True)


def cmd_run(n: int) -> dict:
    acc = _find(n)
    if _live_key(_live()) == _key(acc["email"]):
        raise AgyError(f"account {n} is the live login; run plain `agy` instead")
    layout = _layout()
    if layout is None:
        raise AgyError("run needs agy's token-file layout, learned by the first `enroll`; "
                       "use switch instead")
    exe = _agy_exe()
    if not exe:
        raise AgyError("agy CLI not found on PATH")
    with _signed_in(acc, _unseal(n), layout) as env:
        code = subprocess.call([exe], env=env)
    return {"schemaVersion": SCHEMA_VERSION, "ran": {"number": n, "email": acc["email"]}, "exitCode": code}


def main(argv: list[str]) -> int:
    common = argparse.ArgumentParser(add_help=False)
    common.add_argument("--json", action="store_true")
    p = argparse.ArgumentParser(prog="cswap agy", parents=[common])
    sub = p.add_subparsers(dest="cmd", required=True)
    sub.add_parser("list", parents=[common]).add_argument("--refresh", action="store_true")
    sub.add_parser("add-current", parents=[common])
    sub.add_parser("enroll", parents=[common]).add_argument("config_dir")
    sub.add_parser("login-env", parents=[common]).add_argument("config_dir")
    for name in ("switch", "remove", "run"):
        sub.add_parser(name, parents=[common]).add_argument("n", type=int)
    try:
        args = p.parse_args(argv)
    except SystemExit:
        print(json.dumps(error_envelope(AgyError("invalid arguments"))))
        return 1
    try:
        result = {
            "list": lambda: cmd_list(args.refresh),
            "add-current": cmd_add_current,
            "enroll": lambda: cmd_enroll(args.config_dir),
            "login-env": lambda: cmd_login_env(args.config_dir),
            "switch": lambda: cmd_switch(args.n),
            "remove": lambda: cmd_remove(args.n),
            "run": lambda: cmd_run(args.n),
        }[args.cmd]()
    except (AgyError, _credentials.ProviderCredentialsError, OSError, ValueError, KeyError) as e:
        # KeyError text is a field name, never a value.
        print(json.dumps(error_envelope(e)))
        return 1
    print(json.dumps(result))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
