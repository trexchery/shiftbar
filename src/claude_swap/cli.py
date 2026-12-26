"""The `cswap` command line: dispatch, argument parsing, output and exit codes."""

from __future__ import annotations

import argparse
import importlib
import math
import os
import re
import sys
from pathlib import Path

from claude_swap import __version__, printer
from claude_swap import json_output as jo
from claude_swap.exceptions import ClaudeSwitchError

_PROVIDERS = {"codex": "codex", "grok": "grok", "agy": "antigravity"}
_JSON_COMMANDS = {"list", "ls", "status", "switch", "config"}
_NO_NOTICE = {"help", "-h", "--help", "purge", "upgrade", "update", "run", "auto", "tui", "watch", "menubar"}

_COMMAND_LINES = (
    ("list", "Show accounts with their usage (--json, --token-status, --refresh)"),
    ("status", "Show the active account (--json)"),
    ("switch [ACCOUNT]", "Rotate to the next account, or go to ACCOUNT (--strategy best|next-available)"),
    ("run [ACCOUNT] [-- ARGS]", "Run Claude Code as an account in this terminal only"),
    ("add", "Back up the current Claude Code login as a managed account"),
    ("add-token [TOKEN]", "Add an account from a setup-token or API key (- reads stdin)"),
    ("remove ACCOUNT", "Remove an account"),
    ("disable ACCOUNT", "Keep an account out of automatic switching"),
    ("enable ACCOUNT", "Let a disabled account be switched to again"),
    ("enroll DIR", "Adopt the login held in a separate Claude config directory"),
    ("map [ACCOUNT] [PATH]", "Map a folder to an account (no arguments: list mappings)"),
    ("unmap [PATH]", "Remove a folder mapping"),
    ("alias [ACCOUNT] [NAME]", "Set, list or remove (--unset) account aliases"),
    ("swap A B", "Exchange two accounts' slot numbers"),
    ("move ACCOUNT SLOT", "Move an account to another slot"),
    ("unclaimed [--purge ID]", "List or delete stashed credential entries"),
    ("auto", "Switch accounts automatically before a limit hits"),
    ("config [list|get|set|unset|path]", "Read and change settings"),
    ("export PATH", "Write accounts to a file (--account, --full)"),
    ("import PATH", "Read accounts from an export file (--force)"),
    ("import-usage PATH", "Adopt usage readings from another machine (- reads stdin, --hold SECONDS)"),
    ("stats-sync [--dry-run]", "Count every account's usage in the default login's /stats"),
    ("check 'COMMAND'", "Run a heavy command in turn with other agents (--status, --setup on|off)"),
    ("machines list|add|remove", "Your other computers, for checks to run on"),
    ("codex | grok | agy ...", "Provider accounts (see '<prog> codex --help')"),
    ("handoff / transplant", "Move a session between tools (see their --help)"),
    ("tui", "Open the account dashboard"),
    ("watch", "Open the dashboard as a read-only live monitor"),
    ("menubar", "Start the macOS menu bar (--install-service, --uninstall-service, --service-status)"),
    ("upgrade", "Check for a newer release"),
    ("purge", "Delete all stored data (your current login is untouched)"),
)
_EXAMPLES = """\
Examples:
  {prog} list                      accounts and their usage
  {prog} switch 2                  go to account 2
  {prog} switch --strategy best    go to the account with the most room
  {prog} run 2 -- --resume         run Claude Code as account 2 in this terminal
  {prog} map 2 ~/work/acme         always use account 2 in that folder with 'run'
  {prog} auto --threshold 90       switch automatically at 90% usage
"""


def _prog() -> str:
    name = re.sub(r"\.(exe|py|pyw)$", "", Path(sys.argv[0]).name if sys.argv and sys.argv[0] else "", flags=re.I)
    return name if name and name not in ("__main__", "python", "python3", "py") else "cswap"


