"""The menu bar item and its menu. The accounts come from the backend, changes go through the engine (`cswap`).

`rumps` is macOS only and imported inside `run`, so everything else here imports and tests on any host.
"""

from __future__ import annotations

import json
import os
import queue
import re
import sys
import threading
import time
from dataclasses import dataclass, fields
from datetime import datetime, timezone
from pathlib import Path

from shiftbar import engine
from shiftbar.engine import ShiftbarError

ICON = "⇄"
SEP = " · "
WEEK_S = 7 * 86400
HISTORY_LIMIT = 10
SETTINGS_NAME = "menubar_settings.json"
STATUS_NOTES = {  # the engine's words for an account whose limits it cannot read
    "no_credentials": "no credentials",
    "token_expired": "token expired - log in again",
    "api_key": "API key (no usage readout)",
    "keychain_unavailable": "Keychain unavailable",
    "relogin_required": "re-login needed",
    "foreign_credential": "credential belongs to another account",
}
TITLE_CHOICES = (("off", "None"), ("5h", "Session (5h)"), ("7d", "Weekly (7d)"), ("both", "Both (5h · 7d)"))
INTERVAL_CHOICES = ((60, "1 minute"), (180, "3 minutes"), (300, "5 minutes"))
SWITCHED_NOTE = "Switch takes effect within ~30s - restart Claude Code to apply immediately."


# ---------------------------------------------------------------- settings


@dataclass
class MenuBarSettings:
    show_account_name: bool = True
    title_pct: str = "both"  # off | 5h | 7d | both
    title_scoped: bool = False
    auto_switch_enabled: bool = False

    @classmethod
    def load(cls, path) -> "MenuBarSettings":
        """Never fails: a bad file, unknown keys and wrong-typed values fall back to defaults."""
        settings = cls()
        try:
            raw = json.loads(Path(path).read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return settings
        if not isinstance(raw, dict):
            return settings
        for field in fields(cls):
            value = raw.get(field.name)
            if type(value) is type(getattr(settings, field.name)):
                setattr(settings, field.name, value)
        return settings

    def save(self, path) -> None:
        path = Path(path)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps({f.name: getattr(self, f.name) for f in fields(self)}, indent=2), encoding="utf-8")


# ---------------------------------------------------------------- snapshot adapter

EMPTY_SNAPSHOT: dict = {"accounts": [], "active_email": None, "active_usage": None, "active_alias": None}


def adapt_snapshot(listed: dict | None) -> dict:
    """The backend's account list (`cswap list --json`) as the menu and MenuExtension._account_tools read it.

    Each account row is (number, email, is_active, display_usage, last_good, alias, disabled); display_usage is a note
    where the limits cannot be read, else the last good usage.
    """
    out = {"accounts": [], "active_email": None, "active_usage": None, "active_alias": None}
    for a in (listed or {}).get("accounts") or []:
        good = a.get("usage") or a.get("lastGoodUsage")
        display = STATUS_NOTES.get(a.get("usageStatus"), good)
        out["accounts"].append((int(a["number"]), a["email"], bool(a.get("active")), display, good, a.get("alias") or "", bool(a.get("disabled"))))
        if a.get("active"):
            out.update(active_email=a["email"], active_usage=display, active_alias=a.get("alias") or "")
    return out


# ---------------------------------------------------------------- pure formatting


def reset_ts(stamp) -> float | None:
    """When a limit resets, as the engine writes it (ISO, UTC)."""
    try:
        return datetime.fromisoformat(stamp).timestamp() if stamp else None
    except (TypeError, ValueError):
        return None


