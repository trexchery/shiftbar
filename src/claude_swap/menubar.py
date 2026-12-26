"""macOS menu bar shell. Shiftbar's MenuExtension (shiftbar_mac) adds its items and hosts auto-switching.

`rumps` is macOS only and imported inside `run`, so everything else here (settings, snapshot adapter, formatting)
imports and tests on any host. The TUI reuses the pure formatting helpers.
"""

from __future__ import annotations

import json
import queue
import re
import sys
import threading
import time
from dataclasses import dataclass, fields
from datetime import datetime, timezone
from pathlib import Path

from claude_swap.exceptions import ClaudeSwitchError, ConfigError, CredentialReadError
from claude_swap.pace import compute_pace
from claude_swap.poll_policy import parse_reset_ts

ICON = "⇄"
SEP = " · "
WEEK_S = 7 * 86400
HISTORY_LIMIT = 10
SETTINGS_NAME = "menubar_settings.json"
SENTINEL_NOTES = {
    "no credentials": "no credentials",
    "token expired": "token expired - log in again",
    "api key": "API key (no usage readout)",
    "keychain unavailable": "Keychain unavailable",
    "re-login needed": "re-login needed",
    "foreign credential": "credential belongs to another account",
}
TITLE_CHOICES = (("off", "None"), ("5h", "Session (5h)"), ("7d", "Weekly (7d)"), ("both", "Both (5h · 7d)"))
INTERVAL_CHOICES = ((30, "30 seconds"), (60, "60 seconds"), (300, "5 minutes"))
SWITCHED_NOTE = "Switch takes effect within ~30s - restart Claude Code to apply immediately."


# ---------------------------------------------------------------- settings


@dataclass
class MenuBarSettings:
    show_account_name: bool = True
    title_pct: str = "both"  # off | 5h | 7d | both
    title_scoped: bool = False
    refresh_interval: int = 60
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


def adapt_snapshot(snapshot) -> dict:
    """AccountsSnapshot to the dict the menu (and MenuExtension._account_tools) reads.

    Each account row is (number, email, is_active, display_usage, last_good, alias, disabled, fetched_at);
    display_usage is the note for a sentinel, else the last good usage dict.
    """
    out = {"accounts": [], "active_email": None, "active_usage": None, "active_alias": None}
    for acc in snapshot.accounts:
        entry = acc.usage
        sentinel = getattr(entry, "sentinel", None)
        display = SENTINEL_NOTES.get(sentinel, sentinel) if sentinel else getattr(entry, "last_good", None)
        out["accounts"].append((int(acc.number), acc.email, acc.is_active, display, getattr(entry, "last_good", None),
                                acc.alias, acc.disabled, getattr(entry, "fetched_at", None)))
        if acc.is_active:
            out.update(active_email=acc.email, active_usage=display, active_alias=acc.alias)
    return out


# ---------------------------------------------------------------- pure formatting