def help_text(prog: str) -> str:
    width = max(len(left) for left, _ in _COMMAND_LINES) + 2
    rows = "\n".join(f"  {left:<{width}}{right.replace('<prog>', prog)}" for left, right in _COMMAND_LINES)
    return (f"Usage: {prog} <command> [args] [options]\n\nMulti-Account Switcher for Claude Code\n\nCommands:\n{rows}\n\n"
            f"Aliases: ls=list  rm=remove  update=upgrade\nEvery command takes --help.\n\n" + _EXAMPLES.format(prog=prog))


# ------------------------------------------------------------------ parser

def _hold_seconds(text: str) -> float:
    try:
        value = float(text)
    except ValueError:
        raise argparse.ArgumentTypeError(f"invalid number: {text!r}") from None
    if not math.isfinite(value) or value < 0:
        raise argparse.ArgumentTypeError("must be a finite number of seconds >= 0")
    return value


def _build_parser(prog: str) -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog=prog, usage="%(prog)s <command> [args] [options]", add_help=False)
    parser.add_argument("--version", action="version", version=f"{prog} {__version__}")
    subs = parser.add_subparsers(dest="word", metavar="command")

    def verb(name: str, summary: str, *aliases: str, json: bool = False) -> argparse.ArgumentParser:
        sub = subs.add_parser(name, aliases=list(aliases), help=summary, description=summary)
        sub.set_defaults(verb=name, _parser=sub)
        sub.add_argument("--debug", action="store_true", help="debug logging")
        if json:
            sub.add_argument("--json", action="store_true", help="machine-readable output")
        return sub

    sub = verb("list", "Show accounts with their usage.", "ls", json=True)
    sub.add_argument("--token-status", action="store_true", help="also show the stored token state")
    sub.add_argument("--refresh", action="store_true", help="re-read usage that is older than the 3-minute floor")
    verb("status", "Show the active account.", json=True)
    sub = verb("switch", "Rotate to the next account, or go to NUM|EMAIL|ALIAS.", json=True)
    sub.add_argument("target", nargs="?", metavar="NUM|EMAIL|ALIAS")
    sub.add_argument("--strategy", choices=("best", "next-available"), help="pick the account instead of rotating")
    sub.add_argument("--model", help="with --strategy: also count these per-model weekly limits (comma list, or 'all')")
    sub.add_argument("--force", action="store_true", help="activate stored credentials without backing up the current login")
    sub.add_argument("--exclusive", action="store_true", help="refuse while a 'run' session of the target is live")
    sub.add_argument("--auto", action="store_true", help="the switch is automatic (a limit was hit): it sets no manual hold")
    sub = verb("add", "Back up the current Claude Code login as a managed account.")
    sub.add_argument("--slot", type=int, metavar="NUM")
    sub.add_argument("--alias", metavar="NAME")
    sub = verb("add-token", "Add an account from a setup-token or API key (- reads stdin).")
    sub.add_argument("token", nargs="?", metavar="TOKEN")
    sub.add_argument("--email", metavar="EMAIL")
    sub.add_argument("--slot", type=int, metavar="NUM")
    for name, summary, aliases in (("remove", "Remove an account.", ("rm",)),
                                   ("disable", "Keep an account out of automatic switching.", ()),
                                   ("enable", "Let a disabled account be switched to again.", ())):
        verb(name, summary, *aliases).add_argument("target", metavar="NUM|EMAIL|ALIAS")
    sub = verb("export", "Write accounts to a file.")
    sub.add_argument("path", metavar="PATH")
    sub.add_argument("--account", metavar="NUM|EMAIL", help="export only this account")
    sub.add_argument("--full", action="store_true", help="include everything needed to restore, not just logins")
    sub = verb("import", "Read accounts from an export file.")
    sub.add_argument("path", metavar="PATH")
    sub.add_argument("--force", action="store_true", help="replace accounts that already exist")
    sub = verb("import-usage", "Adopt usage readings from another machine (- reads stdin).")
    sub.add_argument("path", metavar="PATH")
    sub.add_argument("--hold", type=_hold_seconds, metavar="SECONDS", help="stop fetching usage for this long (0 lifts a hold)")
    sub = verb("map", "Map a folder to an account; with no arguments, list the mappings.")
    sub.add_argument("account", nargs="?", metavar="NUM|EMAIL|ALIAS")
    sub.add_argument("path", nargs="?", metavar="PATH", help="default: the current directory")
    verb("unmap", "Remove a folder mapping.").add_argument("path", nargs="?", metavar="PATH", help="default: the current directory")
    sub = verb("alias", "Set, list or remove (--unset) account aliases.")
    sub.add_argument("account", nargs="?", metavar="NUM|EMAIL")
    sub.add_argument("name", nargs="?", metavar="NAME")
    sub.add_argument("--unset", action="store_true", help="remove the account's alias")
    verb("enroll", "Adopt the login held in a separate Claude config directory.").add_argument("dir", metavar="DIR")
    verb("swap", "Exchange two accounts' slot numbers.").add_argument("accounts", nargs=2, metavar=("A", "B"))
    sub = verb("move", "Move an account to another slot.")
    sub.add_argument("account", metavar="NUM|EMAIL|ALIAS")
    sub.add_argument("slot", metavar="SLOT")
    verb("unclaimed", "List stashed credential entries.").add_argument("--purge", metavar="ID", help="delete one entry")
    verb("purge", "Delete all stored data (your current login is untouched).")
    verb("upgrade", "Check GitHub for a newer release (nothing is downloaded).", "update")
    verb("tui", "Open the account dashboard.")
    verb("watch", "Open the dashboard as a read-only live monitor.")
    sub = verb("menubar", "Start the macOS menu bar.")
    sub.add_argument("--install-service", action="store_true", help="start it at login")
    sub.add_argument("--uninstall-service", action="store_true")
    sub.add_argument("--service-status", action="store_true")
    return parser


