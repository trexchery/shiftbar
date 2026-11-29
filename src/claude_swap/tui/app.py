"""The dashboard: one list of account cards, polled every 3 s. `watch` starts read-only until `s` arms the keys."""

from __future__ import annotations

import contextlib
import io
import threading
import time

from textual.app import App, ComposeResult
from textual.binding import Binding
from textual.containers import Vertical
from textual.screen import ModalScreen
from textual.theme import Theme
from textual.widgets import Footer, Header, Input, Label, OptionList
from textual.widgets.option_list import Option

from claude_swap.autoswitch import switch_recorded
from claude_swap.exceptions import ClaudeSwitchError
from claude_swap.settings import load_settings, load_ui_settings
from claude_swap.tui.cards import PALETTES, card

POLL_S = 3
AGE_NOTE_S = 60
ACTIONS = {"switch", "best", "toggle_disabled", "remove", "add_current", "add_token"}


def _theme(name: str) -> Theme:
    p = PALETTES[name]
    return Theme(name=f"cswap-{name}", primary=p["accent"], secondary=p["accent"], accent=p["accent"],
                 warning=p["warn"], error=p["crit"], success=p["ok"], foreground=p["fg"],
                 background=p["background"], surface=p["surface"], panel=p["panel"], dark=name == "dark")


class ConfirmScreen(ModalScreen[bool]):
    BINDINGS = [Binding("y", "answer(True)", "Yes"), Binding("n,escape", "answer(False)", "No")]

    def __init__(self, question: str):
        super().__init__()
        self.question = question

    def compose(self) -> ComposeResult:
        with Vertical(classes="dialog"):
            yield Label(self.question)
            yield Label("[b]y[/b] yes   [b]n[/b] no", classes="hint")

    def action_answer(self, yes: bool) -> None:
        self.dismiss(yes)


class TokenScreen(ModalScreen):
    """Setup-token or API key (masked), optional email label, optional slot; Enter submits."""

    BINDINGS = [Binding("escape", "cancel", "Cancel")]

    def compose(self) -> ComposeResult:
        with Vertical(classes="dialog"):
            yield Label("Add from a setup-token / API key")
            yield Input(password=True, placeholder="token (required)", id="token")
            yield Input(placeholder="email label (optional)", id="email")
            yield Input(placeholder="slot (optional, 1 or more)", id="slot", type="integer")

    def on_input_submitted(self, event: Input.Submitted) -> None:
        token = self.query_one("#token", Input).value.strip()
        slot = self.query_one("#slot", Input).value.strip()
        if not token:
            self.notify("A token is required", severity="error")
        elif slot and int(slot) < 1:
            self.notify("The slot must be 1 or more", severity="error")
        else:
            self.dismiss({"token": token, "email": self.query_one("#email", Input).value.strip() or None,
                          "slot": int(slot) if slot else None})

    def action_cancel(self) -> None:
        self.dismiss(None)