def roll_forward(window, now: float):
    """A weekly window whose reset has passed shows 0% with the reset advanced to the next future boundary."""
    if not isinstance(window, dict):
        return window
    reset = reset_ts(window.get("resetsAt"))
    if reset is None or reset > now:
        return window
    reset += (int((now - reset) // WEEK_S) + 1) * WEEK_S
    stamp = datetime.fromtimestamp(reset, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    return {**window, "pct": 0, "resetsAt": stamp, "aheadOfPace": False}


def countdown(window, now: float) -> str | None:
    reset = reset_ts(window.get("resetsAt")) if isinstance(window, dict) else None
    if reset is None or reset <= now:
        return None
    minutes = int((reset - now) // 60)
    days, rest = divmod(minutes, 1440)
    hours, mins = divmod(rest, 60)
    return f"{days}d {hours}h" if days else f"{hours}h {mins}m" if hours else f"{mins}m"


def pct_of(window) -> float | None:
    value = window.get("pct") if isinstance(window, dict) else None
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) else None


def whole(pct: float) -> str:
    return f"{round(pct)}%"


def usage_windows(usage: dict, now: float):
    """(label, window, ahead) for 5h, 7d and each scoped weekly window, weekly ones rolled forward."""
    out = []
    if pct_of(usage.get("fiveHour")) is not None:
        out.append(("5h", usage["fiveHour"], False))
    for label, item in (("7d", usage.get("sevenDay")), *((None, item) for item in usage.get("scoped") or ())):
        if pct_of(item) is not None:
            week = roll_forward(item, now)
            out.append((label or str(item.get("name") or "limit"), week, bool(week.get("aheadOfPace"))))
    return out


def usage_summary(display, now: float | None = None) -> str:
    """One row's usage text; a string (sentinel note) is shown as is."""
    now = time.time() if now is None else now
    if isinstance(display, str):
        return display
    if not isinstance(display, dict):
        return "usage unavailable"
    parts = []
    for label, window, ahead in usage_windows(display, now):
        if label in ("5h", "7d"):
            text = f"{label} {whole(window['pct'])}"
            left = countdown(window, now)
            text += f" ({left})" if left else ""
            parts.append(text + (" (ahead)" if label == "7d" and ahead else ""))
        else:
            parts.append(f"{label} {whole(window['pct'])}" + (" (!)" if window["pct"] >= 100 else " (ahead)" if ahead else ""))
    spend = display.get("spend")
    if pct_of(spend) is not None:
        parts.append(f"$ {whole(spend['pct'])}")
    return SEP.join(parts) or "usage unavailable"


def account_name(email: str | None, alias: str | None) -> str:
    if alias:
        return alias
    local = (email or "").split("@")[0]
    return local[:12] + "*" if len(local) > 12 else local


def title_text(snapshot: dict, settings: MenuBarSettings, now: float | None = None) -> str:
    """The glyph alone with no active account or nothing to show; else the glyph and the enabled segments."""
    now = time.time() if now is None else now
    if not snapshot.get("active_email"):
        return ICON
    segments = []
    if settings.show_account_name:
        segments.append(account_name(snapshot["active_email"], snapshot.get("active_alias")))
    usage = snapshot.get("active_usage")
    if isinstance(usage, dict):
        for label, window, _ in usage_windows(usage, now):
            if label == "5h" and settings.title_pct in ("5h", "both"):
                segments.append(whole(window["pct"]))
            elif label == "7d" and settings.title_pct in ("7d", "both"):
                segments.append(whole(window["pct"]))
            elif label not in ("5h", "7d") and settings.title_scoped:
                segments.append(f"{label} {whole(window['pct'])}")
    return f"{ICON} {SEP.join(segments)}" if segments else ICON


def other_title(name: str, used: dict, settings: MenuBarSettings) -> str:
    """The same title for an account of another CLI, when there is none of Claude Code."""
    segments = [account_name(name, None)] if settings.show_account_name else []
    segments += [whole(used[kind]) for kind, wanted in (("5h", ("5h", "both")), ("wk", ("7d", "both"))) if kind in used and settings.title_pct in wanted]
    return f"{ICON} {SEP.join(segments)}" if segments else ICON


def account_row_text(row, now: float | None = None) -> str:
    number, email, _active, display, _last, alias, disabled = row
    who = f"{alias} ({email})" if alias else email
    return f"{number}  {who}{'  (disabled)' if disabled else ''}  {usage_summary(display, now)}"


_HISTORY = re.compile(r"^(?P<ts>.*?) - .*Switched from account (?P<a>.+?) to (?P<b>.+?)\s*$")


def parse_switch_history(lines, limit: int = HISTORY_LIMIT, names: dict[str, str] | None = None) -> list[str]:
    """The log holds account numbers only; `names` says whose they are now. `X -> Y   <timestamp to the minute>` for the newest switches first; lines that do not match are skipped."""
    out = []
    for line in reversed(list(lines)):
        match = _HISTORY.match(line)
        if match:
            a, b = ((names or {}).get(match[x], match[x]) for x in "ab")
            out.append(f"{a} → {b}   {match['ts'][:16]}")
            if len(out) == limit:
                break
    return out


def framework_build_warning(framework=None, install_method=None, mac_ver=None) -> str | None:
    """A framework build of Python draws no status item on macOS 26+; say so. The app itself holds one and is fine: macOS
    knows it by its bundle (looked at on 27.2)."""
    import platform
    framework = getattr(sys, "_framework", "") if framework is None else framework
    if mac_ver is None:
        mac_ver = platform.mac_ver()[0] if sys.platform == "darwin" else ""
    try:
        major = int(str(mac_ver).split(".")[0])
    except ValueError:
        return None
    if not framework or major < 26:
        return None
    return ("This Python is a framework build, which shows no menu bar icon on macOS 26 or later. "
            "Run the menu bar with a non-framework Python (for example a uv- or Homebrew-managed one).")


def purge_callbacks(rumps, menu) -> None:
    """rumps keeps every item's callback in a global dict that Menu.clear() never empties (a slow memory leak when
    the menu is rebuilt each refresh). Drop the entries of the whole native tree first; tolerate the dict missing."""
    registry = getattr(getattr(getattr(rumps, "rumps", None), "NSApp", None), "_ns_to_py_and_callback", None)
    native = getattr(menu, "_menu", None)
    if not isinstance(registry, dict) or native is None:
        return
    stack = [native]
    while stack:
        for item in stack.pop().itemArray():
            registry.pop(item, None)
            sub = item.submenu()
            if sub is not None:
                stack.append(sub)


def switch_note(payload) -> tuple[str, str]:
    """(title, body) of the notification after a switch call (its JSON payload)."""
    if isinstance(payload, dict) and not payload.get("switched", True):
        return "No switch", str(payload.get("message") or "Already on that account.")
    return "Account switched", SWITCHED_NOTE


# ---------------------------------------------------------------- the app


def signed_in() -> str | None:
    """The e-mail address `claude` is signed in as, from its own settings; None when it is not."""
    folder = os.environ.get("CLAUDE_CONFIG_DIR")
    try:
        account = json.loads((Path(folder or Path.home()) / ".claude.json").read_text(encoding="utf-8")).get("oauthAccount")
    except (OSError, ValueError, AttributeError):
        return None
    return account.get("emailAddress") if isinstance(account, dict) else None


class _Shell:
    """Holds the state the extension sees as `app`: settings, snapshot, rebuild_menu, take, on_quit."""

    def __init__(self, rumps, extension, app_name: str, icon):
        self.rumps, self.extension, self.name = rumps, extension, app_name
        self.settings_file = engine.backup_dir() / SETTINGS_NAME
        self.settings = MenuBarSettings.load(self.settings_file)
        self.snapshot = EMPTY_SNAPSHOT
        self._ui: queue.Queue = queue.Queue()
        self._config_mtime = self._mtime()
        self.app = rumps.App(app_name, title=ICON, icon=str(icon) if icon else None, quit_button=None)
        self._sync = rumps.Timer(self._on_sync, 1)

    # -- lifecycle

    def start(self) -> None:
        self.extension.start(self)
        self.rebuild_menu()
        self._sync.start()

    def on_quit(self, _sender) -> None:
        self._sync.stop()
        try:
            self.extension.stop()
        finally:
            self.rumps.quit_application()

    # -- what the backend says

    def take(self, listed: dict | None) -> None:
        """A new account list; without one (it could not be read) the last stays."""
        if listed is not None:
            self.snapshot = adapt_snapshot(listed)
        self.rebuild_menu()

    @staticmethod
    def _mtime():
        try:
            return (Path(os.environ.get("CLAUDE_CONFIG_DIR") or Path.home()) / ".claude.json").stat().st_mtime
        except OSError:
            return None

    def _on_sync(self, _timer) -> None:
        try:
            self.extension.tick(self)
        except Exception:
            pass  # the extension reports its own errors; the menu keeps running
        while True:
            try:
                kind, title, body = self._ui.get_nowait()
            except queue.Empty:
                break
            (self.rumps.alert(title=self.name, message=body) if kind == "alert"
             else self.rumps.notification(title, "", body))
        mtime = self._mtime()
        if mtime != self._config_mtime:
            self._config_mtime = mtime
            if (now := signed_in()) and now != self.snapshot["active_email"]:
                self.extension.accounts_changed()

    # -- menu

    def rebuild_menu(self) -> None:
        rumps, menu = self.rumps, self.app.menu
        purge_callbacks(rumps, menu)
        menu.clear()
        self.app.title = title_text(self.snapshot, self.settings)
        other = None if self.snapshot["accounts"] else getattr(self.extension, "other_account", lambda: None)()
        if other:
            self.app.title = other_title(*other, self.settings)
        items = [*self.extension.menu(self, rumps)] if hasattr(self.extension, "menu") else []
        short = getattr(self.extension, "panel", None) is not None  # the accounts and the settings are in the panel
        items += [] if other or short else self._account_items() + [None]
        items += [rumps.MenuItem("Rotate to next", callback=lambda _: self.switch(None)),
                  rumps.MenuItem("Switch to best", callback=lambda _: self.switch(None, "best")),
                  rumps.MenuItem("Next available", callback=lambda _: self.switch(None, "next-available")), None,
                  self._add_menu(), *([] if short else [self._disable_menu(), self._remove_menu()]),
                  rumps.MenuItem("Refresh current credentials", callback=lambda _: self.refresh_credentials()),
                  self._history_menu(), None, *self._settings_menu(short), None,
                  *([] if short else [rumps.MenuItem("Refresh now", callback=lambda _: self.extension.accounts_changed())]),
                  rumps.MenuItem("Quit", callback=self.on_quit)]
        menu.update(items)

    def _account_items(self) -> list:
        rows = self.snapshot["accounts"]
        if not rows:
            return [self.rumps.MenuItem("No managed accounts")]
        items = []
        for row in rows:
            item = self.rumps.MenuItem(account_row_text(row), callback=lambda _, n=row[0]: self.switch(n))
            item.state = int(row[2])
            items.append(item)
        return items

    def _submenu(self, title, rows, action, mark=lambda row: False):
        menu = self.rumps.MenuItem(title)
        for row in rows:
            item = self.rumps.MenuItem(f"{row[0]}  {row[5] or row[1]}", callback=lambda _, r=row: action(r))
            item.state = int(mark(row))
            menu.add(item)
        return menu

    def _add_menu(self):
        menu = self.rumps.MenuItem("Add account")
        menu.add(self.rumps.MenuItem("From current login", callback=lambda _: self.refresh_credentials()))
        menu.add(self.rumps.MenuItem("From setup-token...", callback=lambda _: self.add_from_token()))
        return menu

    def _disable_menu(self):
        return self._submenu("Disable / enable account", self.snapshot["accounts"],
                             lambda r: self.work(lambda: engine.call("enable" if r[6] else "disable", str(r[0]))),
                             mark=lambda r: r[6])

    def _remove_menu(self):
        return self._submenu("Remove account", self.snapshot["accounts"], self.remove)

    def _history_menu(self):
        rumps, menu = self.rumps, self.rumps.MenuItem("Switch history")
        log = engine.backup_dir() / "claude-swap.log"
        try:
            lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
        except OSError:
            lines = []
        for text in parse_switch_history(lines, names={str(a[0]): a[1] for a in self.snapshot["accounts"]}) or ["No switches logged yet"]:
            menu.add(rumps.MenuItem(text))
        menu.add(None)
        menu.add(rumps.MenuItem("Open full log...", callback=lambda _: self._reveal(log)))
        return menu

    @staticmethod
    def _reveal(path: Path) -> None:
        import subprocess
        subprocess.run(["/usr/bin/open", "-R", str(path)], check=False)

    def _settings_menu(self, short=False):
        """`short`: only what the panel has not, the title in the menu bar and how often the limits are read."""
        rumps, settings = self.rumps, self.settings
        menu = rumps.MenuItem("Title in the menu bar" if short else "Settings")

        def check(title, attr, after=None):
            item = rumps.MenuItem(title, callback=lambda _: self.toggle(attr, after))
            item.state = int(getattr(settings, attr))
            return item

        def choose(title, attr, choices, after=None):
            sub = rumps.MenuItem(title)
            for value, label in choices:
                item = rumps.MenuItem(label, callback=lambda _, v=value: self.choose(attr, v, after))
                item.state = int(getattr(settings, attr) == value)
                sub.add(item)
            return sub

        menu.add(check("Show account name in menu bar", "show_account_name"))
        menu.add(choose("Title percentage", "title_pct", TITLE_CHOICES))
        menu.add(check("Show model limits in title", "title_scoped"))
        every = rumps.MenuItem("Refresh interval")
        for value, label in INTERVAL_CHOICES:
            item = rumps.MenuItem(label, callback=lambda _, v=value: self.extension.refresh_every(v))
            item.state = int(self.extension.refresh_seconds() == value)
            every.add(item)
        if short:
            return [menu, every]
        menu.add(every)
        menu.add(check("Auto-switch accounts", "auto_switch_enabled",
                       lambda: self.extension.auto_switch_changed(settings.auto_switch_enabled)))
        return [menu]

    # -- settings actions

    def toggle(self, attr, after=None) -> None:
        self.choose(attr, not getattr(self.settings, attr), after)

    def choose(self, attr, value, after=None) -> None:
        if getattr(self.settings, attr) != value:
            setattr(self.settings, attr, value)
            self.settings.save(self.settings_file)
            if after:
                after()
        self.rebuild_menu()

    # -- account actions (blocking work runs in a thread; results come back through the UI queue)

    def work(self, fn, notify=None) -> None:
        def run():
            try:
                result = fn()
                if notify:
                    self._ui.put(("notify", *notify(result)))
            except ShiftbarError as exc:
                self._ui.put(("alert", self.name, str(exc)))
            except Exception as exc:  # never let an action take the menu down
                self._ui.put(("alert", self.name, f"{type(exc).__name__}: {exc}"))
            self.extension.accounts_changed()
        threading.Thread(target=run, daemon=True, name="menubar-action").start()

    def switch(self, number, strategy=None) -> None:
        which = [str(number)] if number is not None else ["--strategy", strategy] if strategy else []
        self.work(lambda: engine.ask("switch", *which), switch_note)

    def refresh_credentials(self) -> None:
        self.work(lambda: engine.call("add"), lambda _: ("Credentials refreshed", "The current login is stored for its account."))

    def add_from_token(self) -> None:
        self._front()
        rumps = self.rumps
        email = rumps.Window(title="Add account", message="Email for this token:", ok="Next", cancel="Cancel",
                             dimensions=(320, 24)).run()
        if not email.clicked:
            return
        token = rumps.Window(title="Add account", message="Setup-token or API key:", ok="Add", cancel="Cancel",
                             dimensions=(320, 24)).run()
        if token.clicked:
            who = ["--email", email.text.strip()] if email.text.strip() else []
            self.work(lambda: engine.call("add-token", "-", *who, said=token.text.strip() + "\n"))

    def remove(self, row) -> None:
        self._front()
        sure = self.rumps.alert(title=f"Remove account {row[0]}?", message=f"{row[1]} will be removed from Shiftbar.",
                                ok="Remove", cancel="Cancel")
        if sure:
            self.work(lambda: engine.call("remove", str(row[0]), said="y\n"))  # asked just above

    @staticmethod
    def _front() -> None:
        try:
            import AppKit
            AppKit.NSApplication.sharedApplication().activateIgnoringOtherApps_(True)
        except ImportError:
            pass


def run(extension, *, app_name: str = "Shiftbar", icon=None) -> int:
    """Run the menu bar until Quit; returns 0."""
    try:
        import rumps
    except ImportError:
        raise ShiftbarError("Menu bar mode requires 'rumps'. Install with: uv sync") from None
    warning = None if getattr(sys, "frozen", False) else framework_build_warning()
    if warning:
        print(warning, file=sys.stderr)
    try:
        import AppKit
        AppKit.NSApplication.sharedApplication().setActivationPolicy_(AppKit.NSApplicationActivationPolicyAccessory)
    except ImportError:
        pass
    shell = _Shell(rumps, extension, app_name, icon)
    shell.start()
    shell.app.run()
    return 0