# ------------------------------------------------------------------ handlers

def _switcher(args):
    from claude_swap.switcher import ClaudeAccountSwitcher

    return ClaudeAccountSwitcher(debug=getattr(args, "debug", False))


def _emit(payload) -> None:
    if payload is not None:
        print(jo.dumps(payload))


def _usage(args, message: str) -> None:
    args._parser.error(message)


def _list(args) -> None:
    if args.json and args.token_status:
        _usage(args, "--json and --token-status cannot be combined")
    from claude_swap.session import SessionManager

    sw = _switcher(args)
    SessionManager(sw).seal_idle_profiles()  # the tray polls this; windows closed without an exit seal need sealing
    sw.force_usage_refresh = args.refresh
    _emit(sw.list_accounts(show_token_status=args.token_status, json_output=args.json))


def _status(args) -> None:
    _emit(_switcher(args).status(json_output=args.json))


def _switch(args) -> None:
    from claude_swap.autoswitch import switch_recorded
    from claude_swap.paths import get_backup_root
    from claude_swap.settings import load_settings, parse_model_names

    if args.target:
        if args.strategy or args.model:
            _usage(args, "--strategy and --model only apply to a bare 'switch' (no target)")
        sw = _switcher(args)
        _emit(switch_recorded(sw, lambda: sw.switch_to(args.target, json_output=args.json, force=args.force,
                                                       exclusive=args.exclusive), manual=not args.auto))
        return
    if args.model and not args.strategy:
        _usage(args, "--model only works together with --strategy")
    if args.force or args.exclusive or args.auto:
        _usage(args, "--force, --exclusive and --auto need a target account")
    sw = _switcher(args)
    models, source = parse_model_names(args.model), "cli"
    if args.strategy and not models:
        models, source = parse_model_names(load_settings(get_backup_root()).model), "autoswitch.model"
    payload = switch_recorded(sw, lambda: sw.switch(args.strategy, json_output=args.json, models=models,
                                                    model_source="--model" if args.model else None), manual=True)
    if isinstance(payload, dict) and args.strategy and models:
        payload.update(models=list(models), modelSource=source)
    _emit(payload)