class CswapApp(App):
    TITLE = "cswap"
    CSS = """
    OptionList { height: 1fr; border: none; background: $background; }
    OptionList > .option-list--option { padding: 0 1; }
    .watching OptionList > .option-list--option-highlighted { background: $background; }
    ModalScreen { align: center middle; }
    .dialog { width: 64; height: auto; padding: 1 2; background: $panel; border: round $primary; }
    .hint { color: $text-muted; margin-top: 1; }
    """
    BINDINGS = [
        Binding("j", "down", "Down", show=False), Binding("k", "up", "Up", show=False),
        Binding("enter", "switch", "Switch", show=False),
        Binding("b", "best", "Best"), Binding("d", "toggle_disabled", "Disable/enable"),
        Binding("x", "remove", "Remove"), Binding("a", "add_current", "Add login"),
        Binding("t", "add_token", "Add token"), Binding("s", "arm", "Arm keys"),
        Binding("f", "refresh_all", "Refresh"), Binding("q", "quit_app", "Quit"),
    ]

    def __init__(self, switcher, *, start: str = "dashboard", detected=None):
        super().__init__()
        self.switcher = switcher
        self.armed = start != "watch"
        self.snapshot = None
        self._fetching = False
        self._acting = threading.Lock()
        self._placed = False
        self._theme_name = "dark"

    # -- layout

    def compose(self) -> ComposeResult:
        yield Header()
        yield OptionList()
        yield Footer()

    def on_mount(self) -> None:
        self.title = self.TITLE
        setting = load_ui_settings(self.switcher.backup_dir).theme
        self._theme_name = "light" if setting == "light" else "dark"  # auto has no probe here: dark
        for name in PALETTES:
            self.register_theme(_theme(name))
        self.theme = f"cswap-{self._theme_name}"
        self.screen.set_class(not self.armed, "watching")
        self.set_interval(POLL_S, self.poll)
        self.set_interval(1, self.show_age)
        self.poll()

    def check_action(self, action: str, parameters) -> bool | None:
        if action in ACTIONS:
            return self.armed
        return not self.armed if action == "arm" else True

    # -- polling

    def poll(self, full: bool = False) -> None:
        if self._fetching:
            return
        self._fetching = True
        self.run_worker(lambda: self._fetch(full), thread=True)

    def _fetch(self, full: bool) -> None:
        snap = None
        try:
            self.switcher.force_usage_refresh = full
            snap = self.switcher.accounts_snapshot()
        except Exception:
            pass  # keep the cards already shown
        finally:
            self.switcher.force_usage_refresh = False
            self._fetching = False
        if snap is not None:
            self.call_from_thread(self.show, snap)

    def show(self, snap) -> None:
        self.snapshot = snap
        listing = self.query_one(OptionList)
        keep = listing.highlighted_option.id if listing.highlighted_option else None
        threshold = load_settings(self.switcher.backup_dir).threshold
        colors, now = PALETTES[self._theme_name], time.time()
        options = [Option(card(a, now, threshold, colors), id=str(a.number)) for a in snap.accounts]
        listing.clear_options()
        if not options:
            options = [Option("No managed accounts. Press a to store the current Claude Code login.", disabled=True)]
        listing.add_options(options)
        if snap.accounts:
            want = keep if self._placed and keep else snap.active_number
            ids = [str(a.number) for a in snap.accounts]
            listing.highlighted = ids.index(want) if want in ids else 0
            self._placed = True
        self.show_age()

    def show_age(self) -> None:
        age = time.time() - self.snapshot.taken_at if self.snapshot else 0
        self.sub_title = f"updated {int(age)}s ago" if age > AGE_NOTE_S else ""

    # -- cursor

    def action_down(self) -> None:
        self.query_one(OptionList).action_cursor_down()

    def action_up(self) -> None:
        self.query_one(OptionList).action_cursor_up()

    def selected(self) -> str | None:
        option = self.query_one(OptionList).highlighted_option
        return None if option is None or option.disabled else option.id

    def action_refresh_all(self) -> None:
        self.poll(full=True)

    def action_arm(self) -> None:
        self.armed = True
        self.screen.set_class(False, "watching")
        self.refresh_bindings()

    def action_quit_app(self) -> None:
        self.exit(0)

    # -- actions

    def on_option_list_option_selected(self, event: OptionList.OptionSelected) -> None:
        if self.armed:
            self.action_switch()

    def act(self, label: str, call, ok=None) -> None:
        """Run blocking switcher work in a thread, one at a time; the result comes back as a toast."""
        if not self._acting.acquire(blocking=False):
            self.notify("Another action is still running", severity="warning")
            return

        def work() -> None:
            try:
                with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
                    result = call()
                message, severity = ok(result) if ok else (f"{label} done", "information")
                self.call_from_thread(self.notify, message, title=label, severity=severity)
            except ClaudeSwitchError as exc:
                self.call_from_thread(self.notify, str(exc), title=f"{label} - failed", severity="error")
            except Exception as exc:
                self.call_from_thread(self.notify, f"{type(exc).__name__}: {exc}", title=f"{label} - failed",
                                      severity="error")
            finally:
                self._acting.release()
                self.call_from_thread(self.poll)

        self.run_worker(work, thread=True)

    @staticmethod
    def _switched(payload):
        message = str((payload or {}).get("message") or "Switched")
        return message, ("information" if (payload or {}).get("switched", True) else "warning")

    def _switch(self, call) -> None:
        sw = self.switcher
        self.act("Switch", lambda: switch_recorded(sw, call, manual=True), self._switched)

    def action_switch(self) -> None:
        if (number := self.selected()) is not None:
            self._switch(lambda: self.switcher.switch_to(number, json_output=True))

    def action_best(self) -> None:
        self._switch(lambda: self.switcher.switch(strategy="best", json_output=True))

    def _account(self, number):
        return next((a for a in self.snapshot.accounts if str(a.number) == number), None) if self.snapshot else None

    def action_toggle_disabled(self) -> None:
        account = self._account(self.selected())
        if account is not None:
            self.act("Disable" if not account.disabled else "Enable",
                     lambda: self.switcher.set_account_disabled(str(account.number), not account.disabled),
                     lambda _: (f"Account {account.number} {'enabled' if account.disabled else 'disabled'}",
                                "information"))

    def action_remove(self) -> None:
        account = self._account(self.selected())
        if account is None:
            return
        question = (f"Remove account {account.number} ({account.email})? "
                    "Its stored credentials and config backup are deleted.")
        self.push_screen(ConfirmScreen(question), lambda yes: yes and self.act(
            "Remove", lambda: self.switcher.remove_account(str(account.number), assume_yes=True),
            lambda _: (f"Removed account {account.number}", "information")))

    def action_add_current(self) -> None:
        question = ("Back up the current Claude Code login as a managed account? "
                    "If this account is already managed, its stored credentials are refreshed in place.")
        self.push_screen(ConfirmScreen(question), lambda yes: yes and self.act(
            "Add account", lambda: self.switcher.add_account(assume_yes=True),
            lambda _: ("Current login stored", "information")))

    def action_add_token(self) -> None:
        def add(values) -> None:
            if values is None:
                return

            def go() -> None:
                self.act("Add account", lambda: self.switcher.add_account_from_token(
                    token=values["token"], email=values["email"], slot=values["slot"], assume_yes=True),
                    lambda _: ("Account stored", "information"))

            taken = values["slot"] is not None and self._account(str(values["slot"])) is not None
            if taken:
                self.push_screen(ConfirmScreen(f"Slot {values['slot']} is in use. Overwrite it?"),
                                 lambda yes: yes and go())
            else:
                go()

        self.push_screen(TokenScreen(), add)
