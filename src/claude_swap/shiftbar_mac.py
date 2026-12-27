"""Shiftbar's macOS shell; all account policy stays upstream.

The menu bar owns the .NET backend, which hosts auto-switch, quota alerts and
Auto-Prime with the same code as the Windows tray. Credentials are passed only
through the cswap engine, never through this UI.
"""
from __future__ import annotations

import argparse
import contextlib
import json
import os
import queue
import shlex
import shutil
import subprocess
import sys
import threading
import time
from pathlib import Path

from claude_swap import connect as flow
from claude_swap.exceptions import ClaudeSwitchError

# Newest first, as the backend reads them (DockSettings.Env): a pre-rename PATCH_GOBLINS_/HANDOFF_ variable still works.
ENV_PREFIXES = ("SHIFTBAR_", "PATCH_GOBLINS_", "HANDOFF_")
LOGIN_LABEL = "com.shiftbar.app"
# Pre-rename login items: the shared backend's label, then the menu bar's own.
_OLD_LOGIN_LABELS = ("com.patchgoblins.app", "com.patch-goblins.menubar")


def env_value(name: str) -> str | None:
    for prefix in ENV_PREFIXES:
        if value := os.environ.get(prefix + name):
            return value
    return None


def resources() -> Path:
    if os.environ.get("RESOURCEPATH"):
        return Path(os.environ["RESOURCEPATH"])
    if getattr(sys, "frozen", False):
        return Path(sys.executable).parent.parent / "Resources"
    return Path(__file__).resolve().parents[2]


def backend_command() -> list[str]:
    override = env_value("BACKEND")
    if override:
        return [override]
    root = resources()
    names = [root / "backend" / "shiftbar-backend",
             root / "build" / "macos" / "backend" / "shiftbar-backend",
             root / "dock" / "Shiftbar.Backend" / "bin" / "Release" / "net8.0" / "shiftbar-backend",
             root / "dock" / "Shiftbar.Backend" / "bin" / "Debug" / "net8.0" / "shiftbar-backend"]
    for candidate in names:
        if candidate.is_file():
            return [str(candidate)]
    found = shutil.which("shiftbar-backend")
    if found:
        return [found]
    raise ClaudeSwitchError("Shiftbar backend is missing. Install the complete .app or run macos/build-macos.sh.")


_SHELL_PATH: str | None = None


def shell_path() -> str:
    """The PATH of the person's own terminals, asked of their login shell once: CLIs installed through nvm, bun, volta or an npm
    folder of one's own are on no fixed list. Empty when the shell does not answer."""
    global _SHELL_PATH
    if _SHELL_PATH is None:
        _SHELL_PATH = ""
        shell = os.environ.get("SHELL") or "/bin/zsh"
        if getattr(sys, "frozen", False) and not env_value("DATA") and os.access(shell, os.X_OK):
            with contextlib.suppress(OSError, subprocess.SubprocessError):
                said = subprocess.run([shell, "-lic", "printf '\\n<<%s>>\\n' \"$PATH\""], stdin=subprocess.DEVNULL, capture_output=True, text=True,
                                      errors="replace", timeout=6, check=False, start_new_session=True).stdout
                _SHELL_PATH = read_shell_path(said)
    return _SHELL_PATH


def read_shell_path(said: str) -> str:
    """The PATH among whatever a shell's start-up files print. fish parts it with spaces."""
    line = next((x for x in reversed(said.splitlines()) if x.startswith("<<") and x.endswith(">>")), "")[2:-2]
    return line if ":" in line else line.replace(" /", ":/")


def child_environment() -> dict[str, str]:
    env = dict(os.environ)
    # Finder/launchd omits Homebrew and the official Claude CLI install path.
    dirs = [str(Path.home() / ".local" / "bin"), "/opt/homebrew/bin", "/usr/local/bin"]
    found = [d for d in shell_path().split(":") if d.startswith("/")]
    env["PATH"] = os.pathsep.join(dict.fromkeys([*dirs, *env.get("PATH", "").split(os.pathsep), *found]))
    # An override under any prefix keeps its own *_ARGS: the bundled defaults go in only as a pair, never beside it.
    if getattr(sys, "frozen", False):
        if not env_value("PYTHON"):
            env["SHIFTBAR_PYTHON"] = sys.executable
            env["SHIFTBAR_PYTHON_ARGS"] = json.dumps(["--python-dispatch"])
        if not env_value("ENGINE"):
            engine = Path(sys.executable).parent / "cswap"
            if not engine.is_file():
                engine = resources() / "engine" / "cswap"
            if engine.is_file():
                env["SHIFTBAR_ENGINE"] = str(engine)
                env["SHIFTBAR_ENGINE_ARGS"] = "[]"
            else:
                env["SHIFTBAR_ENGINE"] = sys.executable
                env["SHIFTBAR_ENGINE_ARGS"] = json.dumps(["--engine"])
    return env