def _add(args) -> None:
    _switcher(args).add_account(slot=args.slot, alias=args.alias)


def _add_token(args) -> None:
    _switcher(args).add_account_from_token(args.token or "", email=args.email, slot=args.slot)


def _remove(args) -> None:
    _switcher(args).remove_account(args.target)


def _disable(args) -> None:
    _switcher(args).set_account_disabled(args.target, True)


def _enable(args) -> None:
    _switcher(args).set_account_disabled(args.target, False)


def _export(args) -> None:
    from claude_swap import transfer

    transfer.export_accounts(_switcher(args), args.path, account=args.account, full=args.full)


def _import(args) -> None:
    from claude_swap import transfer

    transfer.import_accounts(_switcher(args), args.path, force=args.force)


def _import_usage(args) -> None:
    from claude_swap import transfer

    transfer.import_usage(_switcher(args), args.path, hold_s=args.hold)


def _map(args) -> None:
    from claude_swap.mappings import normalize_path

    sw = _switcher(args)
    if args.account is None:
        sw.list_mappings()
    else:
        sw.map_directory(normalize_path(args.path or os.getcwd()), args.account)


def _unmap(args) -> None:
    from claude_swap.mappings import normalize_path

    _switcher(args).unmap_directory(normalize_path(args.path or os.getcwd()))


def _alias(args) -> None:
    if args.unset and args.name:
        _usage(args, "--unset takes no NAME")
    if args.unset and not args.account:
        _usage(args, "--unset needs an account")
    sw = _switcher(args)
    if args.account is None:
        rows = sw.list_aliases()
        if not rows:
            print("No aliases set")
            return
        print(printer.bolded("Aliases:"))
        for num, name, email in rows:
            print(f"  {num}: {name} {printer.muted(f'({email})')}")
    elif args.unset:
        print(f"Removed alias for Account {sw.unset_alias(args.account)}")
    elif args.name is None:
        _usage(args, "give a NAME for the alias, or --unset to remove it")
    else:
        num, name = sw.set_alias(args.account, args.name)
        print(f"Set alias '{name}' for Account {num}")


def _enroll(args) -> None:
    from claude_swap.enroll import enroll

    sw = _switcher(args)
    sw._refuse_session_shell()
    print(f"Enrolled {enroll(sw, args.dir)}")


def _swap(args) -> None:
    _switcher(args).swap_accounts(*args.accounts)


def _move(args) -> None:
    _switcher(args).move_account(args.account, args.slot)


def _unclaimed(args) -> None:
    if not _switcher(args).unclaimed(args.purge):
        sys.exit(1)


def _purge(args) -> None:
    _switcher(args).purge()


def _upgrade(args) -> None:
    from claude_swap import update_check

    update_check.run_upgrade()


def _tui(args, start: str = "dashboard") -> None:
    from claude_swap import appearance
    from claude_swap.tui import run

    sw = _switcher(args)
    appearance.drain_stdin()
    sys.exit(run(sw) if start == "dashboard" else run(sw, start=start))


def _menubar(args) -> None:
    flags = [args.install_service, args.uninstall_service, args.service_status]
    if sum(flags) > 1:
        _usage(args, "choose one of --install-service, --uninstall-service, --service-status")
    if sys.platform != "darwin":
        raise ClaudeSwitchError("The menu bar is only available on macOS.")
    if not any(flags):
        from claude_swap import shiftbar_mac

        shiftbar_mac.main(["menubar"])
        return
    from claude_swap import launch_agent

    if args.install_service:
        from claude_swap import menubar

        info = launch_agent.install()
        print(f"Menu bar service installed ({info['label']}).")
        print(f"  plist: {info['plist']}")
        print(f"  logs:  {info['stderr_log']}")
        print(printer.dimmed("It starts at login. Run this command again after upgrading."))
        warning = menubar.framework_build_warning()
        if warning:
            printer.warning(f"{warning}\nThen run: {_prog()} menubar --install-service", file=sys.stderr)
    elif args.uninstall_service:
        info = launch_agent.uninstall()
        print("Menu bar service removed." if info["was_loaded"] or info["removed_plist"]
              else "Menu bar service was not installed.")
    else:
        info = launch_agent.status()
        if not info["installed"] and not info["loaded"]:
            print("Menu bar service is not installed.")
            print(printer.dimmed(f"Install it with: {_prog()} menubar --install-service"))
            return
        state = info["state"] or ("loaded" if info["loaded"] else "stopped")
        print(f"Menu bar service: {state}" + (f" (pid {info['pid']})" if info["pid"] else ""))
        print(f"  plist: {info['plist']}")
        if not info["installed"]:
            print(printer.dimmed("The plist is gone but launchd still holds the job."))