def roll_forward(window, now: float):
    """A weekly window whose reset has passed shows 0% with the reset advanced to the next future boundary."""
    if not isinstance(window, dict):
        return window
    reset = parse_reset_ts(window.get("resets_at"))
    if reset is None or reset > now:
        return window
    reset += (int((now - reset) // WEEK_S) + 1) * WEEK_S
    stamp = datetime.fromtimestamp(reset, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    return {**window, "pct": 0, "resets_at": stamp}


def countdown(window, now: float) -> str | None:
    reset = parse_reset_ts(window.get("resets_at")) if isinstance(window, dict) else None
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


def usage_windows(usage: dict, fetched_at, now: float):
    """(label, window, ahead) for 5h, 7d and each scoped weekly window, weekly ones rolled forward."""
    out = []
    if pct_of(usage.get("five_hour")) is not None:
        out.append(("5h", usage["five_hour"], False))
    if pct_of(usage.get("seven_day")) is not None:
        week = roll_forward(usage["seven_day"], now)
        pace = compute_pace(week, fetched_at)
        out.append(("7d", week, bool(pace and pace.ahead)))
    for item in usage.get("scoped") or ():
        if pct_of(item) is not None:
            week = roll_forward(item, now)
            pace = compute_pace(week, fetched_at)
            out.append((str(item.get("name") or "limit"), week, bool(pace and pace.ahead)))
    return out


def usage_summary(display, fetched_at=None, now: float | None = None) -> str:
    """One row's usage text; a string (sentinel note) is shown as is."""
    now = time.time() if now is None else now
    if isinstance(display, str):
        return display
    if not isinstance(display, dict):
        return "usage unavailable"
    parts = []
    for label, window, ahead in usage_windows(display, fetched_at, now):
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
        fetched = next((row[7] for row in snapshot["accounts"] if row[2]), None)
        for label, window, _ in usage_windows(usage, fetched, now):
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
    number, email, _active, display, _last, alias, disabled, fetched = row
    who = f"{alias} ({email})" if alias else email
    return f"{number}  {who}{'  (disabled)' if disabled else ''}  {usage_summary(display, fetched, now)}"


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
    """A framework build of Python draws no status item on macOS 26+; say so (None elsewhere)."""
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


class _Shell:
    """Holds the state the extension sees as `app`: switcher, settings, snapshot, rebuild_menu, refresh_async, on_quit."""

    def __init__(self, rumps, switcher, extension, app_name: str, icon):
        self.rumps, self.switcher, self.extension, self.name = rumps, switcher, extension, app_name
        self.settings_file = Path(switcher.backup_dir) / SETTINGS_NAME
        self.settings = MenuBarSettings.load(self.settings_file)
        self.snapshot = EMPTY_SNAPSHOT
        self._fresh = None
        self._worker: threading.Thread | None = None
        self._ui: queue.Queue = queue.Queue()
        self._logged: dict = {}
        self._config_mtime = self._mtime()
        self.app = rumps.App(app_name, title=ICON, icon=str(icon) if icon else None, quit_button=None)
        self._timer = rumps.Timer(lambda _: self.refresh_async(), self.settings.refresh_interval)
        self._sync = rumps.Timer(self._on_sync, 1)

    # -- lifecycle

    def start(self) -> None:
        self.extension.start(self)
        self.rebuild_menu()
        self._timer.start()
        self._sync.start()
        self.refresh_async()

    def on_quit(self, _sender) -> None:
        self._timer.stop()
        self._sync.stop()
        try:
            self.extension.stop()
        finally:
            self.rumps.quit_application()

    # -- refresh

    def refresh_async(self, full: bool = False) -> None:
        if self._worker is not None and self._worker.is_alive():
            return
        self._worker = threading.Thread(target=self._take, args=(full,), daemon=True, name="menubar-refresh")
        self._worker.start()

    def _take(self, full: bool) -> None:
        try:
            self.switcher.force_usage_refresh = full
            snap = self.switcher.accounts_snapshot()
        except Exception:  # a failed fetch keeps the last good snapshot
            return
        finally:
            self.switcher.force_usage_refresh = False
        self._log_usage(snap)
        self._fresh = adapt_snapshot(snap)

    def _log_usage(self, snap) -> None:
        for acc in snap.accounts:
            usage = getattr(acc.usage, "last_good", None)
            if not isinstance(usage, dict):
                continue
            pair = tuple(pct_of(usage.get(k)) for k in ("five_hour", "seven_day"))
            if self._logged.get(acc.email) == pair:
                continue
            self._logged[acc.email] = pair
            text = []
            for key, tag in (("five_hour", "5h"), ("seven_day", "7d")):
                window = usage.get(key)
                if pct_of(window) is not None:
                    reset = parse_reset_ts(window.get("resets_at"))
                    clock = datetime.fromtimestamp(reset).strftime("%a %H:%M") if reset else "?"
                    text.append(f"{tag} {whole(window['pct'])} (resets {clock})")
            self.switcher._logger.info("usage account %s: %s", acc.number, " · ".join(text))

    def _mtime(self):
        try:
            return self.switcher._get_claude_config_path().stat().st_mtime
        except (OSError, AttributeError):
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
        if self._fresh is not None:
            self.snapshot, self._fresh = self._fresh, None
            self.rebuild_menu()
        mtime = self._mtime()
        if mtime != self._config_mtime:
            self._config_mtime = mtime
            current = self.switcher._get_current_account()
            if current and current[0] != self.snapshot["active_email"]:
                self.refresh_async()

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
        items += [] if other else self._account_items() + [None]
        items += [rumps.MenuItem("Rotate to next", callback=lambda _: self.switch(None)),
                  rumps.MenuItem("Switch to best", callback=lambda _: self.switch(None, "best")),
                  rumps.MenuItem("Next available", callback=lambda _: self.switch(None, "next-available")), None,
                  self._add_menu(), self._disable_menu(), self._remove_menu(),
                  rumps.MenuItem("Refresh current credentials", callback=lambda _: self.refresh_credentials()),
                  self._history_menu(), None, self._settings_menu(), None,
                  rumps.MenuItem("Refresh now", callback=lambda _: self.refresh_async(full=True)),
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
                             lambda r: self.work(lambda: self.switcher.set_account_disabled(str(r[0]), not r[6])),
                             mark=lambda r: r[6])

    def _remove_menu(self):
        return self._submenu("Remove account", self.snapshot["accounts"], self.remove)

    def _history_menu(self):
        rumps, menu = self.rumps, self.rumps.MenuItem("Switch history")
        log = Path(self.switcher.backup_dir) / "claude-swap.log"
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

    def _settings_menu(self):
        rumps, settings = self.rumps, self.settings
        menu = rumps.MenuItem("Settings")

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
        menu.add(choose("Refresh interval", "refresh_interval", INTERVAL_CHOICES, self._restart_timer))
        menu.add(check("Auto-switch accounts", "auto_switch_enabled",
                       lambda: self.extension.auto_switch_changed(settings.auto_switch_enabled)))
        return menu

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

    def _restart_timer(self) -> None:
        self._timer.stop()
        self._timer = self.rumps.Timer(lambda _: self.refresh_async(), self.settings.refresh_interval)
        self._timer.start()

    # -- account actions (blocking work runs in a thread; results come back through the UI queue)

    def work(self, fn, notify=None) -> None:
        def run():
            try:
                result = fn()
                if notify:
                    self._ui.put(("notify", *notify(result)))
            except ClaudeSwitchError as exc:
                self._ui.put(("alert", self.name, str(exc)))
            except Exception as exc:  # never let an action take the menu down
                self._ui.put(("alert", self.name, f"{type(exc).__name__}: {exc}"))
            self.refresh_async()
            getattr(self.extension, "accounts_changed", lambda: None)()
        threading.Thread(target=run, daemon=True, name="menubar-action").start()

    def switch(self, number, strategy=None) -> None:
        from claude_swap.autoswitch import switch_recorded
        sw = self.switcher
        call = (lambda: sw.switch_to(number, json_output=True)) if number is not None \
            else (lambda: sw.switch(strategy=strategy, json_output=True))
        self.work(lambda: switch_recorded(sw, call, manual=True), switch_note)

    def refresh_credentials(self) -> None:
        def run():
            try:
                self.switcher.add_account(slot=None, assume_yes=True)
            except ConfigError as exc:
                raise ClaudeSwitchError("No active Claude Code login detected. Log in first.") from exc
            except CredentialReadError as exc:
                raise ClaudeSwitchError(
                    "Could not read the Claude Code login. A launchd-started app may be blocked from the Keychain; "
                    f"quit and relaunch from a terminal. ({exc})") from exc
        self.work(run, lambda _: ("Credentials refreshed", "The current login is stored for its account."))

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
            self.work(lambda: self.switcher.add_account_from_token(
                token=token.text.strip(), email=email.text.strip() or None, slot=None, assume_yes=True))

    def remove(self, row) -> None:
        self._front()
        sure = self.rumps.alert(title=f"Remove account {row[0]}?", message=f"{row[1]} will be removed from Shiftbar.",
                                ok="Remove", cancel="Cancel")
        if sure:
            self.work(lambda: self.switcher.remove_account(str(row[0]), assume_yes=True))

    @staticmethod
    def _front() -> None:
        try:
            import AppKit
            AppKit.NSApplication.sharedApplication().activateIgnoringOtherApps_(True)
        except ImportError:
            pass


def run(switcher, *, extension=None, app_name: str = "claude-swap", icon=None) -> int:
    """Run the menu bar until Quit; returns 0."""
    try:
        import rumps
    except ImportError:
        raise ClaudeSwitchError("Menu bar mode requires 'rumps'. Install with: uv sync --extra menubar") from None
    if extension is None:
        raise ClaudeSwitchError("The menu bar needs the Shiftbar extension; start it with `shiftbar menubar`.")
    warning = framework_build_warning()
    if warning:
        print(warning, file=sys.stderr)
    try:
        import AppKit
        AppKit.NSApplication.sharedApplication().setActivationPolicy_(AppKit.NSApplicationActivationPolicyAccessory)
    except ImportError:
        pass
    shell = _Shell(rumps, switcher, extension, app_name, icon)
    shell.start()
    shell.app.run()
    return 0