class BackendClient:
    """Concurrent JSONL client: events arrive while a call is waiting."""
    def __init__(self, command=None, *, env=None):
        self.command = command or [*backend_command(), "--serve"]
        self.env = env or child_environment()
        self.events: queue.Queue[dict] = queue.Queue()
        self._pending: dict[int, queue.Queue] = {}
        self._lock = threading.Lock()
        self._serial = 0
        self.process = None
        self._closed = False

    def start(self):
        self.process = subprocess.Popen(self.command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.DEVNULL, text=True, encoding="utf-8",
                                        bufsize=1, env=self.env)
        threading.Thread(target=self._read, daemon=True, name="shiftbar-backend-reader").start()

    def _read(self):
        try:
            for line in self.process.stdout:
                try:
                    message = json.loads(line)
                except (ValueError, TypeError):
                    continue  # backend diagnostics are never displayed as protocol
                if not isinstance(message, dict):
                    continue
                if "event" in message:
                    self.events.put(message)
                else:
                    with self._lock:
                        pending = self._pending.get(message.get("id"))
                    if pending is not None:
                        pending.put(message)
        finally:
            with self._lock:
                for pending in self._pending.values():
                    pending.put({"error": {"message": "The Shiftbar backend stopped."}})
            if not self._closed:
                self.events.put({"event": "stopped"})

    def request(self, method: str, params=None, *, timeout=90):
        result_queue: queue.Queue = queue.Queue(maxsize=2)
        with self._lock:
            if self.process is None or self.process.poll() is not None:
                raise ClaudeSwitchError("The backend is not running. Relaunch Shiftbar.")
            self._serial += 1
            serial = self._serial
            self._pending[serial] = result_queue
            try:
                self.process.stdin.write(json.dumps({"id": serial, "method": method, "params": params or {}}) + "\n")
                self.process.stdin.flush()
            except (OSError, ValueError):
                self._pending.pop(serial, None)
                raise ClaudeSwitchError("The backend connection closed.") from None
        try:
            response = result_queue.get(timeout=timeout)
            if "error" in response:
                detail = response["error"]
                raise ClaudeSwitchError(detail.get("message", "Backend request failed") if isinstance(detail, dict) else str(detail))
            return response.get("result")
        except queue.Empty:
            raise ClaudeSwitchError(f"Backend request timed out ({method}).") from None
        finally:
            with self._lock:
                self._pending.pop(serial, None)

    def close(self):
        self._closed = True
        process = self.process
        if process is None:
            return
        if process.poll() is None:
            try:
                self.request("quit", timeout=10)
            except ClaudeSwitchError:
                pass
            try:
                process.stdin.close()
                process.wait(timeout=10)
            except (OSError, subprocess.TimeoutExpired):
                process.terminate()
        for stream in (process.stdin, process.stdout):
            if stream:
                stream.close()


def run_terminal(argv: list[str], *, cwd: str | None = None) -> Path:
    """Open an argv-safe private command file in the user's macOS Terminal."""
    if sys.platform != "darwin":
        raise ClaudeSwitchError("Opening Terminal is available on macOS only.")
    data = env_value("DATA")  # an isolated instance keeps its launch scripts in its own folder
    root = (Path(data) if data else Path.home() / "Library" / "Application Support" / "shiftbar") / "terminal"
    root.mkdir(parents=True, exist_ok=True, mode=0o700)
    import uuid
    path = root / ("session-" + uuid.uuid4().hex + ".command")
    # Export only launcher configuration, never credentials. Delete the command
    # after the shell reads it; the session itself remains a normal terminal.
    lines = ["#!/bin/bash", "set -e", 'rm -- "$0"']
    if cwd:
        lines.append("cd -- " + shlex.quote(str(Path(cwd).expanduser().resolve())))
    env = child_environment()
    lines.append("export PATH=" + shlex.quote(env["PATH"]))
    for name in ("BACKEND", "ENGINE", "ENGINE_ARGS", "PYTHON", "PYTHON_ARGS", "DATA"):
        value = env.get("SHIFTBAR_" + name) or env_value(name)
        if value:
            lines.append("export SHIFTBAR_" + name + "=" + shlex.quote(value))
    lines.append("exec " + shlex.join(argv))
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o700)
    with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as handle:
        handle.write("\n".join(lines) + "\n")
    subprocess.run(["/usr/bin/open", "-a", "Terminal", str(path)], check=True)
    return path


def app_command(*args: str) -> list[str]:
    if getattr(sys, "frozen", False):
        return [sys.executable, *args]
    return [sys.executable, "-m", "claude_swap.shiftbar_mac", *args]