_HANDLERS = {
    "list": _list, "status": _status, "switch": _switch, "add": _add, "add-token": _add_token, "remove": _remove,
    "disable": _disable, "enable": _enable, "export": _export, "import": _import, "import-usage": _import_usage,
    "map": _map, "unmap": _unmap, "alias": _alias, "enroll": _enroll, "swap": _swap, "move": _move,
    "unclaimed": _unclaimed, "purge": _purge, "upgrade": _upgrade, "tui": _tui,
    "watch": lambda args: _tui(args, "watch"), "menubar": _menubar,
}


# ------------------------------------------------------------------ config

def _config(argv: list[str], prog: str) -> None:
    from claude_swap import settings as S
    from claude_swap.paths import get_backup_root

    epilog = "Settings:\n" + "\n".join(f"  {s.key:<32}{s.help} (default: {S.format_setting_value(s.default)})"
                                       for s in S.SETTING_SPECS.values())
    parser = argparse.ArgumentParser(prog=f"{prog} config", description="Read and change settings.", epilog=epilog,
                                     usage="%(prog)s [--json] [list | get KEY | set KEY VALUE | unset KEY | path]",
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--json", action="store_true", help="machine-readable output (list and get)")
    parser.add_argument("--debug", action="store_true")
    parser.add_argument("words", nargs="*", help=argparse.SUPPRESS)
    args = parser.parse_args(argv)
    action, *rest = args.words or ["list"]
    arity = {"list": 0, "get": 1, "set": 2, "unset": 1, "path": 0}
    if action not in arity:
        parser.error(f"unknown action '{action}' (choose from {', '.join(arity)})")
    if len(rest) != arity[action]:
        parser.error(f"'{action}' takes {arity[action]} argument(s)")
    if args.json and action not in ("list", "get"):
        parser.error("--json only works with 'list' and 'get'")
    root = get_backup_root()
    if action == "path":
        print(S.settings_path(root))
    elif action == "set":
        print(f"{rest[0]} = {S.format_setting_value(S.set_setting(root, rest[0], rest[1]))}")
    elif action == "unset":
        if S.unset_setting(root, rest[0]):
            print(f"{rest[0]} unset (default: {S.format_setting_value(S.setting_spec(rest[0]).default)})")
        else:
            print(printer.muted(f"{rest[0]} is not set; nothing to do"), file=sys.stderr)
    else:
        rows = S.effective_settings(root)
        if action == "get":
            S.setting_spec(rest[0])
            rows = [row for row in rows if row[0].key == rest[0]]
        if args.json and action == "get":
            spec, value, is_set = rows[0]
            print(jo.dumps({"schemaVersion": jo.SCHEMA_VERSION, "key": spec.key, "value": value, "isSet": is_set}))
        elif args.json:
            print(jo.dumps({"schemaVersion": jo.SCHEMA_VERSION, "path": str(S.settings_path(root)),
                            "settings": [{"key": s.key, "value": v, "isSet": i} for s, v, i in rows]}))
        elif action == "get":
            print(S.format_setting_value(rows[0][1]))
        else:
            width = max(len(s.key) for s, _, _ in rows)
            vwidth = max(len(S.format_setting_value(v)) for _, v, _ in rows)
            for spec, value, is_set in rows:
                line = f"{spec.key:<{width}}  {S.format_setting_value(value):<{vwidth}}"
                print(line.rstrip() if is_set else f"{line}  {printer.dimmed('(default)')}")


# ------------------------------------------------------------------ process

def _prepare_process() -> None:
    if sys.platform == "win32":
        os.environ.setdefault("NoDefaultCurrentDirectoryInExePath", "1")  # never pick up a `claude` planted in the cwd
    printer.force_utf8_output()
    try:
        import truststore

        truststore.inject_into_ssl()  # the OS verifier: stale duplicate Windows intermediates break token refresh
    except Exception:  # noqa: BLE001
        pass


def _setup_theme(argv: list[str]) -> None:
    try:
        from claude_swap import appearance
        from claude_swap.paths import get_backup_root
        from claude_swap.settings import load_ui_settings

        setting = load_ui_settings(get_backup_root()).theme
        colors = printer.colors_enabled()
        if setting != "auto" or appearance.cli_should_probe(argv, colors_enabled=colors):
            printer.set_theme(appearance.cli_theme(setting, colors=colors))
    except Exception:  # noqa: BLE001 - cosmetic
        pass


def _delegate(command: str, rest: list[str]) -> None:
    """Commands owned by other modules: their return value is the exit code."""
    if command in _PROVIDERS:
        from claude_swap.providers import _auto

        module = importlib.import_module(f"claude_swap.providers.{_PROVIDERS[command]}")
        sys.exit(_auto.main(module, rest))
    target = {"handoff": "handoff", "transplant": "transplant", "stats-sync": "stats_merge", "check": "turns", "machines": "machines"}.get(command)
    if target:
        sys.exit(importlib.import_module(f"claude_swap.{target}").main(rest))


def _interactive() -> bool:
    try:
        return sys.stdin.isatty() and sys.stdout.isatty()
    except (AttributeError, ValueError):
        return False


def _refuse_root() -> None:
    if hasattr(os, "geteuid") and os.geteuid() == 0:
        raise ClaudeSwitchError("Do not run this script as root")


def _run(argv: list[str], prog: str) -> None:
    command, rest = (argv[0], argv[1:]) if argv else ("", [])
    _delegate(command, rest)
    _setup_theme(argv)
    if command in ("help", "-h", "--help"):
        print(help_text(prog))
        return
    if command not in ("upgrade", "update", "run", "auto"):  # run and auto refuse root themselves
        _refuse_root()
    if command == "run":
        from claude_swap.session import run_command

        run_command(rest, lambda debug: _switcher(argparse.Namespace(debug=debug)))  # never returns
        return
    if command == "auto":
        from claude_swap.autoswitch import run_auto

        sys.exit(run_auto(rest))
    if command == "config":
        return _config(rest, prog)
    if not argv and _interactive():
        argv = ["tui"]
    parser = _build_parser(prog)
    args = parser.parse_args(argv)
    handler = _HANDLERS.get(getattr(args, "verb", None))
    if handler is None:
        parser.error(f"no command given - try '{prog} help'")
    handler(args)


def main() -> None:
    argv = sys.argv[1:]
    command = argv[0] if argv else ""
    json_mode = "--json" in argv and command in _JSON_COMMANDS
    _prepare_process()
    try:
        _run(argv, _prog())
    except KeyboardInterrupt:
        message = "Upgrade cancelled" if command in ("upgrade", "update") else "Operation cancelled"
        print(printer.dimmed(message), file=sys.stderr if json_mode else sys.stdout)
        sys.exit(130)
    except ClaudeSwitchError as exc:
        if json_mode:
            print(jo.dumps(jo.error_envelope(exc)))
        else:
            printer.error(f"Error: {exc}")
        sys.exit(1)
    if "--json" not in argv and command not in _NO_NOTICE:
        try:
            from claude_swap import update_check
            from claude_swap.paths import get_backup_root

            update_check.maybe_notify(get_backup_root())
        except Exception:  # noqa: BLE001
            pass