def add_account() -> str:
    """Reuse official isolated login + Keychain capture without swapping a live login."""
    import tempfile

    from claude_swap.enroll import enroll
    from claude_swap.session import AUTH_OVERRIDE_ENV_VARS, delete_macos_keychain_entry
    from claude_swap.switcher import ClaudeAccountSwitcher
    env = child_environment()
    claude = shutil.which("claude", path=env["PATH"])
    if not claude:
        raise ClaudeSwitchError("Claude Code is not installed on this Mac. Install it (https://claude.com/claude-code), then add the account.")
    with tempfile.TemporaryDirectory(prefix="shiftbar-login-") as temp:
        profile = Path(temp)
        for name in AUTH_OVERRIDE_ENV_VARS:
            env.pop(name, None)
        env["CLAUDE_CONFIG_DIR"] = temp
        env["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = temp
        try:
            outcome = subprocess.run([claude, "auth", "login"], env=env, check=False)
            if outcome.returncode != 0:
                raise ClaudeSwitchError("Claude Code login did not finish. No account was added.")
            return enroll(ClaudeAccountSwitcher(), temp)
        finally:
            if sys.platform == "darwin":
                delete_macos_keychain_entry(profile)


PROVIDERS = {"codex": "Codex", "grok": "Grok", "agy": "Antigravity"}
SITES = {"codex": "https://github.com/openai/codex", "grok": "https://x.ai", "agy": "https://antigravity.google"}

# The settings' names, as the Windows panel words them (SettingsPanel.Names); macOS has only these of them.
SETTING_NAMES = {
    "codexLiveSwap": "Move open Codex sessions too",
    "showAgents": "Show what every agent is running",
    "takeTurns": "Let my agents take turns",
    "computers": "Other computers",
    "autoPrime": "Start 5-hour windows early (Auto-Prime)",
    "autoProjectAccount": "Use a folder's assigned account",
    "preserveRemoteControl": "Restore Remote Control in new terminals",  # macOS only: --restore-rc on terminals Shiftbar opens
    "terminalFolder": "Terminal start folder",
    "quotaNotifications": "Usage limit alerts",
    "browserFollowsAccount": "Open each account's browser profile",
    "browser": "Browser to use",
    "closeOldBrowserWindows": "Close the old account's windows",
    "launchAtLogin": "Start at login",
}


def provider_module(name: str):
    from claude_swap.providers import antigravity, codex, grok
    return {"codex": codex, "grok": grok, "agy": antigravity}[name]


def provider_cli(name: str, path: str) -> str | None:
    found = shutil.which(name, path=path)
    if found:
        return found
    for folder in (Path.home() / ".local" / "bin", Path.home() / f".{name}" / "bin", Path("/opt/homebrew/bin"), Path("/usr/local/bin")):
        candidate = folder / name
        if candidate.is_file() and os.access(candidate, os.X_OK):
            return str(candidate)
    return None


def add_provider(name: str) -> str:
    """Sign a Codex, Grok or Antigravity account in through the CLI's own login, in a temporary profile, then keep it.

    The live login is never touched: the CLI is pointed at a temporary folder, and only the login it writes there is
    imported (sealed) into the engine's store."""
    import tempfile
    if name not in PROVIDERS:
        raise ClaudeSwitchError("Unknown CLI: " + name)
    title, module = PROVIDERS[name], provider_module(name)
    env = child_environment()
    exe = provider_cli(name, env["PATH"])
    if not exe:
        raise ClaudeSwitchError(f"{title} is not installed on this Mac. Install it ({SITES[name]}), then add the account.")
    with contextlib.suppress(Exception):  # first run: the login already on this Mac becomes an account too
        if not module.cmd_list(False).get("accounts"):
            module.cmd_add_current()
    with tempfile.TemporaryDirectory(prefix="shiftbar-login-") as temp:
        os.chmod(temp, 0o700)
        if name == "agy":
            # agy has no auth-location setting: the engine names the environment that keeps the sign-in away from the live login.
            env.update(module.cmd_login_env(temp)["env"])
            command = [exe]
            print("Sign in to Antigravity, then quit it (/exit or Ctrl+C) to finish.", flush=True)
        else:
            env["CODEX_HOME" if name == "codex" else "GROK_HOME"] = temp
            if name == "codex":  # otherwise Codex may pick the Keychain; the engine imports auth.json
                (Path(temp) / "config.toml").write_text('cli_auth_credentials_store = "file"\n', encoding="utf-8")
            for var in ("GROK_AUTH", "GROK_AUTH_PATH"):  # an inline or relocated credential would bypass the temporary home
                env.pop(var, None)
            command = [exe, "login"]
        outcome = subprocess.run(command, env=env, check=False)
        if name != "agy" and outcome.returncode != 0:
            raise ClaudeSwitchError(f"{title} login did not finish. No account was added.")
        added = module.cmd_enroll(temp).get("added") or {}
    return f"{title} {added.get('email', 'account')}"


def _pct(window) -> str:
    return f"{round(window['pct'])}%" if isinstance(window, dict) and isinstance(window.get("pct"), (int, float)) else "–"


def provider_account_label(account: dict) -> str:
    """One menu line: ``● name · Team · 5h 96% · 7d 20%`` (the active login marked, the plan where the CLI reports one)."""
    usage = account.get("usage") or account.get("lastGoodUsage") or {}
    parts = [account.get("alias") or account.get("email") or "account"]
    if account.get("plan"):
        parts.append(str(account["plan"]).capitalize())
    scoped = usage.get("scoped") or []
    if usage.get("fiveHour") or usage.get("sevenDay"):
        parts.append("5h " + _pct(usage.get("fiveHour")))
        parts.append("7d " + _pct(usage.get("sevenDay")))
    else:
        # Limits named per model group (Antigravity): the same pair, each the busiest group's figure for that window.
        for tag, word in (("5h", "5-hour"), ("7d", "weekly")):
            hits = [w for w in scoped if word in str(w.get("name") or "").lower() and isinstance(w.get("pct"), (int, float))]
            if hits:
                parts.append(f"{tag} " + _pct(max(hits, key=lambda w: w["pct"])))
                scoped = [w for w in scoped if w not in hits]
    for window in scoped:
        parts.append(f"{window.get('name') or 'limit'} {_pct(window)}")
    if not (usage.get("fiveHour") or usage.get("sevenDay") or usage.get("scoped")):
        parts.append("no usage reading")
    if account.get("disabled"):
        parts.append("excluded")
    return ("● " if account.get("active") else "   ") + " · ".join(parts)


class MenuExtension:
    hosts_auto_switch = True

    def __init__(self, *, native_smoke=False):
        self.client = BackendClient()
        self.snapshot: dict = {}
        self.browser: dict = {}
        self._refreshing = False
        self._last_refresh = 0.0
        self._stopped = False
        self._restart_at = 0.0
        self._restart_count = 0
        self.native_smoke = native_smoke
        self.smoke_passed = False
        self._smoke_deadline = time.monotonic() + 20
        self.computers: dict | None = None  # asked once, and again after a change
        self.agents: dict | None = None
        self.panel = None
        self._panel_failed = False
        self._step = self._link = None  # another computer being connected
        self._began = 0.0

    def start(self, app):
        self.switcher = app.switcher
        self.client.start()
        self._refresh()

    def _background(self, fn):
        def invoke():
            try:
                fn()
            except Exception:
                self.client.events.put({"event": "ui_error", "message": "The action failed. Check the backend status and try again."})
        threading.Thread(target=invoke, daemon=True).start()

    def _refresh(self):
        if self._refreshing or self._stopped:
            return
        self._refreshing = True
        def take():
            try:
                self.snapshot = self.client.request("status") or {}
                try:
                    self.browser = self.client.request("browserProfiles") or {}
                except ClaudeSwitchError:
                    self.browser = {}  # the account menu still works without browser choices
                if self.computers is None:
                    try:
                        self.computers = self._machines("list", "--json")
                    except (ClaudeSwitchError, OSError, subprocess.SubprocessError, ValueError):
                        self.computers = {}
                self._last_refresh = time.monotonic()
                self.client.events.put({"event": "ui_changed"})
            finally:
                self._refreshing = False
        self._background(take)

    def _attach_panel(self, app):
        """The panel under the menu bar item, once rumps has made the item. Without it the menu opens on every click, as before."""
        item = getattr(getattr(getattr(app, "app", None), "_nsapp", None), "nsstatusitem", None)
        if self.panel is not None or self._panel_failed or item is None:
            return
        try:
            from claude_swap.panel_mac import Panel
            self.panel = Panel.alloc().initWithState_act_(self.panel_state, lambda what, about: self.panel_act(app, what, about))
            self.panel.attach(item)
        except Exception:  # an older macOS, or a rumps that keeps its item elsewhere
            self.panel, self._panel_failed = None, True

    def panel_state(self) -> dict:
        return {"accounts": self.snapshot.get("panel") or [], "headline": "Paused: the backend stopped" if self._stopped else self.snapshot.get("headline") or "",
                "view": self.agents, "connecting": self._connecting(), "began": self._began}

    # ---- Connecting another computer ----

    def _connecting(self):
        step = self._step
        if step is not None and step.stays is not None and time.time() - step.at > step.stays:
            step = self._step = None  # it stands in the list itself by now
        if step is not None and step.cores == "looking" and step.lines[0].slab is None and time.time() - self._began > flow.LONG:
            return flow.looking(for_long=True)
        return step

    def connect_computer(self):
        """In the panel, which stays open meanwhile: the person is at the other computer."""
        if self.panel is None or self._link is not None:
            return
        self._began, self._step = time.time(), flow.looking()
        link = None

        def heard(step):  # on the link's own thread
            from PyObjCTools import AppHelper
            AppHelper.callAfter(lambda: self._heard(link, step))
        try:
            link = self._link = flow.Connecting(app_command("--engine", "machines", "connect", "--json"), child_environment(), heard)
        except OSError:
            self._step = flow.step({"failed": "It could not start."})
        self.panel.held = self._link is not None
        if not self.panel.window.isVisible():
            self.panel.open()
        self.panel.refresh()

    def _heard(self, link, step):
        if link is None or link is not self._link:
            return  # given up since
        self._step = step
        if step.over:
            self._let_go()
        if step.cores == "lit":
            self.computers = None
            self._background(lambda: (self.client.request("watchAgain"), self._refresh()))
        self.panel.refresh()

    def _let_go(self):
        link, self._link = self._link, None
        if link is not None:
            link.stop()
        if self.panel is not None:
            self.panel.held = False

    def _add_menu(self, app):
        """The "+": an account of one of the CLIs, or another computer."""
        import AppKit
        import rumps
        menu = rumps.MenuItem("Add")
        menu.add(rumps.MenuItem("Claude Code account…", callback=lambda _: self._guard(lambda: run_terminal(app_command("--add-account")))))
        for name, title in PROVIDERS.items():
            if name in (self.snapshot.get("providers") or {}):
                menu.add(rumps.MenuItem(f"{title} account…", callback=lambda _, p=name: self._guard(lambda: run_terminal(app_command("--add-provider", p)))))
        menu.add(None)
        menu.add(rumps.MenuItem("Another computer", callback=lambda _: self.connect_computer()))
        self._adding = menu  # its items' callbacks live as long as it does
        menu._menu.popUpMenuPositioningItem_atLocation_inView_(None, AppKit.NSEvent.mouseLocation(), None)

    def other_account(self) -> tuple[str, dict[str, float]] | None:
        """For someone without Claude Code: the account in use of the first CLI that has one, and how much of each limit is used."""
        for group in self.snapshot.get("panel") or []:
            for a in group["accounts"]:
                if a["active"]:
                    return a["name"], {m["kind"]: m["pct"] for m in a["meters"] if m.get("pct") is not None}
        return None

    def accounts_changed(self):
        """An account was switched, added or removed here: the backend lists them again now, not at its next look."""
        def look():
            with contextlib.suppress(ClaudeSwitchError):
                for _ in range(5):
                    if self.client.request("refresh") is not False:
                        break
                    time.sleep(1)  # it was listing already, perhaps from before the change
                self._last_refresh = 0.0  # the next tick reads it
        self._background(look)

    def _look(self, on):
        def tell():
            with contextlib.suppress(ClaudeSwitchError):  # a stopped backend is told of in the panel itself
                self.client.request("look", {"on": on})
        self._background(tell)

    def panel_act(self, app, what, about):
        if what == "open":
            self._look(about)
            if not about:  # nobody is left to compare numbers
                self._let_go()
                self._step = None
        elif what == "plus":
            self._add_menu(app)
        elif what == "connect":
            if about == flow.STOP or about == flow.AGAIN:
                self._let_go()
                self._step = None
                if about == flow.AGAIN:
                    self.connect_computer()
            elif self._link is not None:
                self._link.tell(about)
        elif what == "refresh":
            app.refresh_async(full=True)
            self.accounts_changed()
        elif what == "window":
            from claude_swap.panel_mac import show_terminal
            self._background(lambda: show_terminal(about.get("tty"), about.get("pid")))
        elif what == "account":
            cli, number = about
            accounts = next((g["accounts"] for g in self.snapshot.get("panel") or [] if g["cli"] == cli), [])
            if any(a["number"] == number and not a["active"] for a in accounts):
                app.switch(number) if cli == "claude" else self._switch_provider(cli, number)

    def tick(self, app):
        import rumps
        self._attach_panel(app)
        if self.native_smoke and time.monotonic() > self._smoke_deadline:
            self._finish_smoke(app, False)
            return
        while True:
            try:
                message = self.client.events.get_nowait()
            except queue.Empty:
                break
            event = message.get("event")
            if event == "notify":
                if not self.native_smoke:
                    rumps.notification("Shiftbar", message.get("title", ""), message.get("body", ""))
            elif event == "ui_error":
                if self.native_smoke:
                    self._finish_smoke(app, False)
                    return
                rumps.alert(title="Shiftbar", message=message["message"])
            elif event == "agents":
                self.agents = message.get("view")
            elif event == "stopped":
                self.agents = None
                self._stopped = True
                self._restart_at = time.monotonic() + 3
                rumps.notification("Shiftbar", "Backend stopped", "Auto-switch and quota alerts pause until it restarts.")
                app.rebuild_menu()
            elif event in ("changed", "ready"):
                if event == "ready" and self.panel is not None and self.panel.window.isVisible():
                    self._look(True)  # a restarted backend does not know the panel is open
                self._refresh()
            elif event == "ui_changed":
                self._restart_count = 0
                config = self.snapshot.get("config", {})
                enabled = config.get("autoSwitch") if isinstance(config, dict) else None
                if isinstance(enabled, bool) and app.settings.auto_switch_enabled != enabled:
                    app.settings.auto_switch_enabled = enabled
                    app.settings.save(app.switcher.backup_dir / "menubar_settings.json")
                app.rebuild_menu()
                if self.native_smoke and self.snapshot.get("schemaVersion") == 1 and isinstance(self.snapshot.get("accounts"), dict):
                    self._finish_smoke(app, self._panel_opens())
                    return
        if self._stopped and self._restart_count < 3 and time.monotonic() >= self._restart_at:
            self._restart_count += 1
            self._guard(self.restart)
        if time.monotonic() - self._last_refresh > (0.5 if self.native_smoke else 15):
            self._refresh()

    def _panel_opens(self) -> bool:
        """The smoke's look at the panel: it opens with this very snapshot, draws and closes."""
        if self.panel is None:
            return False
        self.panel.open()
        shown = self.panel.window.isVisible() and bool(self.panel.body.scene.ops) and bool(self.panel.foot.scene.ops)
        self.panel.window.displayIfNeeded()
        self.panel.close()
        return shown and not self.panel.window.isVisible()

    def _finish_smoke(self, app, passed):
        self.smoke_passed = passed
        if passed:
            print("Native menu bar, backend bridge and bundled credential engine: passed", flush=True)
            app.on_quit(None)
        else:
            print("Native menu/backend smoke failed to obtain an account snapshot", file=sys.stderr, flush=True)
            self.stop()
            os._exit(1)  # testing only, isolated HOME verified before any native startup

    def restart(self):
        self.client.close()
        self.client = BackendClient()
        self.client.start()
        self._stopped = False
        self._refreshing = False
        self._refresh()

    def auto_switch_changed(self, enabled):
        self._background(lambda: self.client.request("settings", {"values": {"autoSwitch": bool(enabled)}}))

    def _choose_folder(self):
        import AppKit
        AppKit.NSApplication.sharedApplication().activateIgnoringOtherApps_(True)
        panel = AppKit.NSOpenPanel.openPanel()
        panel.setCanChooseFiles_(False)
        panel.setCanChooseDirectories_(True)
        panel.setAllowsMultipleSelection_(False)
        panel.setMessage_("Choose a folder")
        initial = self.snapshot.get("config", {}).get("terminalFolder")
        if initial and Path(initial).is_dir():
            panel.setDirectoryURL_(AppKit.NSURL.fileURLWithPath_(initial))
        return panel.URL().path() if panel.runModal() == AppKit.NSModalResponseOK else None

    def menu(self, app, rumps):
        tools = rumps.MenuItem("Shiftbar" + (" (stopped)" if self._stopped else ""))
        if self._stopped:
            tools.add(rumps.MenuItem("Restart backend", callback=lambda _: self._guard(self.restart)))
        tools.add(rumps.MenuItem("Open account dashboard", callback=lambda _: self._guard(lambda: run_terminal(app_command("--accounts")))))
        tools.add(rumps.MenuItem("Sign in another account…", callback=lambda _: self._guard(lambda: run_terminal(app_command("--add-account")))))
        tools.add(rumps.MenuItem("Prime fresh 5-hour windows", callback=lambda _: self._background(self._prime)))
        prime_status = rumps.MenuItem("Auto-Prime status")
        for line in self.snapshot.get("primeStatus", []) or ["No fresh 5-hour windows right now"]:
            prime_status.add(rumps.MenuItem(str(line)))
        tools.add(prime_status)
        tools.add(self._account_tools(app, rumps))
        tools.add(self._desktop_settings(rumps))
        return [*self._provider_sections(rumps), tools, None]

    def _provider_sections(self, rumps):
        """One submenu per other CLI in use (Codex, Grok, Antigravity): its accounts, a click switches that CLI's login."""
        items = []
        providers = self.snapshot.get("providers") or {}
        for name, title in PROVIDERS.items():
            if name not in providers:
                continue
            accounts = providers[name] or []
            section = rumps.MenuItem(f"{title} · {len(accounts)} account{'s' if len(accounts) != 1 else ''}")
            for account in sorted(accounts, key=lambda a: (not a.get("active"), a.get("number", 0))):
                section.add(rumps.MenuItem(provider_account_label(account),
                                           callback=lambda _, n=account["number"], p=name: self._switch_provider(p, n)))
            if accounts:
                section.add(None)
            section.add(rumps.MenuItem(f"Sign in another {title} account…" if accounts else f"Add {title} account…",
                                       callback=lambda _, p=name: self._guard(lambda: run_terminal(app_command("--add-provider", p)))))
            if name == "codex":
                live = bool((self.snapshot.get("config") or {}).get("codexLiveSwap"))
                item = rumps.MenuItem(SETTING_NAMES["codexLiveSwap"], callback=lambda _, v=live: self._codex_live(not v))
                item.state = int(live)
                section.add(item)
            items.append(section)
        return items

    def _codex_live(self, on):
        """Open Codex sessions take a switch at their next turn: the engine adds (or removes) its provider in Codex's config."""
        def change():
            self.client.request("codexLiveSwap", {"on": on})
            self._refresh()
        self._background(change)

    def _switch_provider(self, provider, number):
        def switched():
            self.client.request("providerSwitch", {"provider": provider, "number": number})
            self._refresh()
        self._background(switched)

    def _desktop_settings(self, rumps):
        """The Settings submenu, in the Windows panel's sections and words (SETTING_NAMES), for the settings macOS has.
        Auto-switch itself lives in the main menu's Settings, and Move open Codex sessions too in the Codex submenu."""
        config = self.snapshot.get("config", {})
        menu = rumps.MenuItem("Settings")
        defaults = {"showAgents": True, "preserveRemoteControl": True, "closeOldBrowserWindows": True}

        def toggle(key):
            value = bool(config.get(key, defaults.get(key, False)))
            item = rumps.MenuItem(SETTING_NAMES[key], callback=lambda _, k=key, v=value: self._toggle_setting(k, not v, config))
            item.state = int(value)
            return item

        started = []

        def section(title, items):
            if started:
                menu.add(None)  # a separator between sections
            started.append(title)
            menu.add(rumps.MenuItem(title))  # no callback: shown greyed, as a section header
            for item in items:
                menu.add(item)

        section("Accounts & sessions", [toggle("showAgents"), self._take_turns_item(rumps, config), self._computers_menu(rumps), toggle("autoPrime"), toggle("autoProjectAccount"), toggle("preserveRemoteControl"),
                                        rumps.MenuItem(SETTING_NAMES["terminalFolder"] + "…", callback=lambda _: self._set_terminal_folder())])
        section("Notifications", [toggle("quotaNotifications")])
        section("Browser", [toggle("browserFollowsAccount"), self._browser_menu(rumps), toggle("closeOldBrowserWindows")])
        login = rumps.MenuItem(SETTING_NAMES["launchAtLogin"], callback=lambda _: self._guard(self.toggle_login))
        from claude_swap.launch_agent import plist_path
        login.state = int(plist_path(LOGIN_LABEL).exists())
        section("Startup", [login])
        return menu

    def _browser_menu(self, rumps):
        menu = rumps.MenuItem(SETTING_NAMES["browser"])
        chosen = self.browser.get("browser")
        installed = self.browser.get("installed") or []
        for browser in installed:
            item = rumps.MenuItem(browser["name"], callback=lambda _, b=browser["id"]: self._toggle_setting("browser", b, None))
            item.state = int(browser["id"] == chosen)
            menu.add(item)
        if not installed:
            menu.add(rumps.MenuItem("No supported browser found"))
        return menu

    def _browser_profile_menu(self, rumps, email):
        """Auto matches a profile named after (or signed in as) the email; a pick overrides it. None (hidden) while the
        feature is off or the browser has no profiles, as on Windows."""
        config = self.snapshot.get("config", {})
        profiles = self.browser.get("profiles") or []
        if not config.get("browserFollowsAccount") or not profiles:
            return None
        menu = rumps.MenuItem("Browser profile")
        overrides = {k.lower(): v for k, v in (config.get("browserProfiles") or {}).items()}
        picked = overrides.get(email.lower())
        resolved = {k.lower(): v for k, v in (self.browser.get("resolved") or {}).items()}.get(email.lower())
        auto_name = next((p["name"] for p in profiles if p["dir"] == resolved), None) if picked is None else None
        auto = rumps.MenuItem("Auto: match email" + (f" ({auto_name})" if auto_name else ""),
                              callback=lambda _: self._toggle_setting("browserProfile", {"email": email, "dir": None}, None))
        auto.state = int(picked is None)
        menu.add(auto)
        for profile in profiles:
            name, user = profile["name"] or profile["dir"], profile.get("userName") or ""
            item = rumps.MenuItem(f"{name} · {user}" if user and user != name else name,  # Chrome's "Person 1" names repeat
                                  callback=lambda _, d=profile["dir"]: self._toggle_setting("browserProfile", {"email": email, "dir": d}, None))
            item.state = int(picked is not None and picked.lower() == profile["dir"].lower())
            menu.add(item)
        return menu

    def _prime(self):
        status = self.client.request("prime", timeout=300)
        self.client.events.put({"event": "notify", "title": "Auto-Prime", "body": "\n".join(status) if isinstance(status, list) and status else "No fresh 5-hour windows right now."})
        self._refresh()

    def _set_terminal_folder(self):
        def selected():
            folder = self._choose_folder()
            if folder:
                self._background(lambda: self._save_setting("terminalFolder", folder))
        self._guard(selected)

    @staticmethod
    def _machines(*args) -> dict:
        """`cswap machines …`; its own words when it could not."""
        done = subprocess.run(app_command("--engine", "machines", *args), capture_output=True, text=True, encoding="utf-8", timeout=90, check=False, env=child_environment())
        if done.returncode:
            raise ClaudeSwitchError((done.stderr.strip().splitlines() or ["That did not work."])[-1])
        return json.loads(done.stdout) if "--json" in args else {}

    def _computers_menu(self, rumps):
        """The person's other computers. Another one with Shiftbar is connected in the panel; those in the SSH settings are listed
        for one without. None is contacted before it is clicked."""
        menu = rumps.MenuItem(SETTING_NAMES["computers"])
        known = self.computers or {}
        mine, found = known.get("machines") or [], known.get("found") or []

        def change(*args):
            def go():
                try:
                    self._machines(*args)
                    self.client.request("watchAgain")
                except (ClaudeSwitchError, OSError, subprocess.SubprocessError, ValueError) as why:
                    self.client.events.put({"event": "ui_error", "message": str(why)})
                self.computers = None
                self._refresh()
            self._background(go)

        for m in mine:
            item = rumps.MenuItem(f"{m['name']} · {m['cores']} cores")
            item.state = 1
            item.add(rumps.MenuItem("Remove", callback=lambda _, h=m["host"]: change("remove", "--", h)))
            menu.add(item)

        if mine:
            menu.add(None)
        menu.add(rumps.MenuItem("Connect a computer", callback=lambda _: self.connect_computer()))
        menu.add(None)
        for host in found:
            menu.add(rumps.MenuItem(f"Add {host} over SSH", callback=lambda _, h=host: change("add", "--", h)))

        def other(_):
            said = self._input(SETTING_NAMES["computers"], "A computer without Shiftbar that you reach with SSH: its name in your SSH settings, or user@address.")
            if said.clicked and said.text.strip():
                change("add", "--", said.text.strip())
        menu.add(rumps.MenuItem("Add another over SSH…", callback=other))
        return menu

    def _take_turns_item(self, rumps, config):
        """Tests and builds of all agents wait for each other. It writes to the CLIs' own instruction files, so it asks first."""
        on = bool(config.get("takeTurns"))

        def flip(_):
            if not on and not rumps.alert(title="Let my agents take turns?", ok="Turn on", cancel="Cancel",
                                          message="Tests and builds will wait for each other and share the processor. This adds a short part to each "
                                                  "agent's own instructions file; switching it off takes that part out again."):
                return
            self._background(lambda: (self.client.request("takeTurns", {"on": not on}), self._refresh()))

        item = rumps.MenuItem(SETTING_NAMES["takeTurns"], callback=flip)
        item.state = int(on)
        return item

    def _toggle_setting(self, key, value, config):
        """Save a menu toggle."""
        self._background(lambda: self._save_setting(key, value))

    def _save_setting(self, key, value):
        self.client.request("settings", {"values": {key: value}})
        self._refresh()

    @staticmethod
    def _input(title, message):
        import AppKit
        import rumps
        AppKit.NSApplication.sharedApplication().activateIgnoringOtherApps_(True)
        return rumps.Window(title=title, message=message, ok="Save", cancel="Cancel", dimensions=(320, 24)).run()

    def _account_tools(self, app, rumps):
        menu = rumps.MenuItem("Account tools")
        for number, email, _active, _display, _usage, alias, _disabled, _at in app.snapshot["accounts"]:
            account = rumps.MenuItem(f"{number} · {alias or email}")
            account.add(rumps.MenuItem("Open terminal…", callback=lambda _, n=number: self._claude_terminal(n)))
            account.add(rumps.MenuItem("Set alias…", callback=lambda _, n=number: self._alias(app, n)))
            account.add(rumps.MenuItem("Assign folder…", callback=lambda _, n=number: self._map(app, n)))
            if (browser := self._browser_profile_menu(rumps, email)) is not None:
                account.add(browser)
            menu.add(account)
        menu.add(rumps.MenuItem("Remove folder mapping…", callback=lambda _: self._map(app, None)))
        menu.add(rumps.MenuItem("View folder mappings", callback=lambda _: self._guard(lambda: run_terminal(app_command("--engine", "map")))))
        return menu

    def _claude_terminal(self, number):
        def opened():
            folder = self._choose_folder()
            if folder:
                config = self.snapshot.get("config", {})
                args = ["--engine", "run"]
                mapped = False
                if config.get("autoProjectAccount") and hasattr(self, "switcher"):
                    from claude_swap.mappings import MappingStore
                    mapped = MappingStore(self.switcher.backup_dir).resolve(folder) is not None
                if not mapped:
                    args.append(str(number))
                if config.get("preserveRemoteControl", True):
                    args.append("--restore-rc")
                run_terminal(app_command(*args), cwd=folder)
        self._guard(opened)

    def _alias(self, app, number):
        response = self._input("Account alias", "Letters, digits, dot, dash or underscore. Leave blank to remove.")
        if response.clicked == 1:
            def saved():
                if response.text.strip():
                    app.switcher.set_alias(str(number), response.text.strip())
                else:
                    app.switcher.unset_alias(str(number))
                app.refresh_async()
            self._guard(saved)

    def _map(self, app, number):
        def mapped():
            folder = self._choose_folder()
            if not folder:
                return
            from claude_swap.mappings import MappingStore
            store = MappingStore(app.switcher.backup_dir)
            if number is None:
                store.remove(folder)
            else:
                _, email, org = app.switcher.resolve_account(str(number))
                store.set(folder, email, org)
            app.refresh_async()
            self._refresh()
        self._guard(mapped)

    @staticmethod
    def _guard(fn):
        import rumps
        try:
            fn()
        except (ClaudeSwitchError, OSError, subprocess.SubprocessError) as exc:
            rumps.alert(title="Shiftbar", message=str(exc))

    @staticmethod
    def toggle_login():
        from claude_swap import launch_agent
        label = LOGIN_LABEL
        if launch_agent.plist_path(label).exists():
            # Do not boot out our own current process from a menu callback.
            launch_agent.plist_path(label).unlink()
            subprocess.run(["launchctl", "disable", launch_agent.service_target(label)], capture_output=True, check=False)
        else:
            subprocess.run(["launchctl", "enable", launch_agent.service_target(label)], capture_output=True, check=False)
            # Write for the next login. Bootstrapping now would create another UI.
            target = launch_agent.plist_path(label)
            target.parent.mkdir(parents=True, exist_ok=True)
            launch_agent.log_paths(label)[0].parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(launch_agent.build_plist(app_command(), label))

    def stop(self):
        self.client.close()


def _old_app_running(old_data: Path) -> bool:
    """Patch Goblins still runs: its menu bar process, or its backend, which holds backend.lock exclusively (flock)."""
    if subprocess.run(["pgrep", "-x", "Patch Goblins"], capture_output=True, check=False).returncode == 0:
        return True
    lock = old_data / "backend.lock"
    if not lock.is_file():
        return False
    import fcntl
    with open(lock, "rb") as handle:
        try:
            fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            return True
    return False


_LEFT_BEHIND = "agents"  # Patch Goblins' retired agents and their git worktrees: git knows them by that path


def _has_data(old: Path) -> bool:
    """Whether an old data folder holds anything still to carry over."""
    try:
        return old.is_dir() and any(entry.name != _LEFT_BEHIND for entry in old.iterdir())
    except OSError:
        return True


def migrate_from_patch_goblins(home: Path | None = None, running=_old_app_running) -> None:
    """One-time carry-over from the pre-rename Patch Goblins: its data folder and its login item.

    Raises while it still runs: two menu bars must never manage the same accounts. Engine data
    (~/.claude-swap-backup, the Keychain service) never moved and is not touched.
    """
    if env_value("DATA"):
        return  # an isolated instance
    from claude_swap.launch_agent import build_plist, log_paths, plist_path
    home = home or Path.home()
    support = home / "Library" / "Application Support"
    old, new = support / "patch-goblins", support / "shiftbar"
    old_agents = [path for path in (plist_path(label, home) for label in _OLD_LOGIN_LABELS) if path.exists()]
    if not _has_data(old) and not old_agents:
        return
    if running(old):
        raise ClaudeSwitchError("The old Patch Goblins app is still running. Quit it (menu bar, Quit), "
                                "then open Shiftbar again: it carries over your settings.")
    # Patch Goblins' throwaway Terminal launch scripts lived beside its data folder, not in it.
    shutil.rmtree(support / "Patch Goblins" / "terminal", ignore_errors=True)
    with contextlib.suppress(OSError):
        (support / "Patch Goblins").rmdir()
    if old.is_dir():
        # Entry by entry, as on Windows: the retired agents' git worktrees stay where git knows them, and a Shiftbar
        # folder that already exists (a log from an earlier start, say) keeps its entries; the rest move in.
        new.mkdir(parents=True, exist_ok=True)
        for entry in old.iterdir():
            if entry.name != _LEFT_BEHIND and not (new / entry.name).exists():
                try:
                    entry.rename(new / entry.name)
                except OSError:
                    pass  # one locked entry stays behind; the rest move
        if not any(old.iterdir()):
            old.rmdir()
    if old_agents:
        for path in old_agents:
            path.unlink(missing_ok=True)
        target = plist_path(LOGIN_LABEL, home)
        if not target.exists():  # launch at login was on: it stays on under the new label
            log_paths(LOGIN_LABEL, home)[0].parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(build_plist(app_command(), LOGIN_LABEL, home))


def main(argv=None):
    args = list(sys.argv[1:] if argv is None else argv)
    if args and args[0] in ("--engine", "--python-dispatch"):
        args.pop(0)
        from claude_swap.cli import main as engine_main
        sys.argv = ["cswap", *args]
        engine_main()
        return
    parser = argparse.ArgumentParser(prog="shiftbar")
    parser.add_argument("mode", nargs="?", choices=["menubar"], default="menubar")
    parser.add_argument("--accounts", action="store_true", help="Open the existing account dashboard")
    parser.add_argument("--add-account", action="store_true", help="Sign in through the official Claude CLI in an isolated profile")
    parser.add_argument("--add-provider", choices=sorted(PROVIDERS), help="Sign in a Codex, Grok or Antigravity account in an isolated profile")
    parser.add_argument("--native-smoke", action="store_true", help=argparse.SUPPRESS)
    options = parser.parse_args(args)
    try:
        if options.add_account:
            print("Added account: " + add_account())
        elif options.add_provider:
            print("Added account: " + add_provider(options.add_provider))
        elif options.accounts:
            from claude_swap.switcher import ClaudeAccountSwitcher
            from claude_swap.tui.app import CswapApp
            app = CswapApp(ClaudeAccountSwitcher())
            app.TITLE = "Shiftbar · accounts"
            app.run()
        else:
            if sys.platform != "darwin":
                raise ClaudeSwitchError("The native menu bar is available on macOS only. Use --accounts for the account dashboard.")
            from claude_swap import menubar
            from claude_swap.switcher import ClaudeAccountSwitcher
            icon = resources() / "shiftbar.png"
            if options.native_smoke:
                smoke_home = env_value("SMOKE_HOME")
                smoke_data = env_value("DATA")
                if not smoke_home or not smoke_data or Path(smoke_home).resolve() != Path.home().resolve() or not Path(smoke_data).resolve().is_relative_to(Path(smoke_home).resolve()):
                    raise ClaudeSwitchError("Native smoke requires an explicitly isolated HOME and SHIFTBAR_DATA.")
                profile = Path(smoke_home) / "claude-smoke"
                profile.mkdir(mode=0o700, exist_ok=True)
                os.environ["CLAUDE_CONFIG_DIR"] = str(profile)
                os.environ["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = str(profile)
            migrate_from_patch_goblins()  # after the smoke guard: an isolated (smoke) instance never migrates
            extension = MenuExtension(native_smoke=options.native_smoke)
            menubar.run(ClaudeAccountSwitcher(), extension=extension, app_name="Shiftbar", icon=icon if icon.is_file() else None)
            if options.native_smoke:
                if not extension.smoke_passed:
                    raise ClaudeSwitchError("Native menu/backend smoke did not obtain an account snapshot.")
                print("Native menu bar, backend bridge and bundled credential engine: passed")
    except (ClaudeSwitchError, OSError) as exc:
        print(f"Shiftbar: {exc}", file=sys.stderr)
        if sys.platform == "darwin" and not options.native_smoke and not options.add_account and not options.add_provider and not options.accounts:
            _alert(str(exc))  # a menu bar app opened from Finder has no terminal: say it where the user looks
        raise SystemExit(1) from None


def _alert(message: str) -> None:
    # The message goes in as an argument, never into the script's text.
    script = ["-e", "on run argv", "-e", 'display alert "Shiftbar" message (item 1 of argv)', "-e", "end run"]
    with contextlib.suppress(OSError, subprocess.SubprocessError):
        subprocess.run(["/usr/bin/osascript", *script, message], check=False, timeout=600)


if __name__ == "__main__":
    main()
